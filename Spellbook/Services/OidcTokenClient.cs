using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Spellbook.Services;

public sealed record TokenExchangeResult(
    bool Succeeded,
    AccountIdentity? Identity = null,
    string? AccessToken = null,
    DateTimeOffset? ExpiresAtUtc = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? RefreshToken = null,
    string? RevocationAccountKey = null)
{
    public static TokenExchangeResult Ok(
        AccountIdentity identity,
        string accessToken,
        DateTimeOffset expiresAtUtc,
        string? refreshToken = null) =>
        new(true, identity, accessToken, expiresAtUtc, RefreshToken: refreshToken);

    public static TokenExchangeResult Failure(
        string errorCode,
        string errorMessage,
        string? refreshToken = null,
        string? revocationAccountKey = null) =>
        new(
            false,
            ErrorCode: errorCode,
            ErrorMessage: errorMessage,
            RefreshToken: refreshToken,
            RevocationAccountKey: revocationAccountKey);

    public override string ToString() =>
        $"TokenExchangeResult(Succeeded={Succeeded}, Identity={(Identity is null ? "none" : Identity.ToString())}, ErrorCode={ErrorCode ?? "none"}, Tokens=[REDACTED])";
}

public sealed class OidcTokenClient
{
    public const int MaxJwtLength = 8192;
    public const int MaxTokenResponseBytes = 64 * 1024;
    private const double MaxExpiresInSeconds = 30 * 24 * 60 * 60;

    private static readonly Dictionary<string, (string Code, string Message)> KnownTokenErrors =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["invalid_grant"] = ("invalid_grant", "The sign-in authorization code expired or was already used. Start sign-in again."),
            ["access_denied"] = ("access_denied", "Sign-in was denied by the identity provider. Your local decks remain available in guest mode."),
            ["invalid_request"] = ("invalid_request", "The sign-in request was rejected by the identity provider. Start sign-in again."),
            ["temporarily_unavailable"] = ("temporarily_unavailable", "The identity provider is temporarily unavailable. Your local decks remain available in guest mode."),
            ["server_error"] = ("server_error", "The identity provider returned an error. Your local decks remain available in guest mode.")
        };

    private readonly HttpClient httpClient;
    private readonly TimeProvider timeProvider;

    public OidcTokenClient(HttpClient httpClient, TimeProvider? timeProvider = null)
    {
        this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static Uri BuildTokenEndpoint(OidcClientConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new Uri($"{configuration.Authority}/oauth/token", UriKind.Absolute);
    }

    public static Uri BuildRevocationEndpoint(OidcClientConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new Uri($"{configuration.Authority}/oauth/revoke", UriKind.Absolute);
    }

    public async Task<TokenExchangeResult> ExchangeCodeAsync(
        OidcClientConfiguration configuration,
        AuthCallbackResult callback,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(callback);

        if (configuration.Audience is null)
        {
            return TokenExchangeResult.Failure(
                "invalid_configuration",
                "The identity provider is not configured with the Spellbook API audience.");
        }

        if (!callback.Succeeded ||
            string.IsNullOrWhiteSpace(callback.Code) ||
            string.IsNullOrWhiteSpace(callback.CodeVerifier) ||
            string.IsNullOrWhiteSpace(callback.Nonce))
        {
            return TokenExchangeResult.Failure(
                "invalid_callback",
                "Sign-in callback parameters are incomplete. Start sign-in again.");
        }

        var tokenEndpoint = BuildTokenEndpoint(configuration);
        var formFields = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = configuration.ClientId,
            ["code"] = callback.Code,
            ["code_verifier"] = callback.CodeVerifier,
            ["redirect_uri"] = configuration.RedirectUri.AbsoluteUri
        };

        try
        {
            using var operationCancellation = CreateOperationCancellation(cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
            {
                Content = new FormUrlEncodedContent(formFields)
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                operationCancellation.Token);

            if (response.Content.Headers.ContentLength is > MaxTokenResponseBytes)
            {
                return TokenExchangeResult.Failure(
                    "invalid_response",
                    "The identity provider returned an unexpectedly large response. Start sign-in again.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(operationCancellation.Token);
            var body = await ReadBoundedUtf8Async(
                stream,
                MaxTokenResponseBytes,
                operationCancellation.Token);
            if (body is null)
            {
                return TokenExchangeResult.Failure(
                    "invalid_response",
                    "The identity provider returned an unexpectedly large response. Start sign-in again.");
            }

            if (response.StatusCode != HttpStatusCode.OK)
                return MapProviderError(body);

            return ParseAndValidateTokenResponse(
                body,
                configuration,
                callback.Nonce,
                timeProvider.GetUtcNow());
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return TokenExchangeResult.Failure(
                "network_error",
                "The identity provider timed out while completing sign-in. Your local decks remain available in guest mode.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return TokenExchangeResult.Failure(
                "network_error",
                "Could not reach the identity provider to complete sign-in. Your local decks remain available in guest mode.");
        }
    }

    public async Task<TokenExchangeResult> RefreshTokenAsync(
        OidcClientConfiguration configuration,
        string refreshToken,
        AccountIdentity expectedIdentity,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(expectedIdentity);

        if (configuration.Audience is null)
        {
            return TokenExchangeResult.Failure(
                "invalid_configuration",
                "The identity provider is not configured with the Spellbook API audience.");
        }

        if (string.IsNullOrWhiteSpace(refreshToken))
            return TokenExchangeResult.Failure("invalid_refresh_token", "The account session has no valid refresh token.");

        var formFields = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = configuration.ClientId,
            ["refresh_token"] = refreshToken
        };

        try
        {
            using var operationCancellation = CreateOperationCancellation(cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Post, BuildTokenEndpoint(configuration))
            {
                Content = new FormUrlEncodedContent(formFields)
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                operationCancellation.Token);

            if (response.Content.Headers.ContentLength is > MaxTokenResponseBytes)
                return TokenExchangeResult.Failure("invalid_response", "The identity provider returned an unexpectedly large refresh response.");

            await using var stream = await response.Content.ReadAsStreamAsync(operationCancellation.Token);
            var body = await ReadBoundedUtf8Async(
                stream,
                MaxTokenResponseBytes,
                operationCancellation.Token);
            if (body is null)
                return TokenExchangeResult.Failure("invalid_response", "The identity provider returned an unexpectedly large refresh response.");

            if (response.StatusCode != HttpStatusCode.OK)
                return MapProviderError(body, isRefresh: true);

            return ParseAndValidateRefreshTokenResponse(
                body,
                configuration,
                expectedIdentity,
                timeProvider.GetUtcNow(),
                refreshToken);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return TokenExchangeResult.Failure(
                "network_error",
                "The identity provider timed out while refreshing the account session. Sign in again to continue.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return TokenExchangeResult.Failure(
                "network_error",
                "Could not reach the identity provider to refresh the account session. Sign in again to continue.");
        }
    }

    public async Task<bool> RevokeRefreshTokenAsync(
        OidcClientConfiguration configuration,
        string refreshToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (string.IsNullOrWhiteSpace(refreshToken))
            return false;

        var formFields = new Dictionary<string, string>
        {
            ["client_id"] = configuration.ClientId,
            ["token"] = refreshToken,
            ["token_type_hint"] = "refresh_token"
        };

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                BuildRevocationEndpoint(configuration))
            {
                Content = new FormUrlEncodedContent(formFields)
            };

            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    public static TokenExchangeResult ParseAndValidateTokenResponse(
        string json,
        OidcClientConfiguration configuration,
        string expectedNonce,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (string.IsNullOrWhiteSpace(json))
            return TokenExchangeResult.Failure("invalid_response", "The identity provider returned an empty token response.");

        string? refreshToken = null;
        string? revocationAccountKey = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return TokenExchangeResult.Failure("invalid_response", "The identity provider returned an invalid token response.");

            var accessToken = ReadRequiredString(root, "access_token");
            var idToken = ReadRequiredString(root, "id_token");
            refreshToken = ReadRequiredString(root, "refresh_token");
            if (accessToken is null || idToken is null)
                return TokenExchangeResult.Failure(
                    "missing_tokens",
                    "The identity provider response was missing required tokens.",
                    refreshToken);

            if (configuration.UsesRefreshTokens && refreshToken is null)
                return TokenExchangeResult.Failure("missing_refresh_token", "The identity provider did not return the required rotating refresh token.");

            using var accessDoc = TryDecodeJwtPayload(accessToken);
            using var idDoc = TryDecodeJwtPayload(idToken);
            if (accessDoc is null || idDoc is null)
                return TokenExchangeResult.Failure(
                    "malformed_token",
                    "The identity provider returned a malformed token.",
                    refreshToken);

            var accessClaims = accessDoc.RootElement;
            var idClaims = idDoc.RootElement;

            var accessIssuer = ReadRequiredString(accessClaims, "iss");
            var accessSubject = ReadRequiredString(accessClaims, "sub");
            var idIssuer = ReadRequiredString(idClaims, "iss");
            var idSubject = ReadRequiredString(idClaims, "sub");
            var idNonce = ReadRequiredString(idClaims, "nonce");

            if (accessIssuer is null || accessSubject is null ||
                idIssuer is null || idSubject is null || idNonce is null)
            {
                return TokenExchangeResult.Failure(
                    "missing_claims",
                    "The identity provider token is missing required identity claims.",
                    refreshToken);
            }

            if (!string.Equals(accessIssuer, idIssuer, StringComparison.Ordinal) ||
                !MatchesAuthority(accessIssuer, configuration.Authority))
            {
                return TokenExchangeResult.Failure(
                    "invalid_issuer",
                    "The token issuer does not match the configured identity provider.",
                    refreshToken);
            }

            if (!string.Equals(accessSubject, idSubject, StringComparison.Ordinal))
            {
                return TokenExchangeResult.Failure(
                    "subject_mismatch",
                    "The access token and ID token belong to different accounts.",
                    refreshToken);
            }

            revocationAccountKey = AccountIdentity.Create(accessIssuer, accessSubject).AccountKey;
            DateTimeOffset? expiresFromLifetime = null;
            if (root.TryGetProperty("expires_in", out var expiresInElement))
            {
                if (expiresInElement.ValueKind != JsonValueKind.Number ||
                    !expiresInElement.TryGetDouble(out var expiresInSeconds) ||
                    !double.IsFinite(expiresInSeconds) ||
                    expiresInSeconds <= 0 ||
                    expiresInSeconds > MaxExpiresInSeconds)
                {
                    return TokenExchangeResult.Failure(
                        "invalid_expiry",
                        "The identity provider returned an invalid token expiry.",
                        refreshToken,
                        revocationAccountKey);
                }

                expiresFromLifetime = now.AddSeconds(expiresInSeconds);
            }

            if (!FixedTimeEquals(expectedNonce, idNonce))
            {
                return TokenExchangeResult.Failure(
                    "invalid_nonce",
                    "Sign-in nonce verification failed. Start sign-in again.",
                    refreshToken,
                    revocationAccountKey);
            }

            if (configuration.Audience is null || !HasExpectedAudience(accessClaims, configuration.Audience))
            {
                return TokenExchangeResult.Failure(
                    "invalid_audience",
                    "The access token audience does not match Spellbook's API.",
                    refreshToken,
                    revocationAccountKey);
            }

            if (!HasExpectedAudience(idClaims, configuration.ClientId))
            {
                return TokenExchangeResult.Failure(
                    "invalid_id_audience",
                    "The ID token audience does not match this client.",
                    refreshToken,
                    revocationAccountKey);
            }

            if (!TryReadExpiration(accessClaims, out var accessExpiresUtc) ||
                !TryReadExpiration(idClaims, out var idExpiresUtc) ||
                accessExpiresUtc <= now ||
                idExpiresUtc <= now)
            {
                return TokenExchangeResult.Failure(
                    "expired_token",
                    "The returned sign-in token is already expired. Start sign-in again.",
                    refreshToken,
                    revocationAccountKey);
            }

            var effectiveExpiresUtc = expiresFromLifetime is { } lifetime && lifetime < accessExpiresUtc
                ? lifetime
                : accessExpiresUtc;

            var displayHandle = ExtractSafeDisplayHandle(idClaims);
            var identity = AccountIdentity.Create(accessIssuer, accessSubject, displayHandle);
            if (!HasBearerTokenType(root))
                return TokenExchangeResult.Failure(
                    "invalid_token_type",
                    "Unsupported or missing token type returned by the identity provider.",
                    refreshToken,
                    revocationAccountKey);

            return TokenExchangeResult.Ok(identity, accessToken, effectiveExpiresUtc, refreshToken);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return TokenExchangeResult.Failure(
                "invalid_response",
                "The identity provider returned an unreadable token response.",
                refreshToken,
                revocationAccountKey);
        }
    }

    public static TokenExchangeResult ParseAndValidateRefreshTokenResponse(
        string json,
        OidcClientConfiguration configuration,
        AccountIdentity expectedIdentity,
        DateTimeOffset now,
        string? submittedRefreshToken = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(expectedIdentity);
        if (string.IsNullOrWhiteSpace(json))
            return TokenExchangeResult.Failure("invalid_response", "The identity provider returned an empty refresh response.");

        string? rejectedRefreshToken = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return TokenExchangeResult.Failure("invalid_response", "The identity provider returned an invalid refresh response.");

            var accessToken = ReadRequiredString(root, "access_token");
            var rotatedRefreshToken = ReadRequiredString(root, "refresh_token");
            rejectedRefreshToken = rotatedRefreshToken;
            if (submittedRefreshToken is not null &&
                rotatedRefreshToken is not null &&
                FixedTimeEquals(submittedRefreshToken, rotatedRefreshToken))
            {
                rejectedRefreshToken = null;
            }

            if (accessToken is null || rotatedRefreshToken is null)
                return TokenExchangeResult.Failure(
                    "missing_tokens",
                    "The identity provider refresh response was missing required tokens.",
                    rejectedRefreshToken);

            if (submittedRefreshToken is not null &&
                FixedTimeEquals(submittedRefreshToken, rotatedRefreshToken))
            {
                return TokenExchangeResult.Failure(
                    "invalid_response",
                    "The identity provider did not rotate the submitted refresh token.");
            }

            if (!HasBearerTokenType(root))
                return TokenExchangeResult.Failure(
                    "invalid_token_type",
                    "Unsupported or missing token type returned by the identity provider.",
                    rejectedRefreshToken,
                    expectedIdentity.AccountKey);

            DateTimeOffset? expiresFromLifetime = null;
            if (root.TryGetProperty("expires_in", out var expiresInElement))
            {
                if (expiresInElement.ValueKind != JsonValueKind.Number ||
                    !expiresInElement.TryGetDouble(out var expiresInSeconds) ||
                    !double.IsFinite(expiresInSeconds) ||
                    expiresInSeconds <= 0 ||
                    expiresInSeconds > MaxExpiresInSeconds)
                {
                    return TokenExchangeResult.Failure(
                        "invalid_expiry",
                        "The identity provider returned an invalid refresh token expiry.",
                        rejectedRefreshToken,
                        expectedIdentity.AccountKey);
                }

                expiresFromLifetime = now.AddSeconds(expiresInSeconds);
            }

            using var accessDoc = TryDecodeJwtPayload(accessToken);
            if (accessDoc is null)
                return TokenExchangeResult.Failure(
                    "malformed_token",
                    "The identity provider returned a malformed refreshed access token.",
                    rejectedRefreshToken);

            var accessClaims = accessDoc.RootElement;
            var accessIssuer = ReadRequiredString(accessClaims, "iss");
            var accessSubject = ReadRequiredString(accessClaims, "sub");
            if (accessIssuer is null || accessSubject is null)
                return TokenExchangeResult.Failure(
                    "missing_claims",
                    "The refreshed access token is missing required identity claims.",
                    rejectedRefreshToken);

            if (!MatchesAuthority(accessIssuer, configuration.Authority) ||
                !string.Equals(accessIssuer, expectedIdentity.Issuer, StringComparison.Ordinal))
            {
                return TokenExchangeResult.Failure(
                    "invalid_issuer",
                    "The refreshed token issuer changed during the account session.",
                    rejectedRefreshToken);
            }

            if (!string.Equals(accessSubject, expectedIdentity.Subject, StringComparison.Ordinal))
                return TokenExchangeResult.Failure(
                    "subject_mismatch",
                    "The refreshed token belongs to a different account.",
                    rejectedRefreshToken);

            if (configuration.Audience is null || !HasExpectedAudience(accessClaims, configuration.Audience))
                return TokenExchangeResult.Failure(
                    "invalid_audience",
                    "The refreshed access token audience does not match Spellbook's API.",
                    rejectedRefreshToken);

            if (!TryReadExpiration(accessClaims, out var accessExpiresUtc) || accessExpiresUtc <= now)
                return TokenExchangeResult.Failure(
                    "expired_token",
                    "The refreshed access token is already expired.",
                    rejectedRefreshToken);

            var effectiveExpiresUtc = expiresFromLifetime is { } lifetime && lifetime < accessExpiresUtc
                ? lifetime
                : accessExpiresUtc;

            return TokenExchangeResult.Ok(expectedIdentity, accessToken, effectiveExpiresUtc, rotatedRefreshToken);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return TokenExchangeResult.Failure(
                "invalid_response",
                "The identity provider returned an unreadable refresh response.",
                rejectedRefreshToken);
        }
    }

    private static TokenExchangeResult MapProviderError(string body, bool isRefresh = false)
    {
        var fallback = TokenExchangeResult.Failure(
            "token_exchange_failed",
            "The identity provider could not complete sign-in. Your local decks remain available in guest mode.");
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error", out var errorElement) &&
                errorElement.ValueKind == JsonValueKind.String &&
                KnownTokenErrors.TryGetValue(errorElement.GetString()!.Trim(), out var mapped))
            {
                if (isRefresh && mapped.Code == "invalid_grant")
                {
                    return TokenExchangeResult.Failure(
                        mapped.Code,
                        "The account refresh grant expired or was reused. Sign in again to continue.");
                }

                return TokenExchangeResult.Failure(mapped.Code, mapped.Message);
            }

            return fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    private static JsonDocument? TryDecodeJwtPayload(string token)
    {
        if (token.Length > MaxJwtLength)
            return null;

        var parts = token.Split('.');
        if (parts.Length != 3 || parts.Any(string.IsNullOrEmpty))
            return null;

        try
        {
            var headerBytes = Base64Url.DecodeFromChars(parts[0]);
            var payloadBytes = Base64Url.DecodeFromChars(parts[1]);
            _ = Base64Url.DecodeFromChars(parts[2]);

            using var headerDoc = JsonDocument.Parse(headerBytes);
            if (headerDoc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var parsedPayload = JsonDocument.Parse(payloadBytes);
            if (parsedPayload.RootElement.ValueKind != JsonValueKind.Object)
            {
                parsedPayload.Dispose();
                return null;
            }

            return parsedPayload;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    private static bool HasBearerTokenType(JsonElement root) =>
        root.TryGetProperty("token_type", out var tokenTypeElement) &&
        tokenTypeElement.ValueKind == JsonValueKind.String &&
        string.Equals(tokenTypeElement.GetString(), "Bearer", StringComparison.OrdinalIgnoreCase);

    private static bool MatchesAuthority(string tokenIssuer, string configuredAuthority)
    {
        try
        {
            return string.Equals(
                AccountIdentity.NormalizeIssuer(tokenIssuer),
                configuredAuthority,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool HasExpectedAudience(JsonElement claims, string expectedAudience)
    {
        if (!claims.TryGetProperty("aud", out var audElement))
            return false;

        if (audElement.ValueKind == JsonValueKind.String)
            return string.Equals(audElement.GetString(), expectedAudience, StringComparison.Ordinal);

        if (audElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in audElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String &&
                    string.Equals(item.GetString(), expectedAudience, StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }

    private static bool TryReadExpiration(JsonElement claims, out DateTimeOffset expiresAtUtc)
    {
        expiresAtUtc = default;
        if (!claims.TryGetProperty("exp", out var expElement) ||
            expElement.ValueKind != JsonValueKind.Number ||
            !expElement.TryGetInt64(out var expSeconds) ||
            expSeconds <= 0)
            return false;

        try
        {
            expiresAtUtc = DateTimeOffset.FromUnixTimeSeconds(expSeconds);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static string? ExtractSafeDisplayHandle(JsonElement idClaims) =>
        new[] { "nickname", "preferred_username", "name" }
            .Select(claimName => ReadRequiredString(idClaims, claimName)?.Trim())
            .FirstOrDefault(trimmed =>
                trimmed is not null &&
                trimmed.Length <= 64 &&
                !AccountIdentity.ContainsControlCharacters(trimmed));

    private static string? ReadRequiredString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;
        var value = prop.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static bool FixedTimeEquals(string expected, string actual)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private CancellationTokenSource CreateOperationCancellation(CancellationToken cancellationToken)
    {
        var operationCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (httpClient.Timeout != Timeout.InfiniteTimeSpan)
            operationCancellation.CancelAfter(httpClient.Timeout);
        return operationCancellation;
    }

    private static async Task<string?> ReadBoundedUtf8Async(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
                return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            if (buffer.Length + read > maxBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }
    }
}
