using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Text.Json;
using Microsoft.JSInterop;
using Spellbook.Models;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class DeckStoreTests
{
    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow(" ")]
    public async Task LoadReturnsEmptyForMissingStorage(string? json)
    {
        var js = new StorageRuntime { StoredJson = json };

        TestChecks.Empty(await new DeckStore(js).LoadAsync());
        TestChecks.AreEqual("spellbookStorage.get", js.LastCall);
        TestChecks.AreEqual("spellbook.decks.v1", TestChecks.Single(js.LastArguments));
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("not json")]
    [DataRow("{}")]
    public async Task LoadRejectsInvalidStorageWithoutSaving(string json)
    {
        var js = new StorageRuntime { StoredJson = json };

        await TestChecks.ThrowsAsync<InvalidDataException>(() => new DeckStore(js).LoadAsync());
        TestChecks.AreEqual("spellbookStorage.get", js.LastCall);
    }

    [TestMethod]
    public async Task LoadRejectsUnavailableBrowserStorage()
    {
        var js = new StorageRuntime { Failure = new JSException("Storage unavailable") };

        await TestChecks.ThrowsAsync<InvalidDataException>(() => new DeckStore(js).LoadAsync());
        TestChecks.AreEqual("spellbookStorage.get", js.LastCall);
    }

    [TestMethod]
    public async Task SaveAndLoadPreserveDecksAndCardData()
    {
        var js = new StorageRuntime();
        var store = new DeckStore(js);
        var deck = new Deck
        {
            Name = "Bolt & friends",
            Format = "Modern",
            UpdatedUtc = DateTimeOffset.Parse("2026-01-01T12:00:00Z"),
            Cards = [new DeckCard { Name = "Lightning Bolt", Quantity = 4, Section = "Sideboard" }]
        };

        await store.SaveAsync([deck]);

        TestChecks.AreEqual("spellbookStorage.compareExchangeDecks", js.LastCall);
        TestChecks.AreEqual("spellbook.decks.v1", js.LastArguments[0]);
        var saved = TestChecks.Single(store.ParseImport(js.StoredJson!));
        TestChecks.AreEqual(deck.Id, saved.Id);
        var loaded = TestChecks.Single(await store.LoadAsync());
        TestChecks.AreEqual(deck.Id, loaded.Id);
        TestChecks.AreEqual(deck.Name, loaded.Name);
        TestChecks.AreEqual(deck.Format, loaded.Format);
        TestChecks.AreEqual(deck.UpdatedUtc, loaded.UpdatedUtc);
        var card = TestChecks.Single(loaded.Cards);
        TestChecks.AreEqual("Lightning Bolt", card.Name);
        TestChecks.AreEqual(4, card.Quantity);
        TestChecks.AreEqual("Sideboard", card.Section);
        TestChecks.AreEqual(4, loaded.CardCount);
    }

    [TestMethod]
    [DynamicData(nameof(InvalidLocalDecks))]
    public async Task SaveRejectsInvalidDeckBeforeWritingAndPreservesReload(string scenario, Deck? invalidDeck)
    {
        var js = new StorageRuntime();
        var store = new DeckStore(js);
        var original = new Deck { Name = "Last valid deck", Cards = [new DeckCard { Name = "Island" }] };
        await store.SaveAsync([original]);
        var previousJson = js.StoredJson;

        await TestChecks.ThrowsAsync<InvalidDataException>(() => store.SaveAsync([invalidDeck!]));

        Assert.AreEqual(1, js.WriteCount, scenario);
        Assert.AreEqual(previousJson, js.StoredJson, scenario);
        var reloaded = TestChecks.Single(await store.LoadAsync());
        Assert.AreEqual(original.Id, reloaded.Id);
        Assert.AreEqual("Island", TestChecks.Single(reloaded.Cards).Name);
    }

    public static IEnumerable<(string scenario, Deck? deck)> InvalidLocalDecks
    {
        get
        {
            yield return ("null deck", null);
            yield return ("null deck name", new Deck { Name = null! });
            yield return ("blank deck name", new Deck { Name = " " });
            yield return ("long deck name", new Deck { Name = new string('N', 161) });
            yield return ("null format", new Deck { Format = null! });
            yield return ("blank format", new Deck { Format = " " });
            yield return ("long format", new Deck { Format = new string('F', 81) });
            yield return ("null cards", new Deck { Cards = null! });
            yield return ("1001 cards", new Deck { Cards = Enumerable.Range(0, 1001).Select(i => new DeckCard { Name = $"Card {i}" }).ToList() });
            yield return ("null card", new Deck { Cards = [null!] });
            yield return ("null card name", new Deck { Cards = [new DeckCard { Name = null! }] });
            yield return ("blank card name", new Deck { Cards = [new DeckCard { Name = " " }] });
            yield return ("201 character card name", new Deck { Cards = [new DeckCard { Name = new string('C', 201) }] });
            foreach (var quantity in new[] { -1, 0, 251 })
                yield return ($"quantity {quantity}", new Deck { Cards = [new DeckCard { Name = "Island", Quantity = quantity }] });
            yield return ("null section", new Deck { Cards = [new DeckCard { Name = "Island", Section = null! }] });
            yield return ("blank section", new Deck { Cards = [new DeckCard { Name = "Island", Section = " " }] });
            yield return ("long section", new Deck { Cards = [new DeckCard { Name = "Island", Section = new string('S', 81) }] });
            yield return ("duplicate trimmed name and section", new Deck
            {
                Cards = [new DeckCard { Name = " Island ", Section = " Main " }, new DeckCard { Name = "island", Section = "main" }]
            });
            foreach (var mana in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -1, 1001 })
                yield return ($"mana {mana}", new Deck { Cards = [new DeckCard { Name = "Island", Details = new CardDetails { ManaValue = mana } }] });
            foreach (var details in new[]
            {
                new CardDetails { TypeLine = new string('T', 501) },
                new CardDetails { ManaCost = new string('M', 101) },
                new CardDetails { Colors = "WUBRGC" },
                new CardDetails { Colors = "Z" },
                new CardDetails { Colors = "WC" },
                new CardDetails { ImageUrl = "https://example.com/card.jpg" },
                new CardDetails { ImageUrl = "http://cards.scryfall.io/card.jpg" }
            })
                yield return ($"invalid details {JsonSerializer.Serialize(details)}", new Deck { Cards = [new DeckCard { Name = "Island", Details = details }] });
        }
    }

    [TestMethod]
    public async Task SaveAcceptsLocalBoundariesWithoutCloudSizeOrNewIdentityRestrictions()
    {
        var js = new StorageRuntime();
        var store = new DeckStore(js);
        var decks = Enumerable.Range(0, 500).Select(_ => new Deck { Id = Guid.Empty }).ToList();
        decks[0].Name = new string('N', 160);
        decks[0].Format = new string('F', 80);
        decks[0].Cards = Enumerable.Range(0, 1000).Select(i => new DeckCard
        {
            Name = $"{i:D4}" + new string('C', 196),
            Quantity = i == 0 ? 1 : 250,
            Section = new string('S', 80),
            Details = new CardDetails { ManaValue = 1000, TypeLine = new string('T', 500), ManaCost = new string('M', 100), Colors = "WUBRG" }
        }).ToList();

        await store.SaveAsync(decks);

        Assert.IsGreaterThan(256 * 1024, System.Text.Encoding.UTF8.GetByteCount(js.StoredJson!));
        var reloaded = await store.LoadAsync();
        Assert.HasCount(500, reloaded);
        Assert.HasCount(1000, reloaded[0].Cards);
        Assert.AreEqual(200, reloaded[0].Cards[0].Name.Length);
        Assert.AreEqual(250, reloaded[0].Cards[^1].Quantity);
        Assert.AreEqual(Guid.Empty, reloaded[0].Id);
        Assert.AreEqual(Guid.Empty, reloaded[1].Id);
    }

    [TestMethod]
    public async Task ExportDownloadsImportableJson()
    {
        var js = new StorageRuntime();
        var store = new DeckStore(js);
        var deck = new Deck { Name = "Commander" };

        await store.ExportAsync([deck]);

        TestChecks.AreEqual("spellbookStorage.download", js.LastCall);
        TestChecks.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(
            TestChecks.IsType<string>(js.LastArguments[0]),
            @"^\d{4}-\d{2}-\d{2}-local-decks-[A-Za-z0-9._-]+-[0-9a-f]{32}\.json$"));
        var imported = TestChecks.Single(store.ParseImport(TestChecks.IsType<string>(js.LastArguments[1])));
        TestChecks.AreEqual(deck.Id, imported.Id);
        TestChecks.AreEqual(deck.Name, imported.Name);
    }

    [TestMethod]
    public void BackupFileNameUsesLocalDateSanitizedIdentityAndAppVersion()
    {
        var localDate = new DateTime(2026, 2, 3, 23, 59, 0, DateTimeKind.Local);
        var uniqueId = Guid.Parse("0123456789abcdef0123456789abcdef");
        TestChecks.AreEqual("2026-02-03-local-decks-1.2.3-0123456789abcdef0123456789abcdef.json",
            DeckBackupFileName.Create(null, "1.2.3+build.45", localDate, uniqueId));
        TestChecks.AreEqual("2026-02-03-Alice_7-unsafe-decks-1.2.3-0123456789abcdef0123456789abcdef.json",
            DeckBackupFileName.Create(" Alice_7/unsafe ", "1.2.3", localDate, uniqueId));
        TestChecks.AreEqual("2026-02-03-eyJplayer-decks-1.2.3-0123456789abcdef0123456789abcdef.json",
            DeckBackupFileName.Create("eyJplayer", "1.2.3", localDate, uniqueId));

        var currentVersion = DeckBackupFileName.CurrentAppVersion();
        TestChecks.IsFalse(string.IsNullOrWhiteSpace(currentVersion));
        TestChecks.AreNotEqual("unknown", currentVersion);
        TestChecks.IsFalse(currentVersion.Contains('+'));
        TestChecks.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(currentVersion, @"^\d+\.\d+\.\d+"));
    }

    [TestMethod]
    [DataRow("a.b.c", "a.b.c")]
    [DataRow("YWJj.ZGVm.Z2hp", "YWJj.ZGVm.Z2hp")]
    [DataRow("WzFd.WzJd.c2ln", "WzFd.WzJd.c2ln")]
    public void BackupFileNamePreservesDottedHandlesThatAreNotJwts(string handle, string expected)
    {
        var localDate = new DateTime(2026, 2, 3, 12, 0, 0, DateTimeKind.Local);
        var uniqueId = Guid.Parse("0123456789abcdef0123456789abcdef");
        TestChecks.AreEqual($"2026-02-03-{expected}-decks-0.1.1-0123456789abcdef0123456789abcdef.json",
            DeckBackupFileName.Create(handle, "0.1.1", localDate, uniqueId));
    }

    [TestMethod]
    [DataRow("alice@example.com")]
    [DataRow("Bearer secret-token-123")]
    [DataRow("bearer another-token")]
    [DataRow("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjMifQ.signature")]
    [DataRow("eyAiYWxnIjogIkhTMjU2In0.eyJzdWIiOiIxMjM0NTY3ODkwIn0.c2lnbmF0dXJl")]
    public void BackupFileNameNeverIncludesEmailsOrTokens(string sensitiveValue)
    {
        var localDate = new DateTime(2026, 2, 3, 12, 0, 0, DateTimeKind.Local);
        var uniqueId = Guid.Parse("0123456789abcdef0123456789abcdef");
        TestChecks.AreEqual("2026-02-03-local-decks-0.1.1-0123456789abcdef0123456789abcdef.json",
            DeckBackupFileName.Create(sensitiveValue, "0.1.1", localDate, uniqueId));
    }

    [TestMethod]
    public void BackupFileNameDistinguishesOtherwiseIdenticalBackups()
    {
        var localDate = new DateTime(2026, 2, 3, 12, 0, 0, DateTimeKind.Local);
        var first = DeckBackupFileName.Create(
            "Alice", "1.2.3", localDate, Guid.Parse("0123456789abcdef0123456789abcdef"));
        var second = DeckBackupFileName.Create(
            "Alice", "1.2.3", localDate, Guid.Parse("fedcba9876543210fedcba9876543210"));

        TestChecks.AreNotEqual(first, second);
        StringAssert.EndsWith(first, "-0123456789abcdef0123456789abcdef.json");
        StringAssert.EndsWith(second, "-fedcba9876543210fedcba9876543210.json");
    }

    [TestMethod]
    public void BackupFileNameProductionOverloadGeneratesDistinctNames()
    {
        var localDate = new DateTime(2026, 2, 3, 12, 0, 0, DateTimeKind.Local);
        var first = DeckBackupFileName.Create("Alice", "1.2.3", localDate);
        var second = DeckBackupFileName.Create("Alice", "1.2.3", localDate);

        TestChecks.AreNotEqual(first, second);
        TestChecks.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(
            first,
            @"^2026-02-03-Alice-decks-1\.2\.3-[0-9a-f]{32}\.json$"));
        TestChecks.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(
            second,
            @"^2026-02-03-Alice-decks-1\.2\.3-[0-9a-f]{32}\.json$"));
    }

    [TestMethod]
    public async Task ImportAcceptsLegacySpellbookDecksJsonSchemaWithoutOptionalFields()
    {
        var store = new DeckStore(new StorageRuntime());
        const string legacyJson = """
            [
              {
                "id": "11111111-1111-1111-1111-111111111111",
                "name": "Legacy 2HG",
                "format": "Two-Headed Giant",
                "updatedUtc": "2026-01-01T00:00:00Z",
                "cards": [
                  { "name": "Lightning Bolt", "quantity": 4, "section": "Main" },
                  { "name": "Counterspell", "quantity": 2, "section": "Sideboard" }
                ]
              },
              {
                "name": "Minimal Legacy Deck",
                "cards": [
                  { "name": "Sol Ring", "quantity": 1 }
                ]
              }
            ]
            """;

        var imported = store.ParseImport(legacyJson);

        TestChecks.AreEqual(2, imported.Count);
        TestChecks.AreEqual("Legacy 2HG", imported[0].Name);
        TestChecks.AreEqual("Two-Headed Giant", imported[0].Format);
        TestChecks.AreEqual(6, imported[0].CardCount);
        TestChecks.AreEqual(null, imported[0].Cards[0].Details);
        TestChecks.AreEqual("Minimal Legacy Deck", imported[1].Name);
        TestChecks.AreEqual("Casual 60-card", imported[1].Format);
        TestChecks.AreEqual("Main", TestChecks.Single(imported[1].Cards).Section);

        await store.SaveAsync(imported);
        var reloaded = await store.LoadAsync();
        Assert.AreEqual(imported[1].Id, reloaded[1].Id);
        Assert.AreEqual("Casual 60-card", reloaded[1].Format);
        Assert.AreEqual("Main", TestChecks.Single(reloaded[1].Cards).Section);
    }

    [TestMethod]
    public async Task ShareUsesFormattedBackupFileNameAndReturnsOutcome()
    {
        var js = new StorageRuntime { ShareOutcome = "shared" };
        var store = new DeckStore(js);
        var deck = new Deck { Name = "Commander" };

        var outcome = await store.ShareAsync([deck]);

        TestChecks.AreEqual("shared", outcome);
        TestChecks.AreEqual("spellbookStorage.share", js.LastCall);
        TestChecks.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(
            TestChecks.IsType<string>(js.LastArguments[0]),
            @"^\d{4}-\d{2}-\d{2}-local-decks-[A-Za-z0-9._-]+-[0-9a-f]{32}\.json$"));
        var shared = TestChecks.Single(store.ParseImport(TestChecks.IsType<string>(js.LastArguments[1])));
        TestChecks.AreEqual(deck.Name, shared.Name);

        var failingStore = new DeckStore(new StorageRuntime { Failure = new JSException("share failed") });
        await TestChecks.ThrowsAsync<JSException>(() => failingStore.ShareAsync([deck]));
    }

    [TestMethod]
    public async Task SubscribeAndUnsubscribeManageStorageListenerLifecycle()
    {
        var js = new StorageRuntime();
        var store = new DeckStore(js);
        using var target = DotNetObjectReference.Create(new object());

        var subscriptionId = await store.SubscribeAsync(target);
        TestChecks.AreEqual(1, subscriptionId);
        TestChecks.AreEqual("spellbookStorage.subscribe", js.LastCall);
        TestChecks.AreEqual("spellbook.decks.v1", js.LastArguments[0]);

        await store.UnsubscribeAsync(0);
        TestChecks.AreEqual("spellbookStorage.subscribe", js.LastCall);

        await store.UnsubscribeAsync(subscriptionId);
        TestChecks.AreEqual("spellbookStorage.unsubscribe", js.LastCall);
        TestChecks.AreEqual(1, js.LastArguments[0]);
    }

    [TestMethod]
    public async Task LargeCollectionOverTwoMegabytesRoundTripsThroughSaveExportShareAndImport()
    {
        var js = new StorageRuntime();
        var store = new DeckStore(js);
        var largeDecks = Enumerable.Range(0, 25).Select(deckIndex => new Deck
        {
            Name = $"Large Deck {deckIndex:D2} " + new string('A', 60),
            Format = "Commander",
            Cards = Enumerable.Range(0, 400).Select(cardIndex => new DeckCard
            {
                Name = $"Card {deckIndex:D2}-{cardIndex:D4} " + new string('B', 40),
                Quantity = 1,
                Section = "Main",
                Details = new CardDetails
                {
                    ManaValue = 3,
                    ManaCost = "{2}{U}",
                    TypeLine = "Creature — Wizard " + new string('C', 40),
                    Colors = "U"
                }
            }).ToList()
        }).ToList();

        await store.SaveAsync(largeDecks);
        TestChecks.IsTrue(System.Text.Encoding.UTF8.GetByteCount(js.StoredJson!) > 2_000_000);
        TestChecks.IsTrue(System.Text.Encoding.UTF8.GetByteCount(js.StoredJson!) <= DeckStore.MaxBackupBytes);

        await store.ExportAsync(largeDecks);
        var exportedJson = TestChecks.IsType<string>(js.LastArguments[1]);
        TestChecks.IsTrue(System.Text.Encoding.UTF8.GetByteCount(exportedJson) > 2_000_000);
        TestChecks.AreEqual(25, store.ParseImport(exportedJson).Count);

        await store.ShareAsync(largeDecks);
        var sharedJson = TestChecks.IsType<string>(js.LastArguments[1]);
        var restored = store.ParseImport(sharedJson);
        TestChecks.AreEqual(25, restored.Count);
        TestChecks.AreEqual(400, restored[0].CardCount);
    }

    [TestMethod]
    public async Task SaveAndImportRejectCollectionsExceedingDeckOrBackupSizeLimits()
    {
        var js = new StorageRuntime();
        var store = new DeckStore(js);
        await store.SaveAsync([new Deck { Name = "Last valid deck" }]);
        var previousJson = js.StoredJson;
        var tooManyDecks = Enumerable.Range(0, DeckStore.MaxDeckCount + 1).Select(_ => new Deck()).ToList();
        await TestChecks.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(tooManyDecks));

        var oversizedJson = "[" + new string(' ', DeckStore.MaxBackupBytes) + "]";
        TestChecks.Throws<InvalidDataException>(() => store.ParseImport(oversizedJson));

        var oversizedCollection = Enumerable.Range(0, 200).Select(deckIndex => new Deck
        {
            Name = $"Oversized {deckIndex}",
            Cards = Enumerable.Range(0, 250).Select(cardIndex => new DeckCard
            {
                Name = $"Card {deckIndex}-{cardIndex} " + new string('X', 120),
                Quantity = 1,
                Details = new CardDetails { TypeLine = new string('T', 200) }
            }).ToList()
        }).ToList();
        await TestChecks.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(oversizedCollection));
        Assert.AreEqual(1, js.WriteCount);
        Assert.AreEqual(previousJson, js.StoredJson);
        Assert.AreEqual("Last valid deck", TestChecks.Single(await store.LoadAsync()).Name);
    }

    [TestMethod]
    public async Task SaveReportsStorageFailureRatherThanSilentlyLosingChanges()
    {
        var store = new DeckStore(new StorageRuntime { Failure = new JSException("Quota exceeded") });

        await TestChecks.ThrowsAsync<JSException>(() => store.SaveAsync([new Deck()]));
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("not json")]
    [DataRow("{}")]
    public void ImportRejectsInvalidCollections(string json)
    {
        var store = new DeckStore(new StorageRuntime());

        if (json == "not json")
            TestChecks.ThrowsAny<JsonException>(() => store.ParseImport(json));
        else
            TestChecks.Throws<InvalidDataException>(() => store.ParseImport(json));
    }

    [TestMethod]
    public void ImportRejectsMissingRequiredNamesAndCards()
    {
        var store = new DeckStore(new StorageRuntime());

        TestChecks.Throws<InvalidDataException>(() => store.ParseImport("[{\"cards\":[]}]"));
        TestChecks.Throws<InvalidDataException>(() => store.ParseImport("[{\"name\":null,\"cards\":[]}]"));
        TestChecks.Throws<InvalidDataException>(() => store.ParseImport("[{\"name\":\"Imported deck\",\"cards\":null}]"));
        TestChecks.Empty(store.ParseImport("[]"));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    [DataRow(251)]
    public void ImportRejectsOutOfRangeCardQuantities(int quantity)
    {
        var store = new DeckStore(new StorageRuntime());
        var json = JsonSerializer.Serialize(new[] { new Deck { Cards = [new DeckCard { Name = "Island", Quantity = quantity }] } });

        TestChecks.Throws<InvalidDataException>(() => store.ParseImport(json));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(250)]
    public void ImportAcceptsBoundaryCardQuantities(int quantity)
    {
        var store = new DeckStore(new StorageRuntime());
        var json = JsonSerializer.Serialize(new[] { new Deck { Cards = [new DeckCard { Name = "Card", Quantity = quantity }] } });

        TestChecks.AreEqual(quantity, TestChecks.Single(store.ParseImport(json)).CardCount);
    }

    [TestMethod]
    [DataRow(500, true)]
    [DataRow(501, false)]
    public void ImportEnforcesDeckLimit(int count, bool accepted)
    {
        var store = new DeckStore(new StorageRuntime());
        var json = JsonSerializer.Serialize(Enumerable.Range(0, count).Select(_ => new Deck()));

        if (accepted) TestChecks.AreEqual(count, store.ParseImport(json).Count);
        else TestChecks.Throws<InvalidDataException>(() => store.ParseImport(json));
    }

    [TestMethod]
    [DataRow(1000, true)]
    [DataRow(1001, false)]
    public void ImportEnforcesCardsPerDeckLimit(int count, bool accepted)
    {
        var store = new DeckStore(new StorageRuntime());
        var deck = new Deck { Cards = Enumerable.Range(0, count).Select(i => new DeckCard { Name = $"Card {i}" }).ToList() };
        var json = JsonSerializer.Serialize(new[] { deck });

        if (accepted) TestChecks.AreEqual(count, TestChecks.Single(store.ParseImport(json)).Cards.Count);
        else TestChecks.Throws<InvalidDataException>(() => store.ParseImport(json));
    }

    [TestMethod]
    public void CardCountSumsQuantitiesAcrossCards()
    {
        var deck = new Deck();
        TestChecks.AreEqual(0, deck.CardCount);

        deck.Cards = [new DeckCard { Quantity = 4 }, new DeckCard { Quantity = 2 }];

        TestChecks.AreEqual(6, deck.CardCount);
    }


    [TestMethod]
    [DataRow("")]
    [DataRow("  ")]
    public void ImportRejectsBlankContent(string json)
    {
        var store = new DeckStore(new StorageRuntime());
        TestChecks.Throws<InvalidDataException>(() => store.ParseImport(json));
    }

    [TestMethod]
    [DataRow("[null]")]
    [DataRow("[10]")]
    [DataRow("[{}]")]
    [DataRow("[{\"name\":\"\",\"cards\":[]}]")]
    [DataRow("[{\"name\":\"Deck\",\"format\":\"\",\"cards\":[]}]")]
    [DataRow("[{\"name\":\"Deck\",\"cards\":[null]}]")]
    [DataRow("[{\"name\":\"Deck\",\"cards\":[{\"name\":\"\",\"quantity\":1}]}]")]
    [DataRow("[{\"name\":\"Deck\",\"cards\":[{\"name\":\"Bolt\",\"quantity\":1,\"section\":\"\"}]}]")]
    public void ImportRejectsCorruptDeckAndCardRecords(string json)
    {
        var store = new DeckStore(new StorageRuntime());
        TestChecks.Throws<InvalidDataException>(() => store.ParseImport(json));
    }

    [TestMethod]
    public void ImportRejectsOversizedNamesAndFormats()
    {
        var store = new DeckStore(new StorageRuntime());
        TestChecks.Throws<InvalidDataException>(() => store.ParseImport(JsonSerializer.Serialize(new[]
        {
            new Deck { Name = new string('N', 161) }
        })));
        TestChecks.Throws<InvalidDataException>(() => store.ParseImport(JsonSerializer.Serialize(new[]
        {
            new Deck { Format = new string('F', 81) }
        })));
        TestChecks.Throws<InvalidDataException>(() => store.ParseImport(JsonSerializer.Serialize(new[]
        {
            new Deck { Cards = [new DeckCard { Name = new string('C', 201) }] }
        })));
        TestChecks.Throws<InvalidDataException>(() => store.ParseImport(JsonSerializer.Serialize(new[]
        {
            new Deck { Cards = [new DeckCard { Section = new string('S', 81) }] }
        })));
    }

    [TestMethod]
    public void ImportRejectsDuplicateCardNamesIgnoringCaseWithinASection()
    {
        var store = new DeckStore(new StorageRuntime());
        var deck = new Deck
        {
            Cards = [
                new DeckCard { Name = "Lightning Bolt", Section = "Main" },
                new DeckCard { Name = "lightning bolt", Section = "Main" }
            ]
        };
        TestChecks.Throws<InvalidDataException>(() => store.ParseImport(JsonSerializer.Serialize(new[] { deck })));

        deck.Cards[1].Section = "Sideboard";
        TestChecks.AreEqual(2, TestChecks.Single(store.ParseImport(JsonSerializer.Serialize(new[] { deck }))).Cards.Count);
    }

    [TestMethod]
    public void ImportAcceptsScryfallImageMetadataAndRejectsUntrustedImageUrls()
    {
        var store = new DeckStore(new StorageRuntime());
        var deck = new Deck
        {
            Cards = [new DeckCard
            {
                Name = "Baneslayer Angel",
                Details = new CardDetails
                {
                    ManaValue = 5,
                    ManaCost = "{3}{W}{W}",
                    TypeLine = "Creature",
                    Colors = "W",
                    ImageUrl = "https://cards.scryfall.io/small/front/a/b/angel.jpg"
                }
            }]
        };

        var importedCard = TestChecks.Single(TestChecks.Single(store.ParseImport(JsonSerializer.Serialize(new[] { deck }))).Cards);
        TestChecks.AreEqual("{3}{W}{W}", importedCard.Details!.ManaCost);
        TestChecks.AreEqual("https://cards.scryfall.io/small/front/a/b/angel.jpg", importedCard.Details.ImageUrl);

        deck.Cards[0].Details!.ImageUrl = "https://example.com/card.jpg";
        TestChecks.Throws<InvalidDataException>(() => store.ParseImport(JsonSerializer.Serialize(new[] { deck })));
        deck.Cards[0].Details!.ImageUrl = "http://cards.scryfall.io/card.jpg";
        TestChecks.Throws<InvalidDataException>(() => store.ParseImport(JsonSerializer.Serialize(new[] { deck })));
        deck.Cards[0].Details!.ImageUrl = "https://cards.scryfall.io/card.jpg";
        deck.Cards[0].Details!.ManaCost = new string('X', 101);
        TestChecks.Throws<InvalidDataException>(() => store.ParseImport(JsonSerializer.Serialize(new[] { deck })));
    }

    [TestMethod]
    public async Task RecoveryDownloadDoesNotOverwriteEmptyOrUnavailableStorage()
    {
        var runtime = new StorageRuntime { StoredJson = null };
        var store = new DeckStore(runtime);
        await store.ExportDamagedAsync();
        TestChecks.AreEqual("spellbookStorage.get", runtime.LastCall);

        runtime.StoredJson = "  ";
        await store.ExportDamagedAsync();
        TestChecks.AreEqual("spellbookStorage.get", runtime.LastCall);

        runtime.StoredJson = "corrupted backup";
        await store.ExportDamagedAsync();
        TestChecks.AreEqual("spellbookStorage.download", runtime.LastCall);
        TestChecks.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(
            TestChecks.IsType<string>(runtime.LastArguments[0]),
            @"^\d{4}-\d{2}-\d{2}-local-decks-[A-Za-z0-9._-]+-[0-9a-f]{32}\.json$"));
        TestChecks.AreEqual("corrupted backup", runtime.LastArguments[1]);
    }

    [TestMethod]
    public async Task ExportSurfacesBrowserDownloadExceptions()
    {
        var store = new DeckStore(new StorageRuntime { Failure = new JSException("download denied") });
        await TestChecks.ThrowsAsync<JSException>(() => store.ExportAsync([new Deck()]));
    }

    [TestMethod]
    [DataRow(null, null, "local-decks-unknown")]
    [DataRow(" ._- ", "+++build", "local-decks-unknown")]
    [DataRow("alice", "  ", "alice-decks-unknown")]
    public void BackupNameFallsBackForMissingOrUnusableIdentifiers(string? user, string? version, string expected)
    {
        var uniqueId = Guid.Parse("0123456789abcdef0123456789abcdef");
        Assert.AreEqual("2026-02-03-" + expected + "-0123456789abcdef0123456789abcdef.json",
            DeckBackupFileName.Create(user, version, new DateTime(2026, 2, 3), uniqueId));
    }

    [TestMethod]
    [DataRow("relative.jpg")]
    [DataRow("https://cards.scryfall.io.example.com/card.jpg")]
    public void BackupRejectsMalformedAndLookalikeImageOrigins(string imageUrl)
    {
        var deck = new Deck { Cards = [new DeckCard { Name = "Opt", Details = new CardDetails { ImageUrl = imageUrl } }] };
        var store = new DeckStore(new StorageRuntime());
        TestChecks.Throws<InvalidDataException>(() => store.ParseImport(JsonSerializer.Serialize(new[] { deck })));
    }

    [TestMethod]
    [DataRow("create")]
    [DataRow("rename")]
    [DataRow("delete")]
    [DataRow("cards")]
    [DataRow("json")]
    [DataRow("text")]
    public async Task StaleMutationsPreserveUnrelatedCreatesUpdatesDeletesAndImports(string operation)
    {
        var js = new StorageRuntime();
        var first = new DeckStore(js);
        var second = new DeckStore(js);
        await first.SaveAsync([new Deck { Name = "Original" }, new Deck { Name = "Other" }, new Deck { Name = "Deleted" }]);
        var a = await first.LoadAsync();
        var b = await second.LoadAsync();
        var originalId = b[0].Id;
        var deletedId = b[2].Id;
        a[1].Cards.Add(new DeckCard { Name = "Island", Quantity = 4 });
        a.RemoveAt(2);
        a.Add(new Deck { Name = "Other tab create" });
        a = await first.ImportAsync(a, [new Deck { Name = "Other tab import" }]);

        switch (operation)
        {
            case "create": b.Add(new Deck { Name = "Local create" }); break;
            case "rename": b[0].Name = "Local rename"; break;
            case "delete": b.RemoveAt(0); break;
            case "cards": b[0].Cards.Add(new DeckCard { Name = "Forest", Quantity = 3 }); break;
            case "json":
                b = await second.ImportAsync(b, second.ParseImport("""[{"name":"Local JSON","cards":[]}]"""));
                break;
            case "text":
                b = await second.ImportAsync(b, [DeckListCodec.Parse("2 Swamp", "Local text").Deck!]);
                break;
        }
        if (operation is not ("json" or "text")) await second.SaveAsync(b);
        var saved = await first.LoadAsync();
        Assert.HasCount(operation == "delete" ? 3 : operation is "rename" or "cards" ? 4 : 5, saved);
        Assert.IsFalse(saved.Any(d => d.Id == deletedId), "A stale snapshot must not resurrect deletions.");
        Assert.AreEqual(4, saved.Single(d => d.Name == "Other").CardCount);
        Assert.Contains("Other tab create", saved.Select(d => d.Name));
        Assert.Contains("Other tab import", saved.Select(d => d.Name));
        if (operation == "delete") Assert.IsFalse(saved.Any(d => d.Id == originalId));
        if (operation == "rename") Assert.AreEqual("Local rename", saved.Single(d => d.Id == originalId).Name);
        if (operation == "cards") Assert.AreEqual(3, saved.Single(d => d.Id == originalId).CardCount);
        if (operation == "text") Assert.AreEqual("Swamp", saved.Single(d => d.Name == "Local text").Cards.Single().Name);
        if (operation == "json") Assert.Contains("Local JSON", saved.Select(d => d.Name));
        if (operation == "create") Assert.Contains("Local create", saved.Select(d => d.Name));
        Assert.AreSequenceEqual(saved.Select(d => d.Id), b.Select(d => d.Id));
    }

    [TestMethod]
    [DataRow("rename", false)]
    [DataRow("delete", false)]
    [DataRow("cards", false)]
    [DataRow("rename", true)]
    [DataRow("delete", true)]
    [DataRow("cards", true)]
    public async Task CompetingSameDeckChangesKeepSavedVersionAndRecoverableLocalIntent(string operation, bool remoteDelete)
    {
        var js = new StorageRuntime();
        var first = new DeckStore(js);
        var second = new DeckStore(js);
        await first.SaveAsync([new Deck { Name = "Original" }]);
        var a = await first.LoadAsync();
        var b = await second.LoadAsync();
        if (remoteDelete) a.Clear(); else a[0].Name = "Remote rename";
        await first.SaveAsync(a);
        var savedRaw = js.StoredJson;
        if (operation == "delete") b.Clear();
        if (operation == "rename") b[0].Name = "Local rename";
        if (operation == "cards") b[0].Cards.Add(new DeckCard { Name = "Island" });

        var conflict = await Assert.ThrowsExactlyAsync<DeckConflictException>(() => second.SaveAsync(b));

        Assert.AreEqual(savedRaw, js.StoredJson);
        var recovered = second.ParseImport(JsonSerializer.Serialize(conflict.UnsavedDecks));
        Assert.AreEqual(operation == "delete" ? 0 : 1, recovered.Count);
        if (operation == "rename") Assert.AreEqual("Local rename", recovered.Single().Name);
        if (operation == "cards") Assert.AreEqual("Island", recovered.Single().Cards.Single().Name);
        Assert.Contains("Neither version was overwritten", conflict.Message);
        if (operation == "delete") Assert.Contains("Deleting \"Original\"", conflict.Message);
        b.Clear();
        Assert.AreEqual(operation == "delete" ? 0 : 1, conflict.UnsavedDecks.Count);
    }

    [TestMethod]
    public async Task CompareExchangeRetriesFreshMergeWithoutOverwritingWinner()
    {
        var js = new StorageRuntime();
        var store = new DeckStore(js);
        var local = await store.LoadAsync();
        local.Add(new Deck { Name = "Local" });
        js.BeforeWrite = () =>
        {
            js.BeforeWrite = null;
            js.StoredJson = JsonSerializer.Serialize(new[] { new Deck { Name = "Winner" } });
        };

        await store.SaveAsync(local);

        Assert.AreSequenceEqual(["Winner", "Local"], (await store.LoadAsync()).Select(d => d.Name));
        Assert.AreEqual(1, js.WriteCount);
        local[1].Name = "Local again";
        await store.SaveAsync(local);
        Assert.AreSequenceEqual(["Winner", "Local again"], (await store.LoadAsync()).Select(d => d.Name));
    }

    [TestMethod]
    public async Task RepeatedRacesStopWithRecoverableConflictAndNoWrite()
    {
        var js = new StorageRuntime { RejectWrites = true };
        var store = new DeckStore(js);
        var conflict = await Assert.ThrowsExactlyAsync<DeckConflictException>(() => store.SaveAsync([new Deck { Name = "Retry me" }]));
        Assert.AreEqual("Retry me", conflict.UnsavedDecks.Single().Name);
        Assert.AreEqual(0, js.WriteCount);
        Assert.IsNull(js.StoredJson);
    }

    [TestMethod]
    public async Task EditsDuringInteropRemainPendingAndSaveAgainstTheCommittedBaseline()
    {
        var js = new StorageRuntime();
        var store = new DeckStore(js);
        var decks = await store.LoadAsync();
        var deck = new Deck { Name = "First edit" };
        decks.Add(deck);
        js.BeforeWrite = () => { js.BeforeWrite = null; deck.Name = "Next edit"; };
        await store.SaveAsync(decks);
        Assert.AreSame(deck, decks.Single());
        Assert.AreEqual("Next edit", decks.Single().Name);
        Assert.AreEqual("First edit", (await store.LoadAsync()).Single().Name);
        await store.SaveAsync(decks);
        Assert.AreSame(deck, decks.Single());
        Assert.AreEqual("Next edit", (await store.LoadAsync()).Single().Name);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("not json")]
    [DataRow("{}")]
    public async Task ChangedDamagedOrRemovedStorageDoesNotResurrectStaleDecks(string? replacement)
    {
        var js = new StorageRuntime();
        var store = new DeckStore(js);
        await store.SaveAsync([new Deck { Name = "Original" }]);
        var decks = await store.LoadAsync();
        decks.Add(new Deck { Name = "Unsaved" });
        js.StoredJson = replacement;
        await Assert.ThrowsExactlyAsync<DeckConflictException>(() => store.SaveAsync(decks));
        Assert.AreEqual(replacement, js.StoredJson);
        Assert.AreEqual(1, js.WriteCount);
    }

    [TestMethod]
    public async Task RecoveryReplacesOnlyTheObservedDamagedSnapshot()
    {
        var js = new StorageRuntime { StoredJson = "damaged" };
        var store = new DeckStore(js);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.LoadAsync());
        var restored = new List<Deck> { new() { Name = "Restored" } };
        js.StoredJson = "[]";
        await Assert.ThrowsExactlyAsync<DeckConflictException>(() => store.RecoverAsync(restored));
        Assert.AreEqual("[]", js.StoredJson);
        js.StoredJson = "damaged";
        await store.RecoverAsync(restored);
        Assert.AreEqual("Restored", (await store.LoadAsync()).Single().Name);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.RecoverAsync(restored));
    }

    [TestMethod]
    public async Task QuotaFailureRetainsBaselineForRetryAndConcurrentDecks()
    {
        var js = new StorageRuntime();
        var store = new DeckStore(js);
        var decks = await store.LoadAsync();
        decks.Add(new Deck { Name = "Pending" });
        js.WriteFailure = new JSException("Quota exceeded");
        await Assert.ThrowsExactlyAsync<JSException>(() => store.SaveAsync(decks));
        Assert.IsNull(js.StoredJson);
        js.WriteFailure = null;
        await new DeckStore(js).SaveAsync([new Deck { Name = "Concurrent" }]);
        await store.SaveAsync(decks);
        Assert.AreSequenceEqual(["Concurrent", "Pending"], (await store.LoadAsync()).Select(d => d.Name));
    }

    [TestMethod]
    public async Task LegacyDuplicateIdentitiesRoundTripButStaleMergeFailsClosed()
    {
        var js = new StorageRuntime();
        var store = new DeckStore(js);
        await store.SaveAsync([new Deck { Id = Guid.Empty, Name = "One" }, new Deck { Id = Guid.Empty, Name = "Two" }]);
        var decks = await store.LoadAsync();
        decks[0].Name = "Edited";
        await store.SaveAsync(decks);
        var otherStore = new DeckStore(js);
        var other = await otherStore.LoadAsync();
        other.Add(new Deck { Name = "Unrelated" });
        await otherStore.SaveAsync(other);
        var saved = js.StoredJson;
        await Assert.ThrowsExactlyAsync<DeckConflictException>(() => store.SaveAsync(decks));
        Assert.AreEqual(saved, js.StoredJson);
        Assert.AreSequenceEqual(["Edited", "Two", "Unrelated"], (await store.LoadAsync()).Select(d => d.Name));
    }

    [TestMethod]
    public async Task IdenticalLegacyDecksKeepSeparateEditorObjectReferences()
    {
        var store = new DeckStore(new StorageRuntime());
        var timestamp = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var decks = new List<Deck>
        {
            new() { Id = Guid.Empty, Name = "Legacy", UpdatedUtc = timestamp },
            new() { Id = Guid.Empty, Name = "Legacy", UpdatedUtc = timestamp }
        };
        var first = decks[0];
        var second = decks[1];
        await store.SaveAsync(decks);
        Assert.AreSame(first, decks[0]);
        Assert.AreSame(second, decks[1]);
        decks[0].Name = "Only the first changes";
        Assert.AreEqual("Legacy", decks[1].Name);
    }

    [TestMethod]
    public async Task MergedCollectionStillEnforcesGuestLimitsBeforeWrite()
    {
        var js = new StorageRuntime();
        var a = new DeckStore(js);
        await a.SaveAsync(Enumerable.Range(0, 499).Select(i => new Deck { Name = $"Deck {i}" }).ToList());
        var original = await a.LoadAsync();
        await new DeckStore(js).SaveAsync([new Deck { Name = "Deck 500" }]);
        var raw = js.StoredJson;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => a.ImportAsync(original, [new Deck { Name = "Deck 501" }]));
        Assert.AreEqual(raw, js.StoredJson);
        Assert.HasCount(500, await a.LoadAsync());
    }

    [TestMethod]
    public async Task ConcurrentImportsCannotExceedTheMergedUtf8Budget()
    {
        static List<Deck> LargeImport(string prefix) => Enumerable.Range(0, 6).Select(i => new Deck
        {
            Name = $"{prefix} {i}",
            Cards = Enumerable.Range(0, 1000).Select(c => new DeckCard
            {
                Name = $"{c:D4}" + new string('C', 196),
                Details = new CardDetails { TypeLine = new string('T', 500), ManaCost = new string('M', 100) }
            }).ToList()
        }).ToList();
        var js = new StorageRuntime();
        var a = new DeckStore(js);
        var b = new DeckStore(js);
        var first = await a.LoadAsync();
        var second = await b.LoadAsync();
        await a.ImportAsync(first, LargeImport("Saved"));
        var raw = js.StoredJson;
        var ex = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => b.ImportAsync(second, LargeImport("Pending")));
        Assert.Contains("10 MB", ex.Message);
        Assert.AreEqual(raw, js.StoredJson);
        Assert.HasCount(6, await b.LoadAsync());
    }

    private sealed class StorageRuntime : IJSRuntime
    {
        public string? StoredJson { get; set; }
        public string ShareOutcome { get; set; } = "downloaded";
        public Exception? Failure { get; set; }
        public Exception? WriteFailure { get; set; }
        public bool RejectWrites { get; set; }
        public Action? BeforeWrite { get; set; }
        public string? LastCall { get; private set; }
        public int WriteCount { get; private set; }
        public object?[] LastArguments { get; private set; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            LastCall = identifier;
            LastArguments = args ?? [];
            if (Failure is not null) return ValueTask.FromException<TValue>(Failure);
            switch (identifier)
            {
                case "spellbookStorage.get":
                    return ValueTask.FromResult((TValue)(object?)StoredJson!);
                case "spellbookStorage.compareExchangeDecks":
                    if (WriteFailure is not null) return ValueTask.FromException<TValue>(WriteFailure);
                    BeforeWrite?.Invoke();
                    if (RejectWrites || StoredJson != (string?)LastArguments[2])
                        return ValueTask.FromResult((TValue)(object)false);
                    WriteCount++;
                    StoredJson = (string)LastArguments[1]!;
                    return ValueTask.FromResult((TValue)(object)true);
                case "spellbookStorage.download":
                    break;
                case "spellbookStorage.share":
                    return ValueTask.FromResult((TValue)(object)ShareOutcome);
                case "spellbookStorage.subscribe":
                    return ValueTask.FromResult((TValue)(object)1);
                case "spellbookStorage.unsubscribe":
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected JS call: {identifier}");
            }
            return ValueTask.FromResult(default(TValue)!);
        }
    }
}
