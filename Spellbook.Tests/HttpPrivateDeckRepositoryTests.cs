using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spellbook.Models;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class HttpPrivateDeckRepositoryTests
{
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.Parse("2026-12-06T12:00:00Z");
    private static readonly Uri BaseAddress = new("https://spellbook-ag4.pages.dev/");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static (AccountSessionBoundary Boundary, VerifiedOwnerContext Owner) CreateSignedInUser(
        string subject = "auth0|alice",
        string token = "synthetic-bearer-token")
    {
        var config = OidcClientConfiguration.Create(
            "https://spellbook-test.us.auth0.com",
            "spa-client",
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile",
            audience: "https://spellbook-ag4.pages.dev/api");
        var boundary = new AccountSessionBoundary(config, new FixedTimeProvider(BaseTime), storageEnabled: true);
        var identity = AccountIdentity.Create("https://spellbook-test.us.auth0.com/", subject, "Alice");
        boundary.CompleteSignIn(identity, BaseTime.AddHours(1), accessToken: token);
        return (boundary, VerifiedOwnerContext.Create(identity.AccountKey, identity.DisplayHandle));
    }

    private static Deck SampleDeck(string name = "Azorius Control") => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Format = "Modern",
        UpdatedUtc = BaseTime,
        Cards = [new DeckCard { Name = "Counterspell", Quantity = 4, Section = "Main" }]
    };

    private static StoredDeckEnvelope SampleEnvelope(string ownerId, Guid? deckId = null, long revision = 1, string name = "Azorius Control")
    {
        var id = deckId ?? Guid.NewGuid();
        var deck = SampleDeck(name);
        deck.Id = id;
        return new StoredDeckEnvelope
        {
            SchemaVersion = PrivateStorageLimits.CurrentSchemaVersion,
            DeckId = id,
            OwnerId = ownerId,
            Revision = revision,
            CreatedUtc = BaseTime,
            UpdatedUtc = BaseTime,
            Deck = deck
        };
    }

    private static HttpResponseMessage RawResponse(HttpStatusCode status, string? body = null) =>
        body is null
            ? new HttpResponseMessage(status)
            : new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };

    private static HttpResponseMessage StreamResponse(HttpStatusCode status, Stream stream) =>
        new(status) { Content = new StreamContent(stream) };

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, object payload, params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json")
        };
        foreach (var (name, value) in headers)
            response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    [TestMethod]
    public async Task ListAndGetEnforceBearerAuthPaginationCursorAndErrorMapping()
    {
        var (boundary, owner) = CreateSignedInUser();
        var deck1 = SampleEnvelope(owner.OwnerId, Guid.Parse("11111111-1111-4111-8111-111111111111"), 1, "Deck 1");
        var deck2 = SampleEnvelope(owner.OwnerId, Guid.Parse("22222222-2222-4222-8222-222222222222"), 2, "Deck 2");

        var requests = new List<HttpRequestMessage>();
        var handler = new StubHandler((req, _) =>
        {
            requests.Add(req);
            var pathAndQuery = req.RequestUri!.PathAndQuery;
            if (pathAndQuery == "/api/decks?limit=1")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new
                {
                    items = new[] { deck1 },
                    totalCount = 2,
                    limit = 1,
                    hasMore = true
                }));
            }

            if (pathAndQuery == $"/api/decks?limit=1&after={deck1.DeckId:D}")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new
                {
                    items = new[] { deck2 },
                    totalCount = 2,
                    limit = 0,
                    hasMore = false
                }));
            }

            if (pathAndQuery == $"/api/decks/{deck1.DeckId:D}")
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, deck1));

            return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, new { error = "Not found." }));
        });

        var repo = new HttpPrivateDeckRepository(new HttpClient(handler) { BaseAddress = BaseAddress }, boundary);

        var page1 = await repo.ListAsync(owner, new DeckPageRequest(Limit: 1));
        TestChecks.AreEqual(1, page1.Items.Count);
        TestChecks.IsTrue(page1.HasMore);
        TestChecks.AreEqual("Bearer", requests[0].Headers.Authorization!.Scheme);
        TestChecks.AreEqual("synthetic-bearer-token", requests[0].Headers.Authorization!.Parameter);

        var page2 = await repo.ListAsync(owner, new DeckPageRequest(Limit: 1, AfterDeckId: deck1.DeckId));
        TestChecks.AreEqual(1, page2.Items.Count);
        TestChecks.IsFalse(page2.HasMore);
        TestChecks.AreEqual(1, page2.Limit);

        var fetched = await repo.GetAsync(owner, deck1.DeckId);
        Assert.IsNotNull(fetched);
        TestChecks.AreEqual(deck1.DeckId, fetched.DeckId);
        TestChecks.IsNull(await repo.GetAsync(owner, Guid.NewGuid()));
        TestChecks.IsNull(await repo.GetAsync(owner, Guid.Empty));

        // Validation and auth failures.
        await TestChecks.ThrowsAsync<UnauthorizedAccessException>(() => repo.ListAsync(null));
        await TestChecks.ThrowsAsync<UnauthorizedAccessException>(() => repo.ListAsync(VerifiedOwnerContext.Create("other-owner")));
        await TestChecks.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.ListAsync(owner, new DeckPageRequest(Offset: -1)));
        await TestChecks.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.ListAsync(owner, new DeckPageRequest(Limit: 0)));
        await TestChecks.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.ListAsync(owner, new DeckPageRequest(Limit: 101)));
        await TestChecks.ThrowsAsync<ArgumentException>(() => repo.ListAsync(owner, new DeckPageRequest(Offset: 5)));

        // Missing BaseAddress fails cleanly.
        var noBaseRepo = new HttpPrivateDeckRepository(new HttpClient(handler), boundary);
        await TestChecks.ThrowsAsync<InvalidOperationException>(() => noBaseRepo.ListAsync(owner));

        // Server error responses on read endpoints.
        HttpPrivateDeckRepository RepoForStatus(HttpStatusCode status) => new(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(status, new { error = "err" }))))
            { BaseAddress = BaseAddress },
            boundary);

        await TestChecks.ThrowsAsync<UnauthorizedAccessException>(() => RepoForStatus(HttpStatusCode.Unauthorized).ListAsync(owner));
        await TestChecks.ThrowsAsync<UnauthorizedAccessException>(() => RepoForStatus(HttpStatusCode.Forbidden).ListAsync(owner));
        await TestChecks.ThrowsAsync<HttpRequestException>(() => RepoForStatus(HttpStatusCode.TooManyRequests).ListAsync(owner));
        await TestChecks.ThrowsAsync<HttpRequestException>(() => RepoForStatus(HttpStatusCode.ServiceUnavailable).ListAsync(owner));
        await TestChecks.ThrowsAsync<InvalidDataException>(() => RepoForStatus(HttpStatusCode.BadRequest).ListAsync(owner));

        // Malformed JSON, missing items, or cross-owner envelope throws InvalidDataException.
        var badBodies = new[]
        {
            "{invalid",
            "null",
            """{"totalCount":0}""",
            JsonSerializer.Serialize(new { items = new[] { SampleEnvelope("someone-else") }, totalCount = 1, limit = 50, hasMore = false }, JsonOptions)
        };
        foreach (var badRepo in badBodies.Select(body => new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(RawResponse(HttpStatusCode.OK, body)))) { BaseAddress = BaseAddress },
            boundary)))
        {
            await TestChecks.ThrowsAsync<InvalidDataException>(() => badRepo.ListAsync(owner));
        }
    }

    [TestMethod]
    public async Task CreateAndUpdateEnforceIfMatchIdempotencyConflictAndFailureMapping()
    {
        var (boundary, owner) = CreateSignedInUser();
        var deckId = Guid.NewGuid();
        var createdEnvelope = SampleEnvelope(owner.OwnerId, deckId, 1, "Burn");
        var updatedEnvelope = SampleEnvelope(owner.OwnerId, deckId, 2, "Burn v2");
        var serverConflictEnvelope = SampleEnvelope(owner.OwnerId, deckId, 3, "Burn Server");

        string? capturedIdempotency = null;
        string? capturedIfMatch = null;
        var createRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((req, _) =>
            {
                capturedIdempotency = req.Headers.TryGetValues("Idempotency-Key", out var vals) ? vals.First() : null;
                capturedIfMatch = req.Headers.TryGetValues("If-Match", out var etags) ? etags.First() : null;
                if (req.Method == HttpMethod.Post)
                {
                    return Task.FromResult(JsonResponse(
                        HttpStatusCode.Created,
                        createdEnvelope,
                        ("ETag", "\"rev-1\""),
                        ("X-Idempotent-Replay", "true")));
                }

                return Task.FromResult(JsonResponse(HttpStatusCode.OK, updatedEnvelope, ("ETag", "\"rev-2\"")));
            })) { BaseAddress = BaseAddress },
            boundary);

        var created = await createRepo.CreateAsync(owner, SampleDeck("Burn"), "idem-create-1");
        TestChecks.IsTrue(created.Succeeded);
        TestChecks.IsTrue(created.IdempotentReplay);
        TestChecks.AreEqual("idem-create-1", capturedIdempotency);

        var updated = await createRepo.UpdateAsync(owner, deckId, 1, SampleDeck("Burn v2"), "idem-update-1");
        TestChecks.IsTrue(updated.Succeeded);
        TestChecks.IsFalse(updated.IdempotentReplay);
        TestChecks.AreEqual("\"rev-1\"", capturedIfMatch);
        TestChecks.AreEqual("idem-update-1", capturedIdempotency);

        // Local validation and unauthenticated fail closed before HTTP.
        TestChecks.AreEqual(DeckWriteStatus.Unauthorized, (await createRepo.CreateAsync(null, SampleDeck())).Status);
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await createRepo.CreateAsync(owner, new Deck { Name = "" })).Status);
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await createRepo.CreateAsync(owner, SampleDeck(), "bad key")).Status);
        TestChecks.AreEqual(DeckWriteStatus.Unauthorized, (await createRepo.UpdateAsync(null, deckId, 1, SampleDeck())).Status);
        TestChecks.AreEqual(DeckWriteStatus.NotFound, (await createRepo.UpdateAsync(owner, Guid.Empty, 1, SampleDeck())).Status);
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await createRepo.UpdateAsync(owner, deckId, 0, SampleDeck())).Status);
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await createRepo.UpdateAsync(owner, deckId, 1, new Deck { Name = "" })).Status);
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await createRepo.UpdateAsync(owner, deckId, 1, SampleDeck(), "bad key")).Status);

        // 409 conflict on PUT returns DeckConflictDetails with server version.
        var conflictRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(
                HttpStatusCode.Conflict,
                new { error = "Deck revision conflict.", currentRevision = 3, serverVersion = serverConflictEnvelope }))))
            { BaseAddress = BaseAddress },
            boundary);
        var conflict = await conflictRepo.UpdateAsync(owner, deckId, 1, SampleDeck("Local"));
        TestChecks.AreEqual(DeckWriteStatus.Conflict, conflict.Status);
        Assert.IsNotNull(conflict.ConflictDetails);
        TestChecks.AreEqual(3, conflict.ConflictDetails.CurrentRevision);
        TestChecks.AreEqual("Burn Server", conflict.ConflictDetails.ServerVersion.Deck.Name);

        // Unreadable or cross-owner 409 conflict falls back to InvalidInput.
        var badConflictBodies = new[]
        {
            "{bad-json",
            JsonSerializer.Serialize(new { error = "conflict", currentRevision = 2, serverVersion = SampleEnvelope("other-owner", deckId, 2) }, JsonOptions)
        };
        foreach (var badConflictRepo in badConflictBodies.Select(badConflictBody => new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(RawResponse(HttpStatusCode.Conflict, badConflictBody)))) { BaseAddress = BaseAddress },
            boundary)))
        {
            TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await badConflictRepo.UpdateAsync(owner, deckId, 1, SampleDeck())).Status);
        }

        // Cross-owner 201 body is rejected as InvalidInput.
        var crossOwnerCreateRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.Created, SampleEnvelope("other-owner")))))
            { BaseAddress = BaseAddress },
            boundary);
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await crossOwnerCreateRepo.CreateAsync(owner, SampleDeck())).Status);

        // HTTP status mapping across POST and PUT (401, 403, 404, 410, 409 limit on POST, 428, 413, 415, 429, 503, 418).
        foreach (var (status, expected) in new[]
        {
            (HttpStatusCode.Unauthorized, DeckWriteStatus.Unauthorized),
            (HttpStatusCode.Forbidden, DeckWriteStatus.Unauthorized),
            (HttpStatusCode.NotFound, DeckWriteStatus.NotFound),
            (HttpStatusCode.Gone, DeckWriteStatus.NotFound),
            (HttpStatusCode.Conflict, DeckWriteStatus.InvalidInput),
            (HttpStatusCode.BadRequest, DeckWriteStatus.InvalidInput),
            (HttpStatusCode.RequestEntityTooLarge, DeckWriteStatus.InvalidInput),
            (HttpStatusCode.UnsupportedMediaType, DeckWriteStatus.InvalidInput),
            (HttpStatusCode.PreconditionRequired, DeckWriteStatus.InvalidInput),
            (HttpStatusCode.TooManyRequests, DeckWriteStatus.TransientFailure),
            (HttpStatusCode.ServiceUnavailable, DeckWriteStatus.TransientFailure),
            ((HttpStatusCode)418, DeckWriteStatus.InvalidInput)
        })
        {
            var statusRepo = new HttpPrivateDeckRepository(
                new HttpClient(new StubHandler((_, _) => Task.FromResult(RawResponse(status, "")))) { BaseAddress = BaseAddress },
                boundary);
            TestChecks.AreEqual(expected, (await statusRepo.CreateAsync(owner, SampleDeck())).Status);
        }

        // Network offline, timeout, and caller cancellation.
        var offlineRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("offline"))))
            { BaseAddress = BaseAddress },
            boundary);
        TestChecks.AreEqual(DeckWriteStatus.Offline, (await offlineRepo.CreateAsync(owner, SampleDeck())).Status);
        TestChecks.AreEqual(DeckWriteStatus.Offline, (await offlineRepo.UpdateAsync(owner, deckId, 1, SampleDeck())).Status);

        var timeoutRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout"))))
            { BaseAddress = BaseAddress },
            boundary);
        TestChecks.AreEqual(DeckWriteStatus.Offline, (await timeoutRepo.CreateAsync(owner, SampleDeck())).Status);
        TestChecks.AreEqual(DeckWriteStatus.Offline, (await timeoutRepo.UpdateAsync(owner, deckId, 1, SampleDeck())).Status);

        // Mid-flight HTTP cancellation propagates cleanly without swallowing OperationCanceledException.
        using var createCts = new CancellationTokenSource();
        var createCancelRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, ct) => { createCts.Cancel(); return Task.FromCanceled<HttpResponseMessage>(ct); }))
            { BaseAddress = BaseAddress },
            boundary);
        await TestChecks.ThrowsAsync<OperationCanceledException>(() => createCancelRepo.CreateAsync(owner, SampleDeck(), cancellationToken: createCts.Token));

        using var updateCts = new CancellationTokenSource();
        var updateCancelRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, ct) => { updateCts.Cancel(); return Task.FromCanceled<HttpResponseMessage>(ct); }))
            { BaseAddress = BaseAddress },
            boundary);
        await TestChecks.ThrowsAsync<OperationCanceledException>(() => updateCancelRepo.UpdateAsync(owner, deckId, 1, SampleDeck(), cancellationToken: updateCts.Token));
    }

    [TestMethod]
    public async Task DeleteExportAndAccountDeletionFollowLiveContractsAndPreserveLocalData()
    {
        var (boundary, owner) = CreateSignedInUser();
        var deckId = Guid.NewGuid();
        var envelope = SampleEnvelope(owner.OwnerId, deckId, 2);

        string? deleteIfMatch = null;
        string? confirmDeleteHeader = null;
        var repo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((req, _) =>
            {
                if (req.Method == HttpMethod.Delete && req.RequestUri!.AbsolutePath == $"/api/decks/{deckId:D}")
                {
                    deleteIfMatch = req.Headers.TryGetValues("If-Match", out var vals) ? vals.First() : null;
                    return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { deleted = true, deckId }));
                }

                if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/api/account/export")
                {
                    return Task.FromResult(JsonResponse(HttpStatusCode.OK, new
                    {
                        schemaVersion = PrivateStorageLimits.CurrentSchemaVersion,
                        exportedUtc = BaseTime,
                        ownerId = owner.OwnerId,
                        decks = new[] { envelope }
                    }));
                }

                if (req.Method == HttpMethod.Delete && req.RequestUri!.AbsolutePath == "/api/account/data")
                {
                    confirmDeleteHeader = req.Headers.TryGetValues("X-Confirm-Delete", out var vals) ? vals.First() : null;
                    return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { deleted = true, deletedDeckCount = 3 }));
                }

                return Task.FromResult(RawResponse(HttpStatusCode.NotFound));
            })) { BaseAddress = BaseAddress },
            boundary);

        var deleted = await repo.DeleteAsync(owner, deckId, 2);
        TestChecks.IsTrue(deleted.Succeeded);
        TestChecks.AreEqual("\"rev-2\"", deleteIfMatch);

        var exported = await repo.ExportAllAsync(owner);
        TestChecks.AreEqual(owner.OwnerId, exported.OwnerId);
        TestChecks.AreEqual(1, exported.Decks.Count);

        var accountDeleted = await repo.DeleteAllForOwnerAsync(owner, confirmed: true);
        TestChecks.IsTrue(accountDeleted.Succeeded);
        TestChecks.AreEqual(3, accountDeleted.DeletedDeckCount);
        TestChecks.IsTrue(accountDeleted.LocalGuestDataPreserved);
        TestChecks.AreEqual("true", confirmDeleteHeader);

        // Local guardrails before HTTP.
        TestChecks.AreEqual(DeckWriteStatus.Unauthorized, (await repo.DeleteAsync(null, deckId, 1)).Status);
        TestChecks.AreEqual(DeckWriteStatus.NotFound, (await repo.DeleteAsync(owner, Guid.Empty, 1)).Status);
        TestChecks.AreEqual(DeckWriteStatus.InvalidInput, (await repo.DeleteAsync(owner, deckId, 0)).Status);
        TestChecks.IsFalse((await repo.DeleteAllForOwnerAsync(null, confirmed: true)).Succeeded);
        TestChecks.IsFalse((await repo.DeleteAllForOwnerAsync(owner, confirmed: false)).Succeeded);

        // Delete HTTP status mapping.
        foreach (var (status, body, expectedStatus, expectedRevision) in new (HttpStatusCode, string, DeckWriteStatus, long?)[]
        {
            (HttpStatusCode.Unauthorized, """{"error":"auth"}""", DeckWriteStatus.Unauthorized, null),
            (HttpStatusCode.Forbidden, """{"error":"origin"}""", DeckWriteStatus.Unauthorized, null),
            (HttpStatusCode.NotFound, """{"error":"missing"}""", DeckWriteStatus.NotFound, null),
            (HttpStatusCode.Conflict, """{"error":"conflict","currentRevision":5}""", DeckWriteStatus.Conflict, 5),
            (HttpStatusCode.Conflict, "not-json", DeckWriteStatus.Conflict, null),
            (HttpStatusCode.PreconditionRequired, """{"error":"precondition"}""", DeckWriteStatus.InvalidInput, null),
            (HttpStatusCode.BadRequest, """{"error":"bad"}""", DeckWriteStatus.InvalidInput, null),
            (HttpStatusCode.TooManyRequests, """{"error":"rate"}""", DeckWriteStatus.TransientFailure, null),
            (HttpStatusCode.ServiceUnavailable, """{"error":"down"}""", DeckWriteStatus.TransientFailure, null),
            ((HttpStatusCode)418, "", DeckWriteStatus.InvalidInput, null)
        })
        {
            var errRepo = new HttpPrivateDeckRepository(
                new HttpClient(new StubHandler((_, _) => Task.FromResult(RawResponse(status, body)))) { BaseAddress = BaseAddress },
                boundary);
            var delRes = await errRepo.DeleteAsync(owner, deckId, 1);
            TestChecks.AreEqual(expectedStatus, delRes.Status);
            TestChecks.AreEqual(expectedRevision, delRes.CurrentRevision);
        }

        // Export rejects wrong owner/schema/missing decks.
        var badExports = new object[]
        {
            new { schemaVersion = 99, exportedUtc = BaseTime, ownerId = owner.OwnerId, decks = Array.Empty<object>() },
            new { schemaVersion = 1, exportedUtc = BaseTime, ownerId = "other-owner", decks = Array.Empty<object>() },
            new { schemaVersion = 1, exportedUtc = BaseTime, ownerId = owner.OwnerId }
        };
        foreach (var badExportRepo in badExports.Select(badExport => new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, badExport))))
            { BaseAddress = BaseAddress },
            boundary)))
        {
            await TestChecks.ThrowsAsync<InvalidDataException>(() => badExportRepo.ExportAllAsync(owner));
        }

        // Account deletion handles unexpected 200 payload, non-200 error, offline, timeout, and cancellation.
        var badDeleteBodyRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, new { deleted = false }))))
            { BaseAddress = BaseAddress },
            boundary);
        TestChecks.IsFalse((await badDeleteBodyRepo.DeleteAllForOwnerAsync(owner, confirmed: true)).Succeeded);

        var serverFailRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.ServiceUnavailable, new { error = "unavailable" }))))
            { BaseAddress = BaseAddress },
            boundary);
        var serverFailDelete = await serverFailRepo.DeleteAllForOwnerAsync(owner, confirmed: true);
        TestChecks.IsFalse(serverFailDelete.Succeeded);
        TestChecks.IsTrue(serverFailDelete.LocalGuestDataPreserved);

        var offlineRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("offline"))))
            { BaseAddress = BaseAddress },
            boundary);
        TestChecks.AreEqual(DeckWriteStatus.Offline, (await offlineRepo.DeleteAsync(owner, deckId, 1)).Status);
        TestChecks.IsFalse((await offlineRepo.DeleteAllForOwnerAsync(owner, confirmed: true)).Succeeded);

        var timeoutRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout"))))
            { BaseAddress = BaseAddress },
            boundary);
        TestChecks.AreEqual(DeckWriteStatus.Offline, (await timeoutRepo.DeleteAsync(owner, deckId, 1)).Status);
        TestChecks.IsFalse((await timeoutRepo.DeleteAllForOwnerAsync(owner, confirmed: true)).Succeeded);

        using var deleteCts = new CancellationTokenSource();
        var deleteCancelRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, ct) => { deleteCts.Cancel(); return Task.FromCanceled<HttpResponseMessage>(ct); }))
            { BaseAddress = BaseAddress },
            boundary);
        await TestChecks.ThrowsAsync<OperationCanceledException>(() => deleteCancelRepo.DeleteAsync(owner, deckId, 1, deleteCts.Token));

        using var deleteAllCts = new CancellationTokenSource();
        var deleteAllCancelRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, ct) => { deleteAllCts.Cancel(); return Task.FromCanceled<HttpResponseMessage>(ct); }))
            { BaseAddress = BaseAddress },
            boundary);
        await TestChecks.ThrowsAsync<OperationCanceledException>(() => deleteAllCancelRepo.DeleteAllForOwnerAsync(owner, confirmed: true, deleteAllCts.Token));
    }

    [TestMethod]
    public async Task CreateSerializesUnescapedUtf8AndStreamingExportConsumesChunkedStreams()
    {
        var (boundary, owner) = CreateSignedInUser();
        string? sentPayload = null;
        var unicodeDeck = new Deck
        {
            Id = Guid.NewGuid(),
            Name = "Jötun & Æther Control",
            Format = "Legacy",
            UpdatedUtc = BaseTime,
            Cards = [new DeckCard { Name = "Lim-Dûl's Vault", Quantity = 4, Section = "Main" }]
        };
        var envelope1 = SampleEnvelope(owner.OwnerId, Guid.NewGuid(), 1, "Jötun & Æther Control");
        var envelope2 = SampleEnvelope(owner.OwnerId, Guid.NewGuid(), 2, "Second Streamed Deck");
        var exportJson = JsonSerializer.Serialize(new
        {
            schemaVersion = PrivateStorageLimits.CurrentSchemaVersion,
            exportedUtc = BaseTime,
            ownerId = owner.OwnerId,
            extraMeta = new { ignored = true },
            decks = new[] { envelope1, envelope2 }
        }, JsonOptions) + "  \r\n\t ";

        var repo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler(async (req, ct) =>
            {
                if (req.Method == HttpMethod.Post)
                {
                    sentPayload = await req.Content!.ReadAsStringAsync(ct);
                    return JsonResponse(HttpStatusCode.Created, envelope1);
                }

                if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/api/decks")
                    return JsonResponse(HttpStatusCode.OK, new { items = Array.Empty<object>(), totalCount = 0, limit = 50, hasMore = false });

                if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/api/account/export")
                    return StreamResponse(HttpStatusCode.OK, new ChunkedReadStream(Encoding.UTF8.GetBytes(exportJson), maxChunkSize: 17));

                return RawResponse(HttpStatusCode.NotFound);
            })) { BaseAddress = BaseAddress },
            boundary);

        var created = await repo.CreateAsync(owner, unicodeDeck);
        TestChecks.IsTrue(created.Succeeded);
        TestChecks.Contains("Jötun & Æther Control", sentPayload!);
        TestChecks.Contains("Lim-Dûl's Vault", sentPayload!);
        TestChecks.DoesNotContain("\\u00f6", sentPayload!);

        // Stream directly through PrivateDeckSyncService without buffering full account export.
        var downloadedBackups = new List<string>();
        var localStore = new CaptureBackupStore(downloadedBackups);
        var sync = new PrivateDeckSyncService(repo, localStore, timeProvider: new FixedTimeProvider(BaseTime));
        await sync.SignInAsync(owner);

        var summary = await sync.ExportAccountDataStreamingAsync();
        TestChecks.AreEqual(2, summary.DeckCount);
        TestChecks.AreEqual(owner.OwnerId, summary.OwnerId);
        TestChecks.AreEqual(1, downloadedBackups.Count);
        TestChecks.Contains("Second Streamed Deck", downloadedBackups[0]);

        // Malformed / truncated / wrong-status / wrong-token streaming exports fail closed.
        var badExportPayloads = new[]
        {
            "[]",
            "{bad",
            """{"schemaVersion":"bad","exportedUtc":"2026-12-06T12:00:00Z","ownerId":"x","decks":[]}""",
            """{"schemaVersion":1,"exportedUtc":"not-a-date","ownerId":"x","decks":[]}""",
            """{"schemaVersion":1,"exportedUtc":"2026-12-06T12:00:00Z","ownerId":123,"decks":[]}""",
            $$$"""{"schemaVersion":1,"exportedUtc":"2026-12-06T12:00:00Z","ownerId":"{{{owner.OwnerId}}}","decks":{}}""",
            $$"""{"schemaVersion":1,"exportedUtc":"2026-12-06T12:00:00Z","ownerId":"{{owner.OwnerId}}","decks":[123]}""",
            $$"""{"schemaVersion":1,"exportedUtc":"2026-12-06T12:00:00Z","ownerId":"{{owner.OwnerId}}","decks":[""",
            $$"""{"schemaVersion":1,"exportedUtc":"2026-12-06T12:00:00Z","ownerId":"{{owner.OwnerId}}","decks":[{"deckId":"not-a-guid"}]}""",
            $$"""{"schemaVersion":1,"exportedUtc":"2026-12-06T12:00:00Z","ownerId":"{{owner.OwnerId}}","decks":[{"deckId":""",
            $$"""{"schemaVersion":1,"exportedUtc":"2026-12-06T12:00:00Z","ownerId":"{{owner.OwnerId}}","extra":{"unterminated":""",
            $$"""{"schemaVersion":1,"exportedUtc":"2026-12-06T12:00:00Z","ownerId":"{{owner.OwnerId}}","decks":[]} trailing-garbage""",
            $$"""{"schemaVersion":1,"exportedUtc":"2026-12-06T12:00:00Z","ownerId":"{{owner.OwnerId}}","decks":[]} {"second":true}"""
        };
        foreach (var badRepo in badExportPayloads.Select(bad => new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(StreamResponse(HttpStatusCode.OK, new ChunkedReadStream(Encoding.UTF8.GetBytes(bad), 7)))))
            { BaseAddress = BaseAddress },
            boundary)))
        {
            await TestChecks.ThrowsAsync<InvalidDataException>(() => badRepo.ExportAllAsync(owner));
        }

        // Late stream failure after the root closing brace is surfaced instead of silently succeeding.
        var lateFailJson = $$"""{"schemaVersion":1,"exportedUtc":"2026-12-06T12:00:00Z","ownerId":"{{owner.OwnerId}}","decks":[]}""";
        var lateFailRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(StreamResponse(HttpStatusCode.OK, new LateFailingStream(Encoding.UTF8.GetBytes(lateFailJson))))))
            { BaseAddress = BaseAddress },
            boundary);
        await TestChecks.ThrowsAsync<IOException>(() => lateFailRepo.ExportAllAsync(owner));

        // Oversized single deck element (>1 MiB) is rejected without unbounded buffering.
        var hugeDeckJson = $$"""{"schemaVersion":1,"exportedUtc":"2026-12-06T12:00:00Z","ownerId":"{{owner.OwnerId}}","decks":[{"pad":"{{new string('a', 1_100_000)}}"}]}""";
        var hugeRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(StreamResponse(HttpStatusCode.OK, new MemoryStream(Encoding.UTF8.GetBytes(hugeDeckJson))))))
            { BaseAddress = BaseAddress },
            boundary);
        await TestChecks.ThrowsAsync<InvalidDataException>(() => hugeRepo.ExportAllAsync(owner));

        var errorExportRepo = new HttpPrivateDeckRepository(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(RawResponse(HttpStatusCode.ServiceUnavailable, """{"error":"down"}"""))))
            { BaseAddress = BaseAddress },
            boundary);
        await TestChecks.ThrowsAsync<HttpRequestException>(() => errorExportRepo.ExportAllAsync(owner));
    }

    private sealed class LateFailingStream(byte[] prefix) : Stream
    {
        private bool sentPrefix;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => prefix.Length;
        public override long Position { get => sentPrefix ? prefix.Length : 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (sentPrefix)
                throw new IOException("connection reset after payload");
            Array.Copy(prefix, 0, buffer, offset, prefix.Length);
            sentPrefix = true;
            return prefix.Length;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ChunkedReadStream(byte[] data, int maxChunkSize) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var toCopy = Math.Min(Math.Min(count, maxChunkSize), data.Length - position);
            Array.Copy(data, position, buffer, offset, toCopy);
            position += toCopy;
            return toCopy;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CaptureBackupStore(List<string> backups) : ILocalDeckBackingStore
    {
        public Task<List<Deck>> LoadDecksAsync(CancellationToken cancellationToken = default) => Task.FromResult(new List<Deck>());
        public Task SaveDecksAsync(List<Deck> decks, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ExportRecoveryBackupAsync(string? ownerHandle, string jsonPayload, CancellationToken cancellationToken = default)
        {
            backups.Add(jsonPayload);
            return Task.CompletedTask;
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class FixedTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => initialUtc;
    }
}
