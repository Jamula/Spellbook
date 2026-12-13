using System.Security.Cryptography;
using System.Text;

namespace Spellbook.Services;

public enum AccountSessionStatus
{
    Guest,
    Authenticated,
    Expired
}

public sealed record AccountIdentity
{
    public string Issuer { get; }
    public string Subject { get; }
    public string? DisplayHandle { get; }
    public string AccountKey { get; }

    private AccountIdentity(string issuer, string subject, string? displayHandle, string accountKey)
    {
        Issuer = issuer;
        Subject = subject;
        DisplayHandle = displayHandle;
        AccountKey = accountKey;
    }

    public static AccountIdentity Create(string issuer, string subject, string? displayHandle = null)
    {
        var exactIssuer = ValidateIssuer(issuer);
        if (string.IsNullOrWhiteSpace(subject))
            throw new ArgumentException("Subject is required.", nameof(subject));

        if (subject.Length > 255 || ContainsControlCharacters(subject))
            throw new ArgumentException("Subject must be at most 255 printable characters.", nameof(subject));

        string? normalizedHandle = null;
        if (!string.IsNullOrWhiteSpace(displayHandle))
        {
            var trimmedHandle = displayHandle.Trim();
            if (trimmedHandle.Length > 64 || ContainsControlCharacters(trimmedHandle))
                throw new ArgumentException("Display handle must be at most 64 printable characters.", nameof(displayHandle));
            normalizedHandle = trimmedHandle;
        }

        // Canonical owner identity is derived strictly from verified (issuer, subject),
        // never from mutable email addresses or client-supplied user IDs.
        var keyBytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{exactIssuer}\n{subject}"));
        var accountKey = Convert.ToHexStringLower(keyBytes);
        return new AccountIdentity(exactIssuer, subject, normalizedHandle, accountKey);
    }

    public string PublicLabel => DisplayHandle ?? $"Account {AccountKey[..8]}";

    public override string ToString() => $"AccountIdentity({AccountKey[..12]})";

    internal static string NormalizeIssuer(string issuer)
    {
        if (string.IsNullOrWhiteSpace(issuer))
            throw new ArgumentException("Issuer must be a valid HTTPS URL.", nameof(issuer));

        if (!Uri.TryCreate(issuer.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Issuer must be an HTTPS URL without credentials, query, or fragment.", nameof(issuer));

        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    private static string ValidateIssuer(string issuer)
    {
        if (string.IsNullOrWhiteSpace(issuer) ||
            issuer != issuer.Trim() ||
            !Uri.TryCreate(issuer, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Issuer must be an HTTPS URL without credentials, query, or fragment.", nameof(issuer));

        return issuer;
    }

    internal static bool ContainsControlCharacters(string value)
    {
        foreach (var ch in value)
        {
            if (ch < 0x20 || ch == 0x7F)
                return true;
        }

        return false;
    }
}

public sealed record OidcClientConfiguration
{
    public string Authority { get; }
    public Uri AuthorizationEndpoint { get; }
    public string ClientId { get; }
    public Uri RedirectUri { get; }
    public Uri PostLogoutRedirectUri { get; }
    public string Scope { get; }
    public string? Audience { get; }

    public bool UsesRefreshTokens =>
        Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("offline_access", StringComparer.Ordinal);

    private OidcClientConfiguration(
        string authority,
        Uri authorizationEndpoint,
        string clientId,
        Uri redirectUri,
        Uri postLogoutRedirectUri,
        string scope,
        string? audience)
    {
        Authority = authority;
        AuthorizationEndpoint = authorizationEndpoint;
        ClientId = clientId;
        RedirectUri = redirectUri;
        PostLogoutRedirectUri = postLogoutRedirectUri;
        Scope = scope;
        Audience = audience;
    }

    // Intentionally omits any client secret: Blazor WebAssembly is a public client
    // and must use Authorization Code + PKCE without embedded secrets.
    public static OidcClientConfiguration Create(
        string authority,
        string clientId,
        string redirectUri,
        string postLogoutRedirectUri,
        string scope = "openid",
        string? authorizationEndpoint = null,
        string? audience = null)
    {
        var normalizedAuthority = AccountIdentity.NormalizeIssuer(authority);
        var parsedAuthorizationEndpoint = ParseAuthorizationEndpoint(authorizationEndpoint, normalizedAuthority);

        if (string.IsNullOrWhiteSpace(clientId))
            throw new ArgumentException("Client ID is required.", nameof(clientId));

        var trimmedClientId = clientId.Trim();
        if (trimmedClientId.Length > 200 ||
            AccountIdentity.ContainsControlCharacters(trimmedClientId) ||
            trimmedClientId.Any(char.IsWhiteSpace))
            throw new ArgumentException("Client ID must not contain whitespace or control characters.", nameof(clientId));

        var parsedRedirect = ParseExactAppUri(redirectUri, nameof(redirectUri));
        var parsedPostLogout = ParseExactAppUri(postLogoutRedirectUri, nameof(postLogoutRedirectUri));

        if (!string.Equals(
                parsedRedirect.GetLeftPart(UriPartial.Authority),
                parsedPostLogout.GetLeftPart(UriPartial.Authority),
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Post-logout redirect URI must share the exact origin of the redirect URI.", nameof(postLogoutRedirectUri));

        var normalizedScope = NormalizeScope(scope);
        var normalizedAudience = ParseOptionalAudience(audience);
        return new OidcClientConfiguration(
            normalizedAuthority,
            parsedAuthorizationEndpoint,
            trimmedClientId,
            parsedRedirect,
            parsedPostLogout,
            normalizedScope,
            normalizedAudience);
    }

    private static Uri ParseAuthorizationEndpoint(string? authorizationEndpoint, string normalizedAuthority)
    {
        if (authorizationEndpoint is null)
            return new Uri($"{normalizedAuthority}/authorize", UriKind.Absolute);

        if (string.IsNullOrWhiteSpace(authorizationEndpoint) ||
            !Uri.TryCreate(authorizationEndpoint.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            uri.AbsoluteUri.Contains('*'))
            throw new ArgumentException("Authorization endpoint must be an exact HTTPS URL without wildcards, credentials, query, or fragment.", nameof(authorizationEndpoint));

        return uri;
    }

    private static string? ParseOptionalAudience(string? audience)
    {
        if (audience is null)
            return null;

        var trimmed = audience.Trim();
        if (trimmed.Length == 0 ||
            trimmed.Length > 200 ||
            AccountIdentity.ContainsControlCharacters(trimmed) ||
            trimmed.Any(char.IsWhiteSpace))
            throw new ArgumentException("Audience must be a non-empty value of at most 200 characters without whitespace or control characters.", nameof(audience));

        return trimmed;
    }

    private static Uri ParseExactAppUri(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            uri.AbsoluteUri.Contains('*'))
            throw new ArgumentException("Redirect URI must be an exact URI without wildcards, credentials, query, or fragment.", paramName);

        var isHttps = uri.Scheme == Uri.UriSchemeHttps;
        var isLocalLoopback = uri.Scheme == Uri.UriSchemeHttp &&
            (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host == "127.0.0.1");

        if (!isHttps && !isLocalLoopback)
            throw new ArgumentException("Redirect URI must use HTTPS (or loopback HTTP for local development).", paramName);

        return uri;
    }

    private static string NormalizeScope(string scope)
    {
        if (string.IsNullOrWhiteSpace(scope) || AccountIdentity.ContainsControlCharacters(scope))
            throw new ArgumentException("Scope must contain at least 'openid'.", nameof(scope));

        var parts = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!parts.Contains("openid", StringComparer.Ordinal))
            throw new ArgumentException("OIDC scope must include 'openid'.", nameof(scope));

        return string.Join(' ', parts.Distinct(StringComparer.Ordinal));
    }
}

public sealed record PkceAuthRequest(
    Uri AuthorizationUri,
    string State,
    string Nonce,
    string CodeVerifier,
    string CodeChallenge,
    string ReturnUrl,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string? SignOutMarker = null)
{
    public override string ToString() =>
        $"PkceAuthRequest(ReturnUrl={ReturnUrl}, ExpiresAtUtc={ExpiresAtUtc:O}, Secrets=[REDACTED])";
}

public sealed record AuthCallbackParameters(
    string? Code,
    string? State,
    string? Error = null,
    string? ErrorDescription = null)
{
    public override string ToString() => "AuthCallbackParameters([REDACTED])";
}

public sealed record AuthCallbackResult(
    bool Succeeded,
    string? Code,
    string ReturnUrl,
    string? ErrorCode,
    string Message,
    string? CodeVerifier = null,
    string? Nonce = null,
    long? SignInAttemptGeneration = null)
{
    public override string ToString() =>
        $"AuthCallbackResult(Succeeded={Succeeded}, ReturnUrl={ReturnUrl}, ErrorCode={(ErrorCode is null ? "none" : "[REDACTED]")}, Secrets=[REDACTED])";
}

public sealed record AuthSessionState(
    AccountSessionStatus Status,
    AccountIdentity? Identity,
    DateTimeOffset? ExpiresAtUtc,
    string Message)
{
    public bool IsAuthenticatedAt(DateTimeOffset now) =>
        Status == AccountSessionStatus.Authenticated &&
        Identity is not null &&
        ExpiresAtUtc is { } expires &&
        expires > now;

    public override string ToString() =>
        $"AuthSessionState(Status={Status}, Identity={(Identity is null ? "none" : Identity.ToString())}, ExpiresAtUtc={ExpiresAtUtc?.ToString("O") ?? "none"})";
}

public sealed record AuthorizedOwner(string AccountKey, string Issuer, string Subject)
{
    public bool Owns(string? resourceOwnerKey)
    {
        if (string.IsNullOrEmpty(resourceOwnerKey))
            return false;

        var expected = Encoding.UTF8.GetBytes(AccountKey);
        var actual = Encoding.UTF8.GetBytes(resourceOwnerKey);
        return expected.Length == actual.Length &&
               CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    public override string ToString() => $"AuthorizedOwner({AccountKey[..12]})";
}
