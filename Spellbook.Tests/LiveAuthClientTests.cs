using System.Buffers.Text;
using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spellbook.Layout;
using Spellbook.Pages;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class LiveAuthClientTests
{
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.Parse("2026-12-06T12:00:00Z");
    private static readonly Uri AppOrigin = new("https://spellbook-ag4.pages.dev/");
    private const string Authority = "https://spellbook-test.us.auth0.com";
    private const string Issuer = "https://spellbook-test.us.auth0.com/";
    private const string ClientId = "spellbook_public_spa_client_id";
    private const string Audience = "https://spellbook-ag4.pages.dev/api";

    private static OidcClientConfiguration CreateConfig(string? audience = Audience) =>
        OidcClientConfiguration.Create(
            Authority,
            ClientId,
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile",
            audience: audience);

    private static string BuildJwt(object payload, object? header = null)
    {
        var headerJson = JsonSerializer.Serialize(header ?? new { alg = "RS256", typ = "JWT", kid = "k1" });
        var payloadJson = JsonSerializer.Serialize(payload);
        var encodedHeader = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(headerJson));
        var encodedPayload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payloadJson));
        var signature = Base64Url.EncodeToString(Encoding.UTF8.GetBytes("synthetic-sig"));
        return $"{encodedHeader}.{encodedPayload}.{signature}";
    }

    private static HttpResponseMessage CreateResponse(HttpStatusCode status, string? body = null, string mediaType = "application/json") =>
        body is null
            ? new HttpResponseMessage(status)
            : new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, mediaType)
            };

    private static HttpResponseMessage CreateStreamResponse(HttpStatusCode status, Stream stream) =>
        new(status) { Content = new StreamContent(stream) };

    private static string CreateValidTokenResponseJson(
        string nonce,
        DateTimeOffset now,
        string subject = "auth0|alice",
        string? nickname = "Alice",
        string? preferredUsername = null,
        string? name = null,
        object? accessAud = null,
        object? idAud = null,
        int expiresIn = 1800,
        int accessExpOffsetSeconds = 3600,
        int idExpOffsetSeconds = 3600,
        string accessIssuer = Issuer,
        string idIssuer = Issuer,
        string? idSubject = null,
        string? tokenType = "Bearer")
    {
        var accessToken = BuildJwt(new
        {
            iss = accessIssuer,
            sub = subject,
            aud = accessAud ?? Audience,
            exp = now.AddSeconds(accessExpOffsetSeconds).ToUnixTimeSeconds()
        });

        var idClaims = new Dictionary<string, object?>
        {
            ["iss"] = idIssuer,
            ["sub"] = idSubject ?? subject,
            ["aud"] = idAud ?? ClientId,
            ["nonce"] = nonce,
            ["exp"] = now.AddSeconds(idExpOffsetSeconds).ToUnixTimeSeconds()
        };
        if (nickname is not null) idClaims["nickname"] = nickname;
        if (preferredUsername is not null) idClaims["preferred_username"] = preferredUsername;
        if (name is not null) idClaims["name"] = name;
        var idToken = BuildJwt(idClaims);

        var body = new Dictionary<string, object?>
        {
            ["access_token"] = accessToken,
            ["id_token"] = idToken,
            ["expires_in"] = expiresIn
        };
        if (tokenType is not null)
            body["token_type"] = tokenType;
        return JsonSerializer.Serialize(body);
    }

    [TestMethod]
    public async Task AuthConfigClientParsesEnabledDisabledAndFailsClosedOnInvalidOrErrorResponses()
    {
        var enabledJson = JsonSerializer.Serialize(new
        {
            enabled = true,
            authority = Authority,
            clientId = ClientId,
            audience = Audience,
            storageEnabled = true
        });
        var parsed = AuthConfigClient.ParseConfig(enabledJson, AppOrigin);
        TestChecks.IsTrue(parsed.Enabled);
        TestChecks.IsTrue(parsed.StorageEnabled);
        Assert.IsNotNull(parsed.OidcConfiguration);
        TestChecks.AreEqual(Authority, parsed.OidcConfiguration.Authority);
        TestChecks.AreEqual(ClientId, parsed.OidcConfiguration.ClientId);
        TestChecks.AreEqual(Audience, parsed.OidcConfiguration.Audience);
        TestChecks.AreEqual("https://spellbook-ag4.pages.dev/authentication/login-callback", parsed.OidcConfiguration.RedirectUri.AbsoluteUri);
        TestChecks.AreEqual("https://spellbook-ag4.pages.dev/settings", parsed.OidcConfiguration.PostLogoutRedirectUri.AbsoluteUri);

        var authOnly = AuthConfigClient.ParseConfig(
            """{"enabled":true,"authority":"https://spellbook-test.us.auth0.com","clientId":"cid","audience":null,"storageEnabled":false}""",
            AppOrigin);
        TestChecks.IsTrue(authOnly.Enabled);
        TestChecks.IsFalse(authOnly.StorageEnabled);
        TestChecks.IsNull(authOnly.OidcConfiguration!.Audience);

        foreach (var badJson in new string?[]
        {
            null,
            "",
            "{bad-json",
            "[]",
            """{"enabled":false,"authority":"https://spellbook-test.us.auth0.com","clientId":"cid"}""",
            """{"enabled":true,"clientId":"cid"}""",
            """{"enabled":true,"authority":"https://spellbook-test.us.auth0.com"}""",
            """{"enabled":true,"authority":"https://spellbook-test.us.auth0.com","clientId":"cid","audience":123}""",
            """{"enabled":true,"authority":"http://insecure.auth0.com","clientId":"cid"}"""
        })
        {
            var result = AuthConfigClient.ParseConfig(badJson, AppOrigin);
            TestChecks.IsFalse(result.Enabled);
            TestChecks.IsFalse(result.StorageEnabled);
            TestChecks.IsNull(result.OidcConfiguration);
        }

        TestChecks.IsFalse(AuthConfigClient.ParseConfig(enabledJson, null).Enabled);
        TestChecks.IsFalse(AuthConfigClient.ParseConfig(enabledJson, new Uri("/relative", UriKind.Relative)).Enabled);
        TestChecks.Throws<ArgumentNullException>(() => new AuthConfigClient(null!));

        // HTTP failure modes fail closed to Disabled.
        var noOriginClient = new AuthConfigClient(new HttpClient(new StubHandler((_, _) => throw new InvalidOperationException())));
        TestChecks.IsFalse((await noOriginClient.LoadAsync()).Enabled);

        var failingHandlers = new Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[]
        {
            (_, _) => Task.FromResult(CreateResponse(HttpStatusCode.NotFound)),
            (_, _) => Task.FromResult(CreateResponse(HttpStatusCode.ServiceUnavailable)),
            (_, _) => Task.FromResult(CreateResponse(HttpStatusCode.OK, new string('x', AuthConfigClient.MaxResponseBytes + 1), "text/plain")),
            (_, _) => Task.FromResult(CreateStreamResponse(HttpStatusCode.OK, new UnboundedLengthStream(new byte[AuthConfigClient.MaxResponseBytes + 32]))),
            (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("offline")),
            (_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout"))
        };
        foreach (var client in failingHandlers.Select(handler => new AuthConfigClient(new HttpClient(new StubHandler(handler)) { BaseAddress = AppOrigin })))
        {
            var loaded = await client.LoadAsync();
            TestChecks.IsFalse(loaded.Enabled);
        }

        // Caller cancellation propagates mid-flight and does not cache the failure.
        var fetchCalls = 0;
        using var cts = new CancellationTokenSource();
        var cancelClient = new AuthConfigClient(new HttpClient(new StubHandler((_, ct) =>
        {
            fetchCalls++;
            if (fetchCalls == 1)
            {
                cts.Cancel();
                return Task.FromCanceled<HttpResponseMessage>(ct);
            }
            return Task.FromResult(CreateResponse(HttpStatusCode.OK, enabledJson));
        })) { BaseAddress = AppOrigin });

        var boundary = new AccountSessionBoundary();
        await TestChecks.ThrowsAsync<OperationCanceledException>(() => cancelClient.EnsureLoadedAsync(boundary, cts.Token));
        TestChecks.IsFalse(boundary.IsSignInConfigured);

        var notifications = 0;
        boundary.SessionChanged += () => notifications++;
        var loadedConfig = await cancelClient.EnsureLoadedAsync(boundary);
        TestChecks.IsTrue(loadedConfig.Enabled);
        TestChecks.IsTrue(boundary.IsSignInConfigured);
        TestChecks.IsTrue(boundary.IsStorageEnabled);
        TestChecks.AreEqual(1, notifications);

        // Second call uses cached load and does not re-fetch or re-notify.
        var cachedConfig = await cancelClient.EnsureLoadedAsync(boundary);
        TestChecks.IsTrue(cachedConfig.Enabled);
        TestChecks.AreEqual(2, fetchCalls);
        TestChecks.AreEqual(1, notifications);

        // Pre-configured boundary short-circuits without HTTP fetch.
        var preconfigured = new AccountSessionBoundary(CreateConfig(), storageEnabled: true);
        var noCallClient = new AuthConfigClient(new HttpClient(new StubHandler((_, _) => throw new InvalidOperationException())) { BaseAddress = AppOrigin });
        var shortCircuited = await noCallClient.EnsureLoadedAsync(preconfigured);
        TestChecks.IsTrue(shortCircuited.Enabled);
        TestChecks.IsTrue(shortCircuited.StorageEnabled);

        // Transient 503 fails closed without caching the outage so a later retry succeeds once connectivity recovers.
        var recoveryCalls = 0;
        var recoveringClient = new AuthConfigClient(new HttpClient(new StubHandler((_, _) =>
        {
            recoveryCalls++;
            return Task.FromResult(recoveryCalls == 1
                ? CreateResponse(HttpStatusCode.ServiceUnavailable)
                : CreateResponse(HttpStatusCode.OK, enabledJson));
        })) { BaseAddress = AppOrigin });
        var recoveringBoundary = new AccountSessionBoundary();
        TestChecks.IsFalse((await recoveringClient.EnsureLoadedAsync(recoveringBoundary)).Enabled);
        TestChecks.IsFalse(recoveringBoundary.IsSignInConfigured);
        TestChecks.IsTrue((await recoveringClient.EnsureLoadedAsync(recoveringBoundary)).Enabled);
        TestChecks.IsTrue(recoveringBoundary.IsSignInConfigured);
        TestChecks.AreEqual(2, recoveryCalls);
    }

    [TestMethod]
    public async Task OidcTokenClientExchangesAuthorizationCodeWithPkceAndValidatesClaims()
    {
        var config = CreateConfig();
        TestChecks.AreEqual($"{Authority}/oauth/token", OidcTokenClient.BuildTokenEndpoint(config).AbsoluteUri);
        TestChecks.Throws<ArgumentNullException>(() => new OidcTokenClient(null!));

        var pending = PkceAuthFlow.CreateAuthorizationRequest(config, "/settings", BaseTime);
        var callback = PkceAuthFlow.ValidateCallback(pending, new AuthCallbackParameters("auth-code-xyz", pending.State), BaseTime.AddMinutes(1));
        TestChecks.IsTrue(callback.Succeeded);

        string? capturedForm = null;
        Uri? capturedUri = null;
        var handler = new StubHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedForm = await req.Content!.ReadAsStringAsync(ct);
            var json = CreateValidTokenResponseJson(callback.Nonce!, BaseTime, nickname: "Alice_MTG");
            return CreateResponse(HttpStatusCode.OK, json);
        });

        var client = new OidcTokenClient(new HttpClient(handler), new FixedTimeProvider(BaseTime));
        var result = await client.ExchangeCodeAsync(config, callback);
        TestChecks.IsTrue(result.Succeeded);
        Assert.IsNotNull(result.Identity);
        Assert.IsNotNull(result.AccessToken);
        TestChecks.AreEqual($"{Authority}/oauth/token", capturedUri!.AbsoluteUri);
        TestChecks.Contains("grant_type=authorization_code", capturedForm!);
        TestChecks.Contains($"client_id={Uri.EscapeDataString(ClientId)}", capturedForm!);
        TestChecks.Contains("code=auth-code-xyz", capturedForm!);
        TestChecks.Contains($"code_verifier={Uri.EscapeDataString(pending.CodeVerifier)}", capturedForm!);
        TestChecks.DoesNotContain("client_secret", capturedForm!);
        TestChecks.AreEqual("Alice_MTG", result.Identity.PublicLabel);
        TestChecks.AreEqual(Issuer, result.Identity.Issuer);
        TestChecks.AreEqual("auth0|alice", result.Identity.Subject);
        TestChecks.AreEqual(BaseTime.AddSeconds(1800), result.ExpiresAtUtc);
        TestChecks.DoesNotContain(result.AccessToken, result.ToString());
        TestChecks.Contains("Tokens=[REDACTED]", result.ToString());

        // Incomplete callback fails before making network requests.
        var failCallback = new AuthCallbackResult(false, null, "/", "invalid_state", "bad");
        var incomplete = await client.ExchangeCodeAsync(config, failCallback);
        TestChecks.IsFalse(incomplete.Succeeded);
        TestChecks.AreEqual("invalid_callback", incomplete.ErrorCode);

        // Provider error mapping (known OAuth errors and unknown/non-JSON responses).
        foreach (var (body, expectedCode) in new[]
        {
            ("""{"error":"invalid_grant","error_description":"raw secret"}""", "invalid_grant"),
            ("""{"error":"access_denied"}""", "access_denied"),
            ("""{"error":"invalid_request"}""", "invalid_request"),
            ("""{"error":"temporarily_unavailable"}""", "temporarily_unavailable"),
            ("""{"error":"server_error"}""", "server_error"),
            ("""{"error":"unknown_vendor_code"}""", "token_exchange_failed"),
            ("not-json", "token_exchange_failed")
        })
        {
            var errClient = new OidcTokenClient(new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(CreateResponse(HttpStatusCode.BadRequest, body)))), new FixedTimeProvider(BaseTime));
            var errResult = await errClient.ExchangeCodeAsync(config, callback);
            TestChecks.IsFalse(errResult.Succeeded);
            TestChecks.AreEqual(expectedCode, errResult.ErrorCode);
            TestChecks.DoesNotContain("raw secret", errResult.ErrorMessage!);
        }

        // Oversized responses, network errors, timeout, and caller cancellation.
        var bigHeaderClient = new OidcTokenClient(new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(CreateResponse(HttpStatusCode.OK, new string('a', OidcTokenClient.MaxTokenResponseBytes + 1), "text/plain")))), new FixedTimeProvider(BaseTime));
        TestChecks.AreEqual("invalid_response", (await bigHeaderClient.ExchangeCodeAsync(config, callback)).ErrorCode);

        var bigStreamClient = new OidcTokenClient(new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(CreateStreamResponse(HttpStatusCode.OK, new UnboundedLengthStream(new byte[OidcTokenClient.MaxTokenResponseBytes + 16]))))), new FixedTimeProvider(BaseTime));
        TestChecks.AreEqual("invalid_response", (await bigStreamClient.ExchangeCodeAsync(config, callback)).ErrorCode);

        var offlineClient = new OidcTokenClient(new HttpClient(new StubHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("offline")))), new FixedTimeProvider(BaseTime));
        TestChecks.AreEqual("network_error", (await offlineClient.ExchangeCodeAsync(config, callback)).ErrorCode);

        var timeoutClient = new OidcTokenClient(new HttpClient(new StubHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout")))), new FixedTimeProvider(BaseTime));
        TestChecks.AreEqual("network_error", (await timeoutClient.ExchangeCodeAsync(config, callback)).ErrorCode);

        // Mid-flight cancellation during HTTP request propagates cleanly.
        using var midFlightCts = new CancellationTokenSource();
        var midFlightCancelClient = new OidcTokenClient(new HttpClient(new StubHandler((_, ct) =>
        {
            midFlightCts.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(ct);
        })), new FixedTimeProvider(BaseTime));
        await TestChecks.ThrowsAsync<OperationCanceledException>(() => midFlightCancelClient.ExchangeCodeAsync(config, callback, midFlightCts.Token));
    }

    [TestMethod]
    public void OidcTokenClientRejectsMalformedMismatchedAndExpiredTokenResponses()
    {
        var config = CreateConfig();
        const string nonce = "expected-nonce-123";

        // Array audience, preferred_username/name handle fallbacks, and exp-capped expiry.
        var arrayAudJson = CreateValidTokenResponseJson(
            nonce,
            BaseTime,
            nickname: null,
            preferredUsername: "jace_beleren",
            accessAud: new[] { "https://other.api", Audience },
            idAud: new[] { ClientId },
            expiresIn: 7200,
            accessExpOffsetSeconds: 900);
        var arrayAudResult = OidcTokenClient.ParseAndValidateTokenResponse(arrayAudJson, config, nonce, BaseTime);
        TestChecks.IsTrue(arrayAudResult.Succeeded);
        TestChecks.AreEqual("jace_beleren", arrayAudResult.Identity!.PublicLabel);
        TestChecks.AreEqual(BaseTime.AddSeconds(900), arrayAudResult.ExpiresAtUtc);

        // Overlong nickname skipped in favor of name; control-char name falls back to anonymous label.
        var fallbackNameJson = CreateValidTokenResponseJson(
            nonce,
            BaseTime,
            nickname: new string('x', 80),
            name: "Chandra");
        var fallbackNameResult = OidcTokenClient.ParseAndValidateTokenResponse(fallbackNameJson, config, nonce, BaseTime);
        TestChecks.IsTrue(fallbackNameResult.Succeeded);
        TestChecks.AreEqual("Chandra", fallbackNameResult.Identity!.PublicLabel);

        var controlHandleJson = CreateValidTokenResponseJson(
            nonce,
            BaseTime,
            nickname: null,
            name: "bad\nhandle");
        var controlHandleResult = OidcTokenClient.ParseAndValidateTokenResponse(controlHandleJson, config, nonce, BaseTime);
        TestChecks.IsTrue(controlHandleResult.Succeeded);
        TestChecks.Contains("Account ", controlHandleResult.Identity!.PublicLabel);

        // Missing expires_in falls back to access_token exp.
        var noExpiresIn = JsonSerializer.Serialize(new
        {
            access_token = BuildJwt(new { iss = Issuer, sub = "auth0|1", aud = Audience, exp = BaseTime.AddMinutes(20).ToUnixTimeSeconds() }),
            id_token = BuildJwt(new { iss = Issuer, sub = "auth0|1", aud = ClientId, nonce, exp = BaseTime.AddMinutes(30).ToUnixTimeSeconds() })
        });
        var noExpiresInResult = OidcTokenClient.ParseAndValidateTokenResponse(noExpiresIn, config, nonce, BaseTime);
        TestChecks.IsTrue(noExpiresInResult.Succeeded);
        TestChecks.AreEqual(BaseTime.AddMinutes(20), noExpiresInResult.ExpiresAtUtc);

        // Negative validation cases.
        var badCases = new (string Json, string ExpectedError)[]
        {
            ("", "invalid_response"),
            ("[]", "invalid_response"),
            ("{bad", "invalid_response"),
            (CreateValidTokenResponseJson(nonce, BaseTime, tokenType: "DPoP"), "invalid_token_type"),
            ("""{"access_token":"only-one"}""", "missing_tokens"),
            (CreateValidTokenResponseJson(nonce, BaseTime, expiresIn: 0), "invalid_expiry"),
            (CreateValidTokenResponseJson(nonce, BaseTime, expiresIn: 40 * 24 * 3600), "invalid_expiry"),
            ("""{"access_token":"not-a-jwt","id_token":"a.b.c"}""", "malformed_token"),
            (JsonSerializer.Serialize(new { access_token = new string('a', OidcTokenClient.MaxJwtLength + 1), id_token = "a.b.c" }), "malformed_token"),
            (JsonSerializer.Serialize(new { access_token = "!!!.!!!.!!!", id_token = "a.b.c" }), "malformed_token"),
            (JsonSerializer.Serialize(new { access_token = $"{Base64Url.EncodeToString("[]"u8)}.{Base64Url.EncodeToString("{}"u8)}.sig", id_token = "a.b.c" }), "malformed_token"),
            (JsonSerializer.Serialize(new { access_token = $"{Base64Url.EncodeToString("{}"u8)}.{Base64Url.EncodeToString("[]"u8)}.sig", id_token = "a.b.c" }), "malformed_token"),
            (JsonSerializer.Serialize(new
            {
                access_token = BuildJwt(new { iss = Issuer, aud = Audience, exp = BaseTime.AddMinutes(10).ToUnixTimeSeconds() }),
                id_token = BuildJwt(new { iss = Issuer, sub = "auth0|1", aud = ClientId, nonce, exp = BaseTime.AddMinutes(10).ToUnixTimeSeconds() })
            }), "missing_claims"),
            (CreateValidTokenResponseJson(nonce, BaseTime, accessIssuer: "https://evil.example/"), "invalid_issuer"),
            (CreateValidTokenResponseJson(nonce, BaseTime, accessIssuer: "http://not-https/", idIssuer: "http://not-https/"), "invalid_issuer"),
            (CreateValidTokenResponseJson(nonce, BaseTime, idSubject: "auth0|bob"), "subject_mismatch"),
            (CreateValidTokenResponseJson("wrong-nonce", BaseTime), "invalid_nonce"),
            (CreateValidTokenResponseJson(nonce, BaseTime, accessAud: "https://other.api"), "invalid_audience"),
            (CreateValidTokenResponseJson(nonce, BaseTime, accessAud: new[] { "https://other.api" }), "invalid_audience"),
            (JsonSerializer.Serialize(new
            {
                access_token = BuildJwt(new { iss = Issuer, sub = "auth0|1", exp = BaseTime.AddMinutes(10).ToUnixTimeSeconds() }),
                id_token = BuildJwt(new { iss = Issuer, sub = "auth0|1", aud = ClientId, nonce, exp = BaseTime.AddMinutes(10).ToUnixTimeSeconds() })
            }), "invalid_audience"),
            (CreateValidTokenResponseJson(nonce, BaseTime, idAud: "wrong-client"), "invalid_id_audience"),
            (CreateValidTokenResponseJson(nonce, BaseTime, accessExpOffsetSeconds: -10), "expired_token"),
            (CreateValidTokenResponseJson(nonce, BaseTime, idExpOffsetSeconds: -10), "expired_token"),
            (JsonSerializer.Serialize(new
            {
                access_token = BuildJwt(new { iss = Issuer, sub = "auth0|1", aud = Audience, exp = long.MaxValue }),
                id_token = BuildJwt(new { iss = Issuer, sub = "auth0|1", aud = ClientId, nonce, exp = BaseTime.AddMinutes(10).ToUnixTimeSeconds() })
            }), "expired_token"),
            (JsonSerializer.Serialize(new
            {
                access_token = BuildJwt(new { iss = Issuer, sub = "auth0|1", aud = Audience }),
                id_token = BuildJwt(new { iss = Issuer, sub = "auth0|1", aud = ClientId, nonce, exp = BaseTime.AddMinutes(10).ToUnixTimeSeconds() })
            }), "expired_token")
        };

        foreach (var (json, expectedError) in badCases)
        {
            var result = OidcTokenClient.ParseAndValidateTokenResponse(json, config, nonce, BaseTime);
            TestChecks.IsFalse(result.Succeeded);
            TestChecks.AreEqual(expectedError, result.ErrorCode);
        }
    }

    [TestMethod]
    public async Task LivePkceSignInCallbackAndLogoutFlowWorksEndToEndInComponents()
    {
        using var context = new BunitContext();
        var clock = new FixedTimeProvider(BaseTime);
        var txStore = new MemoryTransactionStore();
        var boundary = new AccountSessionBoundary(null, clock, transactionStore: txStore);

        var configJson = JsonSerializer.Serialize(new
        {
            enabled = true,
            authority = Authority,
            clientId = ClientId,
            audience = Audience,
            storageEnabled = true
        });

        string? issuedNonce = null;
        var httpClient = new HttpClient(new StubHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == AuthConfigClient.ConfigPath)
                return Task.FromResult(CreateResponse(HttpStatusCode.OK, configJson));

            if (req.RequestUri.AbsoluteUri == $"{Authority}/oauth/token")
                return Task.FromResult(CreateResponse(HttpStatusCode.OK, CreateValidTokenResponseJson(issuedNonce!, BaseTime, nickname: "Liliana")));

            return Task.FromResult(CreateResponse(HttpStatusCode.NotFound));
        })) { BaseAddress = AppOrigin };

        context.Services.AddSingleton(boundary);
        context.Services.AddSingleton(new AuthConfigClient(httpClient, AppOrigin));
        context.Services.AddSingleton(new OidcTokenClient(httpClient, clock));

        // 1. AccountControls loads runtime config and starts PKCE redirect.
        var controls = context.Render<AccountControls>();
        TestChecks.IsTrue(boundary.IsSignInConfigured);
        TestChecks.IsTrue(boundary.IsStorageEnabled);
        TestChecks.IsFalse(controls.Find("button").HasAttribute("disabled"));
        controls.Find("button").Click();

        var nav = context.Services.GetRequiredService<NavigationManager>();
        TestChecks.Contains($"{Authority}/authorize?", nav.Uri);
        Assert.IsNotNull(txStore.LastSaved);
        issuedNonce = txStore.LastSaved.Nonce;

        // 2. Callback page validates state, exchanges PKCE code for tokens, signs in, and redirects safely to /settings.
        var callbackUrl = $"https://spellbook-ag4.pages.dev/authentication/login-callback?code=code-123&state={Uri.EscapeDataString(txStore.LastSaved.State)}&extra=1";
        nav.NavigateTo(callbackUrl);
        context.Render<LoginCallback>();

        TestChecks.AreEqual(AccountSessionStatus.Authenticated, boundary.GetSession().Status);
        TestChecks.AreEqual("Liliana", boundary.GetSession().Identity!.PublicLabel);
        Assert.IsNotNull(boundary.GetAccessToken());
        TestChecks.IsTrue(nav.Uri.EndsWith("/settings", StringComparison.Ordinal));

        // 3. AccountControls renders signed-in state; Sign out clears token and navigates to Auth0 RP-initiated logout.
        controls.Render();
        TestChecks.Contains("Signed in as", controls.Markup);
        controls.Find("button").Click();
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
        TestChecks.Contains($"{Authority}/v2/logout?", nav.Uri);
        TestChecks.Contains($"client_id={Uri.EscapeDataString(ClientId)}", nav.Uri);
        TestChecks.Contains("returnTo=", nav.Uri);

        // 4. Signing out when BuildLogoutUri is null navigates to relative return path.
        var unconfiguredBoundary = new AccountSessionBoundary(null, clock);
        unconfiguredBoundary.CompleteSignIn(AccountIdentity.Create(Issuer, "auth0|x", "X"), BaseTime.AddMinutes(10), accessToken: "tok");
        TestChecks.IsNull(unconfiguredBoundary.BuildLogoutUri());
        TestChecks.AreEqual("tok", unconfiguredBoundary.GetAccessToken());
        var unconfiguredControls = context.Render<AccountControls>(p => p.Add(x => x.Session, unconfiguredBoundary));
        unconfiguredControls.Find("button").Click();
        TestChecks.IsNull(unconfiguredBoundary.GetAccessToken());
        TestChecks.IsTrue(nav.Uri.EndsWith("/settings", StringComparison.Ordinal));

        // 5. Blocked browser sessionStorage during Sign in shows a recovery alert and does not redirect.
        var blockedBoundary = new AccountSessionBoundary(CreateConfig(), clock, transactionStore: new ThrowingTransactionStore());
        var uriBefore = nav.Uri;
        var blockedControls = context.Render<AccountControls>(p => p.Add(x => x.Session, blockedBoundary));
        blockedControls.Find("button").Click();
        TestChecks.Contains("session storage is unavailable", blockedControls.Find("[role=alert]").TextContent);
        TestChecks.AreEqual(uriBefore, nav.Uri);
    }

    [TestMethod]
    public async Task LoginCallbackHandlesMissingServicesUnconfiguredErrorsAndSupersededAttempts()
    {
        // Query parser edge cases.
        var parsedEmpty = LoginCallback.ParseCallbackParameters("not-a-uri");
        TestChecks.IsNull(parsedEmpty.Code);
        var parsedMulti = LoginCallback.ParseCallbackParameters("https://spellbook-ag4.pages.dev/authentication/login-callback?&&code=c1&code=c2&state=s+1&error=access_denied&error_description=desc+text&flag");
        TestChecks.AreEqual("c1", parsedMulti.Code);
        TestChecks.AreEqual("s 1", parsedMulti.State);
        TestChecks.AreEqual("access_denied", parsedMulti.Error);
        TestChecks.AreEqual("desc text", parsedMulti.ErrorDescription);

        // Missing services.
        using (var ctx = new BunitContext())
        {
            var page = ctx.Render<LoginCallback>();
            TestChecks.Contains("unavailable", page.Find("[role=alert]").TextContent);
        }

        // Unconfigured runtime config.
        using (var ctx = new BunitContext())
        {
            var disabledHttp = new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(CreateResponse(HttpStatusCode.OK, """{"enabled":false}""")))) { BaseAddress = AppOrigin };
            ctx.Services.AddSingleton(new AccountSessionBoundary());
            ctx.Services.AddSingleton(new AuthConfigClient(disabledHttp, AppOrigin));
            ctx.Services.AddSingleton(new OidcTokenClient(disabledHttp));
            var page = ctx.Render<LoginCallback>();
            TestChecks.Contains("not configured", page.Find("[role=alert]").TextContent);
        }

        // Denied browser sessionStorage throws JSException during callback validation and shows recovery UI without token exchange.
        using (var ctx = new BunitContext())
        {
            var clock = new FixedTimeProvider(BaseTime);
            var tokenCalled = false;
            var boundary = new AccountSessionBoundary(CreateConfig(), clock, transactionStore: new ThrowingTransactionStore());
            var tokenHttp = new HttpClient(new StubHandler((_, _) =>
            {
                tokenCalled = true;
                return Task.FromResult(CreateResponse(HttpStatusCode.OK, "{}"));
            })) { BaseAddress = AppOrigin };

            ctx.Services.AddSingleton(boundary);
            ctx.Services.AddSingleton(new OidcTokenClient(tokenHttp, clock));
            var nav = ctx.Services.GetRequiredService<NavigationManager>();
            nav.NavigateTo("https://spellbook-ag4.pages.dev/authentication/login-callback?code=c&state=s");
            var storageDeniedPage = ctx.Render<LoginCallback>();
            TestChecks.Contains("session storage is unavailable", storageDeniedPage.Find("[role=alert]").TextContent);
            TestChecks.IsFalse(tokenCalled);
        }

        // Invalid state & token exchange failure & superseded sign-in attempt.
        using (var ctx = new BunitContext())
        {
            var clock = new FixedTimeProvider(BaseTime);
            var txStore = new MemoryTransactionStore();
            var boundary = new AccountSessionBoundary(CreateConfig(), clock, transactionStore: txStore);

            var failTokenHttp = new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(CreateResponse(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""")))) { BaseAddress = AppOrigin };

            ctx.Services.AddSingleton(boundary);
            ctx.Services.AddSingleton(new OidcTokenClient(failTokenHttp, clock));
            var nav = ctx.Services.GetRequiredService<NavigationManager>();

            // Invalid state without pending request.
            nav.NavigateTo("https://spellbook-ag4.pages.dev/authentication/login-callback?code=c&state=bad");
            var invalidStatePage = ctx.Render<LoginCallback>();
            TestChecks.Contains("No active sign-in request", invalidStatePage.Find("[role=alert]").TextContent);

            // Token exchange failure.
            var req = await boundary.BeginSignInAsync("/settings");
            nav.NavigateTo($"https://spellbook-ag4.pages.dev/authentication/login-callback?code=c&state={Uri.EscapeDataString(req!.State)}");
            var exchangeFailedPage = ctx.Render<LoginCallback>();
            TestChecks.Contains("expired or was already used", exchangeFailedPage.Find("[role=alert]").TextContent);
        }

        // Superseded sign-in attempt (sign-out happens mid-exchange).
        using (var ctx = new BunitContext())
        {
            var clock = new FixedTimeProvider(BaseTime);
            var txStore = new MemoryTransactionStore();
            var boundary = new AccountSessionBoundary(CreateConfig(), clock, transactionStore: txStore);
            var req = await boundary.BeginSignInAsync("/settings");

            var supersedeHttp = new HttpClient(new StubHandler(async (_, _) =>
            {
                await boundary.SignOutAsync();
                return CreateResponse(HttpStatusCode.OK, CreateValidTokenResponseJson(req!.Nonce, BaseTime));
            })) { BaseAddress = AppOrigin };

            ctx.Services.AddSingleton(boundary);
            ctx.Services.AddSingleton(new OidcTokenClient(supersedeHttp, clock));
            var nav = ctx.Services.GetRequiredService<NavigationManager>();
            nav.NavigateTo($"https://spellbook-ag4.pages.dev/authentication/login-callback?code=c&state={Uri.EscapeDataString(req!.State)}");

            var supersededPage = ctx.Render<LoginCallback>();
            TestChecks.Contains("session changed", supersededPage.Find("[role=alert]").TextContent);
            TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        }
    }

    [TestMethod]
    public async Task ApplyRuntimeConfigInvalidatesActiveSessionAndPendingAttemptsOnDisableOrProviderChange()
    {
        var clock = new FixedTimeProvider(BaseTime);
        var cleared = 0;
        var boundary = new AccountSessionBoundary(CreateConfig(), clock, () => cleared++);
        var alice = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");

        // Disabling auth revokes an active authenticated session and clears its access token.
        boundary.CompleteSignIn(alice, BaseTime.AddHours(1), accessToken: "secret-access-token");
        TestChecks.AreEqual("secret-access-token", boundary.GetAccessToken());

        boundary.ApplyRuntimeConfig(RuntimeAuthConfig.Disabled);
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
        TestChecks.IsFalse(boundary.IsSignInConfigured);
        TestChecks.IsFalse(boundary.IsStorageEnabled);
        TestChecks.AreEqual(1, cleared);

        // Replacing an established configuration invalidates both active session and in-flight sign-in attempts.
        var initialConfig = CreateConfig();
        boundary.ApplyRuntimeConfig(new RuntimeAuthConfig(true, true, initialConfig));
        var req = await boundary.BeginSignInAsync("/settings");
        var validated = await boundary.ValidateCallbackAsync(new AuthCallbackParameters("code-1", req!.State));
        TestChecks.IsTrue(validated.Succeeded);

        var replacementConfig = OidcClientConfiguration.Create(
            "https://other-tenant.us.auth0.com",
            "other_client_id",
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile",
            audience: Audience);
        boundary.ApplyRuntimeConfig(new RuntimeAuthConfig(true, true, replacementConfig));

        TestChecks.Throws<InvalidOperationException>(() =>
            boundary.CompleteSignIn(alice, BaseTime.AddHours(1), validated.SignInAttemptGeneration, "tok"));

        // Disabling and re-enabling the same config invalidates any persisted PKCE transaction in IPkceAuthRequestStore.
        var txStore = new MemoryTransactionStore();
        var storeBoundary = new AccountSessionBoundary(initialConfig, clock, transactionStore: txStore);
        var persistedReq = await storeBoundary.BeginSignInAsync("/settings");
        Assert.IsNotNull(persistedReq);
        storeBoundary.ApplyRuntimeConfig(RuntimeAuthConfig.Disabled);
        storeBoundary.ApplyRuntimeConfig(new RuntimeAuthConfig(true, true, initialConfig));
        var staleStoredCallback = await storeBoundary.ValidateCallbackAsync(new AuthCallbackParameters("stale-code", persistedReq.State));
        TestChecks.IsFalse(staleStoredCallback.Succeeded);
        TestChecks.AreEqual("missing_request", staleStoredCallback.ErrorCode);
    }

    private sealed class ThrowingTransactionStore : IPkceAuthRequestStore
    {
        public ValueTask SaveAsync(PkceAuthRequest request, CancellationToken cancellationToken = default) =>
            throw new Microsoft.JSInterop.JSException("sessionStorage denied");
        public ValueTask<PkceAuthRequest?> TakeAsync(CancellationToken cancellationToken = default) =>
            throw new Microsoft.JSInterop.JSException("sessionStorage denied");
        public ValueTask ClearAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask RevokeAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class UnboundedLengthStream(byte[] data) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var toCopy = Math.Min(count, data.Length - position);
            Array.Copy(data, position, buffer, offset, toCopy);
            position += toCopy;
            return toCopy;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class MemoryTransactionStore : IPkceAuthRequestStore
    {
        private PkceAuthRequest? stored;
        public PkceAuthRequest? LastSaved { get; private set; }
        public ValueTask SaveAsync(PkceAuthRequest request, CancellationToken cancellationToken = default)
        {
            stored = request;
            LastSaved = request;
            return ValueTask.CompletedTask;
        }
        public ValueTask<PkceAuthRequest?> TakeAsync(CancellationToken cancellationToken = default)
        {
            var result = stored;
            stored = null;
            return ValueTask.FromResult(result);
        }
        public ValueTask ClearAsync(CancellationToken cancellationToken = default)
        {
            stored = null;
            return ValueTask.CompletedTask;
        }
        public ValueTask RevokeAsync(CancellationToken cancellationToken = default)
        {
            stored = null;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => initialUtc;
    }
}
