using System.Buffers.Text;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class OidcTokenClientRefreshRotationTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-12T12:00:00Z");
    private const string Authority = "https://spellbook-test.us.auth0.com";
    private const string Issuer = "https://spellbook-test.us.auth0.com/";
    private const string ClientId = "spellbook_public_spa_client_id";
    private const string Audience = "https://spellbook-ag4.pages.dev/api";

    [TestMethod]
    public async Task RefreshTokenAsync_ProviderEchoesSubmittedRefreshToken_ReturnsFailure()
    {
        const string refreshToken = "refresh-token-to-rotate";
        var configuration = OidcClientConfiguration.Create(
            Authority,
            ClientId,
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile offline_access",
            audience: Audience);
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(CreateResponse(
                JsonSerializer.Serialize(new
                {
                    access_token = BuildJwt(new
                    {
                        iss = Issuer,
                        sub = identity.Subject,
                        aud = Audience,
                        exp = Now.AddMinutes(10).ToUnixTimeSeconds()
                    }),
                    refresh_token = refreshToken,
                    token_type = "Bearer",
                    expires_in = 300
                }))))),
            new FixedTimeProvider(Now));

        var result = await client.RefreshTokenAsync(configuration, refreshToken, identity);

        TestChecks.IsFalse(result.Succeeded);
        TestChecks.AreEqual("invalid_response", result.ErrorCode);
        TestChecks.IsNull(result.AccessToken);
        TestChecks.IsNull(result.RefreshToken);
        TestChecks.DoesNotContain(refreshToken, result.ErrorMessage!);
        TestChecks.DoesNotContain(refreshToken, result.ToString());
    }

    private static string BuildJwt(object payload)
    {
        var header = Base64Url.EncodeToString("{}"u8);
        var encodedPayload = Base64Url.EncodeToString(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)));
        var signature = Base64Url.EncodeToString("signature"u8);
        return $"{header}.{encodedPayload}.{signature}";
    }

    private static HttpResponseMessage CreateResponse(string body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) :
        HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            response(request, cancellationToken);
    }
}
