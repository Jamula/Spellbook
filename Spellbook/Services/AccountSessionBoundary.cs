namespace Spellbook.Services;

public sealed class AccountSessionBoundary
{
    private const string GuestDefaultMessage = "Using Spellbook in guest mode. Decks stay in this browser.";
    private const string UnconfiguredMessage = "Account sign-in is unavailable in this release. Your local decks remain available in guest mode.";
    private const string ExpiredMessage = "Your session expired. Sign in again to access account features; local decks remain untouched.";
    private const string SignedOutMessage = "Signed out. Private account state was cleared; local guest decks were not deleted.";

    private readonly OidcClientConfiguration? configuration;
    private readonly TimeProvider timeProvider;
    private readonly Action? onPrivateStateCleared;
    private readonly IPkceAuthRequestStore? transactionStore;

    private AuthSessionState state = new(AccountSessionStatus.Guest, null, null, GuestDefaultMessage);
    private PkceAuthRequest? pendingRequest;
    private ITimer? expiryTimer;
    private bool pendingPrivateCleanup;

    public AccountSessionBoundary(
        OidcClientConfiguration? configuration = null,
        TimeProvider? timeProvider = null,
        Action? onPrivateStateCleared = null,
        IPkceAuthRequestStore? transactionStore = null)
    {
        this.configuration = configuration;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.onPrivateStateCleared = onPrivateStateCleared;
        this.transactionStore = transactionStore;
    }

    public event Action? SessionChanged;

    public bool IsSignInConfigured => configuration is not null;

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

        if (transactionStore is not null)
            await transactionStore.SaveAsync(request, cancellationToken);

        pendingRequest = request;
        return request;
    }

    public async ValueTask<AuthCallbackResult> ValidateCallbackAsync(
        AuthCallbackParameters callback,
        CancellationToken cancellationToken = default)
    {
        var currentPending = transactionStore is null
            ? pendingRequest
            : await transactionStore.TakeAsync(cancellationToken);
        pendingRequest = null;
        var result = PkceAuthFlow.ValidateCallback(currentPending, callback, timeProvider.GetUtcNow());
        if (!result.Succeeded)
        {
            state = GetSession() with { Message = result.Message };
            NotifySessionChanged();
        }

        return result;
    }

    public AuthSessionState CompleteSignIn(AccountIdentity identity, DateTimeOffset expiresAtUtc)
    {
        ArgumentNullException.ThrowIfNull(identity);
        GetSession();

        var now = timeProvider.GetUtcNow();
        if (expiresAtUtc <= now)
            throw new InvalidOperationException("Cannot start an account session with an already expired token.");

        if (pendingPrivateCleanup && !TryClearPrivateState())
            throw new InvalidOperationException("Private account state could not be cleared; sign-in is blocked.");

        if (state.Identity is not null &&
            !string.Equals(state.Identity.AccountKey, identity.AccountKey, StringComparison.Ordinal))
        {
            StopExpiryTimer();
            var priorStatus = state.Status == AccountSessionStatus.Expired
                ? AccountSessionStatus.Expired
                : AccountSessionStatus.Guest;
            state = new AuthSessionState(priorStatus, null, null, priorStatus == AccountSessionStatus.Expired ? ExpiredMessage : GuestDefaultMessage);
            if (!TryClearPrivateState())
            {
                NotifySessionChanged();
                throw new InvalidOperationException("Private account state could not be cleared; sign-in is blocked.");
            }
        }

        pendingRequest = null;
        state = new AuthSessionState(
            AccountSessionStatus.Authenticated,
            identity,
            expiresAtUtc,
            $"Signed in as {identity.PublicLabel}.");
        ScheduleExpiry(expiresAtUtc);
        NotifySessionChanged();
        return state;
    }

    public async ValueTask<string> SignOutAsync(
        string? returnUrl = null,
        CancellationToken cancellationToken = default)
    {
        pendingRequest = null;
        StopExpiryTimer();
        state = new AuthSessionState(AccountSessionStatus.Guest, null, null, SignedOutMessage);
        TryClearPrivateState();

        if (transactionStore is not null)
        {
            try
            {
                await transactionStore.ClearAsync(cancellationToken);
            }
            catch
            {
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

    private void ScheduleExpiry(DateTimeOffset expiresAtUtc)
    {
        StopExpiryTimer();
        var delay = expiresAtUtc - timeProvider.GetUtcNow();
        expiryTimer = timeProvider.CreateTimer(
            static boundary => ((AccountSessionBoundary)boundary!).ExpireIfDue(),
            this,
            delay > TimeSpan.Zero ? delay : TimeSpan.Zero,
            Timeout.InfiniteTimeSpan);
    }

    private void ExpireIfDue()
    {
        if (state.Status != AccountSessionStatus.Authenticated ||
            state.IsAuthenticatedAt(timeProvider.GetUtcNow()))
            return;

        pendingRequest = null;
        StopExpiryTimer();
        TryClearPrivateState();
        state = new AuthSessionState(AccountSessionStatus.Expired, null, null, ExpiredMessage);
        NotifySessionChanged();
    }

    private bool TryClearPrivateState()
    {
        pendingPrivateCleanup = true;
        try
        {
            onPrivateStateCleared?.Invoke();
            pendingPrivateCleanup = false;
            return true;
        }
        catch
        {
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
        if (SessionChanged is not { } changed)
            return;

        foreach (Action subscriber in changed.GetInvocationList())
        {
            try
            {
                subscriber();
            }
            catch
            {
            }
        }
    }
}
