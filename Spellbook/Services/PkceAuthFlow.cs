using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Spellbook.Services;

public static class PkceAuthFlow
{
    public static readonly TimeSpan DefaultRequestLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MaxRequestLifetime = TimeSpan.FromMinutes(15);

    public static string CreateChallenge(string codeVerifier)
    {
        if (string.IsNullOrWhiteSpace(codeVerifier) || codeVerifier.Length < 43 || codeVerifier.Length > 128)
            throw new ArgumentException("PKCE code verifier must be between 43 and 128 characters.", nameof(codeVerifier));

        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return Base64Url.EncodeToString(hash);
    }

    public static PkceAuthRequest CreateAuthorizationRequest(
        OidcClientConfiguration configuration,
        string? returnUrl,
        DateTimeOffset now,
        TimeSpan? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var ttl = lifetime ?? DefaultRequestLifetime;
        if (ttl <= TimeSpan.Zero || ttl > MaxRequestLifetime)
            throw new ArgumentOutOfRangeException(nameof(lifetime), "Sign-in request lifetime must be positive and at most 15 minutes.");

        var codeVerifier = GenerateToken(32);
        var codeChallenge = CreateChallenge(codeVerifier);
        var state = GenerateToken(32);
        var nonce = GenerateToken(32);
        var safeReturnUrl = SafeReturnUrl.Normalize(returnUrl);

        var parameters = new List<(string Key, string Value)>
        {
            ("response_type", "code"),
            ("client_id", configuration.ClientId),
            ("redirect_uri", configuration.RedirectUri.AbsoluteUri),
            ("scope", configuration.Scope),
            ("state", state),
            ("nonce", nonce),
            ("code_challenge", codeChallenge),
            ("code_challenge_method", "S256")
        };

        if (configuration.Audience is not null)
            parameters.Add(("audience", configuration.Audience));

        var query = string.Join('&', parameters.Select(pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value)}"));

        var authorizationUri = new Uri($"{configuration.AuthorizationEndpoint.AbsoluteUri}?{query}", UriKind.Absolute);
        return new PkceAuthRequest(
            authorizationUri,
            state,
            nonce,
            codeVerifier,
            codeChallenge,
            safeReturnUrl,
            now,
            now + ttl);
    }

    private static readonly Dictionary<string, string> KnownProviderErrorCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["access_denied"] = "access_denied",
        ["login_required"] = "login_required",
        ["interaction_required"] = "interaction_required",
        ["consent_required"] = "consent_required",
        ["temporarily_unavailable"] = "temporarily_unavailable",
        ["server_error"] = "server_error",
        ["invalid_request"] = "invalid_request"
    };

    public static AuthCallbackResult ValidateCallback(
        PkceAuthRequest? pendingRequest,
        AuthCallbackParameters callback,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(callback);

        if (pendingRequest is null)
            return new AuthCallbackResult(false, null, "/", "missing_request", "No active sign-in request was found. Start sign-in again.");

        if (now >= pendingRequest.ExpiresAtUtc)
            return new AuthCallbackResult(false, null, "/", "expired_request", "The sign-in request expired before completion. Start sign-in again.");

        if (!FixedTimeEquals(pendingRequest.State, callback.State))
            return new AuthCallbackResult(false, null, "/", "invalid_state", "Sign-in state verification failed. Start sign-in again.");

        if (!string.IsNullOrWhiteSpace(callback.Error))
        {
            var normalizedError = KnownProviderErrorCodes.TryGetValue(callback.Error.Trim(), out var knownCode)
                ? knownCode
                : "provider_error";
            var message = normalizedError == "access_denied"
                ? "Sign-in was cancelled. Your local decks remain available in guest mode."
                : "The identity provider could not complete sign-in. Your local decks remain available in guest mode.";
            return new AuthCallbackResult(false, null, "/", normalizedError, message);
        }

        if (string.IsNullOrWhiteSpace(callback.Code))
            return new AuthCallbackResult(false, null, "/", "missing_code", "Sign-in callback did not include an authorization code.");

        return new AuthCallbackResult(
            true,
            callback.Code.Trim(),
            SafeReturnUrl.Normalize(pendingRequest.ReturnUrl),
            null,
            "Authorization callback verified.",
            pendingRequest.CodeVerifier,
            pendingRequest.Nonce);
    }

    private static string GenerateToken(int byteLength)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteLength);
        return Base64Url.EncodeToString(bytes);
    }

    private static bool FixedTimeEquals(string expected, string? actual)
    {
        if (string.IsNullOrEmpty(actual))
            return false;

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }
}
