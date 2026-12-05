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

    private AuthSessionState state = new(AccountSessionStatus.Guest, null, null, GuestDefaultMessage);
    private PkceAuthRequest? pendingRequest;

    public AccountSessionBoundary(
        OidcClientConfiguration? configuration = null,
        TimeProvider? timeProvider = null,
        Action? onPrivateStateCleared = null)
    {
        this.configuration = configuration;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.onPrivateStateCleared = onPrivateStateCleared;
    }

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
        if (state.Status == AccountSessionStatus.Authenticated &&
            !state.IsAuthenticatedAt(timeProvider.GetUtcNow()))
        {
            pendingRequest = null;
            onPrivateStateCleared?.Invoke();
            state = new AuthSessionState(AccountSessionStatus.Expired, null, null, ExpiredMessage);
        }

        return state;
    }

    public PkceAuthRequest? BeginSignIn(string? returnUrl = null)
    {
        var current = GetSession();
        if (configuration is null)
        {
            state = current with { Message = UnconfiguredMessage };
            return null;
        }

        pendingRequest = PkceAuthFlow.CreateAuthorizationRequest(
            configuration,
            returnUrl,
            timeProvider.GetUtcNow());
        return pendingRequest;
    }

    public AuthCallbackResult ValidateCallback(AuthCallbackParameters callback)
    {
        var currentPending = pendingRequest;
        pendingRequest = null; // Single-use PKCE/state prevents callback replay.
        var result = PkceAuthFlow.ValidateCallback(currentPending, callback, timeProvider.GetUtcNow());
        if (!result.Succeeded)
            state = GetSession() with { Message = result.Message };
        return result;
    }

    public AuthSessionState CompleteSignIn(AccountIdentity identity, DateTimeOffset expiresAtUtc)
    {
        ArgumentNullException.ThrowIfNull(identity);

        var now = timeProvider.GetUtcNow();
        if (expiresAtUtc <= now)
            throw new InvalidOperationException("Cannot start an account session with an already expired token.");

        if (state.Identity is not null &&
            !string.Equals(state.Identity.AccountKey, identity.AccountKey, StringComparison.Ordinal))
        {
            onPrivateStateCleared?.Invoke();
        }

        pendingRequest = null;
        state = new AuthSessionState(
            AccountSessionStatus.Authenticated,
            identity,
            expiresAtUtc,
            $"Signed in as {identity.PublicLabel}.");
        return state;
    }

    public string SignOut(string? returnUrl = null)
    {
        pendingRequest = null;
        onPrivateStateCleared?.Invoke();
        state = new AuthSessionState(AccountSessionStatus.Guest, null, null, SignedOutMessage);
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
}
