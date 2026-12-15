using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class AccountSessionCleanupTests
{
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.Parse("2026-12-05T12:00:00Z");

    private static OidcClientConfiguration CreateTestConfig() =>
        OidcClientConfiguration.Create(
            "https://auth.example.test/tenant/",
            "spellbook-public-spa",
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile");

    [TestMethod]
    public async Task SignOutAsyncRecordsTransactionStoreFailureAndPreventsStaleCallbackValidation()
    {
        var clock = new FixedTimeProvider(BaseTime);
        var store = new FaultyTransactionStore { FailNextClear = true };
        var boundary = new AccountSessionBoundary(CreateTestConfig(), clock, transactionStore: store);

        var staleRequest = await boundary.BeginSignInAsync("/settings");
        Assert.IsNotNull(staleRequest);

        var returnPath = await boundary.SignOutAsync("/settings");
        TestChecks.AreEqual("/settings", returnPath);
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        var cleanupError = TestChecks.IsType<JSException>(boundary.LastCleanupError);
        TestChecks.Contains("sessionStorage unavailable", cleanupError.Message);

        // Stale pre-signout transaction must be cleared and rejected rather than honored.
        var staleCallback = await boundary.ValidateCallbackAsync(
            new AuthCallbackParameters("stale-code", staleRequest.State));
        TestChecks.IsFalse(staleCallback.Succeeded);
        TestChecks.AreEqual("missing_request", staleCallback.ErrorCode);
        TestChecks.AreEqual(2, store.ClearAttempts);

        // A fresh sign-in after recovery succeeds normally and returns CodeVerifier and Nonce.
        var freshRequest = await boundary.BeginSignInAsync("/settings");
        Assert.IsNotNull(freshRequest);
        var freshCallback = await boundary.ValidateCallbackAsync(
            new AuthCallbackParameters("fresh-code", freshRequest.State));
        TestChecks.IsTrue(freshCallback.Succeeded);
        TestChecks.AreEqual("fresh-code", freshCallback.Code);
        TestChecks.AreEqual(freshRequest.CodeVerifier, freshCallback.CodeVerifier);
        TestChecks.AreEqual(freshRequest.Nonce, freshCallback.Nonce);
    }

    [TestMethod]
    public async Task ReloadedBoundaryRejectsStaleTransactionAfterSignOutClearFailureOrCancellation()
    {
        var clock = new FixedTimeProvider(BaseTime);
        var store = new FaultyTransactionStore { FailNextClear = true };
        var boundary = new AccountSessionBoundary(CreateTestConfig(), clock, transactionStore: store);

        var staleAfterClearError = await boundary.BeginSignInAsync("/settings");
        Assert.IsNotNull(staleAfterClearError);
        await boundary.SignOutAsync("/settings");

        // Simulate a full WASM reload creating a brand-new boundary with no in-memory flags.
        var reloadedAfterClearError = new AccountSessionBoundary(CreateTestConfig(), clock, transactionStore: store);
        var rejectedAfterClearError = await reloadedAfterClearError.ValidateCallbackAsync(
            new AuthCallbackParameters("stale-code", staleAfterClearError.State));
        TestChecks.IsFalse(rejectedAfterClearError.Succeeded);
        TestChecks.AreEqual("missing_request", rejectedAfterClearError.ErrorCode);

        // Repeat when SignOutAsync is cancelled during ClearAsync.
        var staleAfterCancel = await reloadedAfterClearError.BeginSignInAsync("/settings");
        Assert.IsNotNull(staleAfterCancel);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await TestChecks.ThrowsAsync<OperationCanceledException>(
            () => reloadedAfterClearError.SignOutAsync("/settings", cts.Token).AsTask());

        var reloadedAfterCancel = new AccountSessionBoundary(CreateTestConfig(), clock, transactionStore: store);
        var rejectedAfterCancel = await reloadedAfterCancel.ValidateCallbackAsync(
            new AuthCallbackParameters("stale-cancel-code", staleAfterCancel.State));
        TestChecks.IsFalse(rejectedAfterCancel.Succeeded);
        TestChecks.AreEqual("missing_request", rejectedAfterCancel.ErrorCode);

        // When RevokeAsync or ClearAsync fails with JSException or InvalidOperationException, LastCleanupError is recorded and sign-out completes.
        store.NextRevokeFailure = new JSException("revoke js unavailable");
        await reloadedAfterCancel.SignOutAsync("/settings");
        TestChecks.IsType<JSException>(reloadedAfterCancel.LastCleanupError);

        store.NextRevokeFailure = new InvalidOperationException("revoke state unavailable");
        store.NextClearFailure = new InvalidOperationException("clear state unavailable");
        await reloadedAfterCancel.SignOutAsync("/settings");
        TestChecks.IsType<InvalidOperationException>(reloadedAfterCancel.LastCleanupError);
    }

    [TestMethod]
    public async Task SignOutAsyncPropagatesCancellationAfterRevokingLocalSession()
    {
        var clock = new FixedTimeProvider(BaseTime);
        var store = new FaultyTransactionStore();
        var signal = new RecordingSessionSignal();
        var boundary = new AccountSessionBoundary(
            CreateTestConfig(),
            clock,
            transactionStore: store,
            sessionSignal: signal);
        var alice = AccountIdentity.Create("https://auth.example.test/tenant", "sub-alice", "Alice");
        boundary.CompleteSignIn(alice, BaseTime.AddMinutes(15));

        var notifications = 0;
        boundary.SessionChanged += () => notifications++;

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await TestChecks.ThrowsAsync<OperationCanceledException>(
            () => boundary.SignOutAsync("/settings", cts.Token).AsTask());

        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.AreEqual(1, notifications);
        TestChecks.Throws<UnauthorizedAccessException>(() => boundary.RequireAuthorizedOwner());
        TestChecks.AreEqual(1, signal.PublishCount);
    }

    [TestMethod]
    public void AccountSwitchCleanupFailureRevokesPriorUserRecordsErrorAndBlocksNewUserUntilCleared()
    {
        var clock = new FixedTimeProvider(BaseTime);
        var failWithJsException = false;
        var failWithInvalidOp = false;
        var boundary = new AccountSessionBoundary(
            CreateTestConfig(),
            clock,
            () =>
            {
                if (failWithJsException)
                    throw new JSException("js cache unavailable");
                if (failWithInvalidOp)
                    throw new InvalidOperationException("private cache write locked");
            });

        var alice = AccountIdentity.Create("https://auth.example.test/tenant", "sub-alice", "Alice");
        var bob = AccountIdentity.Create("https://auth.example.test/tenant", "sub-bob", "Bob");
        boundary.CompleteSignIn(alice, BaseTime.AddMinutes(30));

        var notifications = 0;
        boundary.SessionChanged += () => notifications++;

        failWithJsException = true;
        TestChecks.Throws<InvalidOperationException>(
            () => boundary.CompleteSignIn(bob, BaseTime.AddMinutes(30)));
        TestChecks.IsType<JSException>(boundary.LastCleanupError);

        failWithJsException = false;
        failWithInvalidOp = true;
        TestChecks.Throws<InvalidOperationException>(
            () => boundary.CompleteSignIn(bob, BaseTime.AddMinutes(30)));

        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.AreEqual(1, notifications);
        TestChecks.Throws<UnauthorizedAccessException>(() => boundary.RequireAuthorizedOwner());
        var error = TestChecks.IsType<InvalidOperationException>(boundary.LastCleanupError);
        TestChecks.Contains("private cache write locked", error.Message);

        failWithInvalidOp = false;
        var signedIn = boundary.CompleteSignIn(bob, BaseTime.AddMinutes(30));
        TestChecks.AreEqual(AccountSessionStatus.Authenticated, signedIn.Status);
        TestChecks.IsNull(boundary.LastCleanupError);
        TestChecks.AreEqual(bob.AccountKey, boundary.RequireAuthorizedOwner().AccountKey);
    }

    [TestMethod]
    public async Task SessionChangedSubscriberFailureDoesNotBlockOtherSubscribersAndRecordsError()
    {
        var clock = new FixedTimeProvider(BaseTime);
        var boundary = new AccountSessionBoundary(CreateTestConfig(), clock);
        var alice = AccountIdentity.Create("https://auth.example.test/tenant", "sub-alice", "Alice");

        Action failingSubscriber = () => throw new InvalidOperationException("listener disposed");
        Action jsFailingSubscriber = () => throw new JSException("interop disconnected");
        var healthyNotifications = 0;
        boundary.SessionChanged += failingSubscriber;
        boundary.SessionChanged += jsFailingSubscriber;
        boundary.SessionChanged += () => healthyNotifications++;

        boundary.CompleteSignIn(alice, BaseTime.AddMinutes(20));

        TestChecks.AreEqual(1, healthyNotifications);
        var error = TestChecks.IsType<JSException>(boundary.LastNotificationError);
        TestChecks.Contains("interop disconnected", error.Message);
        TestChecks.AreEqual(AccountSessionStatus.Authenticated, boundary.GetSession().Status);

        boundary.SessionChanged -= failingSubscriber;
        boundary.SessionChanged -= jsFailingSubscriber;
        await boundary.SignOutAsync();

        TestChecks.AreEqual(2, healthyNotifications);
        TestChecks.IsNull(boundary.LastNotificationError);
    }

    [TestMethod]
    public async Task InMemoryCallbackValidationWithoutTransactionStoreConsumesPendingRequestOnce()
    {
        var clock = new FixedTimeProvider(BaseTime);
        var boundary = new AccountSessionBoundary(CreateTestConfig(), clock);

        var request = await boundary.BeginSignInAsync("/settings");
        Assert.IsNotNull(request);

        var ok = await boundary.ValidateCallbackAsync(new AuthCallbackParameters("code-1", request.State));
        TestChecks.IsTrue(ok.Succeeded);
        TestChecks.AreEqual("code-1", ok.Code);
        TestChecks.AreEqual(request.CodeVerifier, ok.CodeVerifier);
        TestChecks.AreEqual(request.Nonce, ok.Nonce);

        var replay = await boundary.ValidateCallbackAsync(new AuthCallbackParameters("code-1", request.State));
        TestChecks.IsFalse(replay.Succeeded);
        TestChecks.AreEqual("missing_request", replay.ErrorCode);
    }

    [TestMethod]
    public void ReentrantCleanupCallbackReadingGetSessionDuringExpiryRunsOnceWithoutRecursion()
    {
        var clock = new FixedTimeProvider(BaseTime);
        AccountSessionBoundary? boundary = null;
        var cleanupCalls = 0;
        AccountSessionStatus? observedStatus = null;

        boundary = new AccountSessionBoundary(
            CreateTestConfig(),
            clock,
            () =>
            {
                cleanupCalls++;
                observedStatus = boundary!.GetSession().Status;
            });

        var alice = AccountIdentity.Create("https://auth.example.test/tenant", "sub-alice", "Alice");
        boundary.CompleteSignIn(alice, BaseTime.AddMinutes(5));

        clock.Advance(TimeSpan.FromMinutes(6));
        var session = boundary.GetSession();

        TestChecks.AreEqual(AccountSessionStatus.Expired, session.Status);
        TestChecks.AreEqual(AccountSessionStatus.Expired, observedStatus);
        TestChecks.AreEqual(1, cleanupCalls);
        TestChecks.Throws<UnauthorizedAccessException>(() => boundary.RequireAuthorizedOwner());
    }

    [TestMethod]
    public async Task DelayedSignInCompletionIsRejectedAfterSignOutOrAccountSwitch()
    {
        var clock = new FixedTimeProvider(BaseTime);
        var store = new FaultyTransactionStore();
        var boundary = new AccountSessionBoundary(CreateTestConfig(), clock, transactionStore: store);
        var alice = AccountIdentity.Create("https://auth.example.test/tenant", "sub-alice", "Alice");
        var bob = AccountIdentity.Create("https://auth.example.test/tenant", "sub-bob", "Bob");

        // Case 1: Sign-out after ValidateCallbackAsync invalidates an in-flight code exchange for Alice.
        var reqAlice1 = await boundary.BeginSignInAsync("/settings");
        Assert.IsNotNull(reqAlice1);
        var callbackAlice1 = await boundary.ValidateCallbackAsync(new AuthCallbackParameters("code-a1", reqAlice1.State));
        TestChecks.IsTrue(callbackAlice1.Succeeded);
        Assert.IsNotNull(callbackAlice1.SignInAttemptGeneration);

        await boundary.SignOutAsync("/settings");
        TestChecks.Throws<InvalidOperationException>(() =>
            boundary.CompleteSignIn(alice, BaseTime.AddMinutes(30), callbackAlice1.SignInAttemptGeneration));
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.Throws<UnauthorizedAccessException>(() => boundary.RequireAuthorizedOwner());

        // Case 2: A newer sign-in and completion for Bob rejects Alice's delayed in-flight completion.
        var reqAlice2 = await boundary.BeginSignInAsync("/settings");
        Assert.IsNotNull(reqAlice2);
        var callbackAlice2 = await boundary.ValidateCallbackAsync(new AuthCallbackParameters("code-a2", reqAlice2.State));
        TestChecks.IsTrue(callbackAlice2.Succeeded);

        var reqBob = await boundary.BeginSignInAsync("/settings");
        Assert.IsNotNull(reqBob);
        var callbackBob = await boundary.ValidateCallbackAsync(new AuthCallbackParameters("code-b", reqBob.State));
        TestChecks.IsTrue(callbackBob.Succeeded);
        boundary.CompleteSignIn(bob, BaseTime.AddMinutes(30), callbackBob.SignInAttemptGeneration);
        TestChecks.AreEqual(bob.AccountKey, boundary.RequireAuthorizedOwner().AccountKey);

        TestChecks.Throws<InvalidOperationException>(() =>
            boundary.CompleteSignIn(alice, BaseTime.AddMinutes(30), callbackAlice2.SignInAttemptGeneration));
        // Replaying Bob's already-completed generation is also rejected, while Bob remains authenticated.
        TestChecks.Throws<InvalidOperationException>(() =>
            boundary.CompleteSignIn(bob, BaseTime.AddMinutes(30), callbackBob.SignInAttemptGeneration));
        TestChecks.AreEqual(bob.AccountKey, boundary.RequireAuthorizedOwner().AccountKey);
    }

    private sealed class FixedTimeProvider(DateTimeOffset currentUtc) : TimeProvider
    {
        private DateTimeOffset nowUtc = currentUtc;
        public override DateTimeOffset GetUtcNow() => nowUtc;
        public void Advance(TimeSpan delta) => nowUtc += delta;
    }

    private sealed class FaultyTransactionStore : IPkceAuthRequestStore
    {
        private PkceAuthRequest? stored;
        private long savedGeneration;
        private long currentGeneration;

        public bool FailNextClear { get; set; }
        public Exception? NextClearFailure { get; set; }
        public Exception? NextRevokeFailure { get; set; }
        public int ClearAttempts { get; private set; }

        public ValueTask SaveAsync(PkceAuthRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            stored = request;
            savedGeneration = currentGeneration;
            return ValueTask.CompletedTask;
        }

        public ValueTask<PkceAuthRequest?> TakeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = savedGeneration == currentGeneration ? stored : null;
            stored = null;
            return ValueTask.FromResult(value);
        }

        public ValueTask ClearAsync(CancellationToken cancellationToken = default)
        {
            ClearAttempts++;
            cancellationToken.ThrowIfCancellationRequested();
            if (NextClearFailure is { } nextClearFailure)
            {
                NextClearFailure = null;
                throw nextClearFailure;
            }

            if (FailNextClear)
            {
                FailNextClear = false;
                throw new JSException("sessionStorage unavailable");
            }

            stored = null;
            return ValueTask.CompletedTask;
        }

        public ValueTask DiscardAsync(
            PkceAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            if (stored?.State == request.State)
                stored = null;
            return ValueTask.CompletedTask;
        }

        public ValueTask RevokeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (NextRevokeFailure is { } nextRevokeFailure)
            {
                NextRevokeFailure = null;
                throw nextRevokeFailure;
            }

            currentGeneration++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingSessionSignal : IAccountSessionSignal
    {
        private string? recoveryMarker;
        public int PublishCount { get; private set; }
        public Task SubscribeAsync(
            Func<Task> onRemoteSignOut,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public ValueTask<string> PublishSignOutAsync(
            CancellationToken cancellationToken = default)
        {
            PublishCount++;
            return ValueTask.FromResult("published-marker");
        }

        public ValueTask<string?> EnsureProviderLogoutRecoveryMarkerAsync(
            CancellationToken cancellationToken = default)
        {
            recoveryMarker ??= "recording-provider-logout-recovery";
            return ValueTask.FromResult<string?>(recoveryMarker);
        }
    }
}
