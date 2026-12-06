using System.Text;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spellbook.Models;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class PrivateDeckSyncReviewTests
{
    private static readonly VerifiedOwnerContext Alice = VerifiedOwnerContext.Create("alice");
    private static readonly VerifiedOwnerContext Bob = VerifiedOwnerContext.Create("bob");

    [TestMethod]
    public async Task StaleRefreshAndWriteCannotChangeNewSessionOrRetryAsAnotherOwner()
    {
        var repo = new TestRepository();
        var service = new PrivateDeckSyncService(repo, new LocalStore(), 1);
        await service.SignInAsync(Alice);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repo.CreateHook = async (owner, deck, key, ct) =>
        {
            started.SetResult();
            await gate.Task;
            throw new HttpRequestException("offline");
        };
        var write = service.CreateCloudDeckAsync(new Deck { Name = "Alice draft" });
        await started.Task;
        await service.SignInAsync(Bob);
        gate.SetResult();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await write);
        Assert.AreEqual(1, repo.Keys.Count);
        Assert.AreEqual("alice", repo.Keys[0].Owner);
        Assert.AreEqual(StorageSyncState.SignedInSynced, service.State);
        Assert.AreEqual(0, service.RecoveryDrafts.Count);
        Assert.AreEqual(0, service.CachedCloudDecks.Count);
        await service.SignInAsync(Alice);
        Assert.AreEqual(1, service.RecoveryDrafts.Count);

        var listGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repo.ListHook = async (owner, request, ct) =>
        {
            listStarted.SetResult();
            await listGate.Task;
            return await repo.Inner.ListAsync(owner, request, ct);
        };
        var refresh = service.RefreshFromCloudAsync();
        await listStarted.Task;
        service.SignOut();
        listGate.SetResult();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await refresh);
        Assert.AreEqual(StorageSyncState.GuestLocalOnly, service.State);
        Assert.AreEqual(0, service.CachedCloudDecks.Count);
    }

    [TestMethod]
    public async Task RecoveryDraftRetriesOriginalKeyAndPayloadAfterAmbiguousSuccess()
    {
        var repo = new TestRepository();
        var service = new PrivateDeckSyncService(repo, new LocalStore(), 0);
        await service.SignInAsync(Alice);
        repo.CreateHook = async (owner, deck, key, ct) =>
        {
            await repo.Inner.CreateAsync(owner, deck, key, ct);
            throw new HttpRequestException("response lost");
        };
        var original = new Deck { Name = "Saved once" };
        Assert.AreEqual(DeckWriteStatus.Offline, (await service.CreateCloudDeckAsync(original)).Status);
        var draft = service.RecoveryDrafts.Single();
        original.Name = "changed";
        draft.Deck.Name = "also changed";
        await service.SignInAsync(Bob);
        Assert.AreEqual(DeckWriteStatus.NotFound, (await service.RetryRecoveryDraftAsync(draft.Key)).Status);
        await service.SignInAsync(Alice);
        repo.CreateHook = null;
        var result = await service.RetryRecoveryDraftAsync(draft.Key);
        Assert.IsTrue(result.IdempotentReplay);
        Assert.AreEqual("Saved once", result.Envelope!.Deck.Name);
        Assert.AreEqual(repo.Keys[0].Key, repo.Keys[1].Key);
        Assert.AreEqual(0, service.RecoveryDrafts.Count);
        Assert.AreEqual(1, (await repo.Inner.ListAsync(Alice)).TotalCount);
    }

    [TestMethod]
    public async Task ExpiredOrClockRolledBackDraftCannotRetryOrCreateADuplicate()
    {
        var clock = new TestClock { Now = DateTimeOffset.UtcNow };
        var repo = new TestRepository();
        var service = new PrivateDeckSyncService(repo, new LocalStore(), 0, clock);
        await service.SignInAsync(Alice);
        repo.CreateHook = async (owner, deck, key, ct) =>
        {
            await repo.Inner.CreateAsync(owner, deck, key, ct);
            throw new HttpRequestException("response lost");
        };
        await service.CreateCloudDeckAsync(new Deck { Name = "Ambiguous" });
        var draft = service.RecoveryDrafts.Single();
        repo.CreateHook = null;
        clock.Now = draft.CreatedUtc.AddHours(24);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await service.RetryRecoveryDraftAsync(draft.Key)).Status);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await service.CreateCloudDeckAsync(draft.Deck, draft.Key)).Status);
        clock.Now = draft.CreatedUtc.AddTicks(-1);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await service.RetryRecoveryDraftAsync(draft.Key)).Status);
        Assert.AreEqual(1, repo.Keys.Count);
        Assert.AreEqual(1, service.RecoveryDrafts.Count);
        Assert.AreEqual(1, (await repo.Inner.ListAsync(Alice)).TotalCount);
    }

    [TestMethod]
    public async Task BrowserRecoveryDraftSurvivesServiceRecreationAndRemainsOwnerIsolated()
    {
        var js = new StorageJs();
        var repo = new TestRepository();
        var backing = new DeckStoreLocalBackingStore(new DeckStore(js), js);
        await backing.SaveDecksAsync([new Deck { Name = "Guest" }]);
        var first = new PrivateDeckSyncService(repo, backing, 0);
        await first.SignInAsync(Alice);
        repo.CreateHook = async (owner, deck, key, ct) =>
        {
            await repo.Inner.CreateAsync(owner, deck, key, ct);
            throw new HttpRequestException("response lost");
        };
        Assert.AreEqual(DeckWriteStatus.Offline, (await first.CreateCloudDeckAsync(new Deck { Name = "Recover" })).Status);
        var key = first.RecoveryDrafts.Single().Key;
        var second = new PrivateDeckSyncService(repo, new DeckStoreLocalBackingStore(new DeckStore(js), js), 0);
        await second.SignInAsync(Bob);
        Assert.AreEqual(0, second.RecoveryDrafts.Count);
        await second.SignInAsync(Alice);
        Assert.AreEqual(key, second.RecoveryDrafts.Single().Key);
        repo.CreateHook = null;
        Assert.IsTrue((await second.RetryRecoveryDraftAsync(key)).IdempotentReplay);
        var third = new PrivateDeckSyncService(repo, new DeckStoreLocalBackingStore(new DeckStore(js), js));
        await third.SignInAsync(Alice);
        Assert.AreEqual(0, third.RecoveryDrafts.Count);
        Assert.AreEqual("Guest", (await backing.LoadDecksAsync()).Single().Name);
        Assert.AreEqual(1, (await repo.Inner.ListAsync(Alice)).TotalCount);
    }

    [TestMethod]
    public async Task FailedRecoveryStoragePreventsCloudWrite()
    {
        var js = new StorageJs { FailWrites = true };
        var repo = new TestRepository();
        var service = new PrivateDeckSyncService(repo, new DeckStoreLocalBackingStore(new DeckStore(js), js));
        await service.SignInAsync(Alice);
        var result = await service.CreateCloudDeckAsync(new Deck { Name = "Protected" });
        Assert.AreEqual(DeckWriteStatus.InvalidInput, result.Status);
        Assert.AreEqual(0, repo.Keys.Count);
        Assert.AreEqual("Protected", service.RecoveryDrafts.Single().Deck.Name);
    }

    [TestMethod]
    public async Task PersistedDraftExpiresAcrossReloadAndCorruptionBlocksWrites()
    {
        var clock = new TestClock { Now = DateTimeOffset.UtcNow };
        var js = new StorageJs();
        var repo = new TestRepository();
        var first = new PrivateDeckSyncService(repo, new DeckStoreLocalBackingStore(new DeckStore(js), js), 0, clock);
        await first.SignInAsync(Alice);
        repo.CreateHook = (owner, deck, key, ct) => throw new HttpRequestException("offline");
        await first.CreateCloudDeckAsync(new Deck { Name = "Draft" });
        var draft = first.RecoveryDrafts.Single();
        clock.Now = draft.CreatedUtc.AddHours(24);
        var second = new PrivateDeckSyncService(repo, new DeckStoreLocalBackingStore(new DeckStore(js), js), 0, clock);
        await second.SignInAsync(Alice);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await second.RetryRecoveryDraftAsync(draft.Key)).Status);
        Assert.AreEqual(1, repo.Keys.Count);

        var key = js.Keys.Single(k => k.StartsWith("spellbook.private-draft.", StringComparison.Ordinal));
        js.Replace(key, "not json");
        var third = new PrivateDeckSyncService(repo, new DeckStoreLocalBackingStore(new DeckStore(js), js));
        await Assert.ThrowsExactlyAsync<System.Text.Json.JsonException>(async () => await third.SignInAsync(Alice));
        Assert.AreEqual(StorageSyncState.ErrorPreservingLocal, third.State);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await third.CreateCloudDeckAsync(new Deck { Name = "Must not upload" })).Status);
        Assert.AreEqual(1, repo.Keys.Count);
    }

    [TestMethod]
    public async Task ConflictsCannotCrossOwnersOrBeTamperedWith()
    {
        var repo = new TestRepository();
        var service = new PrivateDeckSyncService(repo, new LocalStore());
        await service.SignInAsync(Alice);
        var created = (await service.CreateCloudDeckAsync(new Deck { Name = "initial" })).Envelope!;
        await repo.Inner.UpdateAsync(Alice, created.DeckId, 1, new Deck { Name = "server" });
        var conflict = (await service.SaveCloudDeckAsync(created.DeckId, 1, new Deck { Name = "local" })).ConflictDetails!;
        conflict.ServerVersion.Deck.Name = "tampered";
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await service.ResolveConflictAsync(conflict, ConflictResolutionChoice.KeepServer)).Status);
        var clean = service.PendingConflicts.Single();
        await service.SignInAsync(Bob);
        Assert.AreEqual(DeckWriteStatus.Unauthorized, (await service.ResolveConflictAsync(clean, ConflictResolutionChoice.KeepServer)).Status);
        Assert.AreEqual(0, service.CachedCloudDecks.Count);
    }

    [TestMethod]
    public async Task ConflictCopyKeysDistinguishDifferentLocalAttempts()
    {
        var repo = new TestRepository();
        var service = new PrivateDeckSyncService(repo, new LocalStore());
        await service.SignInAsync(Alice);
        var id = (await service.CreateCloudDeckAsync(new Deck { Name = "initial" })).Envelope!.DeckId;
        await repo.Inner.UpdateAsync(Alice, id, 1, new Deck { Name = "server" });
        var first = (await service.SaveCloudDeckAsync(id, 1, new Deck { Name = "local one" })).ConflictDetails!;
        Assert.IsTrue((await service.ResolveConflictAsync(first, ConflictResolutionChoice.SaveLocalAsCopy)).Succeeded);
        var firstKey = repo.Keys.Last().Key;
        var second = (await service.SaveCloudDeckAsync(id, 1, new Deck { Name = "local two" })).ConflictDetails!;
        var copy = await service.ResolveConflictAsync(second, ConflictResolutionChoice.SaveLocalAsCopy);
        Assert.IsTrue(copy.Succeeded);
        Assert.AreEqual("local two (Local copy)", copy.Envelope!.Deck.Name);
        Assert.AreNotEqual(firstKey, repo.Keys.Last().Key);
    }

    [TestMethod]
    public async Task MigrationKeysAreStablePerPreviewUniquePerItemAndPayloadSpecific()
    {
        var sameId = Guid.NewGuid();
        var local = new LocalStore { Decks = [new Deck { Id = sameId, Name = "One" }, new Deck { Id = sameId, Name = "Two" }] };
        var repo = new TestRepository();
        var service = new PrivateDeckSyncService(repo, local);
        await service.SignInAsync(Alice);
        var preview = await service.PreviewMigrationAsync();
        Assert.IsTrue((await service.ExecuteMigrationAsync(preview, [], true)).Succeeded);
        var keys = repo.Keys.Select(x => x.Key).ToArray();
        Assert.AreNotEqual(keys[0], keys[1]);
        Assert.IsTrue((await service.ExecuteMigrationAsync(preview, [], true)).Succeeded);
        Assert.AreEqual(keys[0], repo.Keys[2].Key);
        Assert.AreEqual(keys[1], repo.Keys[3].Key);
        preview.Items[0].LocalDeck.Name = "Changed";
        Assert.IsTrue((await service.ExecuteMigrationAsync(preview, [], true)).Succeeded);
        Assert.AreNotEqual(keys[0], repo.Keys[4].Key);
        await service.SignInAsync(Bob);
        Assert.IsFalse((await service.ExecuteMigrationAsync(preview, [], true)).Succeeded);
    }

    [TestMethod]
    public async Task MigrationCopyNameChangesItsIdempotencyKey()
    {
        var repo = new TestRepository();
        var local = new LocalStore { Decks = [new Deck { Name = "Local" }] };
        var service = new PrivateDeckSyncService(repo, local);
        await service.SignInAsync(Alice);
        var preview = await service.PreviewMigrationAsync();
        var id = preview.Items[0].LocalDeck.Id;
        Assert.IsTrue((await service.ExecuteMigrationAsync(preview, [new(id, MigrationAction.KeepBothAsCopy, "First")], true)).Succeeded);
        Assert.IsTrue((await service.ExecuteMigrationAsync(preview, [new(id, MigrationAction.KeepBothAsCopy, "Second")], true)).Succeeded);
        Assert.AreNotEqual(repo.Keys[0].Key, repo.Keys[1].Key);
        Assert.AreEqual(2, (await repo.Inner.ListAsync(Alice)).TotalCount);
    }

    [TestMethod]
    public async Task MigrationPreviewCannotSurviveSameOwnerSessionChangeOrMoveBetweenServices()
    {
        var repo = new TestRepository();
        var local = new LocalStore { Decks = [new Deck { Name = "Local" }] };
        var service = new PrivateDeckSyncService(repo, local);
        await service.SignInAsync(Alice);
        var preview = await service.PreviewMigrationAsync();
        var other = new PrivateDeckSyncService(repo, local);
        await other.SignInAsync(Alice);
        Assert.IsFalse((await other.ExecuteMigrationAsync(preview, [], true)).Succeeded);
        service.SignOut();
        await service.SignInAsync(Alice);
        var result = await service.ExecuteMigrationAsync(preview, [], true);
        Assert.IsFalse(result.Succeeded);
        Assert.IsFalse(result.RecoveryExportCompleted);
        Assert.IsNull(local.Export);
        Assert.AreEqual(0, repo.Keys.Count);
    }

    [TestMethod]
    public async Task MigrationAbortsOversizedBackupAndAccountExportIsRestorable()
    {
        var local = new LocalStore();
        var repo = new TestRepository();
        var service = new PrivateDeckSyncService(repo, local);
        await service.SignInAsync(Alice);
        local.Decks = Enumerable.Range(0, 100).Select(i => new Deck
        {
            Name = $"Deck {i}",
            Cards = Enumerable.Range(0, 200).Select(j => new DeckCard { Name = $"{j:D3}{new string('x', 150)}" }).ToList()
        }).ToList();
        var preview = await service.PreviewMigrationAsync();
        var result = await service.ExecuteMigrationAsync(preview, [], true);
        Assert.IsFalse(result.Succeeded);
        Assert.IsFalse(result.RecoveryExportCompleted);
        Assert.AreEqual(0, repo.Keys.Count);
        Assert.IsNull(local.Export);
        Assert.AreEqual(100, local.Decks.Count);

        await service.CreateCloudDeckAsync(new Deck { Name = "Exported" });
        var export = await service.ExportAccountDataAsync();
        Assert.AreEqual(1, export.Decks.Count);
        Assert.IsTrue(Encoding.UTF8.GetByteCount(local.Export!) <= 2_000_000);
        Assert.AreEqual(Alice.OwnerId, export.OwnerId);
        Assert.AreEqual("Exported", new DeckStore(null!).ParseImport(local.Export!).Single().Name);
    }

    [TestMethod]
    public async Task AccountExportRejectsOversizedUtf8BackupWithoutDownloadingOrDeletingData()
    {
        var repo = new TestRepository();
        for (var i = 0; i < 80; i++)
        {
            var result = await repo.Inner.CreateAsync(Alice, new Deck
            {
                Name = $"Deck {i}",
                Cards = Enumerable.Range(0, 200).Select(j => new DeckCard { Name = $"{j:D3}{new string('x', 150)}" }).ToList()
            });
            Assert.IsTrue(result.Succeeded);
        }
        var local = new LocalStore();
        var service = new PrivateDeckSyncService(repo, local);
        await service.SignInAsync(Alice);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await service.ExportAccountDataAsync());
        Assert.IsNull(local.Export);
        Assert.AreEqual(80, (await repo.Inner.ListAsync(Alice, new DeckPageRequest(Limit: 100))).TotalCount);
        Assert.AreEqual(80, service.CachedCloudDecks.Count);
    }

    [TestMethod]
    public async Task CloudReadsNormalizeAndRejectForeignOrInvalidEnvelopes()
    {
        var repo = new TestRepository();
        var service = new PrivateDeckSyncService(repo, new LocalStore());
        await service.SignInAsync(Alice);
        var envelope = (await repo.Inner.CreateAsync(Alice, new Deck { Name = "valid" })).Envelope!;
        envelope.Deck.Id = Guid.NewGuid();
        repo.ListHook = (owner, request, ct) => Task.FromResult(new DeckPageResult([envelope], 1, 0, 50, false));
        Assert.AreEqual(envelope.DeckId, (await service.RefreshFromCloudAsync()).Single().Deck.Id);
        envelope.OwnerId = Bob.OwnerId;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await service.RefreshFromCloudAsync());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await service.PreviewMigrationAsync());
        envelope.OwnerId = Alice.OwnerId;
        envelope.SchemaVersion = 0;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await service.RefreshFromCloudAsync());
    }

    [TestMethod]
    public async Task CursorPaginationDoesNotSkipRemainingDecksWhenEarlierDeckIsDeleted()
    {
        var repo = new TestRepository();
        for (var i = 0; i < 60; i++)
            await repo.Inner.CreateAsync(Alice, new Deck { Name = $"Deck {i}" });
        var expected = (await repo.Inner.ListAsync(Alice, new DeckPageRequest(Limit: 100))).Items.Select(e => e.DeckId).ToHashSet();
        var requests = new List<DeckPageRequest>();
        repo.ListHook = async (owner, request, ct) =>
        {
            requests.Add(request!);
            var result = await repo.Inner.ListAsync(owner, request, ct);
            if (requests.Count == 1)
            {
                var removed = result.Items[0];
                await repo.Inner.DeleteAsync(owner, removed.DeckId, removed.Revision, ct);
                await repo.Inner.CreateAsync(owner, new Deck { Name = "Inserted" }, cancellationToken: ct);
            }
            return result;
        };
        var service = new PrivateDeckSyncService(repo, new LocalStore());
        var loaded = await service.SignInAsync(Alice);
        Assert.IsTrue(expected.IsSubsetOf(loaded.Select(e => e.DeckId).ToHashSet()));
        Assert.AreEqual(loaded.Count, loaded.Select(e => e.DeckId).Distinct().Count());
        Assert.AreEqual(0, requests[1].Offset);
        Assert.IsNotNull(requests[1].AfterDeckId);
    }

    [TestMethod]
    public async Task CursorPaginationRejectsRepeatedOrEmptyProgressPages()
    {
        var repo = new TestRepository();
        var envelope = (await repo.Inner.CreateAsync(Alice, new Deck { Name = "Deck" })).Envelope!;
        repo.ListHook = (owner, request, ct) =>
            Task.FromResult(new DeckPageResult([envelope], 2, 0, 50, true));
        var service = new PrivateDeckSyncService(repo, new LocalStore());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await service.SignInAsync(Alice));
        repo.ListHook = (owner, request, ct) =>
            Task.FromResult(new DeckPageResult([], 1, 0, 50, true));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await service.RefreshFromCloudAsync());
    }

    [TestMethod]
    public async Task AccountSwitchStopsStalePaginationBeforeNextPage()
    {
        var repo = new TestRepository();
        for (var i = 0; i < 51; i++)
            await repo.Inner.CreateAsync(Alice, new Deck { Name = $"Deck {i}" });
        var service = new PrivateDeckSyncService(repo, new LocalStore());
        await service.SignInAsync(Alice);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        repo.ListHook = async (owner, request, ct) =>
        {
            calls++;
            var result = await repo.Inner.ListAsync(owner, request, ct);
            started.SetResult();
            await gate.Task;
            return result;
        };
        var refresh = service.RefreshFromCloudAsync();
        await started.Task;
        service.SignOut();
        gate.SetResult();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await refresh);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task AccountSwitchDuringMigrationBackupPreventsCloudWrites()
    {
        var repo = new TestRepository();
        var local = new LocalStore { Decks = [new Deck { Name = "Local" }] };
        var service = new PrivateDeckSyncService(repo, local);
        await service.SignInAsync(Alice);
        var preview = await service.PreviewMigrationAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        local.ExportHook = async () => { started.SetResult(); await gate.Task; };
        var migration = service.ExecuteMigrationAsync(preview, [], true);
        await started.Task;
        await service.SignInAsync(Bob);
        gate.SetResult();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await migration);
        Assert.AreEqual(0, repo.Keys.Count);
    }

    [TestMethod]
    public async Task MigrationBackupHandlesLocalStorageFailureAndPropagatesUnexpectedExceptions()
    {
        var repo = new TestRepository();
        var local = new LocalStore { Decks = [new Deck { Name = "Local" }] };
        var service = new PrivateDeckSyncService(repo, local);
        await service.SignInAsync(Alice);
        var preview = await service.PreviewMigrationAsync();

        local.ExportHook = () => throw new JSException("Download blocked");
        var blocked = await service.ExecuteMigrationAsync(preview, [], true);
        Assert.IsFalse(blocked.Succeeded);
        Assert.IsFalse(blocked.RecoveryExportCompleted);
        Assert.IsTrue(blocked.LocalDataPreserved);
        Assert.AreEqual(StorageSyncState.ErrorPreservingLocal, service.State);
        Assert.AreEqual(0, repo.Keys.Count);

        local.ExportHook = () => throw new InvalidOperationException("Unexpected failure");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await service.ExecuteMigrationAsync(preview, [], true));
        Assert.AreEqual(0, repo.Keys.Count);
    }

    private sealed class LocalStore : ILocalDeckBackingStore, IRecoveryDraftBackingStore
    {
        public List<Deck> Decks { get; set; } = [];
        public string? Export { get; private set; }
        public Func<Task>? ExportHook { get; set; }
        private readonly Dictionary<(string Owner, string Key), PrivateDeckSyncService.RecoveryDraft> _drafts = [];
        public Task<IReadOnlyList<PrivateDeckSyncService.RecoveryDraft>> LoadRecoveryDraftsAsync(string ownerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PrivateDeckSyncService.RecoveryDraft>>(_drafts.Where(x => x.Key.Owner == ownerId).Select(x => x.Value).ToList());
        public Task SaveRecoveryDraftAsync(string ownerId, PrivateDeckSyncService.RecoveryDraft draft, CancellationToken cancellationToken = default)
        {
            _drafts[(ownerId, draft.Key)] = draft;
            return Task.CompletedTask;
        }
        public Task DeleteRecoveryDraftAsync(string ownerId, PrivateDeckSyncService.RecoveryDraft draft, CancellationToken cancellationToken = default)
        {
            _drafts.Remove((ownerId, draft.Key));
            return Task.CompletedTask;
        }
        public Task<List<Deck>> LoadDecksAsync(CancellationToken cancellationToken = default) => Task.FromResult(Decks.Select(DeckValidation.CloneDeck).ToList());
        public Task SaveDecksAsync(List<Deck> decks, CancellationToken cancellationToken = default) { Decks = decks; return Task.CompletedTask; }
        public async Task ExportRecoveryBackupAsync(string? ownerHandle, string jsonPayload, CancellationToken cancellationToken = default)
        {
            if (ExportHook is not null) await ExportHook();
            Export = jsonPayload;
        }

    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class StorageJs : IJSRuntime
    {
        private readonly Dictionary<string, string> _storage = new(StringComparer.Ordinal);
        public bool FailWrites { get; set; }
        public IEnumerable<string> Keys => _storage.Keys;
        public void Replace(string key, string value) => _storage[key] = value;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = (string)args![0]!;
            object? result = null;
            switch (identifier)
            {
                case "spellbookStorage.get": _storage.TryGetValue(key, out var value); result = value; break;
                case "spellbookStorage.set":
                    if (FailWrites) throw new JSException("Quota exceeded");
                    _storage[key] = (string)args[1]!;
                    break;
                case "spellbookStorage.remove": _storage.Remove(key); break;
                case "spellbookStorage.keys": result = _storage.Keys.Where(k => k.StartsWith(key, StringComparison.Ordinal)).ToArray(); break;
            }
            return ValueTask.FromResult((TValue)result!);
        }
    }

    private sealed class TestRepository : IPrivateDeckRepository
    {
        public InMemoryPrivateDeckRepository Inner { get; } = new();
        public List<(string? Owner, string? Key)> Keys { get; } = [];
        public Func<VerifiedOwnerContext?, DeckPageRequest?, CancellationToken, Task<DeckPageResult>>? ListHook { get; set; }
        public Func<VerifiedOwnerContext?, Deck, string?, CancellationToken, Task<DeckWriteResult>>? CreateHook { get; set; }
        public Task<DeckPageResult> ListAsync(VerifiedOwnerContext? owner, DeckPageRequest? page = null, CancellationToken cancellationToken = default) =>
            ListHook?.Invoke(owner, page, cancellationToken) ?? Inner.ListAsync(owner, page, cancellationToken);
        public Task<StoredDeckEnvelope?> GetAsync(VerifiedOwnerContext? owner, Guid deckId, CancellationToken cancellationToken = default) => Inner.GetAsync(owner, deckId, cancellationToken);
        public Task<DeckWriteResult> CreateAsync(VerifiedOwnerContext? owner, Deck deck, string? idempotencyKey = null, CancellationToken cancellationToken = default)
        {
            Keys.Add((owner?.OwnerId, idempotencyKey));
            return CreateHook?.Invoke(owner, deck, idempotencyKey, cancellationToken) ?? Inner.CreateAsync(owner, deck, idempotencyKey, cancellationToken);
        }
        public Task<DeckWriteResult> UpdateAsync(VerifiedOwnerContext? owner, Guid deckId, long expectedRevision, Deck deck, string? idempotencyKey = null, CancellationToken cancellationToken = default) => Inner.UpdateAsync(owner, deckId, expectedRevision, deck, idempotencyKey, cancellationToken);
        public Task<DeckDeleteResult> DeleteAsync(VerifiedOwnerContext? owner, Guid deckId, long expectedRevision, CancellationToken cancellationToken = default) => Inner.DeleteAsync(owner, deckId, expectedRevision, cancellationToken);
        public Task<UserAccountExport> ExportAllAsync(VerifiedOwnerContext? owner, CancellationToken cancellationToken = default) => Inner.ExportAllAsync(owner, cancellationToken);
        public Task<AccountDeletionResult> DeleteAllForOwnerAsync(VerifiedOwnerContext? owner, bool confirmed, CancellationToken cancellationToken = default) => Inner.DeleteAllForOwnerAsync(owner, confirmed, cancellationToken);
    }
}
