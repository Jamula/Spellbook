using Microsoft.JSInterop;

namespace Spellbook.Services;

public sealed class AccountSessionBoundary
{
    private const string GuestDefaultMessage = "Using Spellbook in guest mode. Decks stay in this browser.";
    private const string UnconfiguredMessage = "Account sign-in is unavailable in this release. Your local decks remain available in guest mode.";
    private const string ExpiredMessage = "Your session expired. Sign in again to access account features; local decks remain untouched.";
    private const string SignedOutMessage = "Signed out. Private account state was cleared; local guest decks were not deleted.";

    private OidcClientConfiguration? configuration;
    private readonly TimeProvider timeProvider;
    private readonly Action? onPrivateStateCleared;
    private readonly IPkceAuthRequestStore? transactionStore;

    private AuthSessionState state = new(AccountSessionStatus.Guest, null, null, GuestDefaultMessage);
    private PkceAuthRequest? pendingRequest;
    private string? accessToken;
    private ITimer? expiryTimer;
    private bool pendingPrivateCleanup;
    private bool pendingTransactionCleanup;
    private long sessionGeneration;

    public AccountSessionBoundary(
        OidcClientConfiguration? configuration = null,
        TimeProvider? timeProvider = null,
        Action? onPrivateStateCleared = null,
        IPkceAuthRequestStore? transactionStore = null,
        bool storageEnabled = false)
    {
        this.configuration = configuration;
        IsStorageEnabled = configuration is not null && storageEnabled;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.onPrivateStateCleared = onPrivateStateCleared;
        this.transactionStore = transactionStore;
    }

    public event Action? SessionChanged;

    public bool IsSignInConfigured => configuration is not null;

    public bool IsStorageEnabled { get; private set; }

    public OidcClientConfiguration? Configuration => configuration;

    public void ApplyRuntimeConfig(RuntimeAuthConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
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
            pendingRequest = null;
            if (transactionStore is not null)
                pendingTransactionCleanup = true;
            StopExpiryTimer();
            if (state.Status == AccountSessionStatus.Authenticated || accessToken is not null)
            {
                state = new AuthSessionState(
                    AccountSessionStatus.Guest,
                    null,
                    null,
                    nextConfig is null ? UnconfiguredMessage : GuestDefaultMessage);
                TryClearPrivateState();
            }
        }

        NotifySessionChanged();
    }

    public string? GetAccessToken()
    {
        var current = GetSession();
        return current.Status == AccountSessionStatus.Authenticated ? accessToken : null;
    }

    public Uri? BuildLogoutUri()
    {
        if (configuration is null)
            return null;

        var query = $"client_id={Uri.EscapeDataString(configuration.ClientId)}&returnTo={Uri.EscapeDataString(configuration.PostLogoutRedirectUri.AbsoluteUri)}";
        return new Uri($"{configuration.Authority}/v2/logout?{query}", UriKind.Absolute);
    }

    public Exception? LastCleanupError { get; private set; }

    public Exception? LastNotificationError { get; private set; }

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
        if (configuration is null)
        {
            state = current with { Message = UnconfiguredMessage };
            NotifySessionChanged();
            return null;
        }

        var request = PkceAuthFlow.CreateAuthorizationRequest(
            configuration,
            returnUrl,
            timeProvider.GetUtcNow());

        sessionGeneration++;
        if (transactionStore is not null)
        {
            await transactionStore.SaveAsync(request, cancellationToken);
            pendingTransactionCleanup = false;
        }

        pendingRequest = request;
        return request;
    }

    public async ValueTask<AuthCallbackResult> ValidateCallbackAsync(
        AuthCallbackParameters callback,
        CancellationToken cancellationToken = default)
    {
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

        pendingRequest = null;
        var result = PkceAuthFlow.ValidateCallback(currentPending, callback, timeProvider.GetUtcNow());
        if (!result.Succeeded)
        {
            state = GetSession() with { Message = result.Message };
            NotifySessionChanged();
            return result;
        }

        var attemptGeneration = ++sessionGeneration;
        return result with { SignInAttemptGeneration = attemptGeneration };
    }

    public AuthSessionState CompleteSignIn(
        AccountIdentity identity,
        DateTimeOffset expiresAtUtc,
        long? signInAttemptGeneration = null,
        string? accessToken = null)
    {
        ArgumentNullException.ThrowIfNull(identity);
        GetSession();

        if (signInAttemptGeneration is { } expectedGeneration && expectedGeneration != sessionGeneration)
            throw new InvalidOperationException("Sign-in attempt was superseded or invalidated before completion.");

        var now = timeProvider.GetUtcNow();
        if (expiresAtUtc <= now)
            throw new InvalidOperationException("Cannot start an account session with an already expired token.");

        if (pendingPrivateCleanup && !TryClearPrivateState())
            throw new InvalidOperationException("Private account state could not be cleared; sign-in is blocked.");

        if (state.Identity is not null &&
            !string.Equals(state.Identity.AccountKey, identity.AccountKey, StringComparison.Ordinal))
        {
            StopExpiryTimer();
            state = new AuthSessionState(AccountSessionStatus.Guest, null, null, GuestDefaultMessage);
            if (!TryClearPrivateState())
            {
                NotifySessionChanged();
                throw new InvalidOperationException("Private account state could not be cleared; sign-in is blocked.");
            }
        }

        sessionGeneration++;
        pendingRequest = null;
        this.accessToken = string.IsNullOrWhiteSpace(accessToken) ? null : accessToken.Trim();
        state = new AuthSessionState(
            AccountSessionStatus.Authenticated,
            identity,
            expiresAtUtc,
            $"Signed in as {identity.PublicLabel}.");
        ScheduleExpiry(expiresAtUtc - now);
        NotifySessionChanged();
        return state;
    }

    public async ValueTask<string> SignOutAsync(
        string? returnUrl = null,
        CancellationToken cancellationToken = default)
    {
        sessionGeneration++;
        pendingRequest = null;
        StopExpiryTimer();
        state = new AuthSessionState(AccountSessionStatus.Guest, null, null, SignedOutMessage);
        TryClearPrivateState();

        if (transactionStore is not null)
        {
            pendingTransactionCleanup = true;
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
                NotifySessionChanged();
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

        NotifySessionChanged();
        return SafeReturnUrl.Normalize(returnUrl);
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

    private void ScheduleExpiry(TimeSpan delay)
    {
        StopExpiryTimer();
        expiryTimer = timeProvider.CreateTimer(
            static boundary => ((AccountSessionBoundary)boundary!).ExpireIfDue(),
            this,
            delay,
            Timeout.InfiniteTimeSpan);
    }

    private void ExpireIfDue()
    {
        if (state.Status != AccountSessionStatus.Authenticated ||
            state.IsAuthenticatedAt(timeProvider.GetUtcNow()))
            return;

        pendingRequest = null;
        StopExpiryTimer();
        state = new AuthSessionState(AccountSessionStatus.Expired, null, null, ExpiredMessage);
        TryClearPrivateState();
        NotifySessionChanged();
    }

    private bool TryClearPrivateState()
    {
        accessToken = null;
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
            return false;
        }
        catch (InvalidOperationException ex)
        {
            LastCleanupError = ex;
            return false;
        }
    }

    private void StopExpiryTimer()
    {
        expiryTimer?.Dispose();
        expiryTimer = null;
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
