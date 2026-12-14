using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spellbook.Models;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class PrivateStorageTests
{
    private static readonly VerifiedOwnerContext Alice = VerifiedOwnerContext.Create("owner_alice_sha256", "Alice");
    private static readonly VerifiedOwnerContext Bob = VerifiedOwnerContext.Create("owner_bob_sha256", "Bob");

    [TestMethod]
    public void VerifiedOwnerContextValidatesCanonicalOwnerIdentifiers()
    {
        TestChecks.AreEqual("owner_alice_sha256", Alice.OwnerId);
        TestChecks.AreEqual("Alice", Alice.DisplayHandle);
        TestChecks.AreEqual("VerifiedOwner(owner_alice_sha256)", Alice.ToString());

        var noHandle = VerifiedOwnerContext.Create("  owner_trimmed  ", "   ");
        TestChecks.AreEqual("owner_trimmed", noHandle.OwnerId);
        TestChecks.IsNull(noHandle.DisplayHandle);

        TestChecks.Throws<ArgumentException>(() => VerifiedOwnerContext.Create(""));
        TestChecks.Throws<ArgumentException>(() => VerifiedOwnerContext.Create("   "));
        TestChecks.Throws<ArgumentException>(() => VerifiedOwnerContext.Create(new string('a', 129)));
        TestChecks.Throws<ArgumentException>(() => VerifiedOwnerContext.Create("owner with space"));
        TestChecks.Throws<ArgumentException>(() => VerifiedOwnerContext.Create("owner\u0001ctrl"));
    }

    [TestMethod]
    public void DeckValidationEnforcesSchemaLimitsMediaBoundaryAndEnvelopeNormalization()
    {
        var validDeck = CreateDeck("Izzet Tempo", "Modern", ("Lightning Bolt", 4, "Main"));
        validDeck.Cards[0].Details = new CardDetails
        {
            ManaValue = 1,
            ManaCost = "{R}",
            TypeLine = "Instant",
            Colors = "R",
            ImageUrl = "https://cards.scryfall.io/small/front/a/b/bolt.jpg",
            RolesReviewed = true,
            Removal = true
        };

        TestChecks.IsNull(DeckValidation.ValidateDeck(validDeck));
        TestChecks.IsNull(DeckValidation.ValidateIdempotencyKey(null));
        TestChecks.IsNull(DeckValidation.ValidateIdempotencyKey("key-123_abc"));
        TestChecks.Contains("blank", DeckValidation.ValidateIdempotencyKey("   ")!);
        TestChecks.Contains("exceed", DeckValidation.ValidateIdempotencyKey(new string('k', 129))!);
        TestChecks.Contains("visible ASCII", DeckValidation.ValidateIdempotencyKey("bad key")!);

        TestChecks.Contains("required", DeckValidation.ValidateDeck(null)!);
        TestChecks.Contains("name", DeckValidation.ValidateDeck(new Deck { Name = "" })!);
        TestChecks.Contains("name", DeckValidation.ValidateDeck(new Deck { Name = new string('N', 161) })!);
        TestChecks.Contains("format", DeckValidation.ValidateDeck(new Deck { Name = "D", Format = "" })!);
        TestChecks.Contains("format", DeckValidation.ValidateDeck(new Deck { Name = "D", Format = new string('F', 81) })!);
        TestChecks.Contains("1,000", DeckValidation.ValidateDeck(new Deck { Name = "D", Cards = null! })!);
        TestChecks.Contains("1,000", DeckValidation.ValidateDeck(new Deck
        {
            Name = "D",
            Cards = Enumerable.Range(0, 1001).Select(i => new DeckCard { Name = $"Card {i}" }).ToList()
        })!);

        // Card-level and untrusted media checks
        TestChecks.Contains("valid name", DeckValidation.ValidateDeck(new Deck { Name = "D", Cards = [null!] })!);
        TestChecks.Contains("valid name", DeckValidation.ValidateDeck(new Deck { Name = "D", Cards = [new DeckCard { Name = "" }] })!);
        TestChecks.Contains("valid name", DeckValidation.ValidateDeck(new Deck { Name = "D", Cards = [new DeckCard { Name = new string('C', 201) }] })!);
        TestChecks.Contains("between 1 and 250", DeckValidation.ValidateDeck(new Deck { Name = "D", Cards = [new DeckCard { Name = "Opt", Quantity = 0 }] })!);
        TestChecks.Contains("between 1 and 250", DeckValidation.ValidateDeck(new Deck { Name = "D", Cards = [new DeckCard { Name = "Opt", Quantity = 251 }] })!);
        TestChecks.Contains("section", DeckValidation.ValidateDeck(new Deck { Name = "D", Cards = [new DeckCard { Name = "Opt", Section = "" }] })!);
        TestChecks.Contains("section", DeckValidation.ValidateDeck(new Deck { Name = "D", Cards = [new DeckCard { Name = "Opt", Section = new string('S', 81) }] })!);
        TestChecks.Contains("Duplicate", DeckValidation.ValidateDeck(new Deck
        {
            Name = "D",
            Cards = [new DeckCard { Name = "Opt", Section = "Main" }, new DeckCard { Name = "opt", Section = "main" }]
        })!);

        // CardDetails validation including blocking data: URIs / non-Scryfall image URLs
        var badDetailsCases = new[]
        {
            new CardDetails { ManaValue = double.NaN },
            new CardDetails { ManaValue = -1 },
            new CardDetails { ManaValue = 1001 },
            new CardDetails { TypeLine = new string('T', 501) },
            new CardDetails { ManaCost = new string('M', 101) },
            new CardDetails { Colors = "WUBRGC" },
            new CardDetails { Colors = "CW" },
            new CardDetails { Colors = "Z" },
            new CardDetails { ImageUrl = "data:image/png;base64,AAAA" },
            new CardDetails { ImageUrl = "https://evil.example/photo.jpg" },
            new CardDetails { ImageUrl = "http://cards.scryfall.io/bolt.jpg" }
        };
        foreach (var badDetails in badDetailsCases)
        {
            var deck = CreateDeck("Bad Details", "Modern", ("Opt", 1, "Main"));
            deck.Cards[0].Details = badDetails;
            TestChecks.Contains("Card details", DeckValidation.ValidateDeck(deck)!);
        }

        // Oversized deck payload (>256 KiB) rejected
        var oversized = new Deck
        {
            Name = "Oversized",
            Format = "Commander",
            Cards = Enumerable.Range(0, 600).Select(i => new DeckCard
            {
                Name = $"Card-{i}-{new string('X', 150)}",
                Quantity = 1,
                Section = "Main",
                Details = new CardDetails { TypeLine = new string('T', 400) }
            }).ToList()
        };
        TestChecks.Contains("byte limit", DeckValidation.ValidateDeck(oversized)!);

        // Envelope normalization and fail-closed schema versioning
        var deckId = Guid.NewGuid();
        var envelope = new StoredDeckEnvelope
        {
            SchemaVersion = 1,
            DeckId = deckId,
            OwnerId = Alice.OwnerId,
            Revision = 2,
            Deck = validDeck
        };
        var normalized = DeckValidation.NormalizeEnvelope(envelope);
        TestChecks.AreEqual(deckId, normalized.Deck.Id);
        TestChecks.AreEqual(1, normalized.SchemaVersion);

        TestChecks.Throws<InvalidDataException>(() => DeckValidation.NormalizeEnvelope(null));
        TestChecks.Throws<InvalidDataException>(() => DeckValidation.NormalizeEnvelope(new StoredDeckEnvelope { SchemaVersion = 0, DeckId = deckId, OwnerId = Alice.OwnerId, Revision = 1, Deck = validDeck }));
        TestChecks.Throws<InvalidDataException>(() => DeckValidation.NormalizeEnvelope(new StoredDeckEnvelope { SchemaVersion = 2, DeckId = deckId, OwnerId = Alice.OwnerId, Revision = 1, Deck = validDeck }));
        TestChecks.Throws<InvalidDataException>(() => DeckValidation.NormalizeEnvelope(new StoredDeckEnvelope { SchemaVersion = 1, DeckId = Guid.Empty, OwnerId = Alice.OwnerId, Revision = 1, Deck = validDeck }));
        TestChecks.Throws<InvalidDataException>(() => DeckValidation.NormalizeEnvelope(new StoredDeckEnvelope { SchemaVersion = 1, DeckId = deckId, OwnerId = Alice.OwnerId, Revision = 0, Deck = validDeck }));
        TestChecks.Throws<InvalidDataException>(() => DeckValidation.NormalizeEnvelope(new StoredDeckEnvelope { SchemaVersion = 1, DeckId = deckId, OwnerId = Alice.OwnerId, Revision = 1, Deck = new Deck { Name = "" } }));
    }

    [TestMethod]
    public void DeckValidationAcceptsServerShapedBoundaryEnvelopeWithJsIsoTimestamp()
    {
        TestChecks.AreEqual("2026-12-05T00:00:00.000Z", DeckValidation.FormatCanonicalUtcTimestamp(DateTimeOffset.Parse("2026-12-05T00:00:00.000Z")));
        TestChecks.AreEqual("2026-12-05T00:00:00.123Z", DeckValidation.FormatCanonicalUtcTimestamp(DateTimeOffset.Parse("2026-12-05T00:00:00.123Z")));
        TestChecks.AreEqual("2026-12-05T00:00:00.120Z", DeckValidation.FormatCanonicalUtcTimestamp(DateTimeOffset.Parse("2026-12-05T02:00:00.120+02:00")));
        TestChecks.AreEqual("2026-12-05T00:00:00.1234567Z", DeckValidation.FormatCanonicalUtcTimestamp(DateTimeOffset.Parse("2026-12-05T00:00:00.1234567+00:00")));
        TestChecks.AreEqual("2026-12-05T00:00:00.0005Z", DeckValidation.FormatCanonicalUtcTimestamp(DateTimeOffset.Parse("2026-12-05T00:00:00.0005000+00:00")));

        var deckId = Guid.Parse("00000000-0000-4000-8000-000000000001");
        var jsWireOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var clientDeserializeOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        foreach (var jsTimestamp in new[] { "2026-12-05T00:00:00.000Z", "2026-12-05T00:00:00.123Z" })
        {
            var cardNames = Enumerable.Range(0, 1000)
                .Select(i => i == 0 ? "0000-💡-" + new string('a', 90) : $"{i:D4}-{new string('a', 95)}")
                .ToArray();
            var section = new string('s', 75);

            string SerializeServerDeck(string deckName) => JsonSerializer.Serialize(new
            {
                id = deckId.ToString("D"),
                name = deckName,
                format = "Modern",
                updatedUtc = jsTimestamp,
                cards = cardNames.Select(name => new
                {
                    name,
                    quantity = 4,
                    section,
                    details = (CardDetails?)null
                })
            }, jsWireOptions);

            var remaining = PrivateStorageLimits.MaxDeckPayloadBytes - Encoding.UTF8.GetByteCount(SerializeServerDeck("Élan 💡"));
            TestChecks.IsTrue(remaining > 0);
            for (var i = 0; i < cardNames.Length && remaining > 0; i++)
            {
                var add = Math.Min(remaining, 200 - cardNames[i].Length);
                cardNames[i] += new string('x', add);
                remaining -= add;
            }
            TestChecks.AreEqual(0, remaining);

            var exactDeckJson = SerializeServerDeck("Élan 💡");
            TestChecks.AreEqual(PrivateStorageLimits.MaxDeckPayloadBytes, Encoding.UTF8.GetByteCount(exactDeckJson));
            TestChecks.Contains($"\"updatedUtc\":\"{jsTimestamp}\"", exactDeckJson);

            var exactEnvelopeJson =
                $$"""{"schemaVersion":1,"deckId":"{{deckId:D}}","ownerId":"{{Alice.OwnerId}}","revision":1,"createdUtc":"{{jsTimestamp}}","updatedUtc":"{{jsTimestamp}}","deck":{{exactDeckJson}},"clientRequestId":null}""";
            var exactEnvelope = JsonSerializer.Deserialize<StoredDeckEnvelope>(exactEnvelopeJson, clientDeserializeOptions);
            Assert.IsNotNull(exactEnvelope);
            TestChecks.AreEqual(PrivateStorageLimits.MaxDeckPayloadBytes, DeckValidation.GetPersistedPayloadByteCount(exactEnvelope.Deck));

            var normalized = DeckValidation.NormalizeEnvelope(exactEnvelope);
            TestChecks.AreEqual(deckId, normalized.Deck.Id);
            TestChecks.AreEqual("Élan 💡", normalized.Deck.Name);

            var overLimitDeckJson = SerializeServerDeck("Élan 💡!");
            TestChecks.AreEqual(PrivateStorageLimits.MaxDeckPayloadBytes + 1, Encoding.UTF8.GetByteCount(overLimitDeckJson));
            var overLimitEnvelopeJson =
                $$"""{"schemaVersion":1,"deckId":"{{deckId:D}}","ownerId":"{{Alice.OwnerId}}","revision":1,"createdUtc":"{{jsTimestamp}}","updatedUtc":"{{jsTimestamp}}","deck":{{overLimitDeckJson}},"clientRequestId":null}""";
            var overLimitEnvelope = JsonSerializer.Deserialize<StoredDeckEnvelope>(overLimitEnvelopeJson, clientDeserializeOptions);
            Assert.IsNotNull(overLimitEnvelope);
            TestChecks.Throws<InvalidDataException>(() => DeckValidation.NormalizeEnvelope(overLimitEnvelope));
        }
    }

    [TestMethod]
    public void ContentEqualityComparesNormalizedDecksAndCardDetails()
    {
        var a = CreateDeck("Burn", "Modern", ("Mountain", 20, "Main"), ("Lightning Bolt", 4, "Main"));
        var b = CreateDeck(" Burn ", "Modern", ("lightning bolt", 4, "main"), ("Mountain", 20, "Main"));
        TestChecks.IsTrue(DeckValidation.AreDecksContentEqual(a, b));

        var diffName = CreateDeck("Other", "Modern", ("Mountain", 20, "Main"), ("Lightning Bolt", 4, "Main"));
        TestChecks.IsFalse(DeckValidation.AreDecksContentEqual(a, diffName));

        var diffCount = CreateDeck("Burn", "Modern", ("Mountain", 20, "Main"));
        TestChecks.IsFalse(DeckValidation.AreDecksContentEqual(a, diffCount));

        var diffQty = CreateDeck("Burn", "Modern", ("Mountain", 19, "Main"), ("Lightning Bolt", 4, "Main"));
        TestChecks.IsFalse(DeckValidation.AreDecksContentEqual(a, diffQty));

        a.Cards[0].Details = new CardDetails { ManaValue = 0, TypeLine = "Basic Land", Colors = "R", Draw = false };
        TestChecks.IsFalse(DeckValidation.AreDecksContentEqual(a, b));
        TestChecks.IsFalse(DeckValidation.AreDecksContentEqual(b, a));

        b.Cards[1].Details = new CardDetails { ManaValue = 0, TypeLine = "Basic Land", Colors = "r", Draw = false };
        TestChecks.IsTrue(DeckValidation.AreDecksContentEqual(a, b));

        b.Cards[1].Details!.Ramp = true;
        TestChecks.IsFalse(DeckValidation.AreDecksContentEqual(a, b));
    }

    [TestMethod]
    public async Task RepositoryBlocksUnauthenticatedAccessAndEnforcesCrossUserIsolation()
    {
        var repo = new InMemoryPrivateDeckRepository();
        var deck = CreateDeck("Alice Private Deck", "Commander", ("Sol Ring", 1, "Main"));
        var untrustedClientId = deck.Id;

        // Unauthenticated requests fail closed
        await TestChecks.ThrowsAsync<UnauthorizedAccessException>(() => repo.ListAsync(null));
        await TestChecks.ThrowsAsync<UnauthorizedAccessException>(() => repo.GetAsync(null, Guid.NewGuid()));
        await TestChecks.ThrowsAsync<UnauthorizedAccessException>(() => repo.ExportAllAsync(null));
        TestChecks.AreEqual(DeckWriteStatus.Unauthorized, (await repo.CreateAsync(null, deck)).Status);
        TestChecks.AreEqual(DeckWriteStatus.Unauthorized, (await repo.UpdateAsync(null, Guid.NewGuid(), 1, deck)).Status);
        TestChecks.AreEqual(DeckWriteStatus.Unauthorized, (await repo.DeleteAsync(null, Guid.NewGuid(), 1)).Status);
        TestChecks.IsFalse((await repo.DeleteAllForOwnerAsync(null, true)).Succeeded);

        // Alice creates deck; server assigns a fresh ID and binds owner strictly from verified context
        var created = await repo.CreateAsync(Alice, deck);
        TestChecks.IsTrue(created.Succeeded);
        TestChecks.AreEqual(Alice.OwnerId, created.Envelope!.OwnerId);
        TestChecks.AreNotEqual(untrustedClientId, created.Envelope.DeckId);
        TestChecks.AreEqual(created.Envelope.DeckId, created.Envelope.Deck.Id);
        TestChecks.AreEqual(1L, created.Envelope.Revision);

        // Mutating caller object does not alter persisted copy
        created.Envelope.Deck.Name = "Mutated Caller Copy";
        var fetchedByAlice = await repo.GetAsync(Alice, created.Envelope.DeckId);
        TestChecks.AreEqual("Alice Private Deck", fetchedByAlice!.Deck.Name);

        // Bob cannot list, read, update, delete, or export Alice's deck by guessing/supplying her deck ID
        var bobList = await repo.ListAsync(Bob);
        TestChecks.Empty(bobList.Items);
        TestChecks.AreEqual(0, bobList.TotalCount);
        TestChecks.IsNull(await repo.GetAsync(Bob, created.Envelope.DeckId));
        TestChecks.IsNull(await repo.GetAsync(Alice, Guid.Empty));

        var bobUpdate = await repo.UpdateAsync(Bob, created.Envelope.DeckId, 1, CreateDeck("Hijacked", "Commander"));
        TestChecks.AreEqual(DeckWriteStatus.NotFound, bobUpdate.Status);

        var bobDelete = await repo.DeleteAsync(Bob, created.Envelope.DeckId, 1);
        TestChecks.AreEqual(DeckWriteStatus.NotFound, bobDelete.Status);

        var bobExport = await repo.ExportAllAsync(Bob);
        TestChecks.Empty(bobExport.Decks);

        // Bob deleting his own account leaves Alice's deck untouched
        var bobDeleteAll = await repo.DeleteAllForOwnerAsync(Bob, confirmed: true);
        TestChecks.IsTrue(bobDeleteAll.Succeeded);
        TestChecks.AreEqual(0, bobDeleteAll.DeletedDeckCount);
        TestChecks.AreEqual("Alice Private Deck", (await repo.GetAsync(Alice, created.Envelope.DeckId))!.Deck.Name);
    }

    [TestMethod]
    public async Task RepositoryEnforcesOptimisticConcurrencyIdempotencyPaginationAndQuotas()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-05T12:00:00Z"));
        var repo = new InMemoryPrivateDeckRepository(clock);

        // Validation & bad inputs on repository
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await repo.CreateAsync(Alice, new Deck { Name = "" })).Status);
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await repo.CreateAsync(Alice, CreateDeck("Ok", "Modern"), "bad key")).Status);
        TestChecks.AreEqual(DeckWriteStatus.NotFound, (await repo.UpdateAsync(Alice, Guid.Empty, 1, CreateDeck("Ok", "Modern"))).Status);
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await repo.UpdateAsync(Alice, Guid.NewGuid(), 0, CreateDeck("Ok", "Modern"))).Status);
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await repo.UpdateAsync(Alice, Guid.NewGuid(), 1, new Deck { Name = "" })).Status);
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await repo.UpdateAsync(Alice, Guid.NewGuid(), 1, CreateDeck("Ok", "Modern"), "bad key")).Status);
        TestChecks.AreEqual(DeckWriteStatus.NotFound, (await repo.DeleteAsync(Alice, Guid.Empty, 1)).Status);
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await repo.DeleteAsync(Alice, Guid.NewGuid(), 0)).Status);
        await TestChecks.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.ListAsync(Alice, new DeckPageRequest(-1, 10)));
        await TestChecks.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.ListAsync(Alice, new DeckPageRequest(0, 0)));
        await TestChecks.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.ListAsync(Alice, new DeckPageRequest(0, 101)));

        // Idempotent create replay (and isolation across owners)
        var create1 = await repo.CreateAsync(Alice, CreateDeck("Deck One", "Modern"), "idem-1");
        var createReplay = await repo.CreateAsync(Alice, CreateDeck("Deck One", "Modern"), "idem-1");
        TestChecks.IsTrue(createReplay.IdempotentReplay);
        TestChecks.AreEqual(create1.Envelope!.DeckId, createReplay.Envelope!.DeckId);

        var bobSameKey = await repo.CreateAsync(Bob, CreateDeck("Bob Deck", "Modern"), "idem-1");
        TestChecks.IsFalse(bobSameKey.IdempotentReplay);
        TestChecks.AreNotEqual(create1.Envelope.DeckId, bobSameKey.Envelope!.DeckId);

        // Reusing create idempotency key for update fails closed
        var wrongOpReuse = await repo.UpdateAsync(Alice, create1.Envelope.DeckId, 1, CreateDeck("Deck One", "Modern"), "idem-1");
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, wrongOpReuse.Status);

        // Concurrent edits: Device 1 succeeds (rev 1 -> 2), Device 2 gets Conflict with serverVersion intact
        clock.Advance(TimeSpan.FromMinutes(1));
        var update1 = await repo.UpdateAsync(Alice, create1.Envelope.DeckId, 1, CreateDeck("Device 1 Version", "Modern"), "idem-upd-1");
        TestChecks.IsTrue(update1.Succeeded);
        TestChecks.AreEqual(2L, update1.Envelope!.Revision);

        var updateReplay = await repo.UpdateAsync(Alice, create1.Envelope.DeckId, 1, CreateDeck("Device 1 Version", "Modern"), "idem-upd-1");
        TestChecks.IsTrue(updateReplay.IdempotentReplay);
        TestChecks.AreEqual(2L, updateReplay.Envelope!.Revision);

        // Reusing update key for create fails closed
        var wrongCreateReuse = await repo.CreateAsync(Alice, CreateDeck("Other", "Modern"), "idem-upd-1");
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, wrongCreateReuse.Status);

        var staleUpdate = await repo.UpdateAsync(Alice, create1.Envelope.DeckId, 1, CreateDeck("Device 2 Stale", "Modern"));
        TestChecks.AreEqual(DeckWriteStatus.Conflict, staleUpdate.Status);
        TestChecks.AreEqual(2L, staleUpdate.ConflictDetails!.CurrentRevision);
        TestChecks.AreEqual("Device 1 Version", staleUpdate.ConflictDetails.ServerVersion.Deck.Name);

        // Stale delete returns Conflict; matching revision deletes
        var staleDelete = await repo.DeleteAsync(Alice, create1.Envelope.DeckId, 1);
        TestChecks.AreEqual(DeckWriteStatus.Conflict, staleDelete.Status);
        TestChecks.AreEqual(2L, staleDelete.CurrentRevision);

        // Pagination ordering across multiple decks
        clock.Advance(TimeSpan.FromMinutes(1));
        var create2 = await repo.CreateAsync(Alice, CreateDeck("Deck Two", "Commander"));
        clock.Advance(TimeSpan.FromMinutes(1));
        var create3 = await repo.CreateAsync(Alice, CreateDeck("Deck Three", "Standard"));

        var page1 = await repo.ListAsync(Alice, new DeckPageRequest(0, 2));
        TestChecks.AreEqual(3, page1.TotalCount);
        TestChecks.AreEqual(2, page1.Items.Count);
        TestChecks.IsTrue(page1.HasMore);
        TestChecks.IsTrue(page1.Items[0].DeckId.CompareTo(page1.Items[1].DeckId) < 0);

        var page2 = await repo.ListAsync(Alice, new DeckPageRequest(2, 2));
        TestChecks.AreEqual(1, page2.Items.Count);
        TestChecks.IsFalse(page2.HasMore);

        // Explicit confirmation required for account deletion
        TestChecks.IsFalse((await repo.DeleteAllForOwnerAsync(Alice, confirmed: false)).Succeeded);
        var deletedAll = await repo.DeleteAllForOwnerAsync(Alice, confirmed: true);
        TestChecks.IsTrue(deletedAll.Succeeded);
        TestChecks.AreEqual(3, deletedAll.DeletedDeckCount);
        TestChecks.Empty((await repo.ListAsync(Alice)).Items);

        // Enforce 500-deck per-owner limit without affecting other owners
        for (var i = 0; i < PrivateStorageLimits.MaxDecksPerOwner; i++)
        {
            var r = await repo.CreateAsync(Alice, CreateDeck($"Deck {i}", "Modern"));
            TestChecks.IsTrue(r.Succeeded);
        }
        var overLimit = await repo.CreateAsync(Alice, CreateDeck("Deck 501", "Modern"));
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, overLimit.Status);
        TestChecks.Contains("500", overLimit.ErrorMessage!);

        // Cancellation honored
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await TestChecks.ThrowsAsync<OperationCanceledException>(() => repo.ListAsync(Alice, cancellationToken: cts.Token));
    }

    [TestMethod]
    public async Task CursorSurvivesEarlierDeletionAndDeletedReceiptsCannotRestoreDecks()
    {
        var repo = new InMemoryPrivateDeckRepository();
        var deck = CreateDeck("First", "Modern");
        var created = (await repo.CreateAsync(Alice, deck, "create-key")).Envelope!;
        var updated = (await repo.UpdateAsync(Alice, created.DeckId, 1, deck, "update-key")).Envelope!;
        await repo.CreateAsync(Alice, CreateDeck("Second", "Modern"));
        await repo.CreateAsync(Alice, CreateDeck("Third", "Modern"));
        var first = await repo.ListAsync(Alice, new DeckPageRequest(0, 1));
        var firstDeck = TestChecks.Single(first.Items);
        await repo.DeleteAsync(Alice, firstDeck.DeckId, firstDeck.Revision);
        var rest = await repo.ListAsync(Alice, new DeckPageRequest(0, 10, firstDeck.DeckId));
        TestChecks.AreEqual(2, rest.Items.Count);
        await TestChecks.ThrowsAsync<ArgumentException>(() => repo.ListAsync(Alice, new DeckPageRequest(1, 10, firstDeck.DeckId)));

        if (firstDeck.DeckId != created.DeckId)
            await repo.DeleteAsync(Alice, created.DeckId, updated.Revision);
        TestChecks.AreEqual(DeckWriteStatus.NotFound, (await repo.CreateAsync(Alice, deck, "create-key")).Status);
        TestChecks.AreEqual(DeckWriteStatus.NotFound, (await repo.UpdateAsync(Alice, created.DeckId, 1, deck, "update-key")).Status);
        TestChecks.IsNull(await repo.GetAsync(Alice, created.DeckId));
    }

    [TestMethod]
    public async Task ExpiredReceiptsDoNotReplay()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-05T12:00:00Z"));
        var repo = new InMemoryPrivateDeckRepository(clock);
        var deck = CreateDeck("First", "Modern");
        var first = await repo.CreateAsync(Alice, deck, "key");
        clock.Advance(TimeSpan.FromHours(24));
        var second = await repo.CreateAsync(Alice, deck, "key");
        TestChecks.IsFalse(second.IdempotentReplay);
        TestChecks.AreNotEqual(first.Envelope!.DeckId, second.Envelope!.DeckId);
    }

    [TestMethod]
    public async Task SyncServiceSupportsCrossDeviceAccessAccountSwitchingAndConflictResolution()
    {
        var repo = new InMemoryPrivateDeckRepository();
        var device1Local = new FakeLocalDeckBackingStore([CreateDeck("Guest Deck", "Casual 60-card")]);
        var device2Local = new FakeLocalDeckBackingStore();

        TestChecks.Throws<ArgumentOutOfRangeException>(() => new PrivateDeckSyncService(repo, device1Local, maxTransientRetries: -1));
        TestChecks.Throws<ArgumentOutOfRangeException>(() => new PrivateDeckSyncService(repo, device1Local, maxTransientRetries: 6));

        var device1 = new PrivateDeckSyncService(repo, device1Local);
        var device2 = new PrivateDeckSyncService(repo, device2Local);

        // Guest default fails closed on private operations
        TestChecks.AreEqual(StorageSyncState.GuestLocalOnly, device1.State);
        await TestChecks.ThrowsAsync<UnauthorizedAccessException>(() => device1.RefreshFromCloudAsync());
        await TestChecks.ThrowsAsync<UnauthorizedAccessException>(() => device1.PreviewMigrationAsync());
        await TestChecks.ThrowsAsync<UnauthorizedAccessException>(() => device1.ExportAccountDataAsync());
        TestChecks.AreEqual(DeckWriteStatus.Unauthorized, (await device1.CreateCloudDeckAsync(CreateDeck("X", "Modern"))).Status);
        TestChecks.AreEqual(DeckWriteStatus.Unauthorized, (await device1.SaveCloudDeckAsync(Guid.NewGuid(), 1, CreateDeck("X", "Modern"))).Status);
        TestChecks.AreEqual(DeckWriteStatus.Unauthorized, (await device1.DeleteCloudDeckAsync(Guid.NewGuid(), 1, true)).Status);
        TestChecks.IsFalse((await device1.DeleteAccountDataAsync(true)).Succeeded);

        // Device 1 signs in as Alice and creates a deck
        await device1.SignInAsync(Alice);
        TestChecks.AreEqual(StorageSyncState.SignedInSynced, device1.State);
        var created = await device1.CreateCloudDeckAsync(CreateDeck("Cross-Device Deck", "Commander", ("Arcane Signet", 1, "Main")));
        TestChecks.IsTrue(created.Succeeded);

        // Device 2 signs in as Alice and sees the exact same deck
        var device2Decks = await device2.SignInAsync(Alice);
        var seenOnDevice2 = TestChecks.Single(device2Decks);
        TestChecks.AreEqual(created.Envelope!.DeckId, seenOnDevice2.DeckId);
        TestChecks.AreEqual("Cross-Device Deck", seenOnDevice2.Deck.Name);

        // Concurrent edit: Device 1 saves rev 2; Device 2 attempts save at stale rev 1
        var d1Save = await device1.SaveCloudDeckAsync(created.Envelope.DeckId, 1, CreateDeck("Device 1 Edit", "Commander", ("Arcane Signet", 1, "Main")));
        TestChecks.IsTrue(d1Save.Succeeded);
        TestChecks.AreEqual(2L, d1Save.Envelope!.Revision);

        var d2Conflict = await device2.SaveCloudDeckAsync(created.Envelope.DeckId, 1, CreateDeck("Device 2 Edit", "Commander", ("Sol Ring", 1, "Main")));
        TestChecks.AreEqual(DeckWriteStatus.Conflict, d2Conflict.Status);
        TestChecks.AreEqual(StorageSyncState.ConflictPending, device2.State);
        var pending = TestChecks.Single(device2.PendingConflicts);

        // Refresh while conflict pending preserves ConflictPending state
        await device2.RefreshFromCloudAsync();
        TestChecks.AreEqual(StorageSyncState.ConflictPending, device2.State);

        // Resolve 1: KeepServer
        var kept = await device2.ResolveConflictAsync(pending, ConflictResolutionChoice.KeepServer);
        TestChecks.IsTrue(kept.Succeeded);
        TestChecks.AreEqual(StorageSyncState.SignedInSynced, device2.State);
        TestChecks.Empty(device2.PendingConflicts);
        TestChecks.AreEqual("Device 1 Edit", TestChecks.Single(device2.CachedCloudDecks).Deck.Name);

        // Trigger second conflict and resolve via OverwriteServerWithLocal
        var d1Save3 = await device1.SaveCloudDeckAsync(created.Envelope.DeckId, 2, CreateDeck("Device 1 Rev 3", "Commander"));
        TestChecks.IsTrue(d1Save3.Succeeded);
        var d2Conflict2 = await device2.SaveCloudDeckAsync(created.Envelope.DeckId, 2, CreateDeck("Device 2 Wins", "Commander"));
        TestChecks.AreEqual(DeckWriteStatus.Conflict, d2Conflict2.Status);
        var overwritten = await device2.ResolveConflictAsync(d2Conflict2.ConflictDetails!, ConflictResolutionChoice.OverwriteServerWithLocal);
        TestChecks.IsTrue(overwritten.Succeeded);
        TestChecks.AreEqual(4L, overwritten.Envelope!.Revision);
        TestChecks.AreEqual("Device 2 Wins", overwritten.Envelope.Deck.Name);

        // Trigger third conflict with long deck name and resolve via SaveLocalAsCopy
        var d1Save5 = await device1.SaveCloudDeckAsync(created.Envelope.DeckId, 4, CreateDeck("Device 1 Rev 5", "Commander"));
        TestChecks.IsTrue(d1Save5.Succeeded);
        var longName = new string('L', 158);
        var d2Conflict3 = await device2.SaveCloudDeckAsync(created.Envelope.DeckId, 4, CreateDeck(longName, "Commander"));
        TestChecks.AreEqual(DeckWriteStatus.Conflict, d2Conflict3.Status);
        var savedCopy = await device2.ResolveConflictAsync(d2Conflict3.ConflictDetails!, ConflictResolutionChoice.SaveLocalAsCopy);
        TestChecks.IsTrue(savedCopy.Succeeded);
        TestChecks.IsTrue(savedCopy.Envelope!.Deck.Name.EndsWith(" (Local copy)", StringComparison.Ordinal));
        TestChecks.IsTrue(savedCopy.Envelope.Deck.Name.Length <= 160);
        TestChecks.AreEqual(2, device2.CachedCloudDecks.Count);

        // Account switching from Alice -> Bob clears Alice's cache immediately and preserves guest local decks
        await device1.SignInAsync(Bob);
        TestChecks.AreEqual(Bob.OwnerId, device1.ActiveOwner!.OwnerId);
        TestChecks.Empty(device1.CachedCloudDecks);
        TestChecks.Empty(device1.PendingConflicts);
        TestChecks.AreEqual("Guest Deck", TestChecks.Single(device1Local.Decks).Name);

        // SignOut returns to GuestLocalOnly and keeps guest local decks untouched
        device1.SignOut();
        TestChecks.AreEqual(StorageSyncState.GuestLocalOnly, device1.State);
        TestChecks.IsNull(device1.ActiveOwner);
        TestChecks.AreEqual("Guest Deck", TestChecks.Single(device1Local.Decks).Name);

        // ResolveConflict while signed out returns Unauthorized
        TestChecks.AreEqual(DeckWriteStatus.Unauthorized, (await device1.ResolveConflictAsync(d2Conflict3.ConflictDetails!, ConflictResolutionChoice.KeepServer)).Status);
    }

    [TestMethod]
    public async Task SyncServiceHandlesTransientRetriesOfflineFallbackAndNonDestructiveErrors()
    {
        var inner = new InMemoryPrivateDeckRepository();
        var flaky = new FaultInjectingRepository(inner);
        var local = new FakeLocalDeckBackingStore([CreateDeck("Local Protected", "Modern")]);
        var service = new PrivateDeckSyncService(flaky, local, maxTransientRetries: 2);

        await service.SignInAsync(Alice);

        // Fails twice with transient exceptions, succeeds on 3rd attempt with same idempotency key (no duplicates!)
        flaky.FailuresRemaining = 2;
        flaky.ExceptionFactory = () => new HttpRequestException("Temporary 503");
        var created = await service.CreateCloudDeckAsync(CreateDeck("Retried Deck", "Modern"));
        TestChecks.IsTrue(created.Succeeded);
        TestChecks.AreEqual(1, (await inner.ListAsync(Alice)).TotalCount);
        TestChecks.AreEqual(StorageSyncState.SignedInSynced, service.State);

        // Exhausted transient retries fall back to SignedInOfflineFallback and preserve local decks
        flaky.FailuresRemaining = 5;
        flaky.ExceptionFactory = () => new TimeoutException("Timed out");
        var failedSave = await service.SaveCloudDeckAsync(created.Envelope!.DeckId, 1, CreateDeck("Offline Edit", "Modern"));
        TestChecks.AreEqual(DeckWriteStatus.Offline, failedSave.Status);
        TestChecks.AreEqual(StorageSyncState.SignedInOfflineFallback, service.State);
        TestChecks.AreEqual("Local Protected", TestChecks.Single(local.Decks).Name);

        // Retryable TransientFailure status also retries and falls back cleanly
        flaky.FailuresRemaining = 5;
        flaky.ExceptionFactory = null;
        flaky.OverrideWriteResult = DeckWriteResult.TransientError("Rate limited");
        var rateLimited = await service.SaveCloudDeckAsync(created.Envelope.DeckId, 1, CreateDeck("Rate Limited", "Modern"));
        TestChecks.AreEqual(DeckWriteStatus.TransientFailure, rateLimited.Status);
        TestChecks.AreEqual(StorageSyncState.SignedInOfflineFallback, service.State);

        // Non-transient validation error sets ErrorPreservingLocal
        flaky.OverrideWriteResult = null;
        flaky.FailuresRemaining = 0;
        var invalidWrite = await service.CreateCloudDeckAsync(new Deck { Name = "" });
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, invalidWrite.Status);
        TestChecks.AreEqual(StorageSyncState.ErrorPreservingLocal, service.State);

        // Offline refresh during account switch still clears previous user's cache!
        flaky.FailuresRemaining = 1;
        flaky.ExceptionFactory = () => new HttpRequestException("Offline");
        await service.SignInAsync(Bob);
        TestChecks.AreEqual(StorageSyncState.SignedInOfflineFallback, service.State);
        TestChecks.Empty(service.CachedCloudDecks);
        TestChecks.AreEqual("Local Protected", TestChecks.Single(local.Decks).Name);

        // Cloud delete validation, confirmation, conflict, offline failure, and success
        flaky.FailuresRemaining = 0;
        await service.SignInAsync(Alice);
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await service.DeleteCloudDeckAsync(created.Envelope.DeckId, 1, userConfirmed: false)).Status);

        flaky.FailuresRemaining = 1;
        flaky.ExceptionFactory = () => new HttpRequestException("Offline delete");
        var offlineDelete = await service.DeleteCloudDeckAsync(created.Envelope.DeckId, 1, userConfirmed: true);
        TestChecks.AreEqual(DeckWriteStatus.Offline, offlineDelete.Status);
        TestChecks.AreEqual(StorageSyncState.SignedInOfflineFallback, service.State);

        flaky.FailuresRemaining = 0;
        var badRevDelete = await service.DeleteCloudDeckAsync(created.Envelope.DeckId, 99, userConfirmed: true);
        TestChecks.AreEqual(DeckWriteStatus.Conflict, badRevDelete.Status);

        var okDelete = await service.DeleteCloudDeckAsync(created.Envelope.DeckId, 1, userConfirmed: true);
        TestChecks.IsTrue(okDelete.Succeeded);
        TestChecks.Empty(service.CachedCloudDecks);

        // Explicit caller cancellation is rethrown, not masked as offline
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await TestChecks.ThrowsAsync<OperationCanceledException>(() => service.CreateCloudDeckAsync(CreateDeck("C", "Modern"), cancellationToken: cts.Token));
    }

    [TestMethod]
    public async Task MigrationRequiresConfirmationRunsRecoveryExportFirstAvoidsNameMergesAndIsIdempotent()
    {
        var repo = new InMemoryPrivateDeckRepository();

        // Seed Alice's cloud decks
        var cloudIdenticalById = (await repo.CreateAsync(Alice, CreateDeck("Identical By Id", "Modern", ("Opt", 4, "Main")))).Envelope!;
        var cloudIdConflict = (await repo.CreateAsync(Alice, CreateDeck("Id Conflict", "Modern", ("Shock", 4, "Main")))).Envelope!;
        var cloudNameCollision = (await repo.CreateAsync(Alice, CreateDeck("Shared Display Name", "Commander", ("Sol Ring", 1, "Main")))).Envelope!;
        var cloudIdenticalByName = (await repo.CreateAsync(Alice, CreateDeck("Exact Twin", "Standard", ("Plains", 24, "Main")))).Envelope!;

        // Local decks exercising all 5 preview classifications
        var localDecks = new List<Deck>
        {
            new() { Id = cloudIdenticalById.DeckId, Name = "Identical By Id", Format = "Modern", Cards = [new DeckCard { Name = "Opt", Quantity = 4, Section = "Main" }] },
            new() { Id = cloudIdConflict.DeckId, Name = "Id Conflict", Format = "Modern", Cards = [new DeckCard { Name = "Lightning Bolt", Quantity = 4, Section = "Main" }] },
            CreateDeck("Shared Display Name", "Commander", ("Arcane Signet", 1, "Main")), // different ID, same name, different cards
            CreateDeck("Exact Twin", "Standard", ("Plains", 24, "Main")), // different ID, identical content
            CreateDeck("Brand New Local Deck", "Pauper", ("Counterspell", 4, "Main"))
        };

        var localStore = new FakeLocalDeckBackingStore(localDecks);
        var service = new PrivateDeckSyncService(repo, localStore);
        await service.SignInAsync(Alice);

        var preview = await service.PreviewMigrationAsync();
        TestChecks.AreEqual(Alice.OwnerId, preview.OwnerId);
        TestChecks.AreEqual(1, preview.NewCount);
        TestChecks.AreEqual(2, preview.IdenticalCount);
        TestChecks.AreEqual(1, preview.IdConflictCount);
        TestChecks.AreEqual(1, preview.NameCollisionCount);
        // Never merges by display name alone: name collision recommends KeepBothAsCopy
        var nameItem = TestChecks.Single(preview.Items.Where(i => i.LocalDeck.Name == "Shared Display Name"));
        TestChecks.AreEqual(MigrationAction.KeepBothAsCopy, nameItem.RecommendedAction);
        TestChecks.AreEqual(cloudNameCollision.DeckId, nameItem.MatchingCloudByName!.DeckId);

        // Unconfirmed migration is refused with zero recovery exports and zero uploads
        var unconfirmed = await service.ExecuteMigrationAsync(preview, [], userConfirmed: false);
        TestChecks.IsFalse(unconfirmed.Succeeded);
        TestChecks.IsFalse(unconfirmed.RecoveryExportCompleted);
        TestChecks.IsTrue(unconfirmed.LocalDataPreserved);
        TestChecks.Empty(localStore.RecoveryExports);

        // If recovery export fails, abort before uploading anything
        localStore.FailRecoveryExport = true;
        var aborted = await service.ExecuteMigrationAsync(preview, [], userConfirmed: true);
        TestChecks.IsFalse(aborted.Succeeded);
        TestChecks.IsFalse(aborted.RecoveryExportCompleted);
        TestChecks.IsTrue(aborted.LocalDataPreserved);
        TestChecks.AreEqual(4, (await repo.ListAsync(Alice)).TotalCount);
        localStore.FailRecoveryExport = false;

        // Account switch invalidates preview so Alice's local decks are never uploaded to Bob!
        await service.SignInAsync(Bob);
        var wrongOwner = await service.ExecuteMigrationAsync(preview, [], userConfirmed: true);
        TestChecks.IsFalse(wrongOwner.Succeeded);
        TestChecks.Empty((await repo.ListAsync(Bob)).Items);

        // Sign back in as Alice and execute explicit reviewed decisions
        await service.SignInAsync(Alice);
        preview = await service.PreviewMigrationAsync();
        var decisions = new List<MigrationDeckDecision>
        {
            new(cloudIdConflict.DeckId, MigrationAction.UpdateCloud),
            new(nameItem.LocalDeck.Id, MigrationAction.KeepBothAsCopy, "Shared Display Name (Local)"),
            new(localDecks[4].Id, MigrationAction.UploadNew)
        };
        var result = await service.ExecuteMigrationAsync(preview, decisions, userConfirmed: true);
        TestChecks.IsTrue(result.Succeeded);
        TestChecks.IsTrue(result.RecoveryExportCompleted);
        TestChecks.IsTrue(result.LocalDataPreserved);
        TestChecks.AreEqual(1, result.UploadedCount);
        TestChecks.AreEqual(1, result.UpdatedCount);
        TestChecks.AreEqual(1, result.CopiedCount);
        TestChecks.AreEqual(2, result.SkippedCount);
        TestChecks.AreEqual(1, localStore.RecoveryExports.Count);
        TestChecks.AreEqual(5, localStore.Decks.Count); // local decks still preserved!

        // Cloud now has 6 decks (4 original + 1 uploaded + 1 copied; id conflict updated in place)
        TestChecks.AreEqual(6, (await repo.ListAsync(Alice)).TotalCount);

        // Retrying the exact same migration execution is idempotent (no duplicate decks created!)
        var retry = await service.ExecuteMigrationAsync(preview, decisions, userConfirmed: true);
        TestChecks.IsTrue(retry.Succeeded);
        TestChecks.AreEqual(6, (await repo.ListAsync(Alice)).TotalCount);

        // Test invalid UpdateCloud decision (when no matching cloud ID) & KeepCloud & partial failure preservation
        var partialDecisions = new List<MigrationDeckDecision>
        {
            new(nameItem.LocalDeck.Id, MigrationAction.UpdateCloud), // no MatchingCloudById -> records error
            new(localDecks[4].Id, MigrationAction.KeepCloud)
        };
        var partial = await service.ExecuteMigrationAsync(preview, partialDecisions, userConfirmed: true);
        TestChecks.IsFalse(partial.Succeeded);
        TestChecks.IsTrue(partial.LocalDataPreserved);
        TestChecks.NotEmpty(partial.Errors);
        TestChecks.AreEqual(StorageSyncState.ErrorPreservingLocal, service.State);

        // Mid-migration write failures across UploadNew, UpdateCloud, and KeepBothAsCopy preserve local decks
        var flakyRepo = new FaultInjectingRepository(repo);
        var flakyService = new PrivateDeckSyncService(flakyRepo, localStore, maxTransientRetries: 0);
        await flakyService.SignInAsync(Alice);
        var flakyPreview = await flakyService.PreviewMigrationAsync();
        flakyRepo.FailuresRemaining = 50;
        flakyRepo.ExceptionFactory = () => new HttpRequestException("Mid-migration outage");
        var offlinePrecheck = await flakyService.ExecuteMigrationAsync(flakyPreview, [], userConfirmed: true);
        TestChecks.IsFalse(offlinePrecheck.Succeeded);
        TestChecks.IsTrue(offlinePrecheck.LocalDataPreserved);
        TestChecks.AreEqual(StorageSyncState.SignedInOfflineFallback, flakyService.State);

        flakyRepo.FailWritesOnly = true;
        var failedBatch = await flakyService.ExecuteMigrationAsync(
            flakyPreview,
            [
                new(cloudIdConflict.DeckId, MigrationAction.UpdateCloud),
                new(nameItem.LocalDeck.Id, MigrationAction.KeepBothAsCopy),
                new(localDecks[4].Id, MigrationAction.UploadNew)
            ],
            userConfirmed: true);
        TestChecks.IsFalse(failedBatch.Succeeded);
        TestChecks.IsTrue(failedBatch.RecoveryExportCompleted);
        TestChecks.IsTrue(failedBatch.LocalDataPreserved);
        TestChecks.AreEqual(3, failedBatch.Errors.Count);
        TestChecks.AreEqual(5, localStore.Decks.Count);

        // Cancellation during migration recovery export propagates OperationCanceledException
        using var cancelMigration = new CancellationTokenSource();
        cancelMigration.Cancel();
        await TestChecks.ThrowsAsync<OperationCanceledException>(() =>
            service.ExecuteMigrationAsync(preview, decisions, userConfirmed: true, cancellationToken: cancelMigration.Token));
    }

    [TestMethod]
    public async Task ExportAndAccountDeletionPreserveLocalGuestDataAndSupportPagination()
    {
        var repo = new InMemoryPrivateDeckRepository();
        // Seed 55 decks (> DefaultPageSize 50) to verify multi-page loading
        for (var i = 0; i < 55; i++)
            await repo.CreateAsync(Alice, CreateDeck($"Deck {i:D2}", "Modern"));

        var localStore = new FakeLocalDeckBackingStore([CreateDeck("Guest Backup Deck", "Casual 60-card")]);
        var service = new PrivateDeckSyncService(repo, localStore);

        var loaded = await service.SignInAsync(Alice);
        TestChecks.AreEqual(55, loaded.Count);

        // Export account data downloads versioned JSON containing only Alice's 55 decks
        var exported = await service.ExportAccountDataAsync();
        TestChecks.AreEqual(PrivateStorageLimits.CurrentSchemaVersion, exported.SchemaVersion);
        TestChecks.AreEqual(Alice.OwnerId, exported.OwnerId);
        TestChecks.AreEqual(55, exported.Decks.Count);
        TestChecks.Single(localStore.RecoveryExports);

        // Unconfirmed deletion refused
        var refused = await service.DeleteAccountDataAsync(userConfirmed: false);
        TestChecks.IsFalse(refused.Succeeded);
        TestChecks.AreEqual(55, (await repo.ListAsync(Alice)).TotalCount);

        // Confirmed deletion removes all 55 cloud decks, clears private cache, keeps local guest decks intact
        var deleted = await service.DeleteAccountDataAsync(userConfirmed: true);
        TestChecks.IsTrue(deleted.Succeeded);
        TestChecks.AreEqual(55, deleted.DeletedDeckCount);
        TestChecks.IsTrue(deleted.LocalGuestDataPreserved);
        TestChecks.Empty(service.CachedCloudDecks);
        TestChecks.AreEqual(0, (await repo.ListAsync(Alice)).TotalCount);
        TestChecks.AreEqual("Guest Backup Deck", TestChecks.Single(localStore.Decks).Name);
    }

    [TestMethod]
    public async Task DeckStoreLocalBackingStoreDelegatesToDeckStoreAndBrowserDownload()
    {
        var js = new SimpleStorageJsRuntime();
        var deckStore = new DeckStore(js);
        var adapter = new DeckStoreLocalBackingStore(deckStore, js);
        var deck = CreateDeck("Browser Deck", "Modern", ("Opt", 4, "Main"));

        await adapter.SaveDecksAsync([deck]);
        var loaded = await adapter.LoadDecksAsync();
        TestChecks.AreEqual("Browser Deck", TestChecks.Single(loaded).Name);

        await adapter.ExportRecoveryBackupAsync("Alice", "[]");
        TestChecks.AreEqual("spellbookStorage.download", js.LastCall);
        TestChecks.Contains("-Alice-decks-", TestChecks.IsType<string>(js.LastArgs[0]));
        TestChecks.AreEqual("[]", js.LastArgs[1]);
    }

    private static Deck CreateDeck(string name, string format, params (string Name, int Qty, string Section)[] cards) =>
        new()
        {
            Name = name,
            Format = format,
            Cards = cards.Select(c => new DeckCard { Name = c.Name, Quantity = c.Qty, Section = c.Section }).ToList()
        };

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class FakeLocalDeckBackingStore(List<Deck>? initial = null) : ILocalDeckBackingStore, IRecoveryDraftBackingStore
    {
        private readonly Dictionary<(string OwnerId, string Key), PrivateDeckSyncService.RecoveryDraft> _drafts = new();
        public List<Deck> Decks { get; private set; } = initial ?? [];
        public List<(string? Handle, string Payload)> RecoveryExports { get; } = [];
        public bool FailRecoveryExport { get; set; }

        public Task<IReadOnlyList<PrivateDeckSyncService.RecoveryDraft>> LoadRecoveryDraftsAsync(string ownerId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<PrivateDeckSyncService.RecoveryDraft>>(
                _drafts.Where(entry => entry.Key.OwnerId == ownerId).Select(entry => entry.Value).ToList());
        }

        public Task SaveRecoveryDraftAsync(string ownerId, PrivateDeckSyncService.RecoveryDraft draft, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _drafts[(ownerId, draft.Key)] = draft;
            return Task.CompletedTask;
        }

        public Task DeleteRecoveryDraftAsync(string ownerId, PrivateDeckSyncService.RecoveryDraft draft, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _drafts.Remove((ownerId, draft.Key));
            return Task.CompletedTask;
        }

        public Task<List<Deck>> LoadDecksAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Decks.Select(DeckValidation.CloneDeck).ToList());
        }

        public Task SaveDecksAsync(List<Deck> decks, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Decks = decks.Select(DeckValidation.CloneDeck).ToList();
            return Task.CompletedTask;
        }

        public Task ExportRecoveryBackupAsync(string? ownerHandle, string jsonPayload, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailRecoveryExport) throw new IOException("Browser download blocked.");
            RecoveryExports.Add((ownerHandle, jsonPayload));
            return Task.CompletedTask;
        }
    }

    private sealed class FaultInjectingRepository(IPrivateDeckRepository inner) : IPrivateDeckRepository
    {
        public int FailuresRemaining { get; set; }
        public bool FailWritesOnly { get; set; }
        public Func<Exception>? ExceptionFactory { get; set; }
        public DeckWriteResult? OverrideWriteResult { get; set; }

        private void MaybeThrow(bool isWrite = false)
        {
            if (FailWritesOnly && !isWrite) return;
            if (FailuresRemaining > 0 && ExceptionFactory is not null)
            {
                FailuresRemaining--;
                throw ExceptionFactory();
            }
        }

        public Task<DeckPageResult> ListAsync(VerifiedOwnerContext? owner, DeckPageRequest? page = null, CancellationToken cancellationToken = default)
        {
            MaybeThrow(isWrite: false);
            return inner.ListAsync(owner, page, cancellationToken);
        }

        public Task<StoredDeckEnvelope?> GetAsync(VerifiedOwnerContext? owner, Guid deckId, CancellationToken cancellationToken = default) =>
            inner.GetAsync(owner, deckId, cancellationToken);

        public Task<DeckWriteResult> CreateAsync(VerifiedOwnerContext? owner, Deck deck, string? idempotencyKey = null, CancellationToken cancellationToken = default)
        {
            MaybeThrow(isWrite: true);
            if (OverrideWriteResult is not null && FailuresRemaining-- > 0) return Task.FromResult(OverrideWriteResult);
            return inner.CreateAsync(owner, deck, idempotencyKey, cancellationToken);
        }

        public Task<DeckWriteResult> UpdateAsync(VerifiedOwnerContext? owner, Guid deckId, long expectedRevision, Deck deck, string? idempotencyKey = null, CancellationToken cancellationToken = default)
        {
            MaybeThrow(isWrite: true);
            if (OverrideWriteResult is not null && FailuresRemaining-- > 0) return Task.FromResult(OverrideWriteResult);
            return inner.UpdateAsync(owner, deckId, expectedRevision, deck, idempotencyKey, cancellationToken);
        }

        public Task<DeckDeleteResult> DeleteAsync(VerifiedOwnerContext? owner, Guid deckId, long expectedRevision, CancellationToken cancellationToken = default)
        {
            MaybeThrow(isWrite: true);
            return inner.DeleteAsync(owner, deckId, expectedRevision, cancellationToken);
        }

        public Task<UserAccountExport> ExportAllAsync(VerifiedOwnerContext? owner, CancellationToken cancellationToken = default) =>
            inner.ExportAllAsync(owner, cancellationToken);

        public Task<AccountDeletionResult> DeleteAllForOwnerAsync(VerifiedOwnerContext? owner, bool confirmed, CancellationToken cancellationToken = default) =>
            inner.DeleteAllForOwnerAsync(owner, confirmed, cancellationToken);
    }

    private sealed class SimpleStorageJsRuntime : IJSRuntime
    {
        private string? _stored;
        public string? LastCall { get; private set; }
        public object?[] LastArgs { get; private set; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            LastCall = identifier;
            LastArgs = args ?? [];
            if (identifier == "spellbookStorage.get") return ValueTask.FromResult((TValue)(object?)_stored!);
            if (identifier == "spellbookStorage.compareExchangeDecks")
            {
                if (_stored != (string?)LastArgs[2]) return ValueTask.FromResult((TValue)(object)false);
                _stored = (string)LastArgs[1]!;
                return ValueTask.FromResult((TValue)(object)true);
            }
            return ValueTask.FromResult(default(TValue)!);
        }
    }
}
