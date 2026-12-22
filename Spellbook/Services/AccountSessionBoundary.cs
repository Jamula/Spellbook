using Microsoft.JSInterop;

namespace Spellbook.Services;

public sealed class AccountSessionBoundary
{
    private const string ProviderLogoutCompletionFragmentPrefix =
        "spellbook-provider-logout-complete=";
    private const string GuestDefaultMessage = "Using Spellbook in guest mode. Decks stay in this browser.";
    private const string UnconfiguredMessage = "Account sign-in is unavailable in this release. Your local decks remain available in guest mode.";
    private const string ExpiredMessage = "Your session expired. Sign in again to access account features; local decks remain untouched.";
    private const string SignedOutMessage = "Signed out. Private account state was cleared; local guest decks were not deleted.";
    private static readonly TimeSpan RemoteSignOutCleanupWait = TimeSpan.FromSeconds(1);

    private OidcClientConfiguration? configuration;
    private readonly TimeProvider timeProvider;
    private readonly Action? onPrivateStateCleared;
    private readonly IPkceAuthRequestStore? transactionStore;
    private readonly OidcTokenClient? tokenClient;
    private readonly IAccountSessionSignal? sessionSignal;
    private Task crossTabSubscriptionTask;
    private bool crossTabSubscribed;
    private string? lastSuccessfulCrossTabPublishGeneration;
    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private readonly object revocationSync = new();
    private readonly List<Task> signOutRevocationTasks = [];
    private readonly List<Task> pendingCodeExchangeTasks = [];
    private readonly List<RetainedRefreshGrant> retainedRefreshGrants = [];
    private Task<bool>? pendingCleanupPersistenceTask;
    private bool ownsPendingCleanupRecovery;
    private bool pendingCleanupPersistenceFailed;
    private bool pendingCleanupRecoveryInitialized;
    private bool inheritedPendingCleanupRecovery;
    private long cleanupRecoveryGeneration;

    private AuthSessionState state = new(AccountSessionStatus.Guest, null, null, GuestDefaultMessage);
    private PkceAuthRequest? pendingRequest;
    private string? accessToken;
    private string? refreshToken;
    private ITimer? expiryTimer;
    private ITimer? refreshTimer;
    private bool pendingPrivateCleanup;
    private bool pendingTransactionCleanup;
    private long sessionGeneration;
    private long signInAttemptGeneration;
    private PendingProviderLogoutRequest? pendingProviderLogout;

    public AccountSessionBoundary(
        OidcClientConfiguration? configuration = null,
        TimeProvider? timeProvider = null,
        Action? onPrivateStateCleared = null,
        IPkceAuthRequestStore? transactionStore = null,
        bool storageEnabled = false,
        OidcTokenClient? tokenClient = null,
        IAccountSessionSignal? sessionSignal = null)
    {
        this.configuration = configuration;
        IsStorageEnabled = configuration is not null && storageEnabled;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.onPrivateStateCleared = onPrivateStateCleared;
        this.transactionStore = transactionStore;
        this.tokenClient = tokenClient;
        this.sessionSignal = sessionSignal;
        crossTabSubscriptionTask = sessionSignal is null ||
            configuration is null
            ? Task.CompletedTask
            : SubscribeToCrossTabSignOutAsync();
    }

    public sealed record PendingProviderLogoutRequest(
        Uri? LogoutUri,
        string ReturnPath,
        bool IsRemote,
        string? SignOutGeneration,
        bool IsInterruptedCleanupRecovery = false,
        bool IsRecoveryTakeover = false);

    public event Action? SessionChanged;

    public bool IsSignInConfigured => configuration is not null;

    public bool IsStorageEnabled { get; private set; }

    public OidcClientConfiguration? Configuration => configuration;

    public PendingProviderLogoutRequest? PendingProviderLogout => pendingProviderLogout;

    public void ApplyRuntimeConfig(RuntimeAuthConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var previousConfig = configuration;
        var previousRefreshToken = refreshToken;
        var previousAccountKey = state.Identity?.AccountKey;
        var nextConfig = config.Enabled ? config.OidcConfiguration : null;
        var nextStorage = nextConfig is not null && config.StorageEnabled;
        if (Equals(configuration, nextConfig) && IsStorageEnabled == nextStorage)
            return;

        var configChanged = !Equals(configuration, nextConfig);
        var replacingEstablishedOrDisabling =
            nextConfig is null || (configuration is not null && configChanged);

        configuration = nextConfig;
        IsStorageEnabled = nextStorage;

        if (replacingEstablishedOrDisabling)
        {
            sessionGeneration++;
            signInAttemptGeneration++;
            pendingRequest = null;
            if (transactionStore is not null)
            {
                pendingTransactionCleanup = true;
                EnsurePendingSignOutCleanupPersistence();
            }
            StopSessionTimers();
            if (state.Status == AccountSessionStatus.Authenticated ||
                accessToken is not null ||
                refreshToken is not null)
            {
                state = new AuthSessionState(
                    AccountSessionStatus.Guest,
                    null,
                    null,
                    nextConfig is null ? UnconfiguredMessage : GuestDefaultMessage);
                TryClearPrivateState();
            }

            if (previousConfig is not null && previousRefreshToken is not null)
                QueueRefreshTokenRevocation(
                    previousConfig,
                    previousRefreshToken,
                    previousAccountKey);
            QueueRetainedRefreshGrantsForRevocation();
        }

        NotifySessionChanged();
    }

    public string? GetAccessToken()
    {
        var current = GetSession();
        return current.Status == AccountSessionStatus.Authenticated ? accessToken : null;
    }

    public Uri? BuildLogoutUri(string? completionMarker = null)
    {
        if (configuration is null)
            return null;

        var returnUri = configuration.PostLogoutRedirectUri;
        if (!string.IsNullOrWhiteSpace(completionMarker))
        {
            var returnBuilder = new UriBuilder(returnUri)
            {
                Fragment =
                    $"{ProviderLogoutCompletionFragmentPrefix}{Uri.EscapeDataString(completionMarker)}"
            };
            returnUri = returnBuilder.Uri;
        }

        var query = $"client_id={Uri.EscapeDataString(configuration.ClientId)}&returnTo={Uri.EscapeDataString(returnUri.AbsoluteUri)}";
        return new Uri($"{configuration.Authority}/v2/logout?{query}", UriKind.Absolute);
    }

    public async ValueTask<Uri?> BuildLogoutUriAsync(
        CancellationToken cancellationToken = default)
    {
        string? completionMarker = null;
        if (sessionSignal is not null)
        {
            try
            {
                completionMarker =
                    await sessionSignal.EnsureProviderLogoutRecoveryMarkerAsync(
                        cancellationToken);
                if (string.IsNullOrWhiteSpace(completionMarker))
                {
                    LastCrossTabSignalError = new InvalidOperationException(
                        "The browser could not persist provider logout recovery state.");
                    return null;
                }
            }
            catch (Exception ex) when (
                ex is JSException or InvalidOperationException)
            {
                LastCrossTabSignalError = ex;
                return null;
            }
        }
        return BuildLogoutUri(completionMarker);
    }

    public Exception? LastCleanupError { get; private set; }

    public Exception? LastNotificationError { get; private set; }

    public Exception? LastCrossTabSignalError { get; private set; }

    public string? BackupUserIdentifier
    {
        get
        {
            var current = GetSession();
            if (current.Status != AccountSessionStatus.Authenticated || current.Identity is null)
                return null;

            return current.Identity.DisplayHandle ?? current.Identity.AccountKey[..12];
        }
    }

    public AuthSessionState GetSession()
    {
        ExpireIfDue();
        return state;
    }

    public async ValueTask<PkceAuthRequest?> BeginSignInAsync(
        string? returnUrl = null,
        CancellationToken cancellationToken = default)
    {
        var current = GetSession();
        if (pendingProviderLogout is not null)
        {
            state = current with
            {
                Message = "Provider logout is still pending. Complete logout before starting another sign-in."
            };
            NotifySessionChanged();
            return null;
        }

        if (configuration is null)
        {
            state = current with { Message = UnconfiguredMessage };
            NotifySessionChanged();
            return null;
        }

        var expectedConfiguration = configuration;
        var expectedAttemptGeneration = signInAttemptGeneration;
        var signOutMarker = sessionSignal is null
            ? null
            : await sessionSignal.GetSignOutMarkerAsync(cancellationToken);
        if (!IsSignInAttemptCurrent(
                expectedConfiguration,
                expectedAttemptGeneration))
        {
            return null;
        }

        var request = PkceAuthFlow.CreateAuthorizationRequest(
                expectedConfiguration,
                returnUrl,
                timeProvider.GetUtcNow())
            with { SignOutMarker = signOutMarker };

        var savedAttemptGeneration = ++signInAttemptGeneration;
        if (transactionStore is not null)
        {
            await transactionStore.SaveAsync(request, cancellationToken);
            if (!IsSignInAttemptCurrent(
                    expectedConfiguration,
                    savedAttemptGeneration))
            {
                await transactionStore.DiscardAsync(
                    request,
                    CancellationToken.None);
                return null;
            }
            pendingTransactionCleanup = false;
        }

        pendingRequest = request;
        return request;
    }

    private bool IsSignInAttemptCurrent(
        OidcClientConfiguration expectedConfiguration,
        long expectedAttemptGeneration) =>
        signInAttemptGeneration == expectedAttemptGeneration &&
        Equals(configuration, expectedConfiguration);

    public void DeferProviderLogout(Uri? logoutUri, string returnPath)
    {
        pendingProviderLogout = new PendingProviderLogoutRequest(
            logoutUri,
            SafeReturnUrl.Normalize(returnPath),
            IsRemote: false,
            SignOutGeneration: null);
    }

    public async Task<bool> RestorePendingProviderLogoutAsync(
        Uri? providerLogoutReturnUri = null)
    {
        if (sessionSignal is null)
            return true;

        try
        {
            var localPublication =
                await sessionSignal.GetLocalProviderLogoutPublicationAsync();
            var hasPendingLogout =
                await sessionSignal.HasPendingProviderLogoutAsync();
            var hasPendingCleanup =
                await sessionSignal.HasPendingSignOutCleanupAsync();
            lock (revocationSync)
            {
                if (hasPendingCleanup && !ownsPendingCleanupRecovery)
                {
                    inheritedPendingCleanupRecovery = true;
                    pendingCleanupRecoveryInitialized = true;
                }
            }
            var hasIncompleteLocalPublication =
                localPublication?.Completed == false;
            var hasCompletedLocalPublication =
                localPublication?.Completed == true;
            if (!hasPendingLogout &&
                !hasIncompleteLocalPublication &&
                !hasPendingCleanup)
            {
                var completedPublicationBelongsToPendingRequest =
                    hasCompletedLocalPublication &&
                    (pendingProviderLogout is null ||
                     string.Equals(
                         pendingProviderLogout.SignOutGeneration,
                         localPublication!.SignOutGeneration,
                         StringComparison.Ordinal));
                if (completedPublicationBelongsToPendingRequest ||
                    pendingProviderLogout is
                    {
                        IsRemote: true
                    } or
                    {
                        IsRecoveryTakeover: true
                    })
                {
                    var completedRecoveryMarker =
                        await sessionSignal
                            .GetProviderLogoutRecoveryMarkerAsync();
                    if (!string.IsNullOrWhiteSpace(completedRecoveryMarker) &&
                        !await sessionSignal
                            .ConsumeProviderLogoutRecoveryMarkerAsync(
                                completedRecoveryMarker))
                    {
                        return false;
                    }
                    pendingProviderLogout = null;
                }
                return true;
            }

            var sharedCompletionMarker = hasPendingLogout
                ? await sessionSignal.GetSignOutMarkerAsync()
                : string.Empty;
            var isInterruptedCleanupRecovery =
                hasPendingCleanup &&
                !hasPendingLogout &&
                !hasIncompleteLocalPublication;
            var localGeneration = localPublication?.SignOutGeneration;
            var recoveryMarker =
                await sessionSignal
                    .GetProviderLogoutRecoveryMarkerAsync();
            var hasMatchingLocalPublication =
                hasPendingLogout &&
                localPublication is not null &&
                string.Equals(
                    localGeneration,
                    sharedCompletionMarker,
                    StringComparison.Ordinal);
            var isRecoveryTakeover =
                hasPendingLogout &&
                !hasMatchingLocalPublication &&
                !string.IsNullOrWhiteSpace(recoveryMarker);
            var isRemote =
                hasPendingLogout &&
                !hasMatchingLocalPublication &&
                !isRecoveryTakeover;
            var signOutGeneration =
                !string.IsNullOrWhiteSpace(sharedCompletionMarker)
                    ? sharedCompletionMarker
                    : hasIncompleteLocalPublication
                        ? localGeneration
                        : null;
            if (isRemote)
                recoveryMarker = null;
            if (string.IsNullOrWhiteSpace(recoveryMarker) &&
                !isRemote &&
                !isInterruptedCleanupRecovery &&
                (hasPendingLogout || hasIncompleteLocalPublication) &&
                !IsProviderLogoutCompletionAttempt(
                    providerLogoutReturnUri))
            {
                recoveryMarker =
                    await sessionSignal
                        .EnsureProviderLogoutRecoveryMarkerAsync();
            }
            var completionMarker = recoveryMarker ?? signOutGeneration;
            if (string.IsNullOrWhiteSpace(completionMarker))
            {
                if (hasPendingCleanup)
                {
                    pendingProviderLogout = new PendingProviderLogoutRequest(
                        null,
                        "/settings",
                        IsRemote: false,
                        SignOutGeneration: null,
                        IsInterruptedCleanupRecovery:
                            isInterruptedCleanupRecovery);
                    return !IsProviderLogoutCompletionAttempt(
                        providerLogoutReturnUri);
                }
                return false;
            }

            if (IsProviderLogoutCompletion(
                    providerLogoutReturnUri,
                    completionMarker))
            {
                if (!string.Equals(
                        recoveryMarker,
                        completionMarker,
                        StringComparison.Ordinal) &&
                    !isInterruptedCleanupRecovery &&
                    !isRemote &&
                    localPublication is not null)
                {
                    LastCrossTabSignalError = new InvalidOperationException(
                        "Provider logout returned without the tab-scoped recovery marker.");
                    return false;
                }
                if (isInterruptedCleanupRecovery)
                {
                    pendingProviderLogout = new PendingProviderLogoutRequest(
                        null,
                        "/settings",
                        IsRemote: false,
                        SignOutGeneration: null,
                        IsInterruptedCleanupRecovery: true);
                    LastCrossTabSignalError = new InvalidOperationException(
                        "Provider logout returned, but the interrupted token revocation is still unresolved.");
                    return false;
                }
                if (hasPendingCleanup)
                {
                    var isRemoteCompletion = hasPendingLogout &&
                        (localPublication is null ||
                         !string.Equals(
                             localPublication.SignOutGeneration,
                             completionMarker,
                             StringComparison.Ordinal));
                    pendingProviderLogout = new PendingProviderLogoutRequest(
                        null,
                        "/settings",
                        isRemoteCompletion,
                        completionMarker,
                        IsRecoveryTakeover: isRecoveryTakeover);
                    LastCrossTabSignalError = new InvalidOperationException(
                        "Provider logout returned before refresh-token revocation was confirmed.");
                    return false;
                }
                if (hasPendingLogout &&
                    !await ClearPendingProviderLogoutAsync(
                        signOutGeneration,
                        recoveryMarker))
                    return false;
                pendingProviderLogout = null;
                return true;
            }

            if (isRemote && pendingProviderLogout?.IsRemote == false)
                return true;

            if (pendingProviderLogout?.IsRemote != false ||
                !string.Equals(
                    pendingProviderLogout.SignOutGeneration,
                    completionMarker,
                    StringComparison.Ordinal))
            {
                pendingProviderLogout = new PendingProviderLogoutRequest(
                    isRemote || (hasPendingCleanup && !isInterruptedCleanupRecovery)
                        ? null
                        : BuildLogoutUri(completionMarker),
                    "/settings",
                    isRemote,
                    signOutGeneration,
                    IsInterruptedCleanupRecovery:
                        isInterruptedCleanupRecovery,
                    IsRecoveryTakeover: isRecoveryTakeover);
                if (!isRemote && hasCompletedLocalPublication)
                {
                    lastSuccessfulCrossTabPublishGeneration =
                        signOutGeneration;
                }
            }
            return !IsProviderLogoutCompletionAttempt(
                providerLogoutReturnUri);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        {
            LastCrossTabSignalError = ex;
            return false;
        }
    }

    public async Task<bool> ClearPendingProviderLogoutAsync(
        string? expectedSignOutGeneration = null,
        string? expectedRecoveryMarker = null)
    {
        if (sessionSignal is null)
        {
            pendingProviderLogout = null;
            return true;
        }

        try
        {
            expectedSignOutGeneration ??=
                await sessionSignal.GetSignOutMarkerAsync();
            var hasPendingLogout =
                await sessionSignal.HasPendingProviderLogoutAsync();
            var localPublication =
                await sessionSignal.GetLocalProviderLogoutPublicationAsync();
            var recoveryMarker =
                await sessionSignal.GetProviderLogoutRecoveryMarkerAsync();
            var ownsPublication =
                (hasPendingLogout ||
                 !string.IsNullOrWhiteSpace(recoveryMarker)) &&
                (string.Equals(
                     lastSuccessfulCrossTabPublishGeneration,
                     expectedSignOutGeneration,
                     StringComparison.Ordinal) ||
                 localPublication is { Completed: true } &&
                 string.Equals(
                     localPublication.SignOutGeneration,
                     expectedSignOutGeneration,
                     StringComparison.Ordinal) ||
                 pendingProviderLogout?.IsRecoveryTakeover == true &&
                 string.Equals(
                     pendingProviderLogout.SignOutGeneration,
                     expectedSignOutGeneration,
                     StringComparison.Ordinal) ||
                 pendingProviderLogout?.IsInterruptedCleanupRecovery == true &&
                 !string.IsNullOrWhiteSpace(recoveryMarker) &&
                 (expectedRecoveryMarker is null ||
                  string.Equals(
                      recoveryMarker,
                      expectedRecoveryMarker,
                      StringComparison.Ordinal)));
            if (!ownsPublication)
            {
                LastCrossTabSignalError = new InvalidOperationException(
                    "Only the tab that published this provider logout can clear it.");
                return false;
            }
            if (await sessionSignal.HasPendingSignOutCleanupAsync())
            {
                LastCrossTabSignalError = new InvalidOperationException(
                    "Provider logout cannot be cleared before refresh-token revocation completes.");
                return false;
            }
            if (expectedRecoveryMarker is not null &&
                !string.Equals(
                    recoveryMarker,
                    expectedRecoveryMarker,
                    StringComparison.Ordinal))
            {
                LastCrossTabSignalError = new InvalidOperationException(
                    "The provider logout recovery marker changed during finalization.");
                return false;
            }
            if (hasPendingLogout &&
                !await sessionSignal.ClaimPendingProviderLogoutAsync(
                    expectedSignOutGeneration))
            {
                LastCrossTabSignalError = new InvalidOperationException(
                    "Another browser tab already owns provider logout recovery.");
                return false;
            }
            if (!await sessionSignal.ClearPendingProviderLogoutAsync(
                    expectedSignOutGeneration))
            {
                return false;
            }
            if (!string.IsNullOrWhiteSpace(recoveryMarker) &&
                !await sessionSignal.ConsumeProviderLogoutRecoveryMarkerAsync(
                    recoveryMarker))
            {
                return false;
            }
            pendingProviderLogout = null;
            LastCrossTabSignalError = null;
            return true;
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        {
            LastCrossTabSignalError = ex;
            return false;
        }
    }

    public PendingProviderLogoutRequest? TakePendingProviderLogout()
    {
        var pending = pendingProviderLogout;
        pendingProviderLogout = null;
        return pending;
    }

    public async ValueTask<AuthCallbackResult> ValidateCallbackAsync(
        AuthCallbackParameters callback,
        CancellationToken cancellationToken = default)
    {
        var expectedAttemptGeneration = signInAttemptGeneration;
        PkceAuthRequest? currentPending;
        if (transactionStore is null)
        {
            currentPending = pendingRequest;
        }
        else if (pendingTransactionCleanup)
        {
            await transactionStore.ClearAsync(cancellationToken);
            pendingTransactionCleanup = false;
            currentPending = null;
        }
        else
        {
            currentPending = await transactionStore.TakeAsync(cancellationToken);
        }

        if (expectedAttemptGeneration != signInAttemptGeneration)
        {
            pendingRequest = null;
            return new AuthCallbackResult(
                false,
                null,
                "/",
                "superseded_request",
                "Sign-in was superseded before the callback could be verified. Start sign-in again.");
        }

        pendingRequest = null;
        var result = PkceAuthFlow.ValidateCallback(currentPending, callback, timeProvider.GetUtcNow());
        if (!result.Succeeded)
        {
            state = GetSession() with { Message = result.Message };
            NotifySessionChanged();
            return result;
        }

        var attemptGeneration = ++signInAttemptGeneration;
        return result with { SignInAttemptGeneration = attemptGeneration };
    }

    public AuthSessionState CompleteSignIn(
        AccountIdentity identity,
        DateTimeOffset expiresAtUtc,
        long? signInAttemptGeneration = null,
        string? accessToken = null,
        string? refreshToken = null,
        OidcClientConfiguration? exchangeConfiguration = null)
    {
        ArgumentNullException.ThrowIfNull(identity);
        GetSession();

        var generationMismatch =
            signInAttemptGeneration is { } expectedGeneration &&
            expectedGeneration != this.signInAttemptGeneration;
        var configurationMismatch =
            exchangeConfiguration is not null &&
            !Equals(exchangeConfiguration, configuration);
        if (generationMismatch || configurationMismatch)
        {
            if (exchangeConfiguration is not null && refreshToken is not null)
                QueueRefreshTokenRevocation(exchangeConfiguration, refreshToken, identity.AccountKey);
            throw new InvalidOperationException("Sign-in attempt was superseded or invalidated before completion.");
        }

        var now = timeProvider.GetUtcNow();
        if (expiresAtUtc <= now)
        {
            QueueIssuedRefreshTokenRevocation(exchangeConfiguration, refreshToken, identity.AccountKey);
            throw new InvalidOperationException("Cannot start an account session with an already expired token.");
        }

        if (pendingPrivateCleanup && !TryClearPrivateState())
        {
            QueueIssuedRefreshTokenRevocation(exchangeConfiguration, refreshToken, identity.AccountKey);
            throw new InvalidOperationException("Private account state could not be cleared; sign-in is blocked.");
        }

        if (state.Identity is not null &&
            !string.Equals(state.Identity.AccountKey, identity.AccountKey, StringComparison.Ordinal))
        {
            var previousConfig = configuration;
            var previousRefreshToken = this.refreshToken;
            var previousAccountKey = state.Identity.AccountKey;
            StopSessionTimers();
            state = new AuthSessionState(AccountSessionStatus.Guest, null, null, GuestDefaultMessage);
            if (!TryClearPrivateState())
            {
                QueueIssuedRefreshTokenRevocation(exchangeConfiguration, refreshToken, identity.AccountKey);
                if (previousConfig is not null && previousRefreshToken is not null)
                    QueueRefreshTokenRevocation(
                        previousConfig,
                        previousRefreshToken,
                        previousAccountKey);
                QueueRetainedRefreshGrantsForRevocation();
                NotifySessionChanged();
                throw new InvalidOperationException("Private account state could not be cleared; sign-in is blocked.");
            }
            if (previousConfig is not null && previousRefreshToken is not null)
                QueueRefreshTokenRevocation(
                    previousConfig,
                    previousRefreshToken,
                    previousAccountKey);
            QueueRetainedRefreshGrantsForRevocation();
        }

        sessionGeneration++;
        this.signInAttemptGeneration++;
        pendingRequest = null;
        var replacedRefreshToken = this.refreshToken;
        var replacedIdentity = state.Identity;
        var replacedConfiguration = configuration;
        this.accessToken = string.IsNullOrWhiteSpace(accessToken) ? null : accessToken.Trim();
        this.refreshToken = string.IsNullOrWhiteSpace(refreshToken) ? null : refreshToken;
        state = new AuthSessionState(
            AccountSessionStatus.Authenticated,
            identity,
            expiresAtUtc,
            $"Signed in as {identity.PublicLabel}.");
        if (replacedConfiguration is not null &&
            replacedIdentity is not null &&
            string.Equals(replacedIdentity.AccountKey, identity.AccountKey, StringComparison.Ordinal) &&
            replacedRefreshToken is not null &&
            !string.Equals(replacedRefreshToken, refreshToken, StringComparison.Ordinal))
        {
            QueueRefreshTokenRevocation(
                replacedConfiguration,
                replacedRefreshToken,
                replacedIdentity.AccountKey);
        }
        ScheduleSessionTimer(expiresAtUtc);
        NotifySessionChanged();
        return state;
    }

    public IDisposable TrackPendingCodeExchange()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (revocationSync)
        {
            pendingCodeExchangeTasks.Add(completion.Task);
        }

        return new PendingCodeExchangeTracker(this, completion);
    }

    public async Task<bool> RefreshSessionAsync(CancellationToken cancellationToken = default)
    {
        var expectedGeneration = sessionGeneration;
        await refreshGate.WaitAsync(cancellationToken);
        try
        {
            if (expectedGeneration != sessionGeneration)
                return false;

            var current = GetSession();
            var currentConfig = configuration;
            var currentRefreshToken = refreshToken;
            if (tokenClient is null ||
                currentConfig is not { } ||
                !currentConfig.UsesRefreshTokens ||
                current.Status != AccountSessionStatus.Authenticated ||
                current.Identity is null ||
                string.IsNullOrWhiteSpace(currentRefreshToken))
            {
                return false;
            }

            TokenExchangeResult refreshed;
            try
            {
                refreshed = await tokenClient.RefreshTokenAsync(
                    currentConfig,
                    currentRefreshToken,
                    current.Identity,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                if (expectedGeneration == sessionGeneration)
                    ExpireAfterRefreshFailure();
                throw;
            }

            ExpireIfDue();
            if (expectedGeneration != sessionGeneration)
            {
                var refreshTokenToRevoke =
                    refreshed.RefreshToken ?? (!refreshed.Succeeded ? currentRefreshToken : null);
                if (refreshTokenToRevoke is { })
                    QueueRefreshTokenRevocation(
                        currentConfig,
                        refreshTokenToRevoke,
                        current.Identity.AccountKey);
                return false;
            }

            if (current.ExpiresAtUtc is not { } expiresAtUtc ||
                expiresAtUtc <= timeProvider.GetUtcNow())
            {
                if (refreshed.RefreshToken is { } returnedRefreshToken)
                    QueueRefreshTokenRevocation(
                        currentConfig,
                        returnedRefreshToken,
                        current.Identity.AccountKey);
                ExpireIfDue();
                return false;
            }

            if (!refreshed.Succeeded ||
                state.Status != AccountSessionStatus.Authenticated ||
                state.Identity is null ||
                !string.Equals(state.Identity.AccountKey, current.Identity.AccountKey, StringComparison.Ordinal) ||
                refreshed.Identity is null ||
                refreshed.AccessToken is null ||
                refreshed.RefreshToken is null ||
                refreshed.ExpiresAtUtc is null ||
                !string.Equals(refreshed.Identity.AccountKey, current.Identity.AccountKey, StringComparison.Ordinal))
            {
                if (refreshed.RefreshToken is { } rejectedRefreshToken)
                    QueueRefreshTokenRevocation(
                        currentConfig,
                        rejectedRefreshToken,
                        refreshed.RevocationAccountKey ?? current.Identity.AccountKey);
                if (state.Status == AccountSessionStatus.Authenticated)
                    ExpireAfterRefreshFailure();
                return false;
            }

            accessToken = refreshed.AccessToken;
            refreshToken = refreshed.RefreshToken;
            state = current with
            {
                ExpiresAtUtc = refreshed.ExpiresAtUtc,
                Message = $"Signed in as {current.Identity.PublicLabel}."
            };
            ScheduleSessionTimer(refreshed.ExpiresAtUtc.Value);
            NotifySessionChanged();
            return true;
        }
        finally
        {
            refreshGate.Release();
        }
    }

    public async ValueTask<string> SignOutAsync(
        string? returnUrl = null,
        CancellationToken cancellationToken = default)
    {
        return await SignOutCoreAsync(
            returnUrl,
            cancellationToken,
            publishCrossTab: true);
    }

    private async ValueTask<string> SignOutCoreAsync(
        string? returnUrl,
        CancellationToken cancellationToken,
        bool publishCrossTab)
    {
        bool hasRetainedRevocationWork;
        bool hasPendingCodeExchangeWork;
        lock (revocationSync)
        {
            hasRetainedRevocationWork = retainedRefreshGrants.Count > 0;
            hasPendingCodeExchangeWork = pendingCodeExchangeTasks.Count > 0;
        }
        var hadRevocationWork =
            hasPendingCodeExchangeWork ||
            tokenClient is not null &&
            (refreshToken is not null || hasRetainedRevocationWork);
        if (hadRevocationWork)
            EnsurePendingSignOutCleanupPersistence();
        var revocationConfiguration = configuration;
        var refreshTokenToRevoke = refreshToken;
        var revocationAccountKey = state.Identity?.AccountKey;

        sessionGeneration++;
        signInAttemptGeneration++;
        pendingRequest = null;
        StopSessionTimers();
        state = new AuthSessionState(AccountSessionStatus.Guest, null, null, SignedOutMessage);
        TryClearPrivateState();
        if (revocationConfiguration is { } && refreshTokenToRevoke is { })
            QueueRefreshTokenRevocation(
                revocationConfiguration,
                refreshTokenToRevoke,
                revocationAccountKey);
        QueueRetainedRefreshGrantsForRevocation();
        NotifySessionChanged();

        if (transactionStore is not null)
        {
            pendingTransactionCleanup = true;
            EnsurePendingSignOutCleanupPersistence();
            try
            {
                await transactionStore.RevokeAsync(CancellationToken.None);
            }
            catch (JSException ex)
            {
                LastCleanupError = ex;
            }
            catch (InvalidOperationException ex)
            {
                LastCleanupError = ex;
            }

            try
            {
                await transactionStore.ClearAsync(cancellationToken);
                pendingTransactionCleanup = false;
            }
            catch (OperationCanceledException)
            {
                if (publishCrossTab)
                {
                    await PublishCrossTabSignOutAsync();
                }
                else if (!await PersistPendingSignOutCleanupAsync())
                {
                    throw new InvalidOperationException(
                        "The browser could not persist sign-out cleanup recovery state.");
                }
                throw;
            }
            catch (JSException ex)
            {
                LastCleanupError = ex;
            }
            catch (InvalidOperationException ex)
            {
                LastCleanupError = ex;
            }
        }

        if (publishCrossTab)
            await PublishCrossTabSignOutAsync();

        await ClearPendingSignOutCleanupWhenWorkCompletesAsync(
            Task.CompletedTask);
        return SafeReturnUrl.Normalize(returnUrl);
    }

    private async Task SubscribeToCrossTabSignOutAsync()
    {
        try
        {
            await sessionSignal!.SubscribeAsync(HandleRemoteSignOutAsync);
            crossTabSubscribed = true;
            LastCrossTabSignalError = null;
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        {
            LastCrossTabSignalError = ex;
        }
    }

    public async Task<bool> RetryCrossTabSignOutAsync()
    {
        if (sessionSignal is null)
            return true;

        try
        {
            return await RetryCrossTabSignOutCoreAsync();
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        {
            LastCrossTabSignalError = ex;
            return false;
        }
    }

    private async Task<bool> RetryCrossTabSignOutCoreAsync()
    {
        var signal = sessionSignal!;
        if (!await EnsureCrossTabSubscriptionAsync())
            return false;
        if (pendingProviderLogout is { } pending)
        {
            if (pending.IsRemote)
            {
                var expectedGeneration =
                    await signal.GetSignOutMarkerAsync();
                if (!await signal.HasPendingProviderLogoutAsync())
                {
                    pendingProviderLogout = null;
                    return true;
                }
                if (pending.SignOutGeneration is null ||
                    !string.Equals(
                        pending.SignOutGeneration,
                        expectedGeneration,
                        StringComparison.Ordinal))
                {
                    return true;
                }
                return await PrepareProviderLogoutTakeoverAsync(
                    pending,
                    expectedGeneration,
                    replaceRecoveryMarker: true);
            }
            if (pending.IsRecoveryTakeover)
            {
                var expectedGeneration =
                    await signal.GetSignOutMarkerAsync();
                return await PrepareProviderLogoutTakeoverAsync(
                    pending,
                    expectedGeneration,
                    replaceRecoveryMarker: false);
            }
            if (pending.IsInterruptedCleanupRecovery)
            {
                var recoveryMarker =
                    await signal
                        .EnsureProviderLogoutRecoveryMarkerAsync();
                if (string.IsNullOrWhiteSpace(recoveryMarker))
                    return false;

                pendingProviderLogout = pending with
                {
                    LogoutUri = BuildLogoutUri(recoveryMarker),
                    SignOutGeneration = null
                };
                return true;
            }
            var currentGeneration =
                await signal.GetSignOutMarkerAsync();
            var canReuseSuccessfulPublication =
                pending.SignOutGeneration is not null &&
                string.Equals(
                    pending.SignOutGeneration,
                    currentGeneration,
                    StringComparison.Ordinal) &&
                string.Equals(
                    lastSuccessfulCrossTabPublishGeneration,
                    currentGeneration,
                    StringComparison.Ordinal);
            var published =
                canReuseSuccessfulPublication ||
                await PublishCrossTabSignOutAsync();
            if (!published)
                return false;
            var signOutGeneration =
                await signal.GetSignOutMarkerAsync();
            var completionMarker =
                await signal.EnsureProviderLogoutRecoveryMarkerAsync();
            if (string.IsNullOrWhiteSpace(completionMarker))
                return false;
            pendingProviderLogout = pending with
            {
                LogoutUri = BuildLogoutUri(completionMarker),
                SignOutGeneration = signOutGeneration
            };
            return true;
        }

        return await PublishCrossTabSignOutAsync();
    }

    private async Task<bool> PrepareProviderLogoutTakeoverAsync(
        PendingProviderLogoutRequest pending,
        string expectedSignOutGeneration,
        bool replaceRecoveryMarker)
    {
        var recoveryMarker =
            await sessionSignal!.GetProviderLogoutRecoveryMarkerAsync();
        var hasPendingLogout =
            await sessionSignal.HasPendingProviderLogoutAsync();
        var currentGeneration =
            await sessionSignal.GetSignOutMarkerAsync();
        if (!hasPendingLogout)
        {
            if (!string.IsNullOrWhiteSpace(recoveryMarker) &&
                !await sessionSignal.ConsumeProviderLogoutRecoveryMarkerAsync(
                    recoveryMarker))
            {
                return false;
            }
            pendingProviderLogout = null;
            return true;
        }
        if (string.IsNullOrWhiteSpace(expectedSignOutGeneration) ||
            !string.Equals(
                pending.SignOutGeneration,
                expectedSignOutGeneration,
                StringComparison.Ordinal) ||
            !string.Equals(
                expectedSignOutGeneration,
                currentGeneration,
                StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(recoveryMarker) &&
                !await sessionSignal.ConsumeProviderLogoutRecoveryMarkerAsync(
                    recoveryMarker))
            {
                return false;
            }
            pendingProviderLogout = pending with
            {
                LogoutUri = null,
                IsRemote = true,
                SignOutGeneration = currentGeneration,
                IsRecoveryTakeover = false
            };
            return true;
        }

        if (!await sessionSignal.ClaimPendingProviderLogoutAsync(
                expectedSignOutGeneration))
        {
            LastCrossTabSignalError = new InvalidOperationException(
                "Another browser tab already owns provider logout recovery.");
            return false;
        }

        if (replaceRecoveryMarker &&
            !string.IsNullOrWhiteSpace(recoveryMarker) &&
            !await sessionSignal.ConsumeProviderLogoutRecoveryMarkerAsync(
                recoveryMarker))
        {
            return false;
        }
        if (replaceRecoveryMarker ||
            string.IsNullOrWhiteSpace(recoveryMarker))
        {
            recoveryMarker =
                await sessionSignal.EnsureProviderLogoutRecoveryMarkerAsync();
        }
        if (string.IsNullOrWhiteSpace(recoveryMarker))
            return false;

        currentGeneration =
            await sessionSignal.GetSignOutMarkerAsync();
        if (!await sessionSignal.HasPendingProviderLogoutAsync() ||
            !string.Equals(
                expectedSignOutGeneration,
                currentGeneration,
                StringComparison.Ordinal))
        {
            if (!await sessionSignal.ConsumeProviderLogoutRecoveryMarkerAsync(
                    recoveryMarker))
            {
                return false;
            }
            pendingProviderLogout = pending with
            {
                LogoutUri = null,
                IsRemote = true,
                SignOutGeneration = currentGeneration,
                IsRecoveryTakeover = false
            };
            return true;
        }

        pendingProviderLogout = pending with
        {
            LogoutUri = BuildLogoutUri(recoveryMarker),
            IsRemote = false,
            SignOutGeneration = expectedSignOutGeneration,
            IsRecoveryTakeover = true
        };
        return true;
    }

    public async Task<bool> EnsureCrossTabSubscriptionAsync()
    {
        if (sessionSignal is null)
            return true;
        if (crossTabSubscribed)
            return true;

        if (crossTabSubscriptionTask.IsCompleted)
            crossTabSubscriptionTask = SubscribeToCrossTabSignOutAsync();
        await crossTabSubscriptionTask;
        return crossTabSubscribed;
    }

    private async Task<bool> PublishCrossTabSignOutAsync()
    {
        if (sessionSignal is null)
            return true;

        if (!await EnsureCrossTabSubscriptionAsync())
            return false;
        if (!await PersistPendingSignOutCleanupAsync())
            return false;
        try
        {
            if (string.IsNullOrWhiteSpace(
                    await sessionSignal
                        .EnsureProviderLogoutRecoveryMarkerAsync()))
            {
                LastCrossTabSignalError = new InvalidOperationException(
                    "The browser could not persist provider logout recovery state.");
                return false;
            }
        }
        catch (Exception ex) when (
            ex is JSException or InvalidOperationException)
        {
            LastCrossTabSignalError = ex;
            return false;
        }
        try
        {
            lastSuccessfulCrossTabPublishGeneration =
                await sessionSignal.PublishSignOutAsync(CancellationToken.None);
            if (crossTabSubscribed)
                LastCrossTabSignalError = null;
            return crossTabSubscribed;
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        {
            lastSuccessfulCrossTabPublishGeneration = null;
            LastCrossTabSignalError = ex;
            return false;
        }
    }

    private async Task HandleRemoteSignOutAsync()
    {
        await SignOutCoreAsync(
            "/",
            CancellationToken.None,
            publishCrossTab: false);
        await RestorePendingProviderLogoutAsync();
        var cleanupResult =
            await WaitForSignOutRevocationCoreAsync(
                RemoteSignOutCleanupWait,
                CancellationToken.None,
                retryPendingLocalCleanup: false);
        if (cleanupResult != SignOutCleanupResult.Completed ||
            pendingPrivateCleanup ||
            pendingTransactionCleanup)
        {
            throw new InvalidOperationException(
                $"Remote sign-out cleanup did not complete: {cleanupResult}.");
        }
    }

    public async Task<SignOutCleanupResult> WaitForSignOutRevocationAsync(
        TimeSpan maximumWait,
        CancellationToken cancellationToken = default) =>
        await WaitForSignOutRevocationCoreAsync(
            maximumWait,
            cancellationToken,
            retryPendingLocalCleanup: true);

    private async Task<SignOutCleanupResult> WaitForSignOutRevocationCoreAsync(
        TimeSpan maximumWait,
        CancellationToken cancellationToken,
        bool retryPendingLocalCleanup)
    {
        if (maximumWait <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maximumWait), "The maximum wait must be positive.");

        QueueRetainedRefreshGrantsForRevocation();
        Task[] initialCodeExchanges;
        Task[] initialRevocations;
        lock (revocationSync)
        {
            initialCodeExchanges = [.. pendingCodeExchangeTasks];
            initialRevocations = [.. signOutRevocationTasks];
        }
        var hasInMemoryWork =
            initialCodeExchanges.Length > 0 ||
            initialRevocations.Length > 0;
        bool ownsPendingRecovery;
        lock (revocationSync)
        {
            ownsPendingRecovery = ownsPendingCleanupRecovery;
        }

        if (!await PersistPendingSignOutCleanupAsync())
            return SignOutCleanupResult.Failed;
        lock (revocationSync)
        {
            if (pendingCleanupPersistenceFailed)
                return SignOutCleanupResult.Failed;
        }

        var hasPersistedRecovery = false;
        if (sessionSignal is not null)
        {
            try
            {
                hasPersistedRecovery =
                    await sessionSignal.HasPendingSignOutCleanupAsync();
            }
            catch (Exception ex) when (ex is JSException or InvalidOperationException)
            {
                LastCrossTabSignalError = ex;
                return SignOutCleanupResult.Failed;
            }
        }

        if (hasPersistedRecovery &&
            !hasInMemoryWork &&
            !ownsPendingRecovery)
        {
            return SignOutCleanupResult.RecoveryRequired;
        }

        using var timeout = new CancellationTokenSource(maximumWait, timeProvider);
        using var linkedCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await refreshGate.WaitAsync(linkedCancellation.Token);
            refreshGate.Release();

            if (retryPendingLocalCleanup &&
                !await RetryPendingLocalCleanupAsync(linkedCancellation.Token))
                return SignOutCleanupResult.Failed;

            Task[] pendingCodeExchanges;
            lock (revocationSync)
            {
                pendingCodeExchanges = [.. pendingCodeExchangeTasks];
            }

            if (pendingCodeExchanges.Length > 0)
                await Task.WhenAll(pendingCodeExchanges).WaitAsync(linkedCancellation.Token);

            Task[] revocations;
            lock (revocationSync)
            {
                signOutRevocationTasks.RemoveAll(static task => task.IsCompleted);
                revocations = [.. signOutRevocationTasks];
            }
            if (revocations.Length > 0 && tokenClient is not null)
                await Task.WhenAll(revocations).WaitAsync(linkedCancellation.Token);
            else if (revocations.Length > 0)
                return SignOutCleanupResult.RecoveryRequired;
            lock (revocationSync)
            {
                if (retainedRefreshGrants.Count > 0)
                    return SignOutCleanupResult.Failed;
            }
            if (pendingPrivateCleanup || pendingTransactionCleanup)
                return SignOutCleanupResult.Failed;

            bool cleanupOwned;
            lock (revocationSync)
            {
                cleanupOwned = ownsPendingCleanupRecovery;
            }
            if (!cleanupOwned)
                return await ClassifyUnownedCleanupAsync(linkedCancellation.Token);

            lock (revocationSync)
            {
                if (inheritedPendingCleanupRecovery)
                    return SignOutCleanupResult.RecoveryRequired;
            }
            return await ClearPendingSignOutCleanupAsync()
                ? SignOutCleanupResult.Completed
                : SignOutCleanupResult.Failed;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return SignOutCleanupResult.TimedOut;
        }
    }

    private async Task<SignOutCleanupResult> ClassifyUnownedCleanupAsync(
        CancellationToken cancellationToken)
    {
        if (sessionSignal is not null)
        {
            bool pending;
            try
            {
                pending = await sessionSignal.HasPendingSignOutCleanupAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is JSException or InvalidOperationException)
            {
                LastCrossTabSignalError = ex;
                return SignOutCleanupResult.Failed;
            }

            if (pending)
                return SignOutCleanupResult.RecoveryRequired;
        }

        lock (revocationSync)
        {
            if (ownsPendingCleanupRecovery ||
                pendingCleanupPersistenceFailed ||
                HasOutstandingCleanupWorkLocked())
            {
                return SignOutCleanupResult.Failed;
            }
        }

        return SignOutCleanupResult.Completed;
    }

    public void RevokeRejectedTokenGrant(
        OidcClientConfiguration revocationConfiguration,
        TokenExchangeResult rejectedExchange,
        string? revocationAccountKey = null)
    {
        ArgumentNullException.ThrowIfNull(revocationConfiguration);
        ArgumentNullException.ThrowIfNull(rejectedExchange);
        if (!rejectedExchange.Succeeded &&
            rejectedExchange.RefreshToken is { } rejectedRefreshToken)
        {
            QueueRefreshTokenRevocation(
                revocationConfiguration,
                rejectedRefreshToken,
                rejectedExchange.RevocationAccountKey ?? revocationAccountKey);
        }
    }

    private void QueueIssuedRefreshTokenRevocation(
        OidcClientConfiguration? revocationConfiguration,
        string? refreshTokenToRevoke,
        string revocationAccountKey)
    {
        if (revocationConfiguration is not null && refreshTokenToRevoke is not null)
            QueueRefreshTokenRevocation(
                revocationConfiguration,
                refreshTokenToRevoke,
                revocationAccountKey);
    }

    private void FinishPendingCodeExchange(TaskCompletionSource completion)
    {
        lock (revocationSync)
        {
            pendingCodeExchangeTasks.Remove(completion.Task);
            completion.TrySetResult();
        }
        _ = ClearPendingSignOutCleanupWhenWorkCompletesAsync(completion.Task);
    }

    private bool IsProviderLogoutCompletion(
        Uri? returnUri,
        string completionMarker)
    {
        if (configuration is null ||
            returnUri is null ||
            string.IsNullOrWhiteSpace(completionMarker))
        {
            return false;
        }

        var returnWithoutFragment = new UriBuilder(returnUri)
        {
            Fragment = string.Empty
        }.Uri;
        if (returnWithoutFragment != configuration.PostLogoutRedirectUri)
            return false;

        var fragment = Uri.UnescapeDataString(
            returnUri.Fragment.TrimStart('#'));
        return string.Equals(
            fragment,
            $"{ProviderLogoutCompletionFragmentPrefix}{completionMarker}",
            StringComparison.Ordinal);
    }

    private bool IsProviderLogoutCompletionAttempt(Uri? returnUri)
    {
        if (configuration is null || returnUri is null)
            return false;

        var returnWithoutFragment = new UriBuilder(returnUri)
        {
            Fragment = string.Empty
        }.Uri;
        return returnWithoutFragment == configuration.PostLogoutRedirectUri &&
               Uri.UnescapeDataString(returnUri.Fragment.TrimStart('#'))
                   .StartsWith(
                       ProviderLogoutCompletionFragmentPrefix,
                       StringComparison.Ordinal);
    }

    private sealed class PendingCodeExchangeTracker(
        AccountSessionBoundary boundary,
        TaskCompletionSource completion) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                boundary.FinishPendingCodeExchange(completion);
        }
    }

    private void QueueRefreshTokenRevocation(
        OidcClientConfiguration revocationConfiguration,
        string refreshTokenToRevoke,
        string? revocationAccountKey = null)
    {
        if (tokenClient is null || string.IsNullOrWhiteSpace(refreshTokenToRevoke))
            return;

        var revocation = RevokeRefreshTokenWhenSafeAsync(
            revocationConfiguration,
            refreshTokenToRevoke,
            revocationAccountKey);
        lock (revocationSync)
        {
            signOutRevocationTasks.Add(revocation);
        }
        EnsurePendingSignOutCleanupPersistence();
        _ = ClearPendingSignOutCleanupWhenWorkCompletesAsync(revocation);
    }

    private async Task RevokeRefreshTokenWhenSafeAsync(
        OidcClientConfiguration revocationConfiguration,
        string refreshTokenToRevoke,
        string? revocationAccountKey)
    {
        while (true)
        {
            Task[] pendingCodeExchanges;
            lock (revocationSync)
            {
                pendingCodeExchanges = [.. pendingCodeExchangeTasks];
            }

            if (pendingCodeExchanges.Length == 0)
                break;

            await Task.WhenAll(pendingCodeExchanges);
        }

        await refreshGate.WaitAsync();
        var replacementSessionSharesGrant =
            state.Status == AccountSessionStatus.Authenticated &&
            Equals(configuration, revocationConfiguration) &&
            (revocationAccountKey is null ||
             string.Equals(
                 state.Identity?.AccountKey,
                 revocationAccountKey,
                 StringComparison.Ordinal));
        refreshGate.Release();
        if (replacementSessionSharesGrant)
        {
            RetainRefreshGrant(
                revocationConfiguration,
                refreshTokenToRevoke,
                revocationAccountKey);
            return;
        }

        var revoked = await tokenClient!.RevokeRefreshTokenAsync(
            revocationConfiguration,
            refreshTokenToRevoke);
        if (!revoked)
            RetainRefreshGrant(
                revocationConfiguration,
                refreshTokenToRevoke,
                revocationAccountKey);
    }

    private void RetainRefreshGrant(
        OidcClientConfiguration revocationConfiguration,
        string refreshTokenToRevoke,
        string? revocationAccountKey)
    {
        lock (revocationSync)
        {
            if (retainedRefreshGrants.Any(grant =>
                    Equals(grant.Configuration, revocationConfiguration) &&
                    string.Equals(
                        grant.RefreshToken,
                        refreshTokenToRevoke,
                        StringComparison.Ordinal)))
            {
                return;
            }

            retainedRefreshGrants.Add(new RetainedRefreshGrant(
                revocationConfiguration,
                refreshTokenToRevoke,
                revocationAccountKey));
        }
        EnsurePendingSignOutCleanupPersistence();
    }

    private void EnsurePendingSignOutCleanupPersistence()
    {
        lock (revocationSync)
        {
            cleanupRecoveryGeneration++;
            ownsPendingCleanupRecovery = true;
            if (inheritedPendingCleanupRecovery)
                return;
            if (pendingCleanupPersistenceTask is null ||
                pendingCleanupPersistenceTask.IsCompleted &&
                pendingCleanupPersistenceFailed)
            {
                pendingCleanupPersistenceFailed = false;
                pendingCleanupPersistenceTask = sessionSignal is null
                    ? Task.FromResult(true)
                    : pendingCleanupRecoveryInitialized
                        ? MarkPendingSignOutCleanupAsync()
                        : InitializePendingSignOutCleanupAsync();
            }
        }
    }

    private async Task<bool> InitializePendingSignOutCleanupAsync()
    {
        var persisted = await sessionSignal!.HasPendingSignOutCleanupAsync();
        if (persisted)
        {
            lock (revocationSync)
            {
                pendingCleanupRecoveryInitialized = true;
                inheritedPendingCleanupRecovery = true;
            }
            return true;
        }

        if (!await MarkPendingSignOutCleanupAsync())
            return false;

        lock (revocationSync)
        {
            pendingCleanupRecoveryInitialized = true;
        }
        return true;
    }

    private async Task<bool> MarkPendingSignOutCleanupAsync() =>
        await sessionSignal!.MarkPendingSignOutCleanupAsync();

    private async Task<bool> PersistPendingSignOutCleanupAsync()
    {
        while (true)
        {
            Task<bool>? persistenceTask;
            lock (revocationSync)
            {
                persistenceTask = pendingCleanupPersistenceTask;
                if (persistenceTask is null && ownsPendingCleanupRecovery)
                {
                    pendingCleanupPersistenceFailed = false;
                    persistenceTask = inheritedPendingCleanupRecovery ||
                        sessionSignal is null
                        ? Task.FromResult(true)
                        : pendingCleanupRecoveryInitialized
                            ? MarkPendingSignOutCleanupAsync()
                            : InitializePendingSignOutCleanupAsync();
                    pendingCleanupPersistenceTask = persistenceTask;
                }
            }
            if (persistenceTask is null)
                return true;

            try
            {
                var persisted = await persistenceTask;
                lock (revocationSync)
                {
                    if (!ReferenceEquals(
                            pendingCleanupPersistenceTask,
                            persistenceTask))
                    {
                        continue;
                    }
                    if (persisted)
                    {
                        pendingCleanupPersistenceFailed = false;
                        return true;
                    }
                }
            }
            catch (Exception ex) when (
                ex is JSException or InvalidOperationException)
            {
                LastCrossTabSignalError = ex;
                lock (revocationSync)
                {
                    if (!ReferenceEquals(
                            pendingCleanupPersistenceTask,
                            persistenceTask))
                    {
                        continue;
                    }
                }
            }

            lock (revocationSync)
            {
                if (!ReferenceEquals(
                        pendingCleanupPersistenceTask,
                        persistenceTask))
                {
                    continue;
                }
                pendingCleanupPersistenceFailed = true;
                pendingCleanupPersistenceTask = null;
            }
            return false;
        }
    }

    private async Task<bool> ClearPendingSignOutCleanupAsync()
    {
        long expectedGeneration;
        lock (revocationSync)
        {
            // A concurrent completion callback may already have cleared recovery.
            // That is success, not a revocation failure, when no work remains.
            if (!ownsPendingCleanupRecovery)
            {
                return !inheritedPendingCleanupRecovery &&
                    !pendingCleanupPersistenceFailed &&
                    !HasOutstandingCleanupWorkLocked();
            }
            if (inheritedPendingCleanupRecovery)
                return false;
            expectedGeneration = cleanupRecoveryGeneration;
        }

        if (sessionSignal is not null)
        {
            try
            {
                if (!await sessionSignal.ClearPendingSignOutCleanupAsync())
                    return false;
            }
            catch (Exception ex) when (
                ex is JSException or InvalidOperationException)
            {
                LastCrossTabSignalError = ex;
                return false;
            }
        }

        lock (revocationSync)
        {
            if (expectedGeneration != cleanupRecoveryGeneration)
            {
                if (HasOutstandingCleanupWorkLocked())
                {
                    ownsPendingCleanupRecovery = true;
                    pendingCleanupPersistenceFailed = false;
                    pendingCleanupPersistenceTask = sessionSignal is null
                        ? Task.FromResult(true)
                        : MarkPendingSignOutCleanupAsync();
                    return false;
                }

                ownsPendingCleanupRecovery = false;
                pendingCleanupRecoveryInitialized = false;
                inheritedPendingCleanupRecovery = false;
                pendingCleanupPersistenceTask = null;
                pendingCleanupPersistenceFailed = false;
                return true;
            }

            ownsPendingCleanupRecovery = false;
            pendingCleanupRecoveryInitialized = false;
            inheritedPendingCleanupRecovery = false;
            pendingCleanupPersistenceTask = null;
            pendingCleanupPersistenceFailed = false;
        }
        return true;
    }

    private async Task ClearPendingSignOutCleanupWhenWorkCompletesAsync(
        Task work)
    {
        try
        {
            await work;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (JSException)
        {
            return;
        }
        catch (InvalidOperationException)
        {
            return;
        }
        catch (HttpRequestException)
        {
            return;
        }
        catch (IOException)
        {
            return;
        }

        if (!await PersistPendingSignOutCleanupAsync())
            return;

        lock (revocationSync)
        {
            if (!ownsPendingCleanupRecovery ||
                pendingCleanupPersistenceFailed ||
                HasOutstandingCleanupWorkLocked())
            {
                return;
            }
        }

        await ClearPendingSignOutCleanupAsync();
    }

    private bool HasOutstandingCleanupWorkLocked() =>
        pendingCodeExchangeTasks.Count > 0 ||
        signOutRevocationTasks.Any(task => !task.IsCompletedSuccessfully) ||
        retainedRefreshGrants.Count > 0 ||
        pendingPrivateCleanup ||
        pendingTransactionCleanup;

    private async Task<bool> RetryPendingLocalCleanupAsync(
        CancellationToken cancellationToken)
    {
        var cleanupSucceeded = true;
        if (pendingPrivateCleanup && !TryClearPrivateState())
            cleanupSucceeded = false;

        if (pendingTransactionCleanup && transactionStore is not null)
        {
            try
            {
                await transactionStore.ClearAsync(cancellationToken);
                pendingTransactionCleanup = false;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (
                ex is JSException or InvalidOperationException)
            {
                LastCleanupError = ex;
                cleanupSucceeded = false;
            }
        }

        return cleanupSucceeded;
    }

    private void QueueRetainedRefreshGrantsForRevocation()
    {
        RetainedRefreshGrant[] retained;
        lock (revocationSync)
        {
            retained = [.. retainedRefreshGrants];
            retainedRefreshGrants.Clear();
        }

        foreach (var grant in retained)
        {
            QueueRefreshTokenRevocation(
                grant.Configuration,
                grant.RefreshToken,
                grant.RevocationAccountKey);
        }
    }

    private sealed record RetainedRefreshGrant(
        OidcClientConfiguration Configuration,
        string RefreshToken,
        string? RevocationAccountKey)
    {
        public override string ToString() =>
            "RetainedRefreshGrant(Configuration=[REDACTED], RefreshToken=[REDACTED], " +
            $"RevocationAccountKey={(RevocationAccountKey is null ? "none" : "[REDACTED]")})";
    }

    public AuthorizedOwner RequireAuthorizedOwner(string? expectedOwnerKey = null)
    {
        var current = GetSession();
        if (current.Status != AccountSessionStatus.Authenticated || current.Identity is null)
            throw new UnauthorizedAccessException("An active authenticated session is required.");

        var owner = new AuthorizedOwner(
            current.Identity.AccountKey,
            current.Identity.Issuer,
            current.Identity.Subject);

        if (expectedOwnerKey is not null && !owner.Owns(expectedOwnerKey))
            throw new UnauthorizedAccessException("The authenticated account cannot act on another user's resources.");

        return owner;
    }

    private void ScheduleSessionTimer(DateTimeOffset expiresAtUtc)
    {
        StopSessionTimers();
        var remaining = expiresAtUtc - timeProvider.GetUtcNow();
        expiryTimer = timeProvider.CreateTimer(
            static boundary => ((AccountSessionBoundary)boundary!).ExpireIfDue(),
            this,
            remaining,
            Timeout.InfiniteTimeSpan);

        if (tokenClient is not null &&
            configuration?.UsesRefreshTokens == true &&
            refreshToken is not null)
        {
            var leadTicks = Math.Min(TimeSpan.FromMinutes(1).Ticks, Math.Max(1, remaining.Ticks / 10));
            var delay = TimeSpan.FromTicks(Math.Max(0, remaining.Ticks - leadTicks));
            refreshTimer = timeProvider.CreateTimer(
                static boundary => ((AccountSessionBoundary)boundary!).HandleRefreshTimer(),
                this,
                delay,
                Timeout.InfiniteTimeSpan);
        }
    }

    private void HandleRefreshTimer()
    {
        ExpireIfDue();
        if (state.Status != AccountSessionStatus.Authenticated)
            return;

        _ = RefreshSessionAsync();
    }

    private void ExpireAfterRefreshFailure()
    {
        var revocationConfiguration = configuration;
        var refreshTokenToRevoke = refreshToken;
        var revocationAccountKey = state.Identity?.AccountKey;
        sessionGeneration++;
        StopSessionTimers();
        state = new AuthSessionState(AccountSessionStatus.Expired, null, null, ExpiredMessage);
        TryClearPrivateState();
        if (revocationConfiguration is { } && refreshTokenToRevoke is { })
            QueueRefreshTokenRevocation(
                revocationConfiguration,
                refreshTokenToRevoke,
                revocationAccountKey);
        QueueRetainedRefreshGrantsForRevocation();
        NotifySessionChanged();
    }

    private void ExpireIfDue()
    {
        if (state.Status != AccountSessionStatus.Authenticated ||
            state.IsAuthenticatedAt(timeProvider.GetUtcNow()))
            return;

        var revocationConfiguration = configuration;
        var refreshTokenToRevoke = refreshToken;
        var revocationAccountKey = state.Identity?.AccountKey;
        sessionGeneration++;
        StopSessionTimers();
        state = new AuthSessionState(AccountSessionStatus.Expired, null, null, ExpiredMessage);
        TryClearPrivateState();
        if (revocationConfiguration is { } && refreshTokenToRevoke is { })
            QueueRefreshTokenRevocation(
                revocationConfiguration,
                refreshTokenToRevoke,
                revocationAccountKey);
        QueueRetainedRefreshGrantsForRevocation();
        NotifySessionChanged();
    }

    private bool TryClearPrivateState()
    {
        accessToken = null;
        refreshToken = null;
        pendingPrivateCleanup = true;
        try
        {
            onPrivateStateCleared?.Invoke();
            pendingPrivateCleanup = false;
            LastCleanupError = null;
            return true;
        }
        catch (JSException ex)
        {
            LastCleanupError = ex;
            EnsurePendingSignOutCleanupPersistence();
            return false;
        }
        catch (InvalidOperationException ex)
        {
            LastCleanupError = ex;
            EnsurePendingSignOutCleanupPersistence();
            return false;
        }
    }

    private void StopSessionTimers()
    {
        expiryTimer?.Dispose();
        expiryTimer = null;
        refreshTimer?.Dispose();
        refreshTimer = null;
    }

    private void NotifySessionChanged()
    {
        LastNotificationError = null;
        if (SessionChanged is not { } changed)
            return;

        foreach (Action subscriber in changed.GetInvocationList())
        {
            try
            {
                subscriber();
            }
            catch (JSException ex)
            {
                LastNotificationError = ex;
            }
            catch (InvalidOperationException ex)
            {
                LastNotificationError = ex;
            }
        }

    }
}

public enum SignOutCleanupResult
{
    Completed,
    TimedOut,
    Failed,
    RecoveryRequired
}
