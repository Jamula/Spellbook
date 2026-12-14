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
        Assert.AreEqual(0, preview.Items[0].ItemIndex);
        Assert.AreEqual(1, preview.Items[1].ItemIndex);
        Assert.IsTrue((await service.ExecuteMigrationAsync(preview, [], true)).Succeeded);
        var keys = repo.Keys.Select(x => x.Key).ToArray();
        Assert.AreNotEqual(keys[0], keys[1]);
        Assert.IsTrue((await service.ExecuteMigrationAsync(preview, [], true)).Succeeded);
        Assert.AreEqual(keys[0], repo.Keys[2].Key);
        Assert.AreEqual(keys[1], repo.Keys[3].Key);

        // Mutating the reviewed preview object after review is rejected rather than uploading unreviewed data
        preview.Items[0].LocalDeck.Name = "Changed";
        var mutatedResult = await service.ExecuteMigrationAsync(preview, [], true);
        Assert.IsFalse(mutatedResult.Succeeded);
        Assert.AreEqual(4, repo.Keys.Count);

        // Creating a fresh preview after changing the local deck produces a new payload-specific key
        local.Decks[0].Name = "Changed";
        var freshPreview = await service.PreviewMigrationAsync();
        Assert.IsTrue((await service.ExecuteMigrationAsync(freshPreview, [], true)).Succeeded);
        Assert.AreNotEqual(keys[0], repo.Keys[4].Key);

        await service.SignInAsync(Bob);
        Assert.IsFalse((await service.ExecuteMigrationAsync(freshPreview, [], true)).Succeeded);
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
    public async Task LargeAccountExportDownloadsBoundedRestorableChunks()
    {
        var longOwner = VerifiedOwnerContext.Create("alice-long", new string('a', 70));
        var repo = new TestRepository();
        var local = new LocalStore();
        var service = new PrivateDeckSyncService(repo, local);
        await service.SignInAsync(longOwner);

        // Empty account exports as a single restorable [] backup with the base handle.
        var emptyExport = await service.ExportAccountDataAsync();
        Assert.AreEqual(0, emptyExport.Decks.Count);
        Assert.AreEqual(1, local.Exports.Count);
        Assert.AreEqual(longOwner.DisplayHandle, local.Exports[0].Handle);
        Assert.AreEqual("[]", local.Exports[0].Payload);
        Assert.AreEqual(0, new DeckStore(null!).ParseImport(local.Exports[0].Payload).Count);
        local.Exports.Clear();

        for (var i = 0; i < 80; i++)
        {
            var result = await repo.Inner.CreateAsync(longOwner, new Deck
            {
                Name = $"Deck {i}",
                Cards = Enumerable.Range(0, 200).Select(j => new DeckCard { Name = $"{j:D3}{new string('x', 150)}" }).ToList()
            });
            Assert.IsTrue(result.Succeeded);
        }

        var incrementalCounts = new List<int>();
        local.ExportHook = () =>
        {
            incrementalCounts.Add(local.Exports.Count);
            return Task.CompletedTask;
        };

        var export = await service.ExportAccountDataAsync();
        Assert.AreEqual(80, export.Decks.Count);
        Assert.IsTrue(local.Exports.Count >= 2);
        CollectionAssert.AreEqual(Enumerable.Range(0, local.Exports.Count).ToList(), incrementalCounts);

        var restoredNames = new HashSet<string>(StringComparer.Ordinal);
        var fileNames = new HashSet<string>(StringComparer.Ordinal);
        var exportDate = new DateTime(2026, 12, 5);
        for (var i = 0; i < local.Exports.Count; i++)
        {
            var (handle, payload) = local.Exports[i];
            StringAssert.StartsWith(handle!, $"part-{i + 1}-");
            var fileName = DeckBackupFileName.Create(handle, "1.0.0", exportDate);
            Assert.IsTrue(fileNames.Add(fileName), $"Duplicate filename generated for part {i + 1}: {fileName}");
            Assert.IsTrue(Encoding.UTF8.GetByteCount(payload) <= 2_000_000);
            foreach (var deck in new DeckStore(null!).ParseImport(payload))
                restoredNames.Add(deck.Name);
        }
        Assert.AreEqual(80, restoredNames.Count);
        Assert.AreEqual(80, (await repo.Inner.ListAsync(longOwner, new DeckPageRequest(Limit: 100))).TotalCount);

        // Exporting > 500 decks also splits incrementally at the 500-deck restore limit.
        local.Exports.Clear();
        local.ExportHook = null;
        var manyDecks = Enumerable.Range(0, 501).Select(i => new StoredDeckEnvelope
        {
            SchemaVersion = PrivateStorageLimits.CurrentSchemaVersion,
            DeckId = Guid.NewGuid(),
            OwnerId = longOwner.OwnerId,
            Revision = 1,
            CreatedUtc = DateTimeOffset.UtcNow,
            UpdatedUtc = DateTimeOffset.UtcNow,
            Deck = new Deck { Name = $"Tiny {i}" }
        }).ToList();
        repo.ExportAllHook = (o, ct) => Task.FromResult(new UserAccountExport(
            PrivateStorageLimits.CurrentSchemaVersion, DateTimeOffset.UtcNow, longOwner.OwnerId, manyDecks));
        await service.ExportAccountDataAsync();
        Assert.AreEqual(2, local.Exports.Count);
        Assert.AreEqual(500, new DeckStore(null!).ParseImport(local.Exports[0].Payload).Count);
        Assert.AreEqual(1, new DeckStore(null!).ParseImport(local.Exports[1].Payload).Count);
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

    [TestMethod]
    public async Task RepositoryValidatesFinalStoredCloneFingerprintsReceiptsAndRetainsAccountDeletionTombstones()
    {
        var clock = new TestClock { Now = DateTimeOffset.Parse("2026-12-05T00:00:00Z") };
        var repo = new InMemoryPrivateDeckRepository(clock);

        // Build a deck that sits right at the 256 KiB limit with a short timestamp
        var deck = new Deck
        {
            Name = "Limit",
            Format = "Modern",
            UpdatedUtc = clock.Now,
            Cards = Enumerable.Range(0, 1000).Select(i => new DeckCard
            {
                Name = $"{i:D4}-{new string('a', 100)}",
                Section = new string('s', 75),
                Quantity = 1
            }).ToList()
        };
        var remaining = PrivateStorageLimits.MaxDeckPayloadBytes - DeckValidation.GetPersistedPayloadByteCount(deck);
        Assert.IsTrue(remaining > 0);
        foreach (var card in deck.Cards)
        {
            var add = Math.Min(remaining, 200 - card.Name.Length);
            card.Name += new string('x', add);
            remaining -= add;
        }
        Assert.AreEqual(0, remaining);

        var created = await repo.CreateAsync(Alice, deck, "near-limit-create");
        Assert.IsTrue(created.Succeeded);

        // Advance to a fractional-second timestamp (+8 bytes) -> UpdateAsync and CreateAsync must reject before committing
        clock.Now = DateTimeOffset.Parse("2026-12-05T00:00:00.1234567+00:00");
        var oversizedUpdate = await repo.UpdateAsync(Alice, created.Envelope!.DeckId, 1, deck);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, oversizedUpdate.Status);
        Assert.AreEqual(1L, (await repo.GetAsync(Alice, created.Envelope.DeckId))!.Revision);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await repo.CreateAsync(Bob, deck)).Status);

        // Idempotency receipt checks request payload and expectedRevision fingerprint
        var baseDeck = new Deck { Name = "Fingerprinted", Format = "Modern" };
        var fpCreated = await repo.CreateAsync(Alice, baseDeck, "fp-create");
        Assert.IsTrue(fpCreated.Succeeded);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await repo.CreateAsync(Alice, new Deck { Name = "Other", Format = "Modern" }, "fp-create")).Status);

        var fpUpdated = await repo.UpdateAsync(Alice, fpCreated.Envelope!.DeckId, 1, new Deck { Name = "Rev2", Format = "Modern" }, "fp-update");
        Assert.IsTrue(fpUpdated.Succeeded);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await repo.UpdateAsync(Alice, fpCreated.Envelope.DeckId, 1, new Deck { Name = "Different", Format = "Modern" }, "fp-update")).Status);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await repo.UpdateAsync(Alice, fpCreated.Envelope.DeckId, 2, new Deck { Name = "Rev2", Format = "Modern" }, "fp-update")).Status);

        // Account deletion retains non-payload tombstones so delayed create retries cannot recreate deleted data
        var deleted = await repo.DeleteAllForOwnerAsync(Alice, confirmed: true);
        Assert.IsTrue(deleted.Succeeded);
        var delayedCreate = await repo.CreateAsync(Alice, baseDeck, "fp-create");
        Assert.AreEqual(DeckWriteStatus.NotFound, delayedCreate.Status);
        Assert.AreEqual(0, (await repo.ListAsync(Alice)).TotalCount);
    }

    [TestMethod]
    public async Task FailedRecoveryLoadResetsReadinessAndInvalidSaveArgsDoNotPersistDraft()
    {
        var js = new StorageJs();
        var repo = new TestRepository();
        var backing = new DeckStoreLocalBackingStore(new DeckStore(js), js);
        var service = new PrivateDeckSyncService(repo, backing);

        // Sign in as Alice cleanly (_recoveryReady becomes true)
        await service.SignInAsync(Alice);
        Assert.IsTrue((await service.CreateCloudDeckAsync(new Deck { Name = "Alice Deck" })).Succeeded);

        // Invalid deckId or expectedRevision fails BEFORE persisting any recovery draft
        Assert.AreEqual(DeckWriteStatus.NotFound, (await service.SaveCloudDeckAsync(Guid.Empty, 1, new Deck { Name = "Bad Id" })).Status);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await service.SaveCloudDeckAsync(Guid.NewGuid(), 0, new Deck { Name = "Bad Rev" })).Status);
        Assert.AreEqual(0, service.RecoveryDrafts.Count);
        Assert.IsFalse(js.Keys.Any(k => k.StartsWith("spellbook.private-draft.", StringComparison.Ordinal)));

        // Corrupt Bob's recovery draft storage and sign in as Bob: _recoveryReady MUST reset to false
        var badDraft = new PrivateDeckSyncService.RecoveryDraft("bob-key", null, null, new Deck { Name = "Bob" }, DateTimeOffset.UtcNow);
        await backing.SaveRecoveryDraftAsync(Bob.OwnerId, badDraft);
        var bobKey = js.Keys.Single(k => k.StartsWith("spellbook.private-draft.", StringComparison.Ordinal));
        js.Replace(bobKey, "{corrupt");

        await Assert.ThrowsExactlyAsync<System.Text.Json.JsonException>(async () => await service.SignInAsync(Bob));
        var blockedSave = await service.CreateCloudDeckAsync(new Deck { Name = "Must Fail Closed" });
        Assert.AreEqual(DeckWriteStatus.InvalidInput, blockedSave.Status);
        Assert.AreEqual(1, repo.Keys.Count); // only Alice's earlier save hit repo
    }

    [TestMethod]
    public async Task DuplicateLocalIdsDecideIndependentlyDriftRequiresNewPreviewAndSameNameMatchesIdentical()
    {
        var repo = new TestRepository();
        // Cloud has two same-name decks: first differs, second matches local content
        await repo.Inner.CreateAsync(Alice, new Deck { Name = "Burn", Format = "Modern", Cards = [new DeckCard { Name = "Shock", Quantity = 4, Section = "Main" }] });
        var identicalCloud = (await repo.Inner.CreateAsync(Alice, new Deck { Name = "Burn", Format = "Modern", Cards = [new DeckCard { Name = "Lightning Bolt", Quantity = 4, Section = "Main" }] })).Envelope!;

        var sharedId = Guid.NewGuid();
        var local = new LocalStore
        {
            Decks =
            [
                new Deck { Id = sharedId, Name = "Dup One", Format = "Modern" },
                new Deck { Id = sharedId, Name = "Dup Two", Format = "Modern" },
                new Deck { Name = "Burn", Format = "Modern", Cards = [new DeckCard { Name = "Lightning Bolt", Quantity = 4, Section = "Main" }] }
            ]
        };
        var service = new PrivateDeckSyncService(repo, local);
        await service.SignInAsync(Alice);

        var preview = await service.PreviewMigrationAsync();
        // Third item ("Burn") must skip as identical rather than classifying as name collision
        Assert.AreEqual(MigrationAction.SkipIdentical, preview.Items[2].RecommendedAction);
        Assert.AreEqual(identicalCloud.DeckId, preview.Items[2].MatchingCloudByName!.DeckId);

        // Ambiguous decision without ItemIndex for duplicate LocalDeckId is rejected cleanly
        var ambiguous = await service.ExecuteMigrationAsync(preview, [new(sharedId, MigrationAction.UploadNew)], true);
        Assert.IsFalse(ambiguous.Succeeded);
        // Invalid decision variants (unknown action, out-of-range index, duplicate index) rejected cleanly
        Assert.IsFalse((await service.ExecuteMigrationAsync(preview, [new(sharedId, (MigrationAction)999, ItemIndex: 0)], true)).Succeeded);
        Assert.IsFalse((await service.ExecuteMigrationAsync(preview, [new(sharedId, MigrationAction.UploadNew, ItemIndex: 99)], true)).Succeeded);
        Assert.IsFalse((await service.ExecuteMigrationAsync(preview, [new(sharedId, MigrationAction.UploadNew, ItemIndex: 0), new(sharedId, MigrationAction.KeepCloud, ItemIndex: 0)], true)).Succeeded);

        // Local drift before execution rejects preview
        local.Decks.Add(new Deck { Name = "Added Later" });
        var localDrifted = await service.ExecuteMigrationAsync(preview, [], true);
        Assert.IsFalse(localDrifted.Succeeded);
        local.Decks.RemoveAt(local.Decks.Count - 1);

        // Cloud drift before execution rejects preview
        var extraCloud = (await repo.Inner.CreateAsync(Alice, new Deck { Name = "Cloud Drift" })).Envelope!;
        var cloudDrifted = await service.ExecuteMigrationAsync(preview, [], true);
        Assert.IsFalse(cloudDrifted.Succeeded);
        await repo.Inner.DeleteAsync(Alice, extraCloud.DeckId, extraCloud.Revision);

        // Independent decisions using ItemIndex for duplicate LocalDeckId succeed
        var result = await service.ExecuteMigrationAsync(
            preview,
            [
                new(sharedId, MigrationAction.UploadNew, ItemIndex: 0),
                new(sharedId, MigrationAction.KeepBothAsCopy, "Dup Two Custom", ItemIndex: 1)
            ],
            true);
        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual(1, result.UploadedCount);
        Assert.AreEqual(1, result.CopiedCount);
        Assert.AreEqual(1, result.SkippedCount);
    }

    [TestMethod]
    public async Task AccountDeletionDrainsInFlightMutationsRetiresDraftsInvalidatesPreviewsAndKeepsSessionUsable()
    {
        var repo = new TestRepository();
        var local = new LocalStore { Decks = [new Deck { Name = "Guest Deck" }] };
        var service = new PrivateDeckSyncService(repo, local, maxTransientRetries: 0);
        await service.SignInAsync(Alice);
        var preDeletePreview = await service.PreviewMigrationAsync();

        // Seed a persisted recovery draft from an earlier failed write
        repo.CreateHook = (o, d, k, ct) => throw new HttpRequestException("offline");
        Assert.AreEqual(DeckWriteStatus.Offline, (await service.CreateCloudDeckAsync(new Deck { Name = "Offline Draft" })).Status);
        Assert.AreEqual(1, service.RecoveryDrafts.Count);

        // Start an in-flight write that waits until cancelled or released
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancellation = false;
        repo.CreateHook = async (o, d, k, ct) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            catch (OperationCanceledException)
            {
                observedCancellation = true;
                throw;
            }
            return await repo.Inner.CreateAsync(o, d, k, ct);
        };
        var inFlight = service.CreateCloudDeckAsync(new Deck { Name = "In Flight" });
        await started.Task;

        // Account deletion cancels & drains in-flight write, deletes server data, retires durable drafts, and leaves session usable
        var deleted = await service.DeleteAccountDataAsync(userConfirmed: true);
        Assert.IsTrue(deleted.Succeeded);
        Assert.IsTrue(observedCancellation);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await inFlight);
        Assert.AreEqual(0, service.RecoveryDrafts.Count);
        Assert.AreEqual(StorageSyncState.SignedInSynced, service.State);
        Assert.AreEqual("Guest Deck", local.Decks.Single().Name);

        // Pre-deletion migration preview is invalidated
        Assert.IsFalse((await service.ExecuteMigrationAsync(preDeletePreview, [], true)).Succeeded);

        // Signed-in session remains usable for new saves after deletion
        repo.CreateHook = null;
        var postDeleteSave = await service.CreateCloudDeckAsync(new Deck { Name = "Fresh After Delete" });
        Assert.IsTrue(postDeleteSave.Succeeded);
        Assert.AreEqual(1, (await repo.Inner.ListAsync(Alice)).TotalCount);

        // If durable draft removal fails during deletion, session transitions to ErrorPreservingLocal and disables saves
        repo.CreateHook = (o, d, k, ct) => throw new HttpRequestException("offline");
        await service.CreateCloudDeckAsync(new Deck { Name = "Stuck Draft" });
        local.FailDraftDelete = true;
        var delWithDraftFailure = await service.DeleteAccountDataAsync(userConfirmed: true);
        Assert.IsTrue(delWithDraftFailure.Succeeded);
        Assert.AreEqual(StorageSyncState.ErrorPreservingLocal, service.State);
        repo.CreateHook = null;
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await service.CreateCloudDeckAsync(new Deck { Name = "Blocked" })).Status);
    }

    [TestMethod]
    public async Task StaleRefreshAndDelayedReplayDoNotDowngradeCacheOrClearNewerConflicts()
    {
        var repo = new TestRepository();
        var local = new LocalStore();
        var service = new PrivateDeckSyncService(repo, local, maxTransientRetries: 0);
        await service.SignInAsync(Alice);
        var created = (await service.CreateCloudDeckAsync(new Deck { Name = "Rev 1" })).Envelope!;

        // Gate a refresh that captures rev 1 while a mutation commits rev 2
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listCalls = 0;
        repo.ListHook = async (owner, request, ct) =>
        {
            listCalls++;
            var snapshot = await repo.Inner.ListAsync(owner, request, ct);
            if (listCalls == 1)
            {
                refreshStarted.SetResult();
                await refreshGate.Task;
            }
            return snapshot;
        };

        var refreshTask = service.RefreshFromCloudAsync();
        await refreshStarted.Task;
        var rev2 = await service.SaveCloudDeckAsync(created.DeckId, 1, new Deck { Name = "Rev 2" });
        Assert.IsTrue(rev2.Succeeded);
        refreshGate.SetResult();
        var refreshed = await refreshTask;
        Assert.AreEqual(2L, refreshed.Single().Revision);
        Assert.AreEqual("Rev 2", service.CachedCloudDecks.Single().Deck.Name);

        // Trigger a conflict at rev 3 (device 2 saves rev 3 directly in repo)
        repo.ListHook = null;
        await repo.Inner.UpdateAsync(Alice, created.DeckId, 2, new Deck { Name = "Rev 3 Server" });
        var conflict = await service.SaveCloudDeckAsync(created.DeckId, 2, new Deck { Name = "Local Conflict Edit" });
        Assert.AreEqual(DeckWriteStatus.Conflict, conflict.Status);
        Assert.AreEqual(1, service.PendingConflicts.Count);

        // Simulate a stale historical idempotent replay returning rev 2 -> must NOT downgrade cache or clear rev 3 conflict
        repo.UpdateHook = (o, id, exp, d, k, ct) => Task.FromResult(DeckWriteResult.Ok(rev2.Envelope!, idempotentReplay: true));
        await service.SaveCloudDeckAsync(created.DeckId, 1, new Deck { Name = "Rev 2" }, "stale-replay");
        Assert.AreEqual(1, service.PendingConflicts.Count);
        Assert.AreEqual(StorageSyncState.ConflictPending, service.State);
    }

    [TestMethod]
    public async Task ConflictResolutionLoadsLiveServerStateAndDiscardDraftExportsAndRetires()
    {
        var repo = new TestRepository();
        var local = new LocalStore();
        var service = new PrivateDeckSyncService(repo, local, maxTransientRetries: 0);
        await service.SignInAsync(Alice);
        var created = (await service.CreateCloudDeckAsync(new Deck { Name = "V1" })).Envelope!;

        // Device 2 advances server to rev 2; Device 1 hits conflict
        await repo.Inner.UpdateAsync(Alice, created.DeckId, 1, new Deck { Name = "V2" });
        var conflict = (await service.SaveCloudDeckAsync(created.DeckId, 1, new Deck { Name = "Local V2" })).ConflictDetails!;
        Assert.AreEqual(1, service.RecoveryDrafts.Count);

        // Before KeepServer runs, Device 2 advances server to rev 3 -> KeepServer must load rev 3, not downgrade to rev 2
        await repo.Inner.UpdateAsync(Alice, created.DeckId, 2, new Deck { Name = "V3 Latest" });
        var kept = await service.ResolveConflictAsync(conflict, ConflictResolutionChoice.KeepServer);
        Assert.IsTrue(kept.Succeeded);
        Assert.AreEqual(3L, kept.Envelope!.Revision);
        Assert.AreEqual("V3 Latest", service.CachedCloudDecks.Single().Deck.Name);
        Assert.AreEqual(0, service.RecoveryDrafts.Count);

        // Trigger another conflict, then delete on server before KeepServer -> cache removes deleted deck, returns NotFound
        await repo.Inner.UpdateAsync(Alice, created.DeckId, 3, new Deck { Name = "V4" });
        var conflict2 = (await service.SaveCloudDeckAsync(created.DeckId, 3, new Deck { Name = "Local V4" })).ConflictDetails!;
        await repo.Inner.DeleteAsync(Alice, created.DeckId, 4);
        var keptDeleted = await service.ResolveConflictAsync(conflict2, ConflictResolutionChoice.KeepServer);
        Assert.AreEqual(DeckWriteStatus.NotFound, keptDeleted.Status);
        Assert.AreEqual(0, service.CachedCloudDecks.Count);

        // Same for SaveLocalAsCopy when original deck was deleted on server: copy is created, deleted original is NOT resurrected
        var created2 = (await service.CreateCloudDeckAsync(new Deck { Name = "Original" })).Envelope!;
        await repo.Inner.UpdateAsync(Alice, created2.DeckId, 1, new Deck { Name = "Server Edit" });
        var conflict3 = (await service.SaveCloudDeckAsync(created2.DeckId, 1, new Deck { Name = "Copy Me" })).ConflictDetails!;
        await repo.Inner.DeleteAsync(Alice, created2.DeckId, 2);
        var copied = await service.ResolveConflictAsync(conflict3, ConflictResolutionChoice.SaveLocalAsCopy);
        Assert.IsTrue(copied.Succeeded);
        Assert.AreEqual(1, service.CachedCloudDecks.Count);
        Assert.AreEqual("Copy Me (Local copy)", service.CachedCloudDecks.Single().Deck.Name);
        Assert.AreEqual(0, service.RecoveryDrafts.Count);

        // User-confirmed DiscardRecoveryDraftAsync exports backup before removing and refuses unconfirmed discard
        repo.CreateHook = (o, d, k, ct) => throw new HttpRequestException("offline");
        await service.CreateCloudDeckAsync(new Deck { Name = "Failed Draft" });
        var draftKey = service.RecoveryDrafts.Single().Key;
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await service.DiscardRecoveryDraftAsync(draftKey, userConfirmed: false)).Status);
        Assert.AreEqual(DeckWriteStatus.NotFound, (await service.DiscardRecoveryDraftAsync("missing", userConfirmed: true)).Status);

        local.ExportHook = () => throw new IOException("Export blocked");
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await service.DiscardRecoveryDraftAsync(draftKey, userConfirmed: true, exportBeforeDiscard: true)).Status);
        Assert.AreEqual(1, service.RecoveryDrafts.Count);

        local.ExportHook = null;
        var discarded = await service.DiscardRecoveryDraftAsync(draftKey, userConfirmed: true, exportBeforeDiscard: true);
        Assert.IsTrue(discarded.Succeeded);
        Assert.AreEqual(0, service.RecoveryDrafts.Count);
        Assert.AreEqual("Failed Draft", new DeckStore(null!).ParseImport(local.Export!).Single().Name);

        service.SignOut();
        Assert.AreEqual(DeckWriteStatus.Unauthorized, (await service.DiscardRecoveryDraftAsync(draftKey, userConfirmed: true)).Status);
    }

    [TestMethod]
    public void DeckSizeCheckMatchesJsPersistedFormatAtExactLimitWithNonAscii()
    {
        var id = Guid.Parse("00000000-0000-4000-8000-000000000001");
        var timestamp = DateTimeOffset.Parse("2026-12-05T00:00:00Z");
        var deck = new Deck
        {
            Id = id,
            Name = "Élan 💡",
            Format = "Modern",
            UpdatedUtc = timestamp,
            Cards = Enumerable.Range(0, 1000).Select(i => new DeckCard
            {
                Name = i == 0 ? "0000-💡-" + new string('a', 90) : $"{i:D4}-{new string('a', 95)}",
                Section = new string('s', 75),
                Quantity = 4
            }).ToList()
        };

        // Measure exact UTF-8 byte count matching JS sanitizeDeckForStorage (no CardCount, raw UTF-8 non-ASCII)
        var remaining = PrivateStorageLimits.MaxDeckPayloadBytes - DeckValidation.GetPersistedPayloadByteCount(deck);
        Assert.IsTrue(remaining > 0);
        foreach (var card in deck.Cards)
        {
            var add = Math.Min(remaining, 200 - card.Name.Length);
            card.Name += new string('x', add);
            remaining -= add;
        }
        Assert.AreEqual(0, remaining);
        Assert.AreEqual(PrivateStorageLimits.MaxDeckPayloadBytes, DeckValidation.GetPersistedPayloadByteCount(deck));

        // Exact 256 KiB deck with non-ASCII characters passes ValidateDeck and NormalizeEnvelope
        Assert.IsNull(DeckValidation.ValidateDeck(deck));
        var normalized = DeckValidation.NormalizeEnvelope(new StoredDeckEnvelope
        {
            SchemaVersion = 1,
            DeckId = id,
            OwnerId = Alice.OwnerId,
            Revision = 1,
            CreatedUtc = timestamp,
            UpdatedUtc = timestamp,
            Deck = deck
        });
        Assert.AreEqual("Élan 💡", normalized.Deck.Name);

        // Exceeding by 1 byte fails both ValidateDeck and NormalizeEnvelope
        deck.Name += "!";
        Assert.IsNotNull(DeckValidation.ValidateDeck(deck));
        Assert.ThrowsExactly<InvalidDataException>(() => DeckValidation.NormalizeEnvelope(new StoredDeckEnvelope
        {
            SchemaVersion = 1,
            DeckId = id,
            OwnerId = Alice.OwnerId,
            Revision = 1,
            Deck = deck
        }));
    }

    [TestMethod]
    public async Task SignInReconcilesExternallyRetiredDraftsTimestampDuplicatesAndUnpersistedDrafts()
    {
        var js = new StorageJs();
        var backing = new DeckStoreLocalBackingStore(new DeckStore(js), js);
        var clock = new TestClock { Now = DateTimeOffset.Parse("2026-12-05T12:00:00Z") };
        var repo = new TestRepository();

        // Two tabs persisting the same retry key at different timestamps reconcile to the earliest CreatedUtc
        var deck = new Deck { Name = "Shared Draft", Format = "Modern" };
        var earlier = new PrivateDeckSyncService.RecoveryDraft("same-key", null, null, deck, clock.Now);
        var later = new PrivateDeckSyncService.RecoveryDraft("same-key", null, null, deck, clock.Now.AddMinutes(5));
        await backing.SaveRecoveryDraftAsync(Alice.OwnerId, earlier);
        await backing.SaveRecoveryDraftAsync(Alice.OwnerId, later);
        Assert.AreEqual(1, js.Keys.Count(k => k.StartsWith("spellbook.private-draft.", StringComparison.Ordinal)));
        Assert.AreEqual(earlier.CreatedUtc, (await backing.LoadRecoveryDraftsAsync(Alice.OwnerId)).Single().CreatedUtc);

        // Rehydrating timestamp-only duplicates reconciles to the earliest CreatedUtc instead of failing sign-in
        var dupStore = new LocalStore { LoadedOverride = [later, earlier] };
        var dupService = new PrivateDeckSyncService(repo, dupStore, 0, clock);
        await dupService.SignInAsync(Alice);
        Assert.AreEqual(earlier.CreatedUtc, dupService.RecoveryDrafts.Single().CreatedUtc);

        // Actual payload mismatch with same key still throws on sign-in
        var mismatch = new PrivateDeckSyncService.RecoveryDraft("same-key", null, null, new Deck { Name = "Different" }, clock.Now);
        dupStore.LoadedOverride = [earlier, mismatch];
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await dupService.SignInAsync(Alice));

        // Externally retired draft disappears on re-sign-in, while a genuinely unpersisted draft is preserved
        var tab1 = new PrivateDeckSyncService(repo, backing, 0, clock);
        await tab1.SignInAsync(Alice);
        repo.CreateHook = (o, d, k, ct) => throw new HttpRequestException("offline");
        await tab1.CreateCloudDeckAsync(new Deck { Name = "Persisted Draft" }, "persisted-key");
        Assert.AreEqual(2, tab1.RecoveryDrafts.Count); // same-key + persisted-key

        // Another tab discards persisted-key and same-key from durable storage
        await backing.DeleteRecoveryDraftAsync(Alice.OwnerId, later);
        await backing.DeleteRecoveryDraftAsync(Alice.OwnerId, new PrivateDeckSyncService.RecoveryDraft("persisted-key", null, null, new Deck { Name = "Persisted Draft" }, clock.Now));

        // Meanwhile tab1 also has a genuinely unpersisted local draft due to quota failure
        js.FailWrites = true;
        await tab1.CreateCloudDeckAsync(new Deck { Name = "Unpersisted Draft" }, "unpersisted-key");
        js.FailWrites = false;

        tab1.SignOut();
        await tab1.SignInAsync(Alice);
        // Retired durable drafts are gone; only the unpersisted draft remains
        var remainingDraft = tab1.RecoveryDrafts.Single();
        Assert.AreEqual("unpersisted-key", remainingDraft.Key);
    }

    [TestMethod]
    public async Task OverlappingRefreshesAndConflictResolutionPreserveLatestServerState()
    {
        var repo = new TestRepository();
        var service = new PrivateDeckSyncService(repo, new LocalStore(), 0);
        await service.SignInAsync(Alice);
        var created = (await service.CreateCloudDeckAsync(new Deck { Name = "Rev 1" })).Envelope!;

        // Refresh A captures rev 1 and pauses; another device updates to rev 2; Refresh B completes first
        var refreshAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshAGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = 0;
        repo.ListHook = async (owner, request, ct) =>
        {
            var currentCall = Interlocked.Increment(ref call);
            var result = await repo.Inner.ListAsync(owner, request, ct);
            if (currentCall == 1)
            {
                refreshAStarted.SetResult();
                await refreshAGate.Task;
            }
            return result;
        };

        var refreshA = service.RefreshFromCloudAsync();
        await refreshAStarted.Task;
        await repo.Inner.UpdateAsync(Alice, created.DeckId, 1, new Deck { Name = "Rev 2" });
        var refreshBResult = await service.RefreshFromCloudAsync();
        Assert.AreEqual(2L, refreshBResult.Single().Revision);

        // When Refresh A resumes, it must NOT downgrade cache back to Rev 1
        refreshAGate.SetResult();
        await refreshA;
        Assert.AreEqual(2L, service.CachedCloudDecks.Single().Revision);
        Assert.AreEqual("Rev 2", service.CachedCloudDecks.Single().Deck.Name);

        // Now verify Refresh overlapping KeepServer conflict resolution cannot restore stale/deleted deck
        repo.ListHook = null;
        await repo.Inner.UpdateAsync(Alice, created.DeckId, 2, new Deck { Name = "Rev 3" });
        var conflict = (await service.SaveCloudDeckAsync(created.DeckId, 2, new Deck { Name = "Local Conflict" })).ConflictDetails!;

        var staleRefreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleRefreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshCalls = 0;
        repo.ListHook = async (owner, request, ct) =>
        {
            var idx = Interlocked.Increment(ref refreshCalls);
            var snapshot = await repo.Inner.ListAsync(owner, request, ct);
            if (idx == 1)
            {
                staleRefreshStarted.SetResult();
                await staleRefreshGate.Task;
            }
            return snapshot;
        };

        var staleRefresh = service.RefreshFromCloudAsync();
        await staleRefreshStarted.Task;
        // Remote device deletes deck, then KeepServer observes the deletion
        await repo.Inner.DeleteAsync(Alice, created.DeckId, 3);
        var keepResult = await service.ResolveConflictAsync(conflict, ConflictResolutionChoice.KeepServer);
        Assert.AreEqual(DeckWriteStatus.NotFound, keepResult.Status);
        Assert.AreEqual(0, service.CachedCloudDecks.Count);

        // Stale refresh resumes; because ResolveConflictAsync tracked the mutation, stale rev 3 is NOT restored
        staleRefreshGate.SetResult();
        await staleRefresh;
        Assert.AreEqual(0, service.CachedCloudDecks.Count);
    }

    [TestMethod]
    public async Task OverlappingAccountDeletionRejectsSecondCallWithoutClearingBarrier()
    {
        var repo = new TestRepository();
        var service = new PrivateDeckSyncService(repo, new LocalStore(), 0);
        await service.SignInAsync(Alice);
        await service.CreateCloudDeckAsync(new Deck { Name = "To Delete" });

        var deleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleteGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repo.DeleteAllHook = async (owner, confirmed, ct) =>
        {
            deleteStarted.SetResult();
            await deleteGate.Task;
            return await repo.Inner.DeleteAllForOwnerAsync(owner, confirmed, ct);
        };

        var firstDelete = service.DeleteAccountDataAsync(userConfirmed: true);
        await deleteStarted.Task;

        // Second overlapping deletion is rejected immediately without rotating session or clearing barrier
        var secondDelete = await service.DeleteAccountDataAsync(userConfirmed: true);
        Assert.IsFalse(secondDelete.Succeeded);
        StringAssert.Contains(secondDelete.ErrorMessage, "already in progress");

        // Barrier remains active while first deletion is still in flight: saves AND refreshes are blocked/skipped
        var blockedSave = await service.CreateCloudDeckAsync(new Deck { Name = "Must Be Blocked" });
        Assert.AreEqual(DeckWriteStatus.InvalidInput, blockedSave.Status);
        var listCalledDuringDelete = false;
        repo.ListHook = (o, p, ct) => { listCalledDuringDelete = true; return repo.Inner.ListAsync(o, p, ct); };
        await service.RefreshFromCloudAsync();
        Assert.IsFalse(listCalledDuringDelete);

        // Release first deletion -> succeeds cleanly and re-enables session
        deleteGate.SetResult();
        var firstResult = await firstDelete;
        Assert.IsTrue(firstResult.Succeeded);
        Assert.AreEqual(1, firstResult.DeletedDeckCount);
        Assert.AreEqual(0, (await repo.Inner.ListAsync(Alice)).TotalCount);
        Assert.AreEqual(0, service.CachedCloudDecks.Count);
    }

    [TestMethod]
    public async Task ConflictResolutionPreservesNewerConflictRecordedWhileAwaitingServer()
    {
        var repo = new TestRepository();
        var service = new PrivateDeckSyncService(repo, new LocalStore(), 0);
        await service.SignInAsync(Alice);
        var created = (await service.CreateCloudDeckAsync(new Deck { Name = "V1" })).Envelope!;
        await repo.Inner.UpdateAsync(Alice, created.DeckId, 1, new Deck { Name = "V2" });

        // KeepServer: while GetAsync is awaiting, another save records a newer conflict with a different local attempt
        var firstConflict = (await service.SaveCloudDeckAsync(created.DeckId, 1, new Deck { Name = "Attempt A" })).ConflictDetails!;
        var getStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var getGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repo.GetHook = async (o, id, ct) =>
        {
            getStarted.SetResult();
            await getGate.Task;
            return await repo.Inner.GetAsync(o, id, ct);
        };
        var keepTask = service.ResolveConflictAsync(firstConflict, ConflictResolutionChoice.KeepServer);
        await getStarted.Task;
        var secondConflict = (await service.SaveCloudDeckAsync(created.DeckId, 1, new Deck { Name = "Attempt B" })).ConflictDetails!;
        getGate.SetResult();
        await keepTask;
        Assert.AreEqual(StorageSyncState.ConflictPending, service.State);
        Assert.AreEqual("Attempt B", service.PendingConflicts.Single().LocalAttempt.Name);

        // SaveLocalAsCopy: while CreateAsync is awaiting, another save records Attempt C -> Attempt C must remain pending
        repo.GetHook = null;
        var createStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var createGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repo.CreateHook = async (o, d, k, ct) =>
        {
            createStarted.SetResult();
            await createGate.Task;
            return await repo.Inner.CreateAsync(o, d, k, ct);
        };
        var copyTask = service.ResolveConflictAsync(secondConflict, ConflictResolutionChoice.SaveLocalAsCopy);
        await createStarted.Task;
        await service.SaveCloudDeckAsync(created.DeckId, 1, new Deck { Name = "Attempt C" });
        createGate.SetResult();
        await copyTask;
        Assert.AreEqual(StorageSyncState.ConflictPending, service.State);
        Assert.AreEqual("Attempt C", service.PendingConflicts.Single().LocalAttempt.Name);
    }

    [TestMethod]
    public async Task DelayedPreDeletionUpdateResponseDoesNotResurrectDeletedDeck()
    {
        var repo = new TestRepository();
        var service = new PrivateDeckSyncService(repo, new LocalStore(), maxTransientRetries: 0);
        await service.SignInAsync(Alice);
        var created = (await service.CreateCloudDeckAsync(new Deck { Name = "Rev 1" })).Envelope!;

        // Update commits rev 2 on the server, then pauses before returning its response to the caller.
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repo.UpdateHook = async (owner, id, expectedRev, deck, key, ct) =>
        {
            var result = await repo.Inner.UpdateAsync(owner, id, expectedRev, deck, key, ct);
            committed.SetResult();
            await releaseResponse.Task;
            return result;
        };

        var delayedUpdate = service.SaveCloudDeckAsync(created.DeckId, 1, new Deck { Name = "Rev 2" }, "delayed-rev2");
        await committed.Task;

        // While the rev 2 response is delayed, refresh loads rev 2 and the user deletes the deck.
        var refreshed = await service.RefreshFromCloudAsync();
        Assert.AreEqual(2L, refreshed.Single().Revision);
        var deleted = await service.DeleteCloudDeckAsync(created.DeckId, 2, userConfirmed: true);
        Assert.IsTrue(deleted.Succeeded);
        Assert.AreEqual(0, service.CachedCloudDecks.Count);

        // When the delayed rev 2 update response arrives, it must NOT resurrect the deleted deck.
        releaseResponse.SetResult();
        var updateResult = await delayedUpdate;
        Assert.IsTrue(updateResult.Succeeded);
        Assert.AreEqual(0, service.CachedCloudDecks.Count);
        Assert.AreEqual(0, service.RecoveryDrafts.Count);
        Assert.AreEqual(StorageSyncState.SignedInSynced, service.State);

        // A delayed conflict response for the already-deleted deck also must not surface a stale pending conflict.
        repo.UpdateHook = (owner, id, expectedRev, deck, key, ct) =>
            Task.FromResult(DeckWriteResult.Conflict(new DeckConflictDetails(
                created.DeckId, 1, 2, updateResult.Envelope!, deck)));
        var staleConflict = await service.SaveCloudDeckAsync(created.DeckId, 1, new Deck { Name = "Stale" }, "stale-conflict");
        Assert.AreEqual(DeckWriteStatus.Conflict, staleConflict.Status);
        Assert.AreEqual(0, service.PendingConflicts.Count);
        Assert.AreEqual(0, service.CachedCloudDecks.Count);
        Assert.AreEqual(StorageSyncState.SignedInSynced, service.State);
    }

    [TestMethod]
    public async Task CrossTabBrowserBackingStoreReconcilesEarliestTimestampAndRejectsMismatches()
    {
        var clock = new TestClock { Now = DateTimeOffset.Parse("2026-12-05T00:00:00Z") };
        var js = new StorageJs();
        var repo = new TestRepository(clock);
        var tab1Backing = new DeckStoreLocalBackingStore(new DeckStore(js), js);
        var tab2Backing = new DeckStoreLocalBackingStore(new DeckStore(js), js);
        var tab4Backing = new DeckStoreLocalBackingStore(new DeckStore(js), js);
        var tab1 = new PrivateDeckSyncService(repo, tab1Backing, 0, clock);
        var tab2 = new PrivateDeckSyncService(repo, tab2Backing, 0, clock);
        var tab4 = new PrivateDeckSyncService(repo, tab4Backing, 0, clock);

        await tab1.SignInAsync(Alice);
        await tab2.SignInAsync(Alice);
        await tab4.SignInAsync(Alice);

        // Tab 1 creates a deck at T0; server commits it (receipt expires at T0 + 24h), response is lost.
        var sharedDeck = new Deck { Name = "Cross-Tab Shared", Format = "Modern" };
        repo.CreateHook = async (owner, deck, key, ct) =>
        {
            await repo.Inner.CreateAsync(owner, deck, key, ct);
            throw new HttpRequestException("response lost");
        };
        var tab1Result = await tab1.CreateCloudDeckAsync(sharedDeck, "cross-tab-key");
        Assert.AreEqual(DeckWriteStatus.Offline, tab1Result.Status);
        var originalCreatedUtc = clock.Now;
        Assert.AreEqual(originalCreatedUtc, tab1.RecoveryDrafts.Single().CreatedUtc);

        // At T0 + 12h, already-signed-in Tab 2 saves the same retry key offline -> must preserve T0, not extend to T0 + 12h.
        clock.Now = originalCreatedUtc.AddHours(12);
        repo.CreateHook = (owner, deck, key, ct) => throw new HttpRequestException("still offline");
        var tab2Result = await tab2.CreateCloudDeckAsync(sharedDeck, "cross-tab-key");
        Assert.AreEqual(DeckWriteStatus.Offline, tab2Result.Status);
        Assert.AreEqual(originalCreatedUtc, tab2.RecoveryDrafts.Single().CreatedUtc);
        Assert.AreEqual(originalCreatedUtc, (await tab1Backing.LoadRecoveryDraftsAsync(Alice.OwnerId)).Single().CreatedUtc);

        // At T0 + 24h, server receipt has expired; neither Tab 2, reloaded Tab 3, nor already-signed-in Tab 4 may duplicate.
        clock.Now = originalCreatedUtc.AddHours(24);
        repo.CreateHook = null;
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await tab2.RetryRecoveryDraftAsync("cross-tab-key")).Status);

        var tab3 = new PrivateDeckSyncService(repo, new DeckStoreLocalBackingStore(new DeckStore(js), js), 0, clock);
        await tab3.SignInAsync(Alice);
        Assert.AreEqual(originalCreatedUtc, tab3.RecoveryDrafts.Single().CreatedUtc);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await tab3.RetryRecoveryDraftAsync("cross-tab-key")).Status);

        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await tab4.CreateCloudDeckAsync(sharedDeck, "cross-tab-key")).Status);
        Assert.AreEqual(1, (await repo.Inner.ListAsync(Alice)).TotalCount);

        // Cross-tab payload mismatch on the same retry key is rejected without hitting the server or overwriting storage.
        var repoCallsBeforeMismatch = repo.Keys.Count;
        var payloadMismatch = await tab4.CreateCloudDeckAsync(new Deck { Name = "Different Payload" }, "cross-tab-key");
        Assert.AreEqual(DeckWriteStatus.InvalidInput, payloadMismatch.Status);
        Assert.AreEqual(repoCallsBeforeMismatch, repo.Keys.Count);
        Assert.AreEqual("Cross-Tab Shared", (await tab1Backing.LoadRecoveryDraftsAsync(Alice.OwnerId)).Single().Deck.Name);

        // Cross-tab precondition mismatch (different expectedRevision on same key) is also rejected cleanly.
        var created = (await tab1.CreateCloudDeckAsync(new Deck { Name = "Precondition Base" })).Envelope!;
        var updateDeck = new Deck { Name = "Updated Name", Format = "Modern" };
        repo.UpdateHook = (owner, id, rev, d, k, ct) => throw new HttpRequestException("offline");
        Assert.AreEqual(DeckWriteStatus.Offline, (await tab1.SaveCloudDeckAsync(created.DeckId, 1, updateDeck, "upd-tab-key")).Status);
        var updateCalls = 0;
        repo.UpdateHook = (owner, id, rev, d, k, ct) => { updateCalls++; return repo.Inner.UpdateAsync(owner, id, rev, d, k, ct); };
        var revMismatch = await tab2.SaveCloudDeckAsync(created.DeckId, 2, updateDeck, "upd-tab-key");
        Assert.AreEqual(DeckWriteStatus.InvalidInput, revMismatch.Status);
        Assert.AreEqual(0, updateCalls);

        // Reverse order (later already in storage, earlier incoming) also preserves the earlier CreatedUtc.
        var reverseLater = new PrivateDeckSyncService.RecoveryDraft("reverse-key", null, null, sharedDeck, originalCreatedUtc.AddHours(5));
        var reverseEarlier = new PrivateDeckSyncService.RecoveryDraft("reverse-key", null, null, sharedDeck, originalCreatedUtc.AddHours(1));
        await tab1Backing.SaveAndReconcileRecoveryDraftAsync(Alice.OwnerId, reverseLater);
        var reconciledReverse = await tab2Backing.SaveAndReconcileRecoveryDraftAsync(Alice.OwnerId, reverseEarlier);
        Assert.AreEqual(reverseEarlier.CreatedUtc, reconciledReverse.CreatedUtc);
        Assert.AreEqual(reverseEarlier.CreatedUtc,
            (await tab1Backing.LoadRecoveryDraftsAsync(Alice.OwnerId)).Single(d => d.Key == "reverse-key").CreatedUtc);
    }

    private sealed class LocalStore : ILocalDeckBackingStore, IRecoveryDraftBackingStore
    {
        public List<Deck> Decks { get; set; } = [];
        public string? Export { get; private set; }
        public List<(string? Handle, string Payload)> Exports { get; } = [];
        public Func<Task>? ExportHook { get; set; }
        public bool FailDraftDelete { get; set; }
        public IReadOnlyList<PrivateDeckSyncService.RecoveryDraft>? LoadedOverride { get; set; }
        private readonly Dictionary<(string Owner, string Key), PrivateDeckSyncService.RecoveryDraft> _drafts = [];
        public Task<IReadOnlyList<PrivateDeckSyncService.RecoveryDraft>> LoadRecoveryDraftsAsync(string ownerId, CancellationToken cancellationToken = default) =>
            Task.FromResult(LoadedOverride ?? _drafts.Where(x => x.Key.Owner == ownerId).Select(x => x.Value).ToList());
        public Task SaveRecoveryDraftAsync(string ownerId, PrivateDeckSyncService.RecoveryDraft draft, CancellationToken cancellationToken = default)
        {
            _drafts[(ownerId, draft.Key)] = draft;
            return Task.CompletedTask;
        }
        public Task DeleteRecoveryDraftAsync(string ownerId, PrivateDeckSyncService.RecoveryDraft draft, CancellationToken cancellationToken = default)
        {
            if (FailDraftDelete) throw new IOException("Delete failed");
            _drafts.Remove((ownerId, draft.Key));
            return Task.CompletedTask;
        }
        public Task<List<Deck>> LoadDecksAsync(CancellationToken cancellationToken = default) => Task.FromResult(Decks.Select(DeckValidation.CloneDeck).ToList());
        public Task SaveDecksAsync(List<Deck> decks, CancellationToken cancellationToken = default) { Decks = decks; return Task.CompletedTask; }
        public async Task ExportRecoveryBackupAsync(string? ownerHandle, string jsonPayload, CancellationToken cancellationToken = default)
        {
            if (ExportHook is not null) await ExportHook();
            Export = jsonPayload;
            Exports.Add((ownerHandle, jsonPayload));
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
                case "spellbookStorage.compareExchangeDecks":
                    if (FailWrites) throw new JSException("Quota exceeded");
                    _storage.TryGetValue(key, out var current);
                    result = current == (string?)args[2];
                    if ((bool)result) _storage[key] = (string)args[1]!;
                    break;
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

    private sealed class TestRepository(TimeProvider? timeProvider = null) : IPrivateDeckRepository
    {
        public InMemoryPrivateDeckRepository Inner { get; } = new(timeProvider);
        public List<(string? Owner, string? Key)> Keys { get; } = [];
        public Func<VerifiedOwnerContext?, DeckPageRequest?, CancellationToken, Task<DeckPageResult>>? ListHook { get; set; }
        public Func<VerifiedOwnerContext?, Guid, CancellationToken, Task<StoredDeckEnvelope?>>? GetHook { get; set; }
        public Func<VerifiedOwnerContext?, Deck, string?, CancellationToken, Task<DeckWriteResult>>? CreateHook { get; set; }
        public Func<VerifiedOwnerContext?, Guid, long, Deck, string?, CancellationToken, Task<DeckWriteResult>>? UpdateHook { get; set; }
        public Func<VerifiedOwnerContext?, CancellationToken, Task<UserAccountExport>>? ExportAllHook { get; set; }
        public Func<VerifiedOwnerContext?, bool, CancellationToken, Task<AccountDeletionResult>>? DeleteAllHook { get; set; }
        public Task<DeckPageResult> ListAsync(VerifiedOwnerContext? owner, DeckPageRequest? page = null, CancellationToken cancellationToken = default) =>
            ListHook?.Invoke(owner, page, cancellationToken) ?? Inner.ListAsync(owner, page, cancellationToken);
        public Task<StoredDeckEnvelope?> GetAsync(VerifiedOwnerContext? owner, Guid deckId, CancellationToken cancellationToken = default) =>
            GetHook?.Invoke(owner, deckId, cancellationToken) ?? Inner.GetAsync(owner, deckId, cancellationToken);
        public Task<DeckWriteResult> CreateAsync(VerifiedOwnerContext? owner, Deck deck, string? idempotencyKey = null, CancellationToken cancellationToken = default)
        {
            Keys.Add((owner?.OwnerId, idempotencyKey));
            return CreateHook?.Invoke(owner, deck, idempotencyKey, cancellationToken) ?? Inner.CreateAsync(owner, deck, idempotencyKey, cancellationToken);
        }
        public Task<DeckWriteResult> UpdateAsync(VerifiedOwnerContext? owner, Guid deckId, long expectedRevision, Deck deck, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
            UpdateHook?.Invoke(owner, deckId, expectedRevision, deck, idempotencyKey, cancellationToken) ?? Inner.UpdateAsync(owner, deckId, expectedRevision, deck, idempotencyKey, cancellationToken);
        public Task<DeckDeleteResult> DeleteAsync(VerifiedOwnerContext? owner, Guid deckId, long expectedRevision, CancellationToken cancellationToken = default) => Inner.DeleteAsync(owner, deckId, expectedRevision, cancellationToken);
        public Task<UserAccountExport> ExportAllAsync(VerifiedOwnerContext? owner, CancellationToken cancellationToken = default) =>
            ExportAllHook?.Invoke(owner, cancellationToken) ?? Inner.ExportAllAsync(owner, cancellationToken);
        public Task<AccountDeletionResult> DeleteAllForOwnerAsync(VerifiedOwnerContext? owner, bool confirmed, CancellationToken cancellationToken = default) =>
            DeleteAllHook?.Invoke(owner, confirmed, cancellationToken) ?? Inner.DeleteAllForOwnerAsync(owner, confirmed, cancellationToken);
    }
}
