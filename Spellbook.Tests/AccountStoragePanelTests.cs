using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spellbook.Components;
using Spellbook.Models;
using Spellbook.Pages;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class AccountStoragePanelTests
{
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.Parse("2026-12-06T12:00:00Z");

    private static OidcClientConfiguration CreateConfig() =>
        OidcClientConfiguration.Create(
            "https://spellbook-test.us.auth0.com",
            "spellbook-spa",
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile",
            audience: "https://spellbook-ag4.pages.dev/api");

    private static AccountIdentity CreateAlice() =>
        AccountIdentity.Create("https://spellbook-test.us.auth0.com/", "auth0|alice", "Alice");

    private static Deck CreateDeck(string name, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Name = name,
        Format = "Commander",
        UpdatedUtc = BaseTime,
        Cards = [new DeckCard { Name = "Sol Ring", Quantity = 1, Section = "Main" }]
    };

    [TestMethod]
    public void PanelIsHiddenForGuestsAndWhenStorageIsDisabled()
    {
        using var context = new BunitContext();
        var repo = new InMemoryPrivateDeckRepository(new FixedTimeProvider(BaseTime));
        var local = new FakeLocalBackingStore();
        var sync = new PrivateDeckSyncService(repo, local, timeProvider: new FixedTimeProvider(BaseTime));

        // Guest mode: hidden.
        var guestBoundary = new AccountSessionBoundary(CreateConfig(), new FixedTimeProvider(BaseTime), storageEnabled: true);
        var guestCut = context.Render<AccountStoragePanel>(p => p
            .Add(x => x.Session, guestBoundary)
            .Add(x => x.Sync, sync));
        TestChecks.Empty(guestCut.FindAll(".account-storage-panel"));

        // Authenticated but storageEnabled: false: hidden.
        var authOnlyBoundary = new AccountSessionBoundary(CreateConfig(), new FixedTimeProvider(BaseTime), storageEnabled: false);
        authOnlyBoundary.CompleteSignIn(CreateAlice(), BaseTime.AddHours(1), accessToken: "tok");
        var authOnlyCut = context.Render<AccountStoragePanel>(p => p
            .Add(x => x.Session, authOnlyBoundary)
            .Add(x => x.Sync, sync));
        TestChecks.Empty(authOnlyCut.FindAll(".account-storage-panel"));
    }

    [TestMethod]
    public async Task SettingsPanelSupportsSyncMigrationConflictResolutionExportAndConfirmedDeletion()
    {
        using var context = new BunitContext();
        var clock = new FixedTimeProvider(BaseTime);
        var repo = new InMemoryPrivateDeckRepository(clock);
        var alice = CreateAlice();
        var owner = VerifiedOwnerContext.Create(alice.AccountKey, alice.DisplayHandle);

        // Seed one cloud deck and two local decks (one new, one matching cloud deck ID with different content).
        var existingCloud = (await repo.CreateAsync(owner, CreateDeck("Cloud Original"))).Envelope!;
        var localNew = CreateDeck("Local Brew");
        var localIdConflict = CreateDeck("Cloud Original (Edited Local)", existingCloud.DeckId);
        var localStore = new FakeLocalBackingStore([localNew, localIdConflict]);
        var sync = new PrivateDeckSyncService(repo, localStore, timeProvider: clock);

        var boundary = new AccountSessionBoundary(CreateConfig(), clock, storageEnabled: true);
        boundary.CompleteSignIn(alice, BaseTime.AddHours(1), accessToken: "tok");

        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<IJSRuntime>(new FakeSettingsJsRuntime());
        context.Services.AddScoped<DeckStore>();
        context.Services.AddSingleton(boundary);
        context.Services.AddSingleton(sync);

        var settings = context.Render<Settings>();
        TestChecks.Contains("Account cloud sync and migration", settings.Markup);
        TestChecks.Contains("Cloud Original", settings.Markup);

        // Manual sync refresh.
        settings.FindAll("button").Single(b => b.TextContent.Trim() == "Sync now").Click();
        TestChecks.Contains("Synced 1 cloud deck(s).", settings.Find(".account-storage-panel [role=status]").TextContent);

        // Migration preview, decision override, cancel, re-preview, confirm with recovery download.
        settings.FindAll("button").Single(b => b.TextContent.Trim() == "Preview local-to-cloud migration").Click();
        TestChecks.Contains("Local-to-cloud migration preview", settings.Markup);
        TestChecks.Contains("New: 1", settings.Markup);
        TestChecks.Contains("ID conflicts: 1", settings.Markup);

        var confirmMigrateButton = settings.FindAll("button").Single(b => b.TextContent.Trim() == "Confirm and migrate");
        TestChecks.IsTrue(confirmMigrateButton.HasAttribute("disabled"));

        // Change ID-conflict action to UpdateCloud, then cancel preview.
        var selects = settings.FindAll(".account-storage-panel select");
        selects[1].Change(MigrationAction.UpdateCloud.ToString());
        settings.FindAll("button").Single(b => b.TextContent.Trim() == "Cancel preview").Click();
        TestChecks.Contains("Migration preview cancelled.", settings.Find(".account-storage-panel [role=status]").TextContent);

        // Preview again, keep KeepBothAsCopy for conflict, check confirmation box, and execute migration.
        settings.FindAll("button").Single(b => b.TextContent.Trim() == "Preview local-to-cloud migration").Click();
        settings.FindAll(".account-storage-panel input[type=checkbox]")[0].Change(true);
        settings.FindAll("button").Single(b => b.TextContent.Trim() == "Confirm and migrate").Click();

        TestChecks.Contains("Migration complete", settings.Find(".account-storage-panel [role=status]").TextContent);
        TestChecks.AreEqual(1, localStore.RecoveryExports.Count);
        TestChecks.AreEqual(2, localStore.Decks.Count); // Local decks preserved.

        // Trigger a real revision conflict so the Conflict Resolution UI renders, then resolve it.
        var freshCloud = (await repo.GetAsync(owner, existingCloud.DeckId))!;
        await repo.UpdateAsync(owner, freshCloud.DeckId, freshCloud.Revision, CreateDeck("Remote Device Edit", freshCloud.DeckId));
        var conflictWrite = await sync.SaveCloudDeckAsync(freshCloud.DeckId, freshCloud.Revision, CreateDeck("This Device Edit", freshCloud.DeckId));
        TestChecks.AreEqual(DeckWriteStatus.Conflict, conflictWrite.Status);

        settings.FindComponent<AccountStoragePanel>().Render();
        TestChecks.Contains("Sync conflicts (1)", settings.Markup);
        settings.FindAll("button").Single(b => b.TextContent.Trim() == "Save local as copy").Click();
        TestChecks.Contains("Resolved conflict for", settings.Find(".account-storage-panel [role=status]").TextContent);
        TestChecks.Empty(sync.PendingConflicts);

        // Trigger second conflict and resolve with KeepServer.
        var revAfter = (await repo.GetAsync(owner, existingCloud.DeckId))!;
        await repo.UpdateAsync(owner, revAfter.DeckId, revAfter.Revision, CreateDeck("Remote Edit 2", revAfter.DeckId));
        await sync.SaveCloudDeckAsync(revAfter.DeckId, revAfter.Revision, CreateDeck("Local Edit 2", revAfter.DeckId));
        settings.FindComponent<AccountStoragePanel>().Render();
        settings.FindAll("button").Single(b => b.TextContent.Trim() == "Keep server version").Click();
        TestChecks.Empty(sync.PendingConflicts);

        // Trigger third conflict and resolve with OverwriteServerWithLocal (first failing when server advances again, then succeeding).
        var revAfter2 = (await repo.GetAsync(owner, existingCloud.DeckId))!;
        await repo.UpdateAsync(owner, revAfter2.DeckId, revAfter2.Revision, CreateDeck("Remote Edit 3", revAfter2.DeckId));
        await sync.SaveCloudDeckAsync(revAfter2.DeckId, revAfter2.Revision, CreateDeck("Local Edit 3", revAfter2.DeckId));
        // Advance server once more so OverwriteServerWithLocal returns another conflict error.
        var revAfter3 = (await repo.GetAsync(owner, existingCloud.DeckId))!;
        await repo.UpdateAsync(owner, revAfter3.DeckId, revAfter3.Revision, CreateDeck("Remote Edit 4", revAfter3.DeckId));
        settings.FindComponent<AccountStoragePanel>().Render();
        settings.FindAll("button").Single(b => b.TextContent.Trim() == "Overwrite server with local").Click();
        TestChecks.Contains("another device", settings.Find(".account-storage-panel [role=alert]").TextContent);

        // Now resolve the updated pending conflict cleanly.
        settings.FindAll("button").Single(b => b.TextContent.Trim() == "Overwrite server with local").Click();
        TestChecks.Empty(sync.PendingConflicts);

        // Export cloud account data.
        var exportsBefore = localStore.RecoveryExports.Count;
        settings.FindAll("button").Single(b => b.TextContent.Trim() == "Export cloud account data").Click();
        TestChecks.Contains("Exported", settings.Find(".account-storage-panel [role=status]").TextContent);
        TestChecks.IsTrue(localStore.RecoveryExports.Count > exportsBefore);

        // Delete cloud account data requires confirmation checkbox and preserves local decks.
        var deleteBtn = settings.FindAll("button").Single(b => b.TextContent.Trim() == "Delete cloud account data");
        TestChecks.IsTrue(deleteBtn.HasAttribute("disabled"));
        settings.Find(".account-storage-panel details input[type=checkbox]").Change(true);
        settings.FindAll("button").Single(b => b.TextContent.Trim() == "Delete cloud account data").Click();

        TestChecks.Contains("Deleted", settings.Find(".account-storage-panel [role=status]").TextContent);
        TestChecks.AreEqual(0, sync.CachedCloudDecks.Count);
        TestChecks.AreEqual(2, localStore.Decks.Count);

        // Signing out hides panel and clears PrivateDeckSyncService active owner.
        await boundary.SignOutAsync();
        settings.Render();
        TestChecks.Empty(settings.FindAll(".account-storage-panel"));
        TestChecks.IsNull(sync.ActiveOwner);
    }

    [TestMethod]
    public async Task PanelSurfacesOfflineMigrationAndDeletionErrorsWhilePreservingLocalDecks()
    {
        using var context = new BunitContext();
        var clock = new FixedTimeProvider(BaseTime);
        var repo = new FaultingRepository();
        var localStore = new FakeLocalBackingStore([]);
        var sync = new PrivateDeckSyncService(repo, localStore, maxTransientRetries: 0, timeProvider: clock);

        var boundary = new AccountSessionBoundary(CreateConfig(), clock, storageEnabled: true);
        boundary.CompleteSignIn(CreateAlice(), BaseTime.AddHours(1), accessToken: "tok");

        var panel = context.Render<AccountStoragePanel>(p => p
            .Add(x => x.Session, boundary)
            .Add(x => x.Sync, sync));

        // Initial sign-in hits offline fallback and displays alert.
        TestChecks.Contains("Offline fallback", panel.Markup);
        TestChecks.Contains("temporarily unreachable", panel.Find("[role=alert]").TextContent);

        // Manual sync while still offline.
        panel.FindAll("button").Single(b => b.TextContent.Trim() == "Sync now").Click();
        TestChecks.Contains("temporarily unreachable", panel.Find("[role=alert]").TextContent);

        // Preview with 0 local decks when repo recovers.
        repo.ThrowOfflineOnList = false;
        panel.FindAll("button").Single(b => b.TextContent.Trim() == "Preview local-to-cloud migration").Click();
        TestChecks.Contains("No local decks found", panel.Markup);

        // Migration failure (recovery backup export fails) surfaces alert and preserves local decks.
        localStore.Decks.Add(CreateDeck("Safe Local Deck"));
        localStore.FailExport = true;
        panel.FindAll("button").Single(b => b.TextContent.Trim() == "Preview local-to-cloud migration").Click();
        panel.FindAll("input[type=checkbox]")[0].Change(true);
        panel.FindAll("button").Single(b => b.TextContent.Trim() == "Confirm and migrate").Click();
        TestChecks.Contains("Migration aborted", panel.Find("[role=alert]").TextContent);
        TestChecks.Contains("Error (local decks preserved)", panel.Markup);
        TestChecks.AreEqual(1, localStore.Decks.Count);

        // Export exception is caught cleanly by RunGuardedAsync.
        repo.ThrowOnExport = true;
        panel.FindAll("button").Single(b => b.TextContent.Trim() == "Export cloud account data").Click();
        TestChecks.Contains("Local decks remain intact.", panel.Find("[role=alert]").TextContent);

        // Deletion failure surfaces alert and preserves local decks.
        panel.Find("details input[type=checkbox]").Change(true);
        panel.FindAll("button").Single(b => b.TextContent.Trim() == "Delete cloud account data").Click();
        TestChecks.Contains("Delete blocked by server.", panel.Find("[role=alert]").TextContent);
        TestChecks.AreEqual(1, localStore.Decks.Count);

        // Parameter change to a different boundary re-subscribes cleanly.
        var secondBoundary = new AccountSessionBoundary(CreateConfig(), clock, storageEnabled: true);
        panel.Render(p => p.Add(x => x.Session, secondBoundary).Add(x => x.Sync, sync));
        TestChecks.Empty(panel.FindAll(".account-storage-panel"));

        // Timeout (TaskCanceledException) and stream IOException are caught and show recovery alert.
        var timeoutBoundary = new AccountSessionBoundary(CreateConfig(), clock, storageEnabled: true);
        timeoutBoundary.CompleteSignIn(CreateAlice(), BaseTime.AddHours(1), accessToken: "tok");
        var timeoutRepo = new FaultingRepository { ThrowOfflineOnList = false, ExportException = new TaskCanceledException("HTTP timeout") };
        var timeoutSync = new PrivateDeckSyncService(timeoutRepo, localStore, maxTransientRetries: 0, timeProvider: clock);
        var timeoutPanel = context.Render<AccountStoragePanel>(p => p
            .Add(x => x.Session, timeoutBoundary)
            .Add(x => x.Sync, timeoutSync));
        timeoutPanel.FindAll("button").Single(b => b.TextContent.Trim() == "Export cloud account data").Click();
        TestChecks.Contains("timed out or was cancelled", timeoutPanel.Find("[role=alert]").TextContent);

        timeoutRepo.ExportException = new IOException("stream reset");
        timeoutPanel.FindAll("button").Single(b => b.TextContent.Trim() == "Export cloud account data").Click();
        TestChecks.Contains("stream reset", timeoutPanel.Find("[role=alert]").TextContent);
        await Task.CompletedTask;
    }

    [TestMethod]
    public async Task PartialMigrationFailureRetainsReviewedPreviewForIdempotentRetryWithoutDuplicates()
    {
        using var context = new BunitContext();
        var clock = new FixedTimeProvider(BaseTime);
        var innerRepo = new InMemoryPrivateDeckRepository(clock);
        var flakyRepo = new FailOnNthCreateRepository(innerRepo, failAttemptNumber: 2);
        var alice = CreateAlice();
        var owner = VerifiedOwnerContext.Create(alice.AccountKey, alice.DisplayHandle);

        // Seed one cloud deck that collides by name with a local deck, plus a second local deck.
        await innerRepo.CreateAsync(owner, new Deck
        {
            Id = Guid.NewGuid(),
            Name = "Brew",
            Format = "Modern",
            UpdatedUtc = BaseTime,
            Cards = [new DeckCard { Name = "Lightning Bolt", Quantity = 4, Section = "Main" }]
        });
        var localColliding = CreateDeck("Brew");
        var localSecond = CreateDeck("Second Deck");
        var localStore = new FakeLocalBackingStore([localColliding, localSecond]);
        var sync = new PrivateDeckSyncService(flakyRepo, localStore, maxTransientRetries: 0, timeProvider: clock);

        var boundary = new AccountSessionBoundary(CreateConfig(), clock, storageEnabled: true);
        boundary.CompleteSignIn(alice, BaseTime.AddHours(1), accessToken: "tok");

        var panel = context.Render<AccountStoragePanel>(p => p
            .Add(x => x.Session, boundary)
            .Add(x => x.Sync, sync));

        // Preview shows 1 name collision (KeepBothAsCopy) and 1 new deck (UploadNew).
        panel.FindAll("button").Single(b => b.TextContent.Trim() == "Preview local-to-cloud migration").Click();
        panel.FindAll("input[type=checkbox]")[0].Change(true);

        // First attempt: "Brew (Migrated copy)" succeeds, "Second Deck" fails transiently.
        panel.FindAll("button").Single(b => b.TextContent.Trim() == "Confirm and migrate").Click();
        TestChecks.Contains("Failed to upload 'Second Deck'", panel.Find("[role=alert]").TextContent);

        // Reviewed preview MUST remain open so the user can retry with the same per-preview idempotency keys.
        TestChecks.Contains("Local-to-cloud migration preview", panel.Markup);

        // Retry completes "Second Deck" and replays "Brew (Migrated copy)" idempotently without creating a duplicate copy.
        panel.FindAll("button").Single(b => b.TextContent.Trim() == "Confirm and migrate").Click();
        TestChecks.Contains("Migration complete", panel.Find("[role=status]").TextContent);
        TestChecks.DoesNotContain("Local-to-cloud migration preview", panel.Markup);

        var cloudDecks = await innerRepo.ListAsync(owner);
        TestChecks.AreEqual(3, cloudDecks.Items.Count);
        TestChecks.AreEqual(1, cloudDecks.Items.Count(d => d.Deck.Name == "Brew (Migrated copy)"));
    }

    [TestMethod]
    public async Task AccountSwitchResetsMigrationPreviewAndDeletionConfirmationState()
    {
        using var context = new BunitContext();
        var clock = new FixedTimeProvider(BaseTime);
        var repo = new InMemoryPrivateDeckRepository(clock);
        var alice = CreateAlice();
        var bob = AccountIdentity.Create("https://spellbook-test.us.auth0.com/", "auth0|bob", "Bob");
        var bobOwner = VerifiedOwnerContext.Create(bob.AccountKey, bob.DisplayHandle);
        await repo.CreateAsync(bobOwner, CreateDeck("Bob Secret Deck"));

        var localStore = new FakeLocalBackingStore([CreateDeck("Alice Local Deck")]);
        var sync = new PrivateDeckSyncService(repo, localStore, timeProvider: clock);
        var boundary = new AccountSessionBoundary(CreateConfig(), clock, storageEnabled: true);
        boundary.CompleteSignIn(alice, BaseTime.AddHours(1), accessToken: "tok-a");

        var panel = context.Render<AccountStoragePanel>(p => p
            .Add(x => x.Session, boundary)
            .Add(x => x.Sync, sync));

        // Open migration preview and check the cloud account deletion checkbox while signed in as Alice.
        panel.FindAll("button").Single(b => b.TextContent.Trim() == "Preview local-to-cloud migration").Click();
        TestChecks.Contains("Local-to-cloud migration preview", panel.Markup);
        panel.Find("details input[type=checkbox]").Change(true);
        TestChecks.IsFalse(panel.FindAll("button").Single(b => b.TextContent.Trim() == "Delete cloud account data").HasAttribute("disabled"));

        // Switch directly from Alice to Bob (panel stays visible).
        boundary.CompleteSignIn(bob, BaseTime.AddHours(1), accessToken: "tok-b");
        panel.WaitForAssertion(() => TestChecks.Contains("Bob Secret Deck", panel.Markup));

        // Alice's migration preview and deletion confirmation MUST be cleared for Bob.
        TestChecks.DoesNotContain("Local-to-cloud migration preview", panel.Markup);
        TestChecks.IsTrue(panel.FindAll("button").Single(b => b.TextContent.Trim() == "Delete cloud account data").HasAttribute("disabled"));
        TestChecks.AreEqual(bobOwner.OwnerId, sync.ActiveOwner?.OwnerId);
    }

    [TestMethod]
    public async Task MigrationAllowsExplicitCloudTargetUpdateWhenIdsDifferAndAbortsStaleInitClickOnSwitch()
    {
        using var context = new BunitContext();
        var clock = new FixedTimeProvider(BaseTime);
        var repo = new InMemoryPrivateDeckRepository(clock);
        var alice = CreateAlice();
        var owner = VerifiedOwnerContext.Create(alice.AccountKey, alice.DisplayHandle);

        // Cloud deck received a server-assigned ID different from the local deck's ID.
        var uploaded = (await repo.CreateAsync(owner, CreateDeck("Mono Red"))).Envelope!;
        var editedLocal = new Deck
        {
            Id = Guid.NewGuid(),
            Name = "Mono Red",
            Format = "Modern",
            UpdatedUtc = BaseTime.AddMinutes(5),
            Cards =
            [
                new DeckCard { Name = "Lightning Bolt", Quantity = 4, Section = "Main" },
                new DeckCard { Name = "Mountain", Quantity = 20, Section = "Main" }
            ]
        };
        var localStore = new FakeLocalBackingStore([editedLocal]);
        var sync = new PrivateDeckSyncService(repo, localStore, timeProvider: clock);
        var boundary = new AccountSessionBoundary(CreateConfig(), clock, storageEnabled: true);
        boundary.CompleteSignIn(alice, BaseTime.AddHours(1), accessToken: "tok");

        var panel = context.Render<AccountStoragePanel>(p => p
            .Add(x => x.Session, boundary)
            .Add(x => x.Sync, sync));

        panel.FindAll("button").Single(b => b.TextContent.Trim() == "Preview local-to-cloud migration").Click();
        var actionSelect = panel.Find("ul[aria-label='Migration plan items'] select");
        actionSelect.Change(MigrationAction.UpdateCloud.ToString());

        // Switching to UpdateCloud shows explicit target selector prefilled with the same-name cloud deck; clearing it disables confirm.
        panel.FindAll("input[type=checkbox]")[0].Change(true);
        panel.FindAll("ul[aria-label='Migration plan items'] select")[1].Change("");
        TestChecks.IsTrue(panel.FindAll("button").Single(b => b.TextContent.Trim() == "Confirm and migrate").HasAttribute("disabled"));

        // Re-select the reviewed cloud target and confirm: updates existing cloud deck in place (rev 1 -> rev 2) without duplicating.
        panel.FindAll("ul[aria-label='Migration plan items'] select")[1].Change(uploaded.DeckId.ToString("D"));
        panel.FindAll("button").Single(b => b.TextContent.Trim() == "Confirm and migrate").Click();
        TestChecks.Contains("0 uploaded, 1 updated, 0 copied, 0 skipped", panel.Find("[role=status]").TextContent);

        var refreshed = await repo.GetAsync(owner, uploaded.DeckId);
        Assert.IsNotNull(refreshed);
        TestChecks.AreEqual(2, refreshed.Revision);
        TestChecks.AreEqual(24, refreshed.Deck.CardCount);
        TestChecks.AreEqual(1, (await repo.ListAsync(owner)).TotalCount);

        // Service rejects unknown target ID or mismatched revision on explicit UpdateCloud target.
        var badPreview = await sync.PreviewMigrationAsync();
        var wrongTarget = await sync.ExecuteMigrationAsync(
            badPreview,
            [new MigrationDeckDecision(editedLocal.Id, MigrationAction.UpdateCloud, ItemIndex: 0, TargetCloudDeckId: Guid.NewGuid(), ExpectedCloudRevision: 1)],
            userConfirmed: true);
        TestChecks.IsFalse(wrongTarget.Succeeded);

        var wrongRev = await sync.ExecuteMigrationAsync(
            badPreview,
            [new MigrationDeckDecision(editedLocal.Id, MigrationAction.UpdateCloud, ItemIndex: 0, TargetCloudDeckId: uploaded.DeckId, ExpectedCloudRevision: 99)],
            userConfirmed: true);
        TestChecks.IsFalse(wrongRev.Succeeded);

        // Account switch while a click awaits initialization must abort Account A's click so it never executes for Account B.
        var gate = new TaskCompletionSource<DeckPageResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatedRepo = new GatedListRepository(gate);
        var gatedSync = new PrivateDeckSyncService(gatedRepo, localStore, maxTransientRetries: 0, timeProvider: clock);
        var switchBoundary = new AccountSessionBoundary(CreateConfig(), clock, storageEnabled: true);
        var bob = AccountIdentity.Create("https://spellbook-test.us.auth0.com/", "auth0|bob", "Bob");
        switchBoundary.CompleteSignIn(alice, BaseTime.AddHours(1), accessToken: "tok-a");

        var switchPanel = context.Render<AccountStoragePanel>(p => p
            .Add(x => x.Session, switchBoundary)
            .Add(x => x.Sync, gatedSync));

        // Release initial render sign-in, then clear sync owner so the next click genuinely awaits EnsureSyncInitializedAsync on exportGate.
        gate.SetResult(new DeckPageResult([], 0, 0, 50, false));
        switchPanel.WaitForAssertion(() => TestChecks.AreEqual(owner.OwnerId, gatedSync.ActiveOwner?.OwnerId));
        var exportGate = new TaskCompletionSource<DeckPageResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gatedRepo.Gate = exportGate;
        gatedRepo.Entered = entered;
        gatedSync.SignOut();

        // Click Export under Alice; wait until EnsureSyncInitializedAsync is inside ListAsync, then switch to Bob mid-flight.
        var clickTask = switchPanel.InvokeAsync(() =>
            switchPanel.FindAll("button").Single(b => b.TextContent.Trim() == "Export cloud account data").ClickAsync());
        await entered.Task;
        switchBoundary.CompleteSignIn(bob, BaseTime.AddHours(1), accessToken: "tok-b");
        exportGate.SetResult(new DeckPageResult([], 0, 0, 50, false));
        await clickTask;

        TestChecks.AreEqual(0, gatedRepo.ExportCalls);
    }

    [TestMethod]
    public async Task PanelExposesRecoveredDraftsWithRetryAndBackupBeforeDiscard()
    {
        using var context = new BunitContext();
        var clock = new FixedTimeProvider(BaseTime);
        var repo = new InMemoryPrivateDeckRepository(clock);
        var alice = CreateAlice();
        var owner = VerifiedOwnerContext.Create(alice.AccountKey, alice.DisplayHandle);
        var localStore = new FakeLocalBackingStore();

        // Seed two durable recovery drafts: one fresh (retryable) and one expired (>24h old).
        var freshDeck = CreateDeck("Interrupted Upload");
        var expiredDeck = CreateDeck("Expired Draft");
        await localStore.SaveRecoveryDraftAsync(
            owner.OwnerId,
            new PrivateDeckSyncService.RecoveryDraft("draft-fresh-1", null, null, freshDeck, BaseTime.AddMinutes(-5)));
        await localStore.SaveRecoveryDraftAsync(
            owner.OwnerId,
            new PrivateDeckSyncService.RecoveryDraft("draft-expired-1", null, null, expiredDeck, BaseTime.AddHours(-25)));

        var sync = new PrivateDeckSyncService(repo, localStore, timeProvider: clock);
        var boundary = new AccountSessionBoundary(CreateConfig(), clock, storageEnabled: true);
        boundary.CompleteSignIn(alice, BaseTime.AddHours(1), accessToken: "tok");

        var panel = context.Render<AccountStoragePanel>(p => p
            .Add(x => x.Session, boundary)
            .Add(x => x.Sync, sync));

        TestChecks.Contains("Pending recovery drafts (2)", panel.Markup);
        TestChecks.Contains("Interrupted Upload", panel.Markup);
        TestChecks.Contains("Expired Draft", panel.Markup);

        // Retry the fresh draft -> uploads cleanly using its original idempotency key and removes the draft.
        panel.FindAll("button").First(b => b.TextContent.Trim() == "Retry save").Click();
        TestChecks.Contains("Recovered cloud save completed.", panel.Find("[role=status]").TextContent);
        TestChecks.AreEqual(1, (await repo.ListAsync(owner)).TotalCount);
        TestChecks.AreEqual(1, sync.RecoveryDrafts.Count);

        // Retry the expired draft -> shows retry-window-expired guidance without losing the draft.
        panel.FindAll("button").Single(b => b.TextContent.Trim() == "Retry save").Click();
        TestChecks.Contains("retry safety window has expired", panel.Find("[role=alert]").TextContent);
        TestChecks.AreEqual(1, sync.RecoveryDrafts.Count);

        // Export and discard the expired draft -> downloads JSON backup first, then clears the draft.
        panel.FindAll("button").Single(b => b.TextContent.Trim() == "Export and discard draft").Click();
        TestChecks.Contains("Recovery draft backed up and discarded.", panel.Find("[role=status]").TextContent);
        TestChecks.AreEqual(1, localStore.RecoveryExports.Count);
        TestChecks.Contains("Expired Draft", localStore.RecoveryExports[0]);
        TestChecks.Empty(sync.RecoveryDrafts);
    }

    private sealed class GatedListRepository(TaskCompletionSource<DeckPageResult> initialGate) : IPrivateDeckRepository
    {
        public TaskCompletionSource<DeckPageResult> Gate { get; set; } = initialGate;
        public TaskCompletionSource? Entered { get; set; }
        public int ExportCalls { get; private set; }

        public Task<DeckPageResult> ListAsync(VerifiedOwnerContext? owner, DeckPageRequest? page = null, CancellationToken cancellationToken = default)
        {
            Entered?.TrySetResult();
            return Gate.Task.WaitAsync(cancellationToken);
        }

        public Task<StoredDeckEnvelope?> GetAsync(VerifiedOwnerContext? owner, Guid deckId, CancellationToken cancellationToken = default) =>
            Task.FromResult<StoredDeckEnvelope?>(null);
        public Task<DeckWriteResult> CreateAsync(VerifiedOwnerContext? owner, Deck deck, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(DeckWriteResult.Offline());
        public Task<DeckWriteResult> UpdateAsync(VerifiedOwnerContext? owner, Guid deckId, long expectedRevision, Deck deck, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(DeckWriteResult.Offline());
        public Task<DeckDeleteResult> DeleteAsync(VerifiedOwnerContext? owner, Guid deckId, long expectedRevision, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DeckDeleteResult(DeckWriteStatus.Offline));
        public Task<UserAccountExport> ExportAllAsync(VerifiedOwnerContext? owner, CancellationToken cancellationToken = default)
        {
            ExportCalls++;
            return Task.FromResult(new UserAccountExport(1, BaseTime, owner!.OwnerId, []));
        }
        public Task<AccountDeletionResult> DeleteAllForOwnerAsync(VerifiedOwnerContext? owner, bool confirmed, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AccountDeletionResult(false, 0, true));
    }

    private sealed class FailOnNthCreateRepository(IPrivateDeckRepository inner, int failAttemptNumber) : IPrivateDeckRepository
    {
        private int createCalls;

        public Task<DeckPageResult> ListAsync(VerifiedOwnerContext? owner, DeckPageRequest? page = null, CancellationToken cancellationToken = default) =>
            inner.ListAsync(owner, page, cancellationToken);
        public Task<StoredDeckEnvelope?> GetAsync(VerifiedOwnerContext? owner, Guid deckId, CancellationToken cancellationToken = default) =>
            inner.GetAsync(owner, deckId, cancellationToken);
        public Task<DeckWriteResult> CreateAsync(VerifiedOwnerContext? owner, Deck deck, string? idempotencyKey = null, CancellationToken cancellationToken = default)
        {
            if (++createCalls == failAttemptNumber)
                return Task.FromResult(DeckWriteResult.TransientError("Simulated partial migration outage."));
            return inner.CreateAsync(owner, deck, idempotencyKey, cancellationToken);
        }
        public Task<DeckWriteResult> UpdateAsync(VerifiedOwnerContext? owner, Guid deckId, long expectedRevision, Deck deck, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
            inner.UpdateAsync(owner, deckId, expectedRevision, deck, idempotencyKey, cancellationToken);
        public Task<DeckDeleteResult> DeleteAsync(VerifiedOwnerContext? owner, Guid deckId, long expectedRevision, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(owner, deckId, expectedRevision, cancellationToken);
        public Task<UserAccountExport> ExportAllAsync(VerifiedOwnerContext? owner, CancellationToken cancellationToken = default) =>
            inner.ExportAllAsync(owner, cancellationToken);
        public Task<AccountDeletionResult> DeleteAllForOwnerAsync(VerifiedOwnerContext? owner, bool confirmed, CancellationToken cancellationToken = default) =>
            inner.DeleteAllForOwnerAsync(owner, confirmed, cancellationToken);
    }

    private sealed class FakeLocalBackingStore(List<Deck>? initialDecks = null) : ILocalDeckBackingStore, IRecoveryDraftBackingStore
    {
        public List<Deck> Decks { get; } = initialDecks ?? [];
        public List<string> RecoveryExports { get; } = [];
        public bool FailExport { get; set; }
        private readonly Dictionary<string, PrivateDeckSyncService.RecoveryDraft> drafts = new(StringComparer.Ordinal);

        public Task<List<Deck>> LoadDecksAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Decks.Select(DeckValidation.CloneDeck).ToList());

        public Task SaveDecksAsync(List<Deck> decks, CancellationToken cancellationToken = default)
        {
            Decks.Clear();
            Decks.AddRange(decks.Select(DeckValidation.CloneDeck));
            return Task.CompletedTask;
        }

        public Task ExportRecoveryBackupAsync(string? ownerHandle, string jsonPayload, CancellationToken cancellationToken = default)
        {
            if (FailExport)
                throw new JSException("download blocked");
            RecoveryExports.Add(jsonPayload);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<PrivateDeckSyncService.RecoveryDraft>> LoadRecoveryDraftsAsync(string ownerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PrivateDeckSyncService.RecoveryDraft>>(drafts.Values.ToList());

        public Task SaveRecoveryDraftAsync(string ownerId, PrivateDeckSyncService.RecoveryDraft draft, CancellationToken cancellationToken = default)
        {
            drafts[draft.Key] = draft;
            return Task.CompletedTask;
        }

        public Task DeleteRecoveryDraftAsync(string ownerId, PrivateDeckSyncService.RecoveryDraft draft, CancellationToken cancellationToken = default)
        {
            drafts.Remove(draft.Key);
            return Task.CompletedTask;
        }
    }

    private sealed class FaultingRepository : IPrivateDeckRepository
    {
        public bool ThrowOfflineOnList { get; set; } = true;
        public bool ThrowOnExport { get; set; }
        public Exception? ExportException { get; set; }

        public Task<DeckPageResult> ListAsync(VerifiedOwnerContext? owner, DeckPageRequest? page = null, CancellationToken cancellationToken = default)
        {
            if (ThrowOfflineOnList)
                throw new HttpRequestException("offline");
            return Task.FromResult(new DeckPageResult([], 0, 0, 50, false));
        }

        public Task<StoredDeckEnvelope?> GetAsync(VerifiedOwnerContext? owner, Guid deckId, CancellationToken cancellationToken = default) =>
            Task.FromResult<StoredDeckEnvelope?>(null);

        public Task<DeckWriteResult> CreateAsync(VerifiedOwnerContext? owner, Deck deck, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(DeckWriteResult.Offline());

        public Task<DeckWriteResult> UpdateAsync(VerifiedOwnerContext? owner, Guid deckId, long expectedRevision, Deck deck, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(DeckWriteResult.Offline());

        public Task<DeckDeleteResult> DeleteAsync(VerifiedOwnerContext? owner, Guid deckId, long expectedRevision, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DeckDeleteResult(DeckWriteStatus.Offline, ErrorMessage: "offline", IsRetryable: true));

        public Task<UserAccountExport> ExportAllAsync(VerifiedOwnerContext? owner, CancellationToken cancellationToken = default)
        {
            if (ExportException is not null)
                throw ExportException;
            if (ThrowOnExport)
                throw new HttpRequestException("Export unavailable.");
            return Task.FromResult(new UserAccountExport(1, BaseTime, owner!.OwnerId, []));
        }

        public Task<AccountDeletionResult> DeleteAllForOwnerAsync(VerifiedOwnerContext? owner, bool confirmed, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AccountDeletionResult(false, 0, LocalGuestDataPreserved: true, "Delete blocked by server."));
    }

    private sealed class FakeSettingsJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "spellbookStorage.get")
                return ValueTask.FromResult((TValue)(object?)"[]"!)!;
            return ValueTask.FromResult(default(TValue)!);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => initialUtc;
    }
}
