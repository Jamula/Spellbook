using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bunit;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spellbook.Components;
using Spellbook.Layout;
using Spellbook.Models;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class CoverageGapTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-06T12:00:00Z");
    private static readonly VerifiedOwnerContext Alice = VerifiedOwnerContext.Create("alice", "Alice");

    [TestMethod]
    public void SafeReturnUrlRejectsProtocolRelativePaths()
    {
        Assert.IsFalse(SafeReturnUrl.IsSafe("//evil.example"));
        Assert.IsFalse(SafeReturnUrl.IsSafe("/\\evil.example"));
        Assert.AreEqual("/", SafeReturnUrl.Normalize("//evil.example", "https://evil.example"));
    }

    [TestMethod]
    public void BlankIssuerIsRejectedBeforeAClientConfigurationIsCreated()
    {
        var error = Assert.ThrowsExactly<ArgumentException>(() =>
            OidcClientConfiguration.Create(
                " ",
                "spa-client",
                "https://spellbook.example/authentication/login-callback",
                "https://spellbook.example/settings",
                "openid"));
        StringAssert.Contains(error.Message, "HTTPS URL");
    }

    [TestMethod]
    public void AccountIdentityWithoutDisplayHandleUsesAccountKeyLabel()
    {
        var identity = AccountIdentity.Create("https://spellbook-test.example/issuer", "auth0|alice");

        Assert.IsNull(identity.DisplayHandle);
        Assert.AreEqual($"Account {identity.AccountKey[..8]}", identity.PublicLabel);
        StringAssert.StartsWith(identity.ToString(), "AccountIdentity(");
    }

    [TestMethod]
    public async Task PkceStoreRejectsIncompleteOrExpiredRestoredTransactions()
    {
        var created = Now;
        var expires = Now.AddMinutes(5);
        var valid = new PkceAuthRequest(
            new Uri("https://spellbook-test.example/authorize"),
            "state",
            "nonce",
            "verifier",
            "challenge",
            "/",
            created,
            expires);
        var store = new BrowserPkceAuthRequestStore(new ScriptedJsRuntime(JsonSerializer.Serialize(valid)));
        await store.DiscardAsync(valid);
        await store.RevokeAsync();
        Assert.ThrowsExactly<ArgumentNullException>(() => store.DiscardAsync(null!).AsTask().GetAwaiter().GetResult());
        var restored = await store.TakeAsync();
        Assert.IsNotNull(restored);
        Assert.AreEqual(valid.State, restored.State);

        var validJson = JsonSerializer.Serialize(valid);
        foreach (var payload in new[]
        {
            "null",
            "{not-json",
            WithProperty(validJson, "AuthorizationUri", null),
            WithProperty(validJson, "State", " "),
            WithProperty(validJson, "Nonce", ""),
            WithProperty(validJson, "CodeVerifier", " "),
            WithProperty(validJson, "CodeChallenge", ""),
            WithProperty(validJson, "ExpiresAtUtc", created)
        })
        {
            var restoredInvalid = await new BrowserPkceAuthRequestStore(new ScriptedJsRuntime(payload)).TakeAsync();
            Assert.IsNull(restoredInvalid, payload);
        }

        // Release builds can inline this private check into TakeAsync, so invoke it directly
        // to record each rejected field.
        var validate = typeof(BrowserPkceAuthRequestStore).GetMethod(
            "IsValidRestoredRequest",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        Assert.IsFalse((bool)validate.Invoke(null, [null])!);
        Assert.IsFalse((bool)validate.Invoke(null, [valid with { AuthorizationUri = null! }])!);
        Assert.IsFalse((bool)validate.Invoke(null, [valid with { State = " " }])!);
        Assert.IsFalse((bool)validate.Invoke(null, [valid with { Nonce = "" }])!);
        Assert.IsFalse((bool)validate.Invoke(null, [valid with { CodeVerifier = " " }])!);
        Assert.IsFalse((bool)validate.Invoke(null, [valid with { CodeChallenge = "" }])!);
        Assert.IsFalse((bool)validate.Invoke(null, [valid with { ExpiresAtUtc = created }])!);
        Assert.IsTrue((bool)validate.Invoke(null, [valid])!);
    }

    private static string WithProperty(string json, string name, object? value)
    {
        var node = JsonNode.Parse(json)!.AsObject();
        node[name] = value is null ? null : JsonValue.Create(value);
        return node.ToJsonString();
    }

    [TestMethod]
    public async Task AnalyticsOperationsFailClosedWhenANewerConsentActionSupersedesThem()
    {
        var configuration = new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: true);

        var afterConfigure = await RunInitializeRace(configuration, "spellbookPrivacy.configure", throwAfterBump: false);
        Assert.IsFalse(afterConfigure.CurrentState.Decided, "A superseded configure result must not replace the newer consent state.");

        var afterSubscribe = await RunInitializeRace(configuration, "spellbookPrivacy.subscribe", throwAfterBump: false);
        Assert.IsFalse(afterSubscribe.CurrentState.Active);

        var configureFailed = await RunInitializeRace(configuration, "spellbookPrivacy.configure", throwAfterBump: true);
        Assert.IsFalse(configureFailed.CurrentState.Usage);

        var optInSubscribe = await RunOptInRace(configuration, "spellbookPrivacy.subscribe", throwAfterBump: false);
        Assert.IsFalse(optInSubscribe.Saved);

        var optInRead = await RunOptInRace(configuration, "spellbookPrivacy.read", throwAfterBump: false);
        Assert.IsFalse(optInRead.Saved);

        var optInFailed = await RunOptInRace(configuration, "spellbookPrivacy.configure", throwAfterBump: true);
        Assert.IsFalse(optInFailed.Unavailable, "A superseded opt-in failure must not report the stale call as unavailable.");
        Assert.IsFalse(optInFailed.Saved);

        var declined = await RunDeclineRace(configuration, throwAfterBump: false);
        Assert.IsFalse(declined.Saved);
        Assert.IsFalse(declined.Unavailable);

        var declineFailed = await RunDeclineRace(configuration, throwAfterBump: true);
        Assert.IsFalse(declineFailed.Saved);
        Assert.IsFalse(declineFailed.Unavailable, "A superseded revoke failure must not report the stale call as unavailable.");
    }

    [TestMethod]
    public void RefreshParserRejectsInvalidExpiryAndMissingIdentityClaims()
    {
        var configuration = OidcClientConfiguration.Create(
            "https://spellbook-test.example",
            "spa-client",
            "https://spellbook.example/authentication/login-callback",
            "https://spellbook.example/settings",
            "openid profile offline_access",
            audience: "https://spellbook.example/api");
        var identity = AccountIdentity.Create("https://spellbook-test.example/", "auth0|alice", "Alice");

        foreach (var expiresIn in new object[] { "soon", 0, 60d * 60 * 24 * 31 })
        {
            var result = OidcTokenClient.ParseAndValidateRefreshTokenResponse(
                RefreshJson(identity, expiresIn, includeIssuer: true, includeSubject: true),
                configuration,
                identity,
                Now,
                "submitted-refresh-token");
            Assert.AreEqual("invalid_expiry", result.ErrorCode);
            Assert.AreEqual(identity.AccountKey, result.RevocationAccountKey);
            Assert.IsNull(result.AccessToken);
        }

        foreach (var includeIssuer in new[] { true, false })
        {
            var result = OidcTokenClient.ParseAndValidateRefreshTokenResponse(
                RefreshJson(identity, 300, includeIssuer, includeSubject: !includeIssuer),
                configuration,
                identity,
                Now,
                "submitted-refresh-token");
            Assert.AreEqual("missing_claims", result.ErrorCode);
            Assert.AreEqual("rotated-refresh-token", result.RefreshToken);
        }
    }

    [TestMethod]
    public async Task RevokeRefreshTokenPropagatesCallerCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            })),
            TimeProvider.System);
        var configuration = OidcClientConfiguration.Create(
            "https://spellbook-test.example",
            "spa-client",
            "https://spellbook.example/authentication/login-callback",
            "https://spellbook.example/settings",
            "openid profile offline_access",
            audience: "https://spellbook.example/api");

        var error = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            client.RevokeRefreshTokenAsync(configuration, "refresh-token", cancellation.Token));
        Assert.AreEqual(cancellation.Token, error.CancellationToken);
    }

    [TestMethod]
    public async Task CloudSaveRejectsInvalidInputAndPreservesDraftsWhenLocalRemovalFails()
    {
        var repo = new InMemoryPrivateDeckRepository(new FixedTimeProvider(Now));
        var local = new MemoryLocalStore { DeleteException = new IOException("draft file is locked") };
        var service = new PrivateDeckSyncService(repo, local, maxTransientRetries: 0, timeProvider: new FixedTimeProvider(Now));
        await service.SignInAsync(Alice);

        var blankKey = await service.CreateCloudDeckAsync(new Deck { Name = "Valid" }, " ");
        Assert.AreEqual(DeckWriteStatus.InvalidInput, blankKey.Status);
        StringAssert.Contains(blankKey.ErrorMessage, "blank");

        var invalidUpdate = await service.SaveCloudDeckAsync(Guid.NewGuid(), 1, new Deck { Name = " " });
        Assert.AreEqual(DeckWriteStatus.InvalidInput, invalidUpdate.Status);
        StringAssert.Contains(invalidUpdate.ErrorMessage, "name");

        var saved = await service.CreateCloudDeckAsync(new Deck { Name = "Kept locally" });
        Assert.IsTrue(saved.Succeeded);
        Assert.AreEqual(StorageSyncState.ErrorPreservingLocal, service.State);
        StringAssert.Contains(service.LastError, "could not be removed");
        Assert.AreEqual(1, service.RecoveryDrafts.Count);

        var discarded = await service.DiscardRecoveryDraftAsync(
            service.RecoveryDrafts[0].Key,
            userConfirmed: true,
            exportBeforeDiscard: false);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, discarded.Status);
        StringAssert.Contains(discarded.ErrorMessage, "could not be removed from local storage");

        service.SignOut();
        var retry = await service.RetryRecoveryDraftAsync(service.RecoveryDrafts.FirstOrDefault()?.Key ?? "missing");
        Assert.AreEqual(DeckWriteStatus.Unauthorized, retry.Status);
    }

    [TestMethod]
    public async Task SignInRejectsRecoveryDraftsThatCannotBeRetriedSafely()
    {
        var local = new MemoryLocalStore
        {
            LoadedDrafts =
            [
                new PrivateDeckSyncService.RecoveryDraft(
                    "retry-key",
                    Guid.NewGuid(),
                    null,
                    new Deck { Name = "Broken draft" },
                    Now)
            ]
        };
        var service = new PrivateDeckSyncService(new InMemoryPrivateDeckRepository(), local, maxTransientRetries: 0);

        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => service.SignInAsync(Alice));
        StringAssert.Contains(error.Message, "recovery draft is invalid");
    }

    [TestMethod]
    public async Task AccountDeletionPausesDeckDeletionConflictResolutionAndRefresh()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repo = new HookRepository(new InMemoryPrivateDeckRepository())
        {
            OnDeleteAll = async () =>
            {
                started.TrySetResult();
                await release.Task;
                return new AccountDeletionResult(true, 0, LocalGuestDataPreserved: true);
            }
        };
        var service = new PrivateDeckSyncService(repo, new MemoryLocalStore(), maxTransientRetries: 0);
        await service.SignInAsync(Alice);
        var deletion = service.DeleteAccountDataAsync(userConfirmed: true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var deckDelete = await service.DeleteCloudDeckAsync(Guid.NewGuid(), 1, userConfirmed: true);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, deckDelete.Status);
        StringAssert.Contains(deckDelete.ErrorMessage, "Account deletion is in progress");

        var conflict = new DeckConflictDetails(
            Guid.NewGuid(),
            1,
            2,
            new StoredDeckEnvelope { OwnerId = Alice.OwnerId, DeckId = Guid.NewGuid(), Revision = 2, Deck = new Deck { Name = "Server" } },
            new Deck { Name = "Local" });
        var resolved = await service.ResolveConflictAsync(conflict, ConflictResolutionChoice.KeepServer);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, resolved.Status);
        StringAssert.Contains(resolved.ErrorMessage, "conflict resolution is paused");

        var refreshed = await service.RefreshFromCloudAsync();
        Assert.AreEqual(0, refreshed.Count);

        release.TrySetResult();
        Assert.IsTrue((await deletion).Succeeded);
    }

    [TestMethod]
    public async Task ExportAndMigrationRejectTamperedOrForeignAccountPayloads()
    {
        var foreign = new HookRepository(new InMemoryPrivateDeckRepository())
        {
            ExportOverride = _ => new UserAccountExport(PrivateStorageLimits.CurrentSchemaVersion, Now, "someone-else", []),
            StreamingOverride = owner => new AccountExportSummary(99, Now, owner.OwnerId, 0)
        };
        var foreignService = new PrivateDeckSyncService(foreign, new MemoryLocalStore(), maxTransientRetries: 0);
        await foreignService.SignInAsync(Alice);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => foreignService.ExportAccountDataAsync());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => foreignService.ExportAccountDataStreamingAsync());

        var local = new MemoryLocalStore { Decks = [new Deck { Name = "Local only" }] };
        var service = new PrivateDeckSyncService(new InMemoryPrivateDeckRepository(), local, maxTransientRetries: 0);
        await service.SignInAsync(Alice);
        var preview = await service.PreviewMigrationAsync();
        Assert.AreEqual(1, preview.Items.Count);
        ((List<MigrationPlanItem>)preview.Items).Clear();

        var migrated = await service.ExecuteMigrationAsync(preview, [], userConfirmed: true);
        Assert.IsFalse(migrated.Succeeded);
        StringAssert.Contains(migrated.Errors[0], "modified after review");
    }

    [TestMethod]
    public async Task CloudConflictThatDoesNotMatchItsServerDeckIsRejected()
    {
        var deckId = Guid.NewGuid();
        var repo = new HookRepository(new InMemoryPrivateDeckRepository())
        {
            CreateOverride = owner => DeckWriteResult.Conflict(new DeckConflictDetails(
                deckId,
                1,
                2,
                new StoredDeckEnvelope
                {
                    OwnerId = owner.OwnerId,
                    DeckId = Guid.NewGuid(),
                    Revision = 9,
                    Deck = new Deck { Name = "Server" }
                },
                new Deck { Name = "Local" }))
        };
        var service = new PrivateDeckSyncService(repo, new MemoryLocalStore(), maxTransientRetries: 0);
        await service.SignInAsync(Alice);

        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            service.CreateCloudDeckAsync(new Deck { Name = "Local" }));
        StringAssert.Contains(error.Message, "does not match its server deck");
    }

    [TestMethod]
    public async Task UnknownConflictChoiceIsRejectedAfterTheConflictIsPending()
    {
        var deckId = Guid.NewGuid();
        var repo = new HookRepository(new InMemoryPrivateDeckRepository())
        {
            CreateOverride = owner => DeckWriteResult.Conflict(new DeckConflictDetails(
                deckId,
                1,
                2,
                new StoredDeckEnvelope
                {
                    OwnerId = owner.OwnerId,
                    DeckId = deckId,
                    Revision = 2,
                    Deck = new Deck { Name = "Server copy", Id = deckId }
                },
                new Deck { Name = "Local copy" }))
        };
        var service = new PrivateDeckSyncService(repo, new MemoryLocalStore(), maxTransientRetries: 0);
        await service.SignInAsync(Alice);
        var created = await service.CreateCloudDeckAsync(new Deck { Name = "Local copy" });
        Assert.AreEqual(DeckWriteStatus.Conflict, created.Status);
        Assert.AreEqual(StorageSyncState.ConflictPending, service.State);

        var resolved = await service.ResolveConflictAsync(created.ConflictDetails!, (ConflictResolutionChoice)99);
        Assert.AreEqual(DeckWriteStatus.InvalidInput, resolved.Status);
        StringAssert.Contains(resolved.ErrorMessage, "Unknown conflict resolution choice");
    }

    [TestMethod]
    public async Task RefreshReturnsCachedDecksWhileAnotherMutationIsStillInFlight()
    {
        var listEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseList = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var createEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCreate = new TaskCompletionSource<DeckWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = false;
        var repo = new HookRepository(new InMemoryPrivateDeckRepository())
        {
            OnList = async () =>
            {
                if (!armed)
                    return new DeckPageResult([], 0, 0, 50, false);
                listEntered.TrySetResult();
                await releaseList.Task;
                return new DeckPageResult([], 0, 0, 50, false);
            },
            CreateOverrideAsync = async _ =>
            {
                createEntered.TrySetResult();
                return await releaseCreate.Task;
            }
        };
        var service = new PrivateDeckSyncService(repo, new MemoryLocalStore(), maxTransientRetries: 0);
        await service.SignInAsync(Alice);
        armed = true;

        var refresh = service.RefreshFromCloudAsync();
        await listEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var write = service.CreateCloudDeckAsync(new Deck { Name = "Blocking write" }, "blocking-key");
        await createEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        releaseList.TrySetResult();

        var refreshed = await refresh;
        Assert.AreEqual(0, refreshed.Count);
        releaseCreate.TrySetResult(DeckWriteResult.Invalid("unused"));
        Assert.AreEqual(DeckWriteStatus.InvalidInput, (await write).Status);
    }

    [TestMethod]
    public async Task BrowserDraftStoreRejectsMismatchedKeysAndCanDeleteOnAFreshLock()
    {
        var js = new DictionaryJsRuntime();
        js.SetKeys(["wrong-key"]);
        js.SetValue("wrong-key", """
            {"ownerId":"alice","draft":{"key":"retry","deck":{"name":"Broken","format":"Casual 60-card","cards":[]},"createdUtc":"2026-12-06T12:00:00Z"}}
            """);
        var backing = new DeckStoreLocalBackingStore(new DeckStore(js), js);

        var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            backing.LoadRecoveryDraftsAsync("alice"));
        StringAssert.Contains(error.Message, "does not match");

        var freshJs = new DictionaryJsRuntime();
        var fresh = new DeckStoreLocalBackingStore(new DeckStore(freshJs), freshJs);
        await fresh.DeleteRecoveryDraftAsync(
            "alice",
            new PrivateDeckSyncService.RecoveryDraft("retry", null, null, new Deck { Name = "Gone" }, Now));

        var removal = freshJs.Invocations.Single(call => call.Identifier == "spellbookStorage.remove");
        Assert.AreEqual(RecoveryDraftStorageKey("alice", "retry"), removal.Arguments[0]);
    }

    [TestMethod]
    public async Task TruncatedAccountExportsFailClosed()
    {
        var identity = AccountIdentity.Create("https://spellbook-test.example/", "auth0|alice", "Alice");
        var boundary = new AccountSessionBoundary(
            OidcClientConfiguration.Create(
                "https://spellbook-test.example",
                "spa-client",
                "https://spellbook.example/authentication/login-callback",
                "https://spellbook.example/settings",
                "openid profile",
                audience: "https://spellbook.example/api"),
            new FixedTimeProvider(Now),
            storageEnabled: true);
        boundary.CompleteSignIn(identity, Now.AddHours(1), accessToken: "token");
        var owner = VerifiedOwnerContext.Create(identity.AccountKey, identity.DisplayHandle);
        var prefix = $$"""{"schemaVersion":1,"exportedUtc":"2026-12-06T12:00:00Z","ownerId":"{{identity.AccountKey}}","decks":""";

        foreach (var body in new[]
        {
            prefix + "[",
            prefix + """[{"deckId":""",
            """{"schemaVersion":1,"extra":"""
        })
        {
            using var client = new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                })))
            {
                BaseAddress = new Uri("https://spellbook.example/")
            };
            var repo = new HttpPrivateDeckRepository(client, boundary);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                repo.ExportAllAsync(owner));
        }
    }

    [TestMethod]
    public async Task AccountStorageGuardsIgnoreInvalidChoicesAndStaleActions()
    {
        using var context = new BunitContext();
        var panel = context.Render<AccountStoragePanel>();
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var item = new MigrationPlanItem(new Deck { Name = "Local" }, null, null, MigrationAction.UploadNew, "new");
        var preview = new MigrationPreview(Alice.OwnerId, [item], 1, 0, 0, 0);
        Assert.IsFalse((bool)typeof(AccountStoragePanel).GetMethod("HasValidMigrationTargets", flags)!
            .Invoke(panel.Instance, null)!, "A missing preview is not a confirmable migration.");
        var selectedActions = (Dictionary<int, MigrationAction>)typeof(AccountStoragePanel)
            .GetField("selectedActions", flags)!.GetValue(panel.Instance)!;
        selectedActions[item.ItemIndex] = MigrationAction.UploadNew;
        typeof(AccountStoragePanel).GetField("migrationPreview", flags)!.SetValue(panel.Instance, preview);

        typeof(AccountStoragePanel).GetMethod("UpdateDecision", flags)!
            .Invoke(panel.Instance, [item.ItemIndex, item, "not-a-migration-action"]);

        Assert.AreEqual(1, selectedActions.Count);
        Assert.AreEqual(MigrationAction.UploadNew, selectedActions[item.ItemIndex]);
        Assert.IsTrue((bool)typeof(AccountStoragePanel).GetMethod("HasValidMigrationTargets", flags)!
            .Invoke(panel.Instance, null)!);

        var calls = 0;
        var guarded = typeof(AccountStoragePanel).GetMethod("RunGuardedAsync", flags)!;
        await (Task)guarded.Invoke(panel.Instance, [new Func<long, Task>(_ =>
        {
            calls++;
            return Task.CompletedTask;
        }), 99L])!;
        panel.Instance.GetType().GetField("busy", flags)!.SetValue(panel.Instance, true);
        await (Task)guarded.Invoke(panel.Instance, [new Func<long, Task>(_ =>
        {
            calls++;
            return Task.CompletedTask;
        }), null])!;
        Assert.AreEqual(0, calls);

        panel.Instance.GetType().GetField("busy", flags)!.SetValue(panel.Instance, false);
        await (Task)guarded.Invoke(panel.Instance, [new Func<long, Task>(_ =>
        {
            calls++;
            return Task.CompletedTask;
        }), null])!;
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public void AccountControlsUnsubscribesThePreviousSessionBoundary()
    {
        using var context = new BunitContext();
        var first = new AccountSessionBoundary();
        var second = new AccountSessionBoundary();
        var identity = AccountIdentity.Create("https://spellbook-test.example/", "auth0|bob", "Bob");
        var page = context.Render<AccountControls>(parameters => parameters.Add(component => component.Session, first));
        page.Render(parameters => parameters.Add(component => component.Session, second));

        Assert.IsFalse(HasAccountControlsSubscriber(first));
        Assert.IsTrue(HasAccountControlsSubscriber(second));

        var expiresAt = DateTimeOffset.UtcNow.AddHours(1);
        first.CompleteSignIn(identity, expiresAt, accessToken: "token");
        Assert.IsFalse(page.Markup.Contains("Signed in as"));

        second.CompleteSignIn(identity, expiresAt, accessToken: "token");
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Signed in as")));
        Assert.IsTrue(page.Markup.Contains("Bob"));
    }

    private static async Task<AnalyticsConsentService> RunInitializeRace(
        AnalyticsConfiguration configuration,
        string bumpOn,
        bool throwAfterBump)
    {
        var js = new RacingConsentJs(bumpOn, throwAfterBump);
        var service = new AnalyticsConsentService(js, configuration);
        js.Service = service;
        await service.InitializeAsync();
        return service;
    }

    private static async Task<AnalyticsConsentUpdateResult> RunOptInRace(
        AnalyticsConfiguration configuration,
        string bumpOn,
        bool throwAfterBump)
    {
        var js = new RacingConsentJs(bumpOn, throwAfterBump);
        var service = new AnalyticsConsentService(js, configuration);
        js.Service = service;
        return await service.OptInUsageAsync();
    }

    private static async Task<AnalyticsConsentUpdateResult> RunDeclineRace(
        AnalyticsConfiguration configuration,
        bool throwAfterBump)
    {
        var js = new RacingConsentJs("spellbookPrivacy.revoke", throwAfterBump);
        var service = new AnalyticsConsentService(js, configuration);
        js.Service = service;
        return await service.DeclineOrRevokeAsync();
    }

    private static string RecoveryDraftStorageKey(string ownerId, string retryKey)
    {
        static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        return $"spellbook.private-draft.v1.{Hash(ownerId)}.{Hash(retryKey)}";
    }

    private static bool HasAccountControlsSubscriber(AccountSessionBoundary boundary)
    {
        var handlers = typeof(AccountSessionBoundary)
            .GetField("SessionChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?
            .GetValue(boundary) as Delegate;
        return handlers?.GetInvocationList().Any(handler => handler.Target is AccountControls) == true;
    }

    private static string RefreshJson(AccountIdentity identity, object expiresIn, bool includeIssuer, bool includeSubject)
    {
        var claims = new Dictionary<string, object?>
        {
            ["aud"] = "https://spellbook.example/api",
            ["exp"] = Now.AddMinutes(10).ToUnixTimeSeconds()
        };
        if (includeIssuer)
            claims["iss"] = identity.Issuer;
        if (includeSubject)
            claims["sub"] = identity.Subject;
        var token = string.Join('.',
            Base64Url("""{"alg":"none"}"""),
            Base64Url(JsonSerializer.Serialize(claims)),
            Base64Url("signature"));
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["access_token"] = token,
            ["refresh_token"] = "rotated-refresh-token",
            ["token_type"] = "Bearer",
            ["expires_in"] = expiresIn
        });
    }

    private static string Base64Url(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class ScriptedJsRuntime(string payload) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            object? result = identifier == "spellbookAuthTransaction.take" ? payload : null;
            return ValueTask.FromResult(result is null ? default! : (TValue)result);
        }
    }

    private sealed class RacingConsentJs(string bumpOn, bool throwAfterBump) : IJSRuntime
    {
        public AnalyticsConsentService? Service { get; set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == bumpOn)
            {
                Service?.OnConsentStateChanged(null);
                if (throwAfterBump)
                    throw new JSException("superseded");
            }

            object? result = identifier switch
            {
                "spellbookPrivacy.configure" when !throwAfterBump => new AnalyticsConsentState(
                    Usage: true, Recordings: false, Decided: true, Configured: true, Active: true),
                "spellbookPrivacy.subscribe" => 1,
                "spellbookPrivacy.setConsent" or "spellbookPrivacy.revoke" or "spellbookPrivacy.track" => true,
                "spellbookPrivacy.read" => new AnalyticsConsentState(
                    Usage: true, Recordings: false, Decided: true, Configured: true, Active: true),
                _ => null
            };
            if (result is null || typeof(TValue).IsInstanceOfType(result) || (Nullable.GetUnderlyingType(typeof(TValue)) ?? typeof(TValue)).IsInstanceOfType(result))
                return ValueTask.FromResult(result is null ? default! : (TValue)result);
            return ValueTask.FromResult(default(TValue)!);
        }
    }

    private sealed class DictionaryJsRuntime : IJSRuntime
    {
        private readonly Dictionary<string, string?> values = new(StringComparer.Ordinal);
        private string[] keys = [];
        public List<(string Identifier, object?[] Arguments)> Invocations { get; } = [];

        public void SetKeys(string[] storageKeys) => keys = storageKeys;
        public void SetValue(string key, string? value) => values[key] = value;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Invocations.Add((identifier, args ?? []));
            object? result = identifier switch
            {
                "spellbookStorage.keys" => keys,
                "spellbookStorage.get" => values.GetValueOrDefault(args?[0]?.ToString() ?? ""),
                _ => null
            };
            return ValueTask.FromResult(result is null ? default! : (TValue)result);
        }
    }

    private sealed class MemoryLocalStore : ILocalDeckBackingStore, IRecoveryDraftBackingStore
    {
        public List<Deck> Decks { get; set; } = [];
        public List<PrivateDeckSyncService.RecoveryDraft> LoadedDrafts { get; set; } = [];
        public Exception? DeleteException { get; set; }

        public Task<List<Deck>> LoadDecksAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Decks.Select(deck => new Deck
            {
                Id = deck.Id,
                Name = deck.Name,
                Format = deck.Format,
                UpdatedUtc = deck.UpdatedUtc,
                Cards = deck.Cards
            }).ToList());

        public Task SaveDecksAsync(List<Deck> decks, CancellationToken cancellationToken = default)
        {
            Decks = decks;
            return Task.CompletedTask;
        }

        public Task ExportRecoveryBackupAsync(string? ownerHandle, string jsonPayload, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<PrivateDeckSyncService.RecoveryDraft>> LoadRecoveryDraftsAsync(
            string ownerId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PrivateDeckSyncService.RecoveryDraft>>(LoadedDrafts);

        public Task SaveRecoveryDraftAsync(
            string ownerId,
            PrivateDeckSyncService.RecoveryDraft draft,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task DeleteRecoveryDraftAsync(
            string ownerId,
            PrivateDeckSyncService.RecoveryDraft draft,
            CancellationToken cancellationToken = default)
        {
            if (DeleteException is not null)
                throw DeleteException;
            return Task.CompletedTask;
        }
    }

    private sealed class HookRepository(IPrivateDeckRepository inner) : IPrivateDeckRepository, IStreamingPrivateDeckExporter
    {
        public Func<Task<AccountDeletionResult>>? OnDeleteAll { get; set; }
        public Func<VerifiedOwnerContext, UserAccountExport>? ExportOverride { get; set; }
        public Func<VerifiedOwnerContext, AccountExportSummary>? StreamingOverride { get; set; }
        public Func<VerifiedOwnerContext, DeckWriteResult>? CreateOverride { get; set; }
        public Func<VerifiedOwnerContext, Task<DeckWriteResult>>? CreateOverrideAsync { get; set; }
        public Func<Task<DeckPageResult>>? OnList { get; set; }

        public Task<DeckPageResult> ListAsync(VerifiedOwnerContext? owner, DeckPageRequest? page = null, CancellationToken cancellationToken = default) =>
            OnList is null ? inner.ListAsync(owner, page, cancellationToken) : OnList();

        public Task<StoredDeckEnvelope?> GetAsync(VerifiedOwnerContext? owner, Guid deckId, CancellationToken cancellationToken = default) =>
            inner.GetAsync(owner, deckId, cancellationToken);

        public Task<DeckWriteResult> CreateAsync(VerifiedOwnerContext? owner, Deck deck, string? idempotencyKey = null, CancellationToken cancellationToken = default)
        {
            if (owner is not null && CreateOverrideAsync is not null)
                return CreateOverrideAsync(owner);
            if (owner is not null && CreateOverride is not null)
                return Task.FromResult(CreateOverride(owner));
            return inner.CreateAsync(owner, deck, idempotencyKey, cancellationToken);
        }

        public Task<DeckWriteResult> UpdateAsync(VerifiedOwnerContext? owner, Guid deckId, long expectedRevision, Deck deck, string? idempotencyKey = null, CancellationToken cancellationToken = default) =>
            inner.UpdateAsync(owner, deckId, expectedRevision, deck, idempotencyKey, cancellationToken);

        public Task<DeckDeleteResult> DeleteAsync(VerifiedOwnerContext? owner, Guid deckId, long expectedRevision, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(owner, deckId, expectedRevision, cancellationToken);

        public Task<UserAccountExport> ExportAllAsync(VerifiedOwnerContext? owner, CancellationToken cancellationToken = default) =>
            ExportOverride is null || owner is null
                ? inner.ExportAllAsync(owner, cancellationToken)
                : Task.FromResult(ExportOverride(owner));

        public async Task<AccountDeletionResult> DeleteAllForOwnerAsync(VerifiedOwnerContext? owner, bool confirmed, CancellationToken cancellationToken = default)
        {
            if (OnDeleteAll is not null)
                return await OnDeleteAll();
            return await inner.DeleteAllForOwnerAsync(owner, confirmed, cancellationToken);
        }

        public Task<AccountExportSummary> StreamExportAsync(
            VerifiedOwnerContext? owner,
            Func<StoredDeckEnvelope, CancellationToken, ValueTask> onDeck,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(StreamingOverride!(owner!));
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
