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

    private static OidcClientConfiguration CreateRefreshConfig() =>
        OidcClientConfiguration.Create(
            Authority,
            ClientId,
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile offline_access",
            audience: Audience);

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
        string? tokenType = "Bearer",
        string? refreshToken = "refresh-token-1")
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
        if (refreshToken is not null)
            body["refresh_token"] = refreshToken;
        return JsonSerializer.Serialize(body);
    }

    private static string CreateRefreshTokenResponseJson(
        DateTimeOffset now,
        string subject = "auth0|alice",
        string issuer = Issuer,
        object? accessAudience = null,
        string? tokenType = "Bearer",
        string? refreshToken = "refresh-token-2",
        int expiresIn = 1800,
        int accessExpOffsetSeconds = 3600)
    {
        var body = new Dictionary<string, object?>
        {
            ["access_token"] = BuildJwt(new
            {
                iss = issuer,
                sub = subject,
                aud = accessAudience ?? Audience,
                exp = now.AddSeconds(accessExpOffsetSeconds).ToUnixTimeSeconds()
            }),
            ["expires_in"] = expiresIn
        };
        if (tokenType is not null)
            body["token_type"] = tokenType;
        if (refreshToken is not null)
            body["refresh_token"] = refreshToken;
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
        TestChecks.AreEqual("openid profile offline_access", parsed.OidcConfiguration.Scope);
        TestChecks.IsTrue(parsed.OidcConfiguration.UsesRefreshTokens);
        TestChecks.AreEqual("https://spellbook-ag4.pages.dev/authentication/login-callback", parsed.OidcConfiguration.RedirectUri.AbsoluteUri);
        TestChecks.AreEqual("https://spellbook-ag4.pages.dev/settings", parsed.OidcConfiguration.PostLogoutRedirectUri.AbsoluteUri);

        var missingAudience = AuthConfigClient.ParseConfig(
            """{"enabled":true,"authority":"https://spellbook-test.us.auth0.com","clientId":"cid","audience":null,"storageEnabled":false}""",
            AppOrigin);
        TestChecks.IsFalse(missingAudience.Enabled);
        TestChecks.IsFalse(missingAudience.StorageEnabled);
        TestChecks.IsNull(missingAudience.OidcConfiguration);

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
    public async Task OidcTokenClientRotatesRefreshTokensAndRejectsChangedIdentityOrReuse()
    {
        var config = CreateRefreshConfig();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        string? capturedForm = null;
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler(async (req, ct) =>
            {
                capturedForm = await req.Content!.ReadAsStringAsync(ct);
                return CreateResponse(HttpStatusCode.OK, CreateRefreshTokenResponseJson(BaseTime));
            })),
            new FixedTimeProvider(BaseTime));

        var refreshed = await client.RefreshTokenAsync(config, "refresh-token-1", identity);
        TestChecks.IsTrue(refreshed.Succeeded);
        Assert.IsNotNull(refreshed.AccessToken);
        Assert.IsNotNull(refreshed.RefreshToken);
        TestChecks.AreEqual("refresh-token-2", refreshed.RefreshToken);
        TestChecks.AreEqual(identity, refreshed.Identity);
        TestChecks.Contains("grant_type=refresh_token", capturedForm!);
        TestChecks.Contains("client_id=spellbook_public_spa_client_id", capturedForm!);
        TestChecks.Contains("refresh_token=refresh-token-1", capturedForm!);
        TestChecks.DoesNotContain("client_secret", capturedForm!);
        TestChecks.DoesNotContain(refreshed.AccessToken, refreshed.ToString());
        TestChecks.DoesNotContain(refreshed.RefreshToken, refreshed.ToString());

        var invalidResponses = new (string Json, string Error)[]
        {
            (CreateRefreshTokenResponseJson(BaseTime, refreshToken: null), "missing_tokens"),
            (CreateRefreshTokenResponseJson(BaseTime, tokenType: null), "invalid_token_type"),
            (CreateRefreshTokenResponseJson(BaseTime, tokenType: "DPoP"), "invalid_token_type"),
            (CreateRefreshTokenResponseJson(BaseTime, subject: "auth0|bob"), "subject_mismatch"),
            (CreateRefreshTokenResponseJson(BaseTime, issuer: "https://evil.example/"), "invalid_issuer"),
            (CreateRefreshTokenResponseJson(BaseTime, accessAudience: "https://other-api.example"), "invalid_audience"),
            (CreateRefreshTokenResponseJson(BaseTime, accessExpOffsetSeconds: -1), "expired_token")
        };
        foreach (var (json, expectedError) in invalidResponses)
        {
            var rejected = OidcTokenClient.ParseAndValidateRefreshTokenResponse(
                json,
                config,
                identity,
                BaseTime);
            TestChecks.IsFalse(rejected.Succeeded);
            TestChecks.AreEqual(expectedError, rejected.ErrorCode);
        }

        var reuseClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(CreateResponse(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""")))),
            new FixedTimeProvider(BaseTime));
        var reused = await reuseClient.RefreshTokenAsync(config, "already-used-token", identity);
        TestChecks.IsFalse(reused.Succeeded);
        TestChecks.AreEqual("invalid_grant", reused.ErrorCode);
        TestChecks.Contains("reused", reused.ErrorMessage!);
    }

    [TestMethod]
    public async Task AccountSessionBoundaryRotatesRefreshTokenAndFailsClosedOnReuse()
    {
        var config = CreateRefreshConfig();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var clock = new FakeTimeProvider(BaseTime);
        var capturedForms = new List<string>();
        var calls = 0;
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (req, ct) =>
            {
                capturedForms.Add(await req.Content!.ReadAsStringAsync(ct));
                calls++;
                if (calls == 1)
                {
                    requestStarted.TrySetResult();
                    return await releaseResponse.Task;
                }

                return CreateResponse(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");
            })),
            clock);
        var cleared = 0;
        var boundary = new AccountSessionBoundary(
            config,
            clock,
            () => cleared++,
            tokenClient: tokenClient);
        boundary.CompleteSignIn(
            identity,
            BaseTime.AddMinutes(10),
            accessToken: "access-token-1",
            refreshToken: "refresh-token-1");

        boundary.SessionChanged += () =>
        {
            if (boundary.GetSession().Status == AccountSessionStatus.Authenticated &&
                boundary.GetAccessToken() != "access-token-1")
                refreshApplied.TrySetResult();
        };
        clock.Advance(TimeSpan.FromMinutes(9));
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        releaseResponse.TrySetResult(CreateResponse(
            HttpStatusCode.OK,
            CreateRefreshTokenResponseJson(clock.GetUtcNow())));
        await refreshApplied.Task.WaitAsync(TimeSpan.FromSeconds(2));
        TestChecks.AreEqual(AccountSessionStatus.Authenticated, boundary.GetSession().Status);
        Assert.IsNotNull(boundary.GetAccessToken());
        TestChecks.AreNotEqual("access-token-1", boundary.GetAccessToken());
        TestChecks.Contains("refresh_token=refresh-token-1", capturedForms[0]);

        TestChecks.IsFalse(await boundary.RefreshSessionAsync());
        TestChecks.AreEqual(AccountSessionStatus.Expired, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
        TestChecks.AreEqual(1, cleared);
        TestChecks.Contains("refresh_token=refresh-token-2", capturedForms[1]);
        TestChecks.Throws<UnauthorizedAccessException>(() => boundary.RequireAuthorizedOwner());
    }

    [TestMethod]
    [DataRow("begin")]
    [DataRow("validate")]
    public async Task SignInProgressDoesNotDiscardRotatedTokenFromInFlightRefresh(string signInTransition)
    {
        var config = CreateRefreshConfig();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var clock = new FakeTimeProvider(BaseTime);
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshForms = new List<string>();
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                refreshForms.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (refreshForms.Count == 1)
                {
                    requestStarted.TrySetResult();
                    return await releaseResponse.Task;
                }

                return CreateResponse(
                    HttpStatusCode.OK,
                    CreateRefreshTokenResponseJson(clock.GetUtcNow(), refreshToken: "refresh-token-3"));
            })),
            clock);
        var boundary = new AccountSessionBoundary(config, clock, tokenClient: tokenClient);
        boundary.CompleteSignIn(
            identity,
            BaseTime.AddMinutes(10),
            accessToken: "access-token-1",
            refreshToken: "refresh-token-1");

        PkceAuthRequest? signInRequest = null;
        AuthCallbackResult? callback = null;
        if (signInTransition == "validate")
        {
            signInRequest = await boundary.BeginSignInAsync();
            Assert.IsNotNull(signInRequest);
        }

        var pendingRefresh = boundary.RefreshSessionAsync();
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        if (signInTransition == "begin")
        {
            signInRequest = await boundary.BeginSignInAsync();
            Assert.IsNotNull(signInRequest);
        }
        else
        {
            callback = await boundary.ValidateCallbackAsync(
                new AuthCallbackParameters("code-1", signInRequest!.State));
            TestChecks.IsTrue(callback.Succeeded);
        }

        releaseResponse.TrySetResult(CreateResponse(
            HttpStatusCode.OK,
            CreateRefreshTokenResponseJson(clock.GetUtcNow())));

        TestChecks.IsTrue(await pendingRefresh);
        TestChecks.AreEqual(AccountSessionStatus.Authenticated, boundary.GetSession().Status);

        TestChecks.IsTrue(await boundary.RefreshSessionAsync());
        TestChecks.AreEqual(2, refreshForms.Count);
        TestChecks.Contains("refresh_token=refresh-token-2", refreshForms[1]);
        TestChecks.DoesNotContain("refresh_token=refresh-token-1", refreshForms[1]);

        callback ??= await boundary.ValidateCallbackAsync(
            new AuthCallbackParameters("code-1", signInRequest!.State));
        TestChecks.IsTrue(callback.Succeeded);
        boundary.CompleteSignIn(
            identity,
            BaseTime.AddMinutes(20),
            callback.SignInAttemptGeneration,
            accessToken: "access-token-after-sign-in",
            refreshToken: "refresh-token-after-sign-in");
        TestChecks.AreEqual("access-token-after-sign-in", boundary.GetAccessToken());
    }

    [TestMethod]
    public async Task LateRefreshResponseCannotResurrectAnExpiredSession()
    {
        var config = CreateRefreshConfig();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var clock = new FakeTimeProvider(BaseTime);
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (_, _) =>
            {
                requestStarted.TrySetResult();
                return await releaseResponse.Task;
            })),
            clock);
        var cleared = 0;
        var boundary = new AccountSessionBoundary(
            config,
            clock,
            () => cleared++,
            tokenClient: tokenClient);
        boundary.CompleteSignIn(
            identity,
            BaseTime.AddMinutes(10),
            accessToken: "access-token-1",
            refreshToken: "refresh-token-1");

        var pendingRefresh = boundary.RefreshSessionAsync();
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromMinutes(11));
        releaseResponse.TrySetResult(CreateResponse(
            HttpStatusCode.OK,
            CreateRefreshTokenResponseJson(clock.GetUtcNow())));

        TestChecks.IsFalse(await pendingRefresh);
        TestChecks.AreEqual(AccountSessionStatus.Expired, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
        TestChecks.AreEqual(1, cleared);
    }

    [TestMethod]
    [DataRow("sign-out", true)]
    [DataRow("sign-out", false)]
    [DataRow("provider-change", true)]
    [DataRow("provider-change", false)]
    [DataRow("account-replacement", true)]
    [DataRow("account-replacement", false)]
    public async Task LateRefreshResponseCannotCrossSessionTransitions(string transition, bool refreshSucceeds)
    {
        var config = CreateRefreshConfig();
        var alice = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var bob = AccountIdentity.Create(Issuer, "auth0|bob", "Bob");
        var clock = new FakeTimeProvider(BaseTime);
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshForms = new List<string>();
        var revocationForms = new List<string>();
        var revocationsFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                if (request.RequestUri!.AbsolutePath.EndsWith(
                    "/oauth/revoke",
                    StringComparison.Ordinal))
                {
                    lock (revocationForms)
                    {
                        revocationForms.Add(form);
                        if (revocationForms.Count == 2)
                            revocationsFinished.TrySetResult();
                    }
                    return CreateResponse(HttpStatusCode.OK);
                }

                refreshForms.Add(form);
                if (refreshForms.Count > 1)
                {
                    return CreateResponse(
                        HttpStatusCode.OK,
                        CreateRefreshTokenResponseJson(clock.GetUtcNow(), subject: "auth0|bob"));
                }

                requestStarted.TrySetResult();
                return await releaseResponse.Task;
            })),
            clock);
        var cleanupCalls = 0;
        string? privateState = "alice-private-state";
        var boundary = new AccountSessionBoundary(
            config,
            clock,
            () =>
            {
                cleanupCalls++;
                privateState = null;
            },
            tokenClient: tokenClient);
        boundary.CompleteSignIn(
            alice,
            BaseTime.AddMinutes(10),
            accessToken: "access-token-alice",
            refreshToken: "refresh-token-alice");

        var pendingRefresh = boundary.RefreshSessionAsync();
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        switch (transition)
        {
            case "sign-out":
                await boundary.SignOutAsync();
                break;
            case "provider-change":
                var replacementConfig = OidcClientConfiguration.Create(
                    "https://replacement-auth.example",
                    "replacement-client",
                    "https://spellbook-ag4.pages.dev/authentication/login-callback",
                    "https://spellbook-ag4.pages.dev/settings",
                    "openid profile offline_access",
                    audience: Audience);
                boundary.ApplyRuntimeConfig(new RuntimeAuthConfig(true, true, replacementConfig));
                break;
            case "account-replacement":
                boundary.CompleteSignIn(
                    bob,
                    BaseTime.AddMinutes(20),
                    accessToken: "access-token-bob",
                    refreshToken: "refresh-token-bob");
                privateState = "bob-private-state";
                break;
            default:
                throw new InvalidOperationException($"Unknown transition: {transition}");
        }

        releaseResponse.TrySetResult(refreshSucceeds
            ? CreateResponse(
                HttpStatusCode.OK,
                CreateRefreshTokenResponseJson(clock.GetUtcNow(), refreshToken: "refresh-token-stale"))
            : CreateResponse(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}"""));

        TestChecks.IsFalse(await pendingRefresh);
        await revocationsFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        TestChecks.AreEqual(2, revocationForms.Count);
        TestChecks.AreEqual(1, cleanupCalls);
        if (transition == "account-replacement")
        {
            TestChecks.AreEqual(AccountSessionStatus.Authenticated, boundary.GetSession().Status);
            TestChecks.AreEqual(bob.AccountKey, boundary.RequireAuthorizedOwner().AccountKey);
            TestChecks.AreEqual("access-token-bob", boundary.GetAccessToken());
            TestChecks.AreEqual("bob-private-state", privateState);

            TestChecks.IsTrue(await boundary.RefreshSessionAsync());
            TestChecks.Contains("refresh_token=refresh-token-bob", refreshForms[1]);
            TestChecks.DoesNotContain("refresh_token=refresh-token-alice", refreshForms[1]);
            TestChecks.AreEqual("bob-private-state", privateState);
            TestChecks.AreEqual(1, cleanupCalls);
        }
        else
        {
            TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
            TestChecks.IsNull(boundary.GetAccessToken());
            TestChecks.IsNull(privateState);
            TestChecks.IsFalse(await boundary.RefreshSessionAsync());
        }
    }

    [TestMethod]
    public async Task SuccessfulRefreshIsRevokedAfterAccountSwitchCleanupFailure()
    {
        var config = CreateRefreshConfig();
        var alice = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var bob = AccountIdentity.Create(Issuer, "auth0|bob", "Bob");
        var clock = new FakeTimeProvider(BaseTime);
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<HttpResponseMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var revocationForms = new List<string>();
        var revocationsFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith(
                    "/oauth/revoke",
                    StringComparison.Ordinal))
                {
                    var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                    lock (revocationForms)
                    {
                        revocationForms.Add(form);
                        if (revocationForms.Count == 2)
                            revocationsFinished.TrySetResult();
                    }
                    return CreateResponse(HttpStatusCode.OK);
                }

                refreshStarted.TrySetResult();
                return await releaseRefresh.Task;
            })),
            clock);
        var cleanupFails = false;
        var boundary = new AccountSessionBoundary(
            config,
            clock,
            () =>
            {
                if (cleanupFails)
                    throw new InvalidOperationException("private cleanup unavailable");
            },
            tokenClient: tokenClient);
        boundary.CompleteSignIn(
            alice,
            BaseTime.AddMinutes(10),
            accessToken: "access-token-alice",
            refreshToken: "refresh-token-alice");

        var pendingRefresh = boundary.RefreshSessionAsync();
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cleanupFails = true;
        TestChecks.Throws<InvalidOperationException>(() =>
            boundary.CompleteSignIn(
                bob,
                BaseTime.AddMinutes(20),
                accessToken: "access-token-bob",
                refreshToken: "refresh-token-bob"));
        releaseRefresh.TrySetResult(CreateResponse(
            HttpStatusCode.OK,
            CreateRefreshTokenResponseJson(
                clock.GetUtcNow(),
                refreshToken: "refresh-token-alice-rotated")));

        TestChecks.IsFalse(await pendingRefresh);
        await revocationsFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=refresh-token-alice", StringComparison.Ordinal)));
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=refresh-token-alice-rotated", StringComparison.Ordinal)));
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
    }

    [TestMethod]
    public async Task RefreshResponseCannotCrossDeadlineWhenExpiryTimerHasNotRun()
    {
        var config = CreateRefreshConfig();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var clock = new FakeTimeProvider(BaseTime);
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (_, _) =>
            {
                requestStarted.TrySetResult();
                return await releaseResponse.Task;
            })),
            clock);
        var cleared = 0;
        var boundary = new AccountSessionBoundary(
            config,
            clock,
            () => cleared++,
            tokenClient: tokenClient);
        boundary.CompleteSignIn(
            identity,
            BaseTime.AddMinutes(10),
            accessToken: "access-token-1",
            refreshToken: "refresh-token-1");

        clock.AdvanceWithoutFiringTimers(TimeSpan.FromMinutes(9));
        var pendingRequest = await boundary.BeginSignInAsync();
        Assert.IsNotNull(pendingRequest);
        var pendingRefresh = boundary.RefreshSessionAsync();
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.AdvanceWithoutFiringTimers(TimeSpan.FromMinutes(2));
        var callback = await boundary.ValidateCallbackAsync(
            new AuthCallbackParameters("late-refresh-code", pendingRequest.State));
        TestChecks.IsTrue(callback.Succeeded);
        releaseResponse.TrySetResult(CreateResponse(
            HttpStatusCode.OK,
            CreateRefreshTokenResponseJson(clock.GetUtcNow())));

        TestChecks.IsFalse(await pendingRefresh);
        TestChecks.AreEqual(1, cleared);
        TestChecks.AreEqual(AccountSessionStatus.Expired, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
        TestChecks.AreEqual(1, cleared);
    }

    [TestMethod]
    public async Task AutoRefreshKeepsHardExpiryArmedWhileRequestIsPending()
    {
        var config = CreateRefreshConfig();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var clock = new FakeTimeProvider(BaseTime);
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (_, _) =>
            {
                requestStarted.TrySetResult();
                return await releaseResponse.Task;
            })),
            clock);
        var cleared = 0;
        var boundary = new AccountSessionBoundary(
            config,
            clock,
            () => cleared++,
            tokenClient: tokenClient);
        boundary.CompleteSignIn(
            identity,
            BaseTime.AddMinutes(10),
            accessToken: "access-token-1",
            refreshToken: "refresh-token-1");

        clock.Advance(TimeSpan.FromMinutes(9));
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromMinutes(1).Add(TimeSpan.FromSeconds(1)));

        TestChecks.AreEqual(1, cleared);

        releaseResponse.TrySetResult(CreateResponse(
            HttpStatusCode.OK,
            CreateRefreshTokenResponseJson(clock.GetUtcNow())));
        TestChecks.IsFalse(await boundary.RefreshSessionAsync());
        TestChecks.AreEqual(AccountSessionStatus.Expired, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
        TestChecks.AreEqual(1, cleared);
    }

    [TestMethod]
    public async Task RefreshCancellationExpiresOnlyTheOriginatingSessionGeneration()
    {
        var config = CreateRefreshConfig();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");

        var currentClock = new FakeTimeProvider(BaseTime);
        var currentRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var currentTokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (_, cancellationToken) =>
            {
                currentRequestStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("Unreachable");
            })),
            currentClock);
        var currentCleared = 0;
        var currentBoundary = new AccountSessionBoundary(
            config,
            currentClock,
            () => currentCleared++,
            tokenClient: currentTokenClient);
        currentBoundary.CompleteSignIn(
            identity,
            BaseTime.AddMinutes(10),
            accessToken: "access-token-current",
            refreshToken: "refresh-token-current");
        using var currentCancellation = new CancellationTokenSource();

        var currentRefresh = currentBoundary.RefreshSessionAsync(currentCancellation.Token);
        await currentRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        currentCancellation.Cancel();

        await TestChecks.ThrowsAsync<OperationCanceledException>(() => currentRefresh);
        TestChecks.AreEqual(1, currentCleared);
        TestChecks.AreEqual(AccountSessionStatus.Expired, currentBoundary.GetSession().Status);
        TestChecks.IsNull(currentBoundary.GetAccessToken());

        var replacementClock = new FakeTimeProvider(BaseTime);
        var staleRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleTokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (_, cancellationToken) =>
            {
                staleRequestStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("Unreachable");
            })),
            replacementClock);
        var replacementCleared = 0;
        var replacementBoundary = new AccountSessionBoundary(
            config,
            replacementClock,
            () => replacementCleared++,
            tokenClient: staleTokenClient);
        replacementBoundary.CompleteSignIn(
            identity,
            BaseTime.AddMinutes(10),
            accessToken: "access-token-old",
            refreshToken: "refresh-token-old");
        using var staleCancellation = new CancellationTokenSource();

        var staleRefresh = replacementBoundary.RefreshSessionAsync(staleCancellation.Token);
        await staleRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        replacementBoundary.CompleteSignIn(
            identity,
            BaseTime.AddMinutes(20),
            accessToken: "access-token-replacement",
            refreshToken: "refresh-token-replacement");
        staleCancellation.Cancel();

        await TestChecks.ThrowsAsync<OperationCanceledException>(() => staleRefresh);
        TestChecks.AreEqual(0, replacementCleared);
        TestChecks.AreEqual(AccountSessionStatus.Authenticated, replacementBoundary.GetSession().Status);
        TestChecks.AreEqual("access-token-replacement", replacementBoundary.GetAccessToken());
        TestChecks.AreEqual(identity.AccountKey, replacementBoundary.RequireAuthorizedOwner().AccountKey);
    }

    [TestMethod]
    [DataRow("cancellation")]
    [DataRow("response")]
    public async Task QueuedRefreshCannotUseSessionReplacementWhileWaitingForGate(string completion)
    {
        var config = CreateRefreshConfig();
        var alice = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var bob = AccountIdentity.Create(Issuer, "auth0|bob", "Bob");
        var clock = new FakeTimeProvider(BaseTime);
        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstResponse = new TaskCompletionSource<HttpResponseMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var queuedRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseQueuedResponse = new TaskCompletionSource<HttpResponseMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshForms = new List<string>();
        var revocationForms = new List<string>();
        var revocationsFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                if (request.RequestUri!.AbsolutePath.EndsWith(
                    "/oauth/revoke",
                    StringComparison.Ordinal))
                {
                    lock (revocationForms)
                    {
                        revocationForms.Add(form);
                        if (revocationForms.Count == 2)
                            revocationsFinished.TrySetResult();
                    }
                    return CreateResponse(HttpStatusCode.OK);
                }

                refreshForms.Add(form);
                if (refreshForms.Count == 1)
                {
                    firstRequestStarted.TrySetResult();
                    return await releaseFirstResponse.Task.WaitAsync(cancellationToken);
                }

                queuedRequestStarted.TrySetResult();
                return await releaseQueuedResponse.Task.WaitAsync(cancellationToken);
            })),
            clock);
        var cleared = 0;
        var boundary = new AccountSessionBoundary(
            config,
            clock,
            () => cleared++,
            tokenClient: tokenClient);
        boundary.CompleteSignIn(
            alice,
            BaseTime.AddMinutes(10),
            accessToken: "access-token-alice",
            refreshToken: "refresh-token-alice");

        var firstRefresh = boundary.RefreshSessionAsync();
        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using var queuedCancellation = new CancellationTokenSource();
        var queuedRefresh = boundary.RefreshSessionAsync(queuedCancellation.Token);

        boundary.CompleteSignIn(
            bob,
            BaseTime.AddMinutes(20),
            accessToken: "access-token-bob",
            refreshToken: "refresh-token-bob");
        releaseFirstResponse.TrySetResult(CreateResponse(
            HttpStatusCode.OK,
            CreateRefreshTokenResponseJson(clock.GetUtcNow(), refreshToken: "refresh-token-alice-rotated")));
        TestChecks.IsFalse(await firstRefresh);

        _ = await Task.WhenAny(queuedRefresh, queuedRequestStarted.Task)
            .WaitAsync(TimeSpan.FromSeconds(2));
        if (completion == "cancellation")
            queuedCancellation.Cancel();
        else
            releaseQueuedResponse.TrySetResult(CreateResponse(
                HttpStatusCode.OK,
                CreateRefreshTokenResponseJson(
                    clock.GetUtcNow(),
                    subject: "auth0|bob",
                    refreshToken: "refresh-token-bob-rotated")));

        TestChecks.IsFalse(await queuedRefresh);
        TestChecks.AreEqual(1, refreshForms.Count);
        TestChecks.Contains("refresh_token=refresh-token-alice", refreshForms[0]);
        TestChecks.DoesNotContain("refresh_token=refresh-token-bob", refreshForms[0]);
        TestChecks.AreEqual(AccountSessionStatus.Authenticated, boundary.GetSession().Status);
        TestChecks.AreEqual(bob.AccountKey, boundary.RequireAuthorizedOwner().AccountKey);
        TestChecks.AreEqual("access-token-bob", boundary.GetAccessToken());
        TestChecks.AreEqual(1, cleared);
        await revocationsFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        TestChecks.AreEqual(2, revocationForms.Count);
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=refresh-token-alice", StringComparison.Ordinal)));
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=refresh-token-alice-rotated", StringComparison.Ordinal)));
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
            id_token = BuildJwt(new { iss = Issuer, sub = "auth0|1", aud = ClientId, nonce, exp = BaseTime.AddMinutes(30).ToUnixTimeSeconds() }),
            token_type = "Bearer"
        });
        var noExpiresInResult = OidcTokenClient.ParseAndValidateTokenResponse(noExpiresIn, config, nonce, BaseTime);
        TestChecks.IsTrue(noExpiresInResult.Succeeded);
        TestChecks.AreEqual(BaseTime.AddMinutes(20), noExpiresInResult.ExpiresAtUtc);

        var missingRequiredRefresh = OidcTokenClient.ParseAndValidateTokenResponse(
            CreateValidTokenResponseJson(nonce, BaseTime, refreshToken: null),
            CreateRefreshConfig(),
            nonce,
            BaseTime);
        TestChecks.IsFalse(missingRequiredRefresh.Succeeded);
        TestChecks.AreEqual("missing_refresh_token", missingRequiredRefresh.ErrorCode);

        // Negative validation cases.
        var badCases = new (string Json, string ExpectedError)[]
        {
            ("", "invalid_response"),
            ("[]", "invalid_response"),
            ("{bad", "invalid_response"),
            (CreateValidTokenResponseJson(nonce, BaseTime, tokenType: "DPoP"), "invalid_token_type"),
            (CreateValidTokenResponseJson(nonce, BaseTime, tokenType: null), "invalid_token_type"),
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
    public async Task AlreadyClearedSignOutCleanupIsNotReportedAsRevocationFailure()
    {
        var clock = new FakeTimeProvider(BaseTime);
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            clock,
            tokenClient: new OidcTokenClient(
                new HttpClient(new StubHandler((_, _) =>
                    Task.FromResult(CreateResponse(HttpStatusCode.OK)))),
                clock));
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            accessToken: "access-token-1",
            refreshToken: "refresh-token-1");
        await boundary.SignOutAsync("/settings");
        TestChecks.AreEqual(
            SignOutCleanupResult.Completed,
            await boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2)));

        var cleared = await InvokeClearPendingSignOutCleanupAsync(boundary);

        TestChecks.IsTrue(cleared);
        TestChecks.AreEqual(
            SignOutCleanupResult.Completed,
            await boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public async Task InheritedSignOutCleanupClearDoesNotClaimLocalRevocationSuccess()
    {
        var signal = new ControllableAccountSessionSignal { PendingCleanup = true };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FakeTimeProvider(BaseTime),
            sessionSignal: signal);
        TestChecks.IsTrue(await boundary.RestorePendingProviderLogoutAsync());

        var cleared = await InvokeClearPendingSignOutCleanupAsync(boundary);

        TestChecks.IsFalse(cleared);
        TestChecks.AreEqual(
            SignOutCleanupResult.RecoveryRequired,
            await boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UnownedSignOutCleanupClearFailsWhenRecoveryIsIncomplete(bool persistenceFailed)
    {
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FakeTimeProvider(BaseTime));
        SetPrivate(boundary, "ownsPendingCleanupRecovery", false);
        SetPrivate(boundary, "pendingCleanupPersistenceFailed", persistenceFailed);
        SetPrivate(boundary, "pendingPrivateCleanup", !persistenceFailed);

        var cleared = await InvokeClearPendingSignOutCleanupAsync(boundary);

        TestChecks.IsFalse(cleared);
    }

    [TestMethod]
    public async Task ActiveWaiterAcceptsClearedLocalCleanupWithoutSignal()
    {
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FakeTimeProvider(BaseTime),
            tokenClient: new OidcTokenClient(
                new HttpClient(new StubHandler((_, _) =>
                    Task.FromResult(CreateResponse(HttpStatusCode.OK)))),
                new FakeTimeProvider(BaseTime)));
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            accessToken: "access-token-1",
            refreshToken: "refresh-token-1");
        var gate = GetRefreshGate(boundary);
        TestChecks.IsTrue(await gate.WaitAsync(TimeSpan.FromSeconds(2)));
        try
        {
            await boundary.SignOutAsync("/settings");
            var wait = boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2));
            SetPrivate(boundary, "ownsPendingCleanupRecovery", false);
            gate.Release();
            TestChecks.AreEqual(SignOutCleanupResult.Completed, await wait);
        }
        finally
        {
            if (gate.CurrentCount == 0)
                gate.Release();
        }
    }

    [TestMethod]
    public async Task ActiveWaiterAcceptsCleanupClearedBeforeOwnershipCheck()
    {
        var signal = new ControllableAccountSessionSignal();
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FakeTimeProvider(BaseTime),
            tokenClient: new OidcTokenClient(
                new HttpClient(new StubHandler((_, _) =>
                    Task.FromResult(CreateResponse(HttpStatusCode.OK)))),
                new FakeTimeProvider(BaseTime)),
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            accessToken: "access-token-1",
            refreshToken: "refresh-token-1");
        var gate = GetRefreshGate(boundary);
        TestChecks.IsTrue(await gate.WaitAsync(TimeSpan.FromSeconds(2)));
        try
        {
            await boundary.SignOutAsync("/settings");
            var wait = boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2));
            signal.PendingCleanup = false;
            SetPrivate(boundary, "ownsPendingCleanupRecovery", false);

            gate.Release();
            TestChecks.AreEqual(SignOutCleanupResult.Completed, await wait);
        }
        finally
        {
            if (gate.CurrentCount == 0)
                gate.Release();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ActiveWaiterKeepsIncompleteSignalRecoveryFailClosed(bool signalReadFails)
    {
        var signal = new ControllableAccountSessionSignal();
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FakeTimeProvider(BaseTime),
            tokenClient: new OidcTokenClient(
                new HttpClient(new StubHandler((_, _) =>
                    Task.FromResult(CreateResponse(HttpStatusCode.OK)))),
                new FakeTimeProvider(BaseTime)),
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            accessToken: "access-token-1",
            refreshToken: "refresh-token-1");
        var gate = GetRefreshGate(boundary);
        TestChecks.IsTrue(await gate.WaitAsync(TimeSpan.FromSeconds(2)));
        try
        {
            await boundary.SignOutAsync("/settings");
            var wait = boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2));
            SetPrivate(boundary, "ownsPendingCleanupRecovery", false);
            signal.FailRecoveryReads = signalReadFails;

            gate.Release();
            TestChecks.AreEqual(
                signalReadFails
                    ? SignOutCleanupResult.Failed
                    : SignOutCleanupResult.RecoveryRequired,
                await wait);
        }
        finally
        {
            if (gate.CurrentCount == 0)
                gate.Release();
        }
    }

    [TestMethod]
    [DataRow("outstanding")]
    [DataRow("owned")]
    [DataRow("persistence")]
    public async Task ActiveWaiterDoesNotCompleteWhenCleanupAppearsDuringSignalRead(string appeared)
    {
        var clock = new FakeTimeProvider(BaseTime);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signal = new ControllableAccountSessionSignal
        {
            PendingCleanupReadBlocked = readBlocked,
            ReleaseBlockedPendingCleanupRead = releaseRead.Task
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            clock,
            tokenClient: new OidcTokenClient(
                new HttpClient(new StubHandler((_, _) =>
                    Task.FromResult(CreateResponse(HttpStatusCode.OK)))),
                clock),
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            accessToken: "access-token-1",
            refreshToken: "refresh-token-1");
        var gate = GetRefreshGate(boundary);
        TestChecks.IsTrue(await gate.WaitAsync(TimeSpan.FromSeconds(2)));
        try
        {
            await boundary.SignOutAsync("/settings");
            var wait = boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2));
            signal.BlockNextPendingCleanupRead = true;
            SetPrivate(boundary, "ownsPendingCleanupRecovery", false);
            signal.PendingCleanup = false;
            gate.Release();
            await readBlocked.Task.WaitAsync(TimeSpan.FromSeconds(2));
            switch (appeared)
            {
                case "owned":
                    SetPrivate(boundary, "ownsPendingCleanupRecovery", true);
                    break;
                case "persistence":
                    SetPrivate(boundary, "pendingCleanupPersistenceFailed", true);
                    break;
                default:
                    SetPrivate(boundary, "pendingPrivateCleanup", true);
                    break;
            }

            releaseRead.TrySetResult();
            TestChecks.AreEqual(SignOutCleanupResult.Failed, await wait);
        }
        finally
        {
            releaseRead.TrySetResult();
            if (gate.CurrentCount == 0)
                gate.Release();
        }
    }

    [TestMethod]
    public async Task ActiveWaiterTimesOutWhenSignalReadExceedsCleanupBound()
    {
        var clock = new FakeTimeProvider(BaseTime);
        var readBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signal = new ControllableAccountSessionSignal
        {
            PendingCleanupReadBlocked = readBlocked,
            ReleaseBlockedPendingCleanupRead = new TaskCompletionSource().Task
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            clock,
            tokenClient: new OidcTokenClient(
                new HttpClient(new StubHandler((_, _) =>
                    Task.FromResult(CreateResponse(HttpStatusCode.OK)))),
                clock),
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            accessToken: "access-token-1",
            refreshToken: "refresh-token-1");
        var gate = GetRefreshGate(boundary);
        TestChecks.IsTrue(await gate.WaitAsync(TimeSpan.FromSeconds(2)));
        try
        {
            await boundary.SignOutAsync("/settings");
            var wait = boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2));
            signal.BlockNextPendingCleanupRead = true;
            SetPrivate(boundary, "ownsPendingCleanupRecovery", false);
            signal.PendingCleanup = false;
            gate.Release();
            await readBlocked.Task.WaitAsync(TimeSpan.FromSeconds(2));
            clock.Advance(TimeSpan.FromSeconds(2));
            TestChecks.AreEqual(SignOutCleanupResult.TimedOut, await wait);
        }
        finally
        {
            if (gate.CurrentCount == 0)
                gate.Release();
        }
    }

    [TestMethod]
    public async Task ActiveWaiterPropagatesCallerCancellationDuringSignalRead()
    {
        var clock = new FakeTimeProvider(BaseTime);
        var readBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signal = new ControllableAccountSessionSignal
        {
            PendingCleanupReadBlocked = readBlocked,
            ReleaseBlockedPendingCleanupRead = new TaskCompletionSource().Task
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            clock,
            tokenClient: new OidcTokenClient(
                new HttpClient(new StubHandler((_, _) =>
                    Task.FromResult(CreateResponse(HttpStatusCode.OK)))),
                clock),
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            accessToken: "access-token-1",
            refreshToken: "refresh-token-1");
        var gate = GetRefreshGate(boundary);
        TestChecks.IsTrue(await gate.WaitAsync(TimeSpan.FromSeconds(2)));
        using var caller = new CancellationTokenSource();
        try
        {
            await boundary.SignOutAsync("/settings");
            var wait = boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2), caller.Token);
            signal.BlockNextPendingCleanupRead = true;
            SetPrivate(boundary, "ownsPendingCleanupRecovery", false);
            signal.PendingCleanup = false;
            gate.Release();
            await readBlocked.Task.WaitAsync(TimeSpan.FromSeconds(2));
            caller.Cancel();
            var canceled = false;
            try
            {
                await wait;
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            TestChecks.IsTrue(canceled);
        }
        finally
        {
            if (gate.CurrentCount == 0)
                gate.Release();
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AccountControlsSignOutCoordinatesDelayedRefreshRevocationsWithNavigation(
        bool refreshCompletesWithinBound)
    {
        using var context = new BunitContext();
        var clock = new FakeTimeProvider(BaseTime);
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<HttpResponseMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var revocationForms = new List<string>();
        var revocationsFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                if (request.RequestUri!.AbsoluteUri == $"{Authority}/oauth/token")
                {
                    refreshStarted.TrySetResult();
                    return await releaseRefresh.Task;
                }

                if (request.RequestUri.AbsoluteUri == $"{Authority}/oauth/revoke")
                {
                    var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                    lock (revocationForms)
                    {
                        revocationForms.Add(form);
                        if (revocationForms.Count == 2)
                            revocationsFinished.TrySetResult();
                    }

                    return CreateResponse(HttpStatusCode.OK);
                }

                return CreateResponse(HttpStatusCode.NotFound);
            })),
            clock);
        var cleared = 0;
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            clock,
            () => cleared++,
            tokenClient: tokenClient);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            accessToken: "access-token-1",
            refreshToken: "refresh-token-1");
        var signInRequests = 0;
        var controls = context.Render<AccountControls>(p => p
            .Add(x => x.Session, boundary)
            .Add(x => x.OnSignInRequested, _ => signInRequests++));
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var uriBeforeSignOut = navigation.Uri;

        var pendingRefresh = boundary.RefreshSessionAsync();
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var signOutNavigation = controls.Find("button").ClickAsync();
        controls.WaitForAssertion(() =>
            TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status));

        TestChecks.IsNull(boundary.GetAccessToken());
        TestChecks.AreEqual(1, cleared);
        TestChecks.AreEqual(uriBeforeSignOut, navigation.Uri);
        TestChecks.Empty(revocationForms);
        controls.WaitForAssertion(() =>
            TestChecks.IsTrue(controls.Find("button").HasAttribute("disabled")));

        var startSignIn = typeof(AccountControls).GetMethod(
            "StartSignIn",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.IsNotNull(startSignIn);
        await ((Task)startSignIn.Invoke(controls.Instance, null)!).WaitAsync(TimeSpan.FromSeconds(2));
        TestChecks.AreEqual(0, signInRequests);
        TestChecks.AreEqual(uriBeforeSignOut, navigation.Uri);

        if (refreshCompletesWithinBound)
        {
            releaseRefresh.TrySetResult(CreateResponse(
                HttpStatusCode.OK,
                CreateRefreshTokenResponseJson(
                    clock.GetUtcNow(),
                    refreshToken: "refresh-token-2")));
            TestChecks.IsFalse(await pendingRefresh);
            await signOutNavigation.WaitAsync(TimeSpan.FromSeconds(2));
        }
        else
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            await signOutNavigation.WaitAsync(TimeSpan.FromSeconds(2));
            TestChecks.AreEqual(uriBeforeSignOut, navigation.Uri);
            TestChecks.Contains(
                "cleanup is still finishing",
                controls.Find("[role=alert]").TextContent);
            TestChecks.Contains("Retry sign-out", controls.Find("button").TextContent);
            releaseRefresh.TrySetResult(CreateResponse(
                HttpStatusCode.OK,
                CreateRefreshTokenResponseJson(
                    clock.GetUtcNow(),
                    refreshToken: "refresh-token-2")));
            TestChecks.IsFalse(await pendingRefresh);
            await revocationsFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await controls.Find("button").ClickAsync();
        }

        await revocationsFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        TestChecks.Contains($"{Authority}/v2/logout?", navigation.Uri);
        controls.WaitForAssertion(() =>
            TestChecks.IsFalse(controls.Find("button").HasAttribute("disabled")));
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
        TestChecks.AreEqual(1, cleared);
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=refresh-token-1", StringComparison.Ordinal)));
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=refresh-token-2", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AccountControlsSignInWaitsForQueuedRevocationBeforeRedirect(bool expired)
    {
        using var context = new BunitContext();
        var clock = new FakeTimeProvider(BaseTime);
        var revocationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRevocation = new TaskCompletionSource<HttpResponseMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (_, cancellationToken) =>
            {
                revocationStarted.TrySetResult();
                return await releaseRevocation.Task.WaitAsync(cancellationToken);
            })),
            clock);
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            clock,
            tokenClient: tokenClient);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(1),
            accessToken: "access-token",
            refreshToken: "refresh-token");
        if (expired)
            clock.Advance(TimeSpan.FromMinutes(2));
        else
            await boundary.SignOutAsync();
        await revocationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        PkceAuthRequest? startedRequest = null;
        var controls = context.Render<AccountControls>(parameters => parameters
            .Add(component => component.Session, boundary)
            .Add(component => component.OnSignInRequested, request => startedRequest = request));
        var signIn = controls.Find("button");
        TestChecks.IsFalse(signIn.HasAttribute("disabled"));

        var click = signIn.ClickAsync();
        controls.WaitForAssertion(() =>
            TestChecks.IsTrue(controls.Find("button").HasAttribute("disabled")));
        TestChecks.IsNull(startedRequest);

        releaseRevocation.TrySetResult(CreateResponse(HttpStatusCode.OK));
        await click;

        Assert.IsNotNull(startedRequest);
        TestChecks.IsFalse(controls.Find("button").HasAttribute("disabled"));
        TestChecks.AreEqual(
            expired ? AccountSessionStatus.Expired : AccountSessionStatus.Guest,
            boundary.GetSession().Status);
    }

    [TestMethod]
    public async Task AccountControlsDoesNotNavigateWhenCrossTabSignOutCannotBePublished()
    {
        using var context = new BunitContext();
        var signal = new ControllableAccountSessionSignal();
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            accessToken: "access-token",
            refreshToken: "refresh-token");
        PkceAuthRequest? startedRequest = null;
        var controls = context.Render<AccountControls>(parameters => parameters
            .Add(component => component.Session, boundary)
            .Add(component => component.OnSignInRequested, request => startedRequest = request));
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var uriBeforeSignOut = navigation.Uri;

        signal.FailPublish = true;
        await controls.Find("button").ClickAsync();
        TestChecks.AreEqual(uriBeforeSignOut, navigation.Uri);
        TestChecks.Contains(
            "other tabs could not be notified",
            controls.Find("[role=alert]").TextContent);
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.IsNull(await boundary.BeginSignInAsync());
        controls.Dispose();

        var remountedControls = context.Render<AccountControls>(parameters =>
            parameters.Add(component => component.Session, boundary));
        TestChecks.Contains("Retry sign-out", remountedControls.Find("button").TextContent);

        signal.FailPublish = false;
        await remountedControls.Find("button").ClickAsync();
        TestChecks.IsNull(startedRequest);
        TestChecks.Contains($"{Authority}/v2/logout?", navigation.Uri);
        TestChecks.AreEqual(2, signal.PublishCount);
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
    }

    [TestMethod]
    public async Task AccountControlsNavigatesProviderLogoutAfterRevocationFailureCompletes()
    {
        using var context = new BunitContext();
        var failRevocation = true;
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(CreateResponse(failRevocation
                    ? HttpStatusCode.ServiceUnavailable
                    : HttpStatusCode.OK)))),
            new FixedTimeProvider(BaseTime));
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            tokenClient: tokenClient);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            accessToken: "access-token",
            refreshToken: "refresh-token");
        var controls = context.Render<AccountControls>(parameters =>
            parameters.Add(component => component.Session, boundary));
        var navigation = context.Services.GetRequiredService<NavigationManager>();

        await controls.Find("button").ClickAsync();

        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.AreEqual("Retry sign-out", controls.Find("button").TextContent);
        TestChecks.Contains(
            "revocation failed",
            controls.Find("[role=alert]").TextContent);
        TestChecks.DoesNotContain($"{Authority}/v2/logout?", navigation.Uri);

        failRevocation = false;
        await controls.Find("button").ClickAsync();
        TestChecks.Contains($"{Authority}/v2/logout?", navigation.Uri);
    }

    [TestMethod]
    public async Task AccountControlsRetriesFailedCrossTabSubscriptionBeforeProviderLogout()
    {
        using var context = new BunitContext();
        var signal = new ControllableAccountSessionSignal
        {
            FailSubscribe = true
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            accessToken: "access-token",
            refreshToken: "refresh-token");
        var controls = context.Render<AccountControls>(parameters =>
            parameters.Add(component => component.Session, boundary));
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var uriBeforeSignOut = navigation.Uri;

        await controls.Find("button").ClickAsync();
        TestChecks.AreEqual(uriBeforeSignOut, navigation.Uri);
        Assert.IsNotNull(boundary.LastCrossTabSignalError);
        TestChecks.AreEqual(3, signal.SubscribeCount);
        TestChecks.AreEqual(0, signal.PublishCount);

        signal.FailSubscribe = false;
        await controls.Find("button").ClickAsync();

        TestChecks.AreEqual(4, signal.SubscribeCount);
        TestChecks.AreEqual(1, signal.PublishCount);
        TestChecks.IsNull(boundary.LastCrossTabSignalError);
        TestChecks.Contains($"{Authority}/v2/logout?", navigation.Uri);
    }

    [TestMethod]
    public async Task BeginSignInCapturesCurrentCrossTabSignOutMarker()
    {
        var signal = new ControllableAccountSessionSignal
        {
            SignOutMarker = "captured-marker"
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);

        var request = await boundary.BeginSignInAsync("/settings");

        Assert.IsNotNull(request);
        TestChecks.AreEqual("captured-marker", request.SignOutMarker);
    }

    [TestMethod]
    public async Task BuildLogoutUriFailsClosedWhenRecoveryMarkerCannotPersist()
    {
        var missingMarkerSignal = new ControllableAccountSessionSignal
        {
            SuppressRecoveryMarker = true
        };
        var missingMarkerBoundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: missingMarkerSignal);

        TestChecks.IsNull(await missingMarkerBoundary.BuildLogoutUriAsync());
        TestChecks.IsType<InvalidOperationException>(
            missingMarkerBoundary.LastCrossTabSignalError);

        var throwingSignal = new ControllableAccountSessionSignal
        {
            FailEnsureRecoveryMarker = true
        };
        var throwingBoundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: throwingSignal);

        TestChecks.IsNull(await throwingBoundary.BuildLogoutUriAsync());
        TestChecks.IsType<Microsoft.JSInterop.JSException>(
            throwingBoundary.LastCrossTabSignalError);
    }

    [TestMethod]
    public async Task RetryCrossTabSignOutSucceedsWithoutASessionSignal()
    {
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime));

        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
    }

    [TestMethod]
    public async Task RestoreRejectsMalformedIncompletePublicationWithoutCleanupState()
    {
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: new ControllableAccountSessionSignal
            {
                SuppressRecoveryMarker = true,
                LocalPublication = new ProviderLogoutPublicationState(
                    string.Empty,
                    Completed: false)
            });

        TestChecks.IsFalse(
            await boundary.RestorePendingProviderLogoutAsync());
        TestChecks.IsNull(boundary.PendingProviderLogout);
    }

    [TestMethod]
    public async Task ClearPendingProviderLogoutFailsClosedOnRecoveryStorageOutcomes()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "completed-marker",
            LocalPublication = new ProviderLogoutPublicationState(
                "completed-marker",
                Completed: true),
            ProviderLogoutRecoveryMarker = "recovery-marker",
            PendingCleanup = true
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);

        TestChecks.IsFalse(
            await boundary.ClearPendingProviderLogoutAsync("completed-marker"));
        TestChecks.IsType<InvalidOperationException>(
            boundary.LastCrossTabSignalError);

        signal.PendingCleanup = false;
        signal.FailClearProviderLogout = true;
        TestChecks.IsFalse(
            await boundary.ClearPendingProviderLogoutAsync("completed-marker"));
        TestChecks.IsTrue(signal.PendingProviderLogoutIntent);
        TestChecks.AreEqual(
            "recovery-marker",
            signal.ProviderLogoutRecoveryMarker);

        signal.FailClearProviderLogout = false;
        signal.FailConsumeRecoveryMarker = true;
        TestChecks.IsFalse(
            await boundary.ClearPendingProviderLogoutAsync("completed-marker"));
        TestChecks.IsFalse(signal.PendingProviderLogoutIntent);
        TestChecks.AreEqual(
            "recovery-marker",
            signal.ProviderLogoutRecoveryMarker);

        signal.FailConsumeRecoveryMarker = false;
        TestChecks.IsTrue(
            await boundary.RestorePendingProviderLogoutAsync());
        TestChecks.IsNull(signal.ProviderLogoutRecoveryMarker);
        TestChecks.IsNull(boundary.PendingProviderLogout);
    }

    [TestMethod]
    public async Task ProviderReturnPreservesRecoveryProofWhenIntentClearFails()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "completed-marker",
            LocalPublication = new ProviderLogoutPublicationState(
                "completed-marker",
                Completed: true),
            ProviderLogoutRecoveryMarker = "recovery-marker",
            RemainingClearFailures = 1
        };
        var returnUri = new Uri(
            "https://spellbook-ag4.pages.dev/settings" +
            "#spellbook-provider-logout-complete=recovery-marker");

        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        TestChecks.IsFalse(
            await boundary.RestorePendingProviderLogoutAsync(returnUri));
        TestChecks.IsTrue(signal.PendingProviderLogoutIntent);
        TestChecks.AreEqual(
            "recovery-marker",
            signal.ProviderLogoutRecoveryMarker);

        var reloadedBoundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        TestChecks.IsTrue(
            await reloadedBoundary.RestorePendingProviderLogoutAsync(
                returnUri));
        TestChecks.IsFalse(signal.PendingProviderLogoutIntent);
        TestChecks.IsNull(signal.ProviderLogoutRecoveryMarker);
    }

    [TestMethod]
    public async Task ClearPendingProviderLogoutRejectsChangedFinalizationMarker()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "completed-marker",
            LocalPublication = new ProviderLogoutPublicationState(
                "completed-marker",
                Completed: true),
            ProviderLogoutRecoveryMarker = "current-recovery-marker"
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);

        TestChecks.IsFalse(
            await boundary.ClearPendingProviderLogoutAsync(
                "completed-marker",
                "stale-recovery-marker"));

        var error = TestChecks.IsType<InvalidOperationException>(
            boundary.LastCrossTabSignalError);
        TestChecks.Contains("marker changed", error.Message);
        TestChecks.IsTrue(signal.PendingProviderLogoutIntent);
        TestChecks.AreEqual(
            "current-recovery-marker",
            signal.ProviderLogoutRecoveryMarker);
        TestChecks.AreEqual(0, signal.ClaimPendingProviderLogoutCount);
        TestChecks.AreEqual(0, signal.ClearPendingProviderLogoutCount);
    }

    [TestMethod]
    public async Task RecoveryTakeoverFailsClosedWhenAnotherTabOwnsClaim()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "remote-marker",
            FailClaimPendingProviderLogout = true
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        await boundary.RestorePendingProviderLogoutAsync();
        TestChecks.IsFalse(await boundary.RetryCrossTabSignOutAsync());

        var error = TestChecks.IsType<InvalidOperationException>(
            boundary.LastCrossTabSignalError);
        TestChecks.Contains("already owns", error.Message);
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsTrue(boundary.PendingProviderLogout.IsRemote);
        TestChecks.AreEqual(
            "remote-marker",
            boundary.PendingProviderLogout.SignOutGeneration);
        TestChecks.IsTrue(signal.PendingProviderLogoutIntent);
        TestChecks.IsNull(signal.ProviderLogoutRecoveryMarker);
        TestChecks.AreEqual(1, signal.ClaimPendingProviderLogoutCount);
    }

    [TestMethod]
    public async Task RecoveryTakeoverReturnsToRemoteOwnerWhenIntentChangesAfterClaim()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "remote-marker",
            PendingProviderLogoutAfterClaim = false
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        await boundary.RestorePendingProviderLogoutAsync();
        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());

        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsTrue(boundary.PendingProviderLogout.IsRemote);
        TestChecks.IsFalse(boundary.PendingProviderLogout.IsRecoveryTakeover);
        TestChecks.IsNull(boundary.PendingProviderLogout.LogoutUri);
        TestChecks.IsFalse(signal.PendingProviderLogoutIntent);
        TestChecks.IsNull(signal.ProviderLogoutRecoveryMarker);
    }

    [TestMethod]
    public async Task RecoveryTakeoverPreservesRemoteStateWhenProofReplacementFails()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "remote-marker",
            FailConsumeRecoveryMarker = true
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        await boundary.RestorePendingProviderLogoutAsync();
        signal.ProviderLogoutRecoveryMarker = "stale-proof";

        TestChecks.IsFalse(await boundary.RetryCrossTabSignOutAsync());

        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsTrue(boundary.PendingProviderLogout.IsRemote);
        TestChecks.IsFalse(boundary.PendingProviderLogout.IsRecoveryTakeover);
        TestChecks.AreEqual(
            "stale-proof",
            signal.ProviderLogoutRecoveryMarker);
    }

    [TestMethod]
    public async Task UnconfiguredBoundaryDefersCrossTabSubscription()
    {
        var signal = new ControllableAccountSessionSignal();
        var boundary = new AccountSessionBoundary(sessionSignal: signal);

        TestChecks.AreEqual(0, signal.SubscribeCount);
        TestChecks.IsTrue(await boundary.EnsureCrossTabSubscriptionAsync());
        TestChecks.AreEqual(1, signal.SubscribeCount);
    }

    [TestMethod]
    public async Task BeginSignInIsInvalidatedWhileReadingCrossTabSignOutMarker()
    {
        var signal = new BlockingMarkerSessionSignal();
        var store = new MemoryTransactionStore();
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            transactionStore: store,
            sessionSignal: signal);

        var signIn = boundary.BeginSignInAsync("/settings").AsTask();
        await signal.MarkerReadStarted.WaitAsync(TimeSpan.FromSeconds(2));
        await boundary.SignOutAsync("/settings");
        signal.ReleaseMarkerRead();

        TestChecks.IsNull(await signIn);
        TestChecks.IsNull(store.LastSaved);
    }

    [TestMethod]
    public async Task StaleBeginSignInDiscardDoesNotRemoveNewerStoredAttempt()
    {
        var signal = new ControllableAccountSessionSignal();
        var store = new GatedSaveTransactionStore();
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            transactionStore: store,
            sessionSignal: signal);

        var firstSignIn = boundary.BeginSignInAsync("/settings").AsTask();
        await store.FirstSaveStarted.WaitAsync(TimeSpan.FromSeconds(2));
        var second = await boundary.BeginSignInAsync("/settings");
        store.ReleaseFirstSave();

        TestChecks.IsNull(await firstSignIn);
        Assert.IsNotNull(second);
        var stored = await store.TakeAsync();
        Assert.IsNotNull(stored);
        TestChecks.AreEqual(second.State, stored.State);
    }

    [TestMethod]
    public async Task AccountControlsRestoresPersistedProviderLogoutIntentAfterReload()
    {
        using var context = new BunitContext();
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "provider-logout-marker",
            LocalPublication = new ProviderLogoutPublicationState(
                "provider-logout-marker",
                Completed: true)
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        var controls = context.Render<AccountControls>(parameters =>
            parameters.Add(component => component.Session, boundary));
        var navigation = context.Services.GetRequiredService<NavigationManager>();

        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.Contains("Retry sign-out", controls.Find("button").TextContent);
        await controls.Find("button").ClickAsync();

        TestChecks.AreEqual(0, signal.ClearPendingProviderLogoutCount);
        TestChecks.IsTrue(signal.PendingProviderLogoutIntent);
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.Contains($"{Authority}/v2/logout?", navigation.Uri);

        var logoutUri = new Uri(navigation.Uri);
        var returnTo = logoutUri.Query
            .TrimStart('?')
            .Split('&')
            .Select(pair => pair.Split('=', 2))
            .Where(pair => pair.Length == 2 && pair[0] == "returnTo")
            .Select(pair => Uri.UnescapeDataString(pair[1]))
            .Single();
        navigation.NavigateTo(returnTo);
        controls.Dispose();
        var restoredControls = context.Render<AccountControls>(parameters =>
            parameters.Add(component => component.Session, boundary));

        TestChecks.AreEqual(1, signal.ClearPendingProviderLogoutCount);
        TestChecks.IsFalse(signal.PendingProviderLogoutIntent);
        TestChecks.IsNull(boundary.PendingProviderLogout);
        TestChecks.Contains("Sign in", restoredControls.Find("button").TextContent);
    }

    [TestMethod]
    public async Task AccountControlsRestoresProviderLogoutIntentRaisedAfterMount()
    {
        using var context = new BunitContext();
        var signal = new ControllableAccountSessionSignal();
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        PkceAuthRequest? startedRequest = null;
        var controls = context.Render<AccountControls>(parameters => parameters
            .Add(component => component.Session, boundary)
            .Add(component => component.OnSignInRequested, request =>
                startedRequest = request));
        var navigation = context.Services.GetRequiredService<NavigationManager>();

        signal.PendingProviderLogoutIntent = true;
        signal.SignOutMarker = "remote-sign-out-marker";
        await controls.Find("button").ClickAsync();

        TestChecks.IsNull(startedRequest);
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.AreEqual(0, signal.PublishCount);
        TestChecks.AreEqual(0, signal.ClearPendingProviderLogoutCount);
        TestChecks.AreNotEqual("http://localhost/", navigation.Uri);
        TestChecks.Contains($"{Authority}/v2/logout?", navigation.Uri);
    }

    [TestMethod]
    public async Task AccountControlsDoesNotSignInWhenRemoteLogoutCompletesBeforeRetry()
    {
        using var context = new BunitContext();
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "remote-marker"
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        PkceAuthRequest? startedRequest = null;
        var controls = context.Render<AccountControls>(parameters => parameters
            .Add(component => component.Session, boundary)
            .Add(component => component.OnSignInRequested, request =>
                startedRequest = request));
        TestChecks.Contains("Retry sign-out", controls.Find("button").TextContent);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var initialUri = navigation.Uri;
        signal.PendingProviderLogoutIntent = false;
        await controls.Find("button").ClickAsync();

        TestChecks.IsNull(startedRequest);
        TestChecks.IsNull(boundary.PendingProviderLogout);
        TestChecks.AreEqual(initialUri, navigation.Uri);
        TestChecks.AreEqual(0, signal.PublishCount);
        TestChecks.Contains("Sign in", controls.Find("button").TextContent);
    }

    [TestMethod]
    public async Task AccountControlsTreatsProviderLogoutDisappearanceDuringRetryAsCompletion()
    {
        using var context = new BunitContext();
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "remote-marker"
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        PkceAuthRequest? startedRequest = null;
        var controls = context.Render<AccountControls>(parameters => parameters
            .Add(component => component.Session, boundary)
            .Add(component => component.OnSignInRequested, request =>
                startedRequest = request));
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var initialUri = navigation.Uri;
        signal.PendingProviderLogoutDisappearOnRead =
            signal.PendingProviderLogoutReadCount + 2;

        await controls.Find("button").ClickAsync();

        TestChecks.IsNull(startedRequest);
        TestChecks.IsNull(boundary.PendingProviderLogout);
        TestChecks.AreEqual(initialUri, navigation.Uri);
        TestChecks.IsFalse(controls.FindAll("[role=alert]").Any());
        TestChecks.Contains("Sign in", controls.Find("button").TextContent);
    }

    [TestMethod]
    public async Task AccountControlsConsumesCompletedCleanupOnlyRequest()
    {
        using var context = new BunitContext();
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime));
        boundary.DeferProviderLogout(null, "/settings");
        PkceAuthRequest? startedRequest = null;
        var controls = context.Render<AccountControls>(parameters => parameters
            .Add(component => component.Session, boundary)
            .Add(component => component.OnSignInRequested, request =>
                startedRequest = request));
        var navigation = context.Services.GetRequiredService<NavigationManager>();

        await controls.Find("button").ClickAsync();

        TestChecks.IsNull(boundary.PendingProviderLogout);
        TestChecks.AreEqual(
            "http://localhost/settings",
            navigation.Uri);

        navigation.NavigateTo("/");
        await controls.Find("button").ClickAsync();
        Assert.IsNotNull(startedRequest);
    }

    [TestMethod]
    public async Task CompletedLocalPublicationDoesNotMakeLaterCleanupRemote()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingCleanup = true,
            LocalPublication = new ProviderLogoutPublicationState(
                "completed-local-marker",
                Completed: true)
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);

        TestChecks.IsTrue(await boundary.RestorePendingProviderLogoutAsync());

        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsFalse(boundary.PendingProviderLogout.IsRemote);
        TestChecks.IsNull(boundary.PendingProviderLogout.SignOutGeneration);
    }

    [TestMethod]
    public async Task RemoteLogoutCanBeTakenOverAfterPublishingTabDisappears()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "orphaned-marker"
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        TestChecks.IsTrue(await boundary.RestorePendingProviderLogoutAsync());

        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsFalse(boundary.PendingProviderLogout.IsRemote);
        TestChecks.IsTrue(boundary.PendingProviderLogout.IsRecoveryTakeover);
        Assert.IsNotNull(boundary.PendingProviderLogout.LogoutUri);
        TestChecks.AreEqual(
            SignOutCleanupResult.Completed,
            await boundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
        var returnUri = new Uri(
            "https://spellbook-ag4.pages.dev/settings" +
            $"#spellbook-provider-logout-complete={signal.ProviderLogoutRecoveryMarker}");

        TestChecks.IsTrue(
            await boundary.RestorePendingProviderLogoutAsync(returnUri));
        TestChecks.IsFalse(signal.PendingProviderLogoutIntent);
        TestChecks.IsNull(signal.ProviderLogoutRecoveryMarker);
        TestChecks.IsNull(boundary.PendingProviderLogout);
    }

    [TestMethod]
    public async Task RemoteLogoutTakeoverRequiresCoordinatedClaim()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "orphaned-marker",
            FailClaimPendingProviderLogout = true
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        await boundary.RestorePendingProviderLogoutAsync();

        TestChecks.IsFalse(await boundary.RetryCrossTabSignOutAsync());

        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsTrue(boundary.PendingProviderLogout.IsRemote);
        TestChecks.IsFalse(boundary.PendingProviderLogout.IsRecoveryTakeover);
        TestChecks.IsNull(boundary.PendingProviderLogout.LogoutUri);
        TestChecks.AreEqual(1, signal.ClaimPendingProviderLogoutCount);
    }

    [TestMethod]
    public async Task RemoteLogoutTakeoverWaitsForStableGeneration()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "orphaned-marker"
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        await boundary.RestorePendingProviderLogoutAsync();

        signal.SignOutMarker = "newer-marker";
        TestChecks.IsTrue(await boundary.RestorePendingProviderLogoutAsync());
        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsFalse(boundary.PendingProviderLogout.IsRemote);
        TestChecks.IsTrue(boundary.PendingProviderLogout!.IsRecoveryTakeover);
        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
    }

    [TestMethod]
    public async Task RecoveryTakeoverRotatesProofWhenGenerationChanges()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "orphaned-marker"
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        TestChecks.IsTrue(await boundary.RestorePendingProviderLogoutAsync());
        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        var staleMarker = signal.ProviderLogoutRecoveryMarker;
        Assert.IsNotNull(staleMarker);

        signal.SignOutMarker = "newer-orphaned-marker";
        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsTrue(boundary.PendingProviderLogout.IsRemote);
        TestChecks.IsNull(signal.ProviderLogoutRecoveryMarker);

        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsFalse(boundary.PendingProviderLogout.IsRemote);
        TestChecks.AreEqual(
            "newer-orphaned-marker",
            boundary.PendingProviderLogout.SignOutGeneration);
        TestChecks.AreNotEqual(
            staleMarker,
            signal.ProviderLogoutRecoveryMarker);
        Assert.IsNotNull(boundary.PendingProviderLogout.LogoutUri);
    }

    [TestMethod]
    public async Task ReloadedRecoveryTakeoverCanContinueWithFreshTabProof()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "orphaned-marker"
        };
        var originalBoundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        await originalBoundary.RestorePendingProviderLogoutAsync();
        await originalBoundary.RetryCrossTabSignOutAsync();
        await originalBoundary.RetryCrossTabSignOutAsync();
        var originalMarker = signal.ProviderLogoutRecoveryMarker;
        Assert.IsNotNull(originalMarker);

        var reloadedBoundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        TestChecks.IsTrue(
            await reloadedBoundary.RestorePendingProviderLogoutAsync());
        Assert.IsNotNull(reloadedBoundary.PendingProviderLogout);
        TestChecks.IsTrue(reloadedBoundary.PendingProviderLogout.IsRecoveryTakeover);
        TestChecks.IsTrue(
            await reloadedBoundary.RetryCrossTabSignOutAsync());
        TestChecks.AreEqual(
            originalMarker,
            signal.ProviderLogoutRecoveryMarker);
        Assert.IsNotNull(reloadedBoundary.PendingProviderLogout?.LogoutUri);

        var returnUri = new Uri(
            "https://spellbook-ag4.pages.dev/settings" +
            $"#spellbook-provider-logout-complete={originalMarker}");
        TestChecks.IsTrue(
            await reloadedBoundary.RestorePendingProviderLogoutAsync(returnUri));
        TestChecks.IsFalse(signal.PendingProviderLogoutIntent);
        TestChecks.IsNull(signal.ProviderLogoutRecoveryMarker);
    }

    [TestMethod]
    public async Task RemoteLogoutTakeoverFailsClosedWithoutRecoveryMarker()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "orphaned-marker"
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        await boundary.RestorePendingProviderLogoutAsync();
        signal.SuppressRecoveryMarker = true;

        TestChecks.IsFalse(await boundary.RetryCrossTabSignOutAsync());
        TestChecks.IsTrue(boundary.PendingProviderLogout!.IsRemote);
    }

    [TestMethod]
    public void LoginCallbackRequiresCrossTabSubscriptionBeforeTokenExchange()
    {
        using var context = new BunitContext();
        var signal = new ControllableAccountSessionSignal
        {
            FailSubscribe = true
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        var tokenCalled = false;
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
            {
                tokenCalled = true;
                return Task.FromResult(CreateResponse(HttpStatusCode.OK, "{}"));
            })),
            new FixedTimeProvider(BaseTime));
        context.Services.AddSingleton(boundary);
        context.Services.AddSingleton(tokenClient);

        var page = context.Render<LoginCallback>();

        TestChecks.Contains(
            "Cross-tab account sign-out is unavailable",
            page.Find("[role=alert]").TextContent);
        TestChecks.IsFalse(tokenCalled);
        TestChecks.AreEqual(2, signal.SubscribeCount);
    }

    [TestMethod]
    public void AccountControlsKeepsGuestModeUsableWhenRecoveryStorageReadsThrow()
    {
        using var context = new BunitContext();
        var signal = new ControllableAccountSessionSignal
        {
            FailRecoveryReads = true
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);

        var controls = context.Render<AccountControls>(parameters =>
            parameters.Add(component => component.Session, boundary));

        TestChecks.AreEqual(
            AccountSessionStatus.Guest,
            boundary.GetSession().Status);
        Assert.IsNotNull(boundary.LastCrossTabSignalError);
        TestChecks.Contains(
            "recovery state could not be cleared",
            controls.Find("[role=alert]").TextContent);
        TestChecks.IsFalse(controls.Find("button").HasAttribute("disabled"));
    }

    [TestMethod]
    public void LoginCallbackReplaysPersistedProviderLogoutBeforeTokenExchange()
    {
        using var context = new BunitContext();
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "persisted-marker",
            LocalPublication = new ProviderLogoutPublicationState(
                "persisted-marker",
                Completed: true)
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        var tokenCalled = false;
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
            {
                tokenCalled = true;
                return Task.FromResult(CreateResponse(HttpStatusCode.OK, "{}"));
            })),
            new FixedTimeProvider(BaseTime));
        context.Services.AddSingleton(boundary);
        context.Services.AddSingleton(tokenClient);
        var navigation = context.Services.GetRequiredService<NavigationManager>();

        context.Render<LoginCallback>();

        TestChecks.IsFalse(tokenCalled);
        TestChecks.AreEqual(0, signal.PublishCount);
        TestChecks.AreEqual(0, signal.ClearPendingProviderLogoutCount);
        TestChecks.IsTrue(signal.PendingProviderLogoutIntent);
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.Contains($"{Authority}/v2/logout?", navigation.Uri);
    }

    [TestMethod]
    public void LoginCallbackShowsRecoveryWhenProviderLogoutDisappearsDuringRetry()
    {
        using var context = new BunitContext();
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "remote-marker",
            PendingProviderLogoutDisappearOnRead = 2
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        var tokenCalled = false;
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
            {
                tokenCalled = true;
                return Task.FromResult(CreateResponse(HttpStatusCode.OK, "{}"));
            })),
            new FixedTimeProvider(BaseTime));
        context.Services.AddSingleton(boundary);
        context.Services.AddSingleton(tokenClient);

        var page = context.Render<LoginCallback>();

        TestChecks.IsFalse(tokenCalled);
        TestChecks.IsNull(boundary.PendingProviderLogout);
        TestChecks.Contains(
            "completed before sign-in could continue",
            page.Find("[role=alert]").TextContent);
        TestChecks.AreEqual("Back to Settings", page.FindAll("a")[0].TextContent);
        TestChecks.AreEqual("Return to Decks", page.FindAll("a")[1].TextContent);
    }

    [TestMethod]
    public async Task CrossTabSignOutClearsAndRevokesEachTabsOwnGrant()
    {
        var config = CreateRefreshConfig();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var hub = new CrossTabAuthSessionHub();
        var signalA = hub.CreateEndpoint();
        var signalB = hub.CreateEndpoint();
        var revocationForms = new List<string>();
        var revocationsFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                lock (revocationForms)
                {
                    revocationForms.Add(form);
                    if (revocationForms.Count == 2)
                        revocationsFinished.TrySetResult();
                }
                return CreateResponse(HttpStatusCode.OK);
            })),
            new FixedTimeProvider(BaseTime));
        var clearsA = 0;
        var clearsB = 0;
        var tabA = new AccountSessionBoundary(
            config,
            new FixedTimeProvider(BaseTime),
            () => clearsA++,
            tokenClient: tokenClient,
            sessionSignal: signalA);
        var tabB = new AccountSessionBoundary(
            config,
            new FixedTimeProvider(BaseTime),
            () => clearsB++,
            tokenClient: tokenClient,
            sessionSignal: signalB);
        tabA.CompleteSignIn(
            identity,
            BaseTime.AddMinutes(10),
            accessToken: "access-token-a",
            refreshToken: "refresh-token-a");
        tabB.CompleteSignIn(
            identity,
            BaseTime.AddMinutes(10),
            accessToken: "access-token-b",
            refreshToken: "refresh-token-b");

        await tabA.SignOutAsync("/settings");
        await revocationsFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await tabA.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2));
        await tabB.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2));

        TestChecks.AreEqual(AccountSessionStatus.Guest, tabA.GetSession().Status);
        TestChecks.AreEqual(AccountSessionStatus.Guest, tabB.GetSession().Status);
        TestChecks.AreEqual(1, clearsA);
        TestChecks.AreEqual(1, clearsB);
        TestChecks.AreEqual(2, revocationForms.Count);
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=refresh-token-a", StringComparison.Ordinal)));
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=refresh-token-b", StringComparison.Ordinal)));
        Assert.IsNotNull(tabB.PendingProviderLogout);
    }

    [TestMethod]
    public async Task CompletedSharedProviderLogoutClearsRemotePendingRequest()
    {
        var config = CreateRefreshConfig();
        var hub = new CrossTabAuthSessionHub();
        var tabA = new AccountSessionBoundary(
            config,
            new FixedTimeProvider(BaseTime),
            sessionSignal: hub.CreateEndpoint());
        var tabB = new AccountSessionBoundary(
            config,
            new FixedTimeProvider(BaseTime),
            sessionSignal: hub.CreateEndpoint());

        await tabA.SignOutAsync("/settings");
        Assert.IsNotNull(tabB.PendingProviderLogout);
        TestChecks.IsTrue(await tabA.ClearPendingProviderLogoutAsync());

        TestChecks.IsTrue(await tabB.RestorePendingProviderLogoutAsync());
        TestChecks.IsNull(tabB.PendingProviderLogout);
    }

    [TestMethod]
    public async Task RetryCrossTabSignOutDoesNotRepublishRemotePendingRequest()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "remote-marker"
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);

        TestChecks.IsTrue(await boundary.RestorePendingProviderLogoutAsync());
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsTrue(boundary.PendingProviderLogout.IsRemote);
        TestChecks.AreEqual("remote-marker", boundary.PendingProviderLogout.SignOutGeneration);

        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        TestChecks.AreEqual(0, signal.PublishCount);
    }

    [TestMethod]
    public async Task RetryCrossTabSignOutRepublishesOnlyLocalPendingRequest()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "local-marker"
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        boundary.DeferProviderLogout(
            boundary.BuildLogoutUri("local-marker"),
            "/settings");

        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        TestChecks.AreEqual(1, signal.PublishCount);
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsFalse(boundary.PendingProviderLogout.IsRemote);
        TestChecks.AreEqual(
            "published-marker-1",
            boundary.PendingProviderLogout.SignOutGeneration);
    }

    [TestMethod]
    public async Task RestoredFailedLocalPublicationRetriesAfterReload()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "failed-local-marker",
            LocalPublication = new ProviderLogoutPublicationState(
                "failed-local-marker",
                Completed: false)
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);

        TestChecks.IsTrue(await boundary.RestorePendingProviderLogoutAsync());
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsFalse(boundary.PendingProviderLogout.IsRemote);

        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        TestChecks.AreEqual(1, signal.PublishCount);
    }

    [TestMethod]
    public async Task RestoredIncompleteLocalPublicationRetriesWithoutSharedIntent()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = false,
            LocalPublication = new ProviderLogoutPublicationState(
                "failed-before-shared-intent",
                Completed: false)
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);

        TestChecks.IsTrue(await boundary.RestorePendingProviderLogoutAsync());
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsFalse(boundary.PendingProviderLogout.IsRemote);
        TestChecks.AreEqual(
            "failed-before-shared-intent",
            boundary.PendingProviderLogout.SignOutGeneration);

        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        TestChecks.AreEqual(1, signal.PublishCount);
    }

    [TestMethod]
    public async Task NewerSharedIntentSupersedesIncompleteLocalPublication()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "newer-shared-marker",
            LocalPublication = new ProviderLogoutPublicationState(
                "stale-incomplete-local-marker",
                Completed: false)
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);

        TestChecks.IsTrue(await boundary.RestorePendingProviderLogoutAsync());
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsTrue(boundary.PendingProviderLogout.IsRemote);
        TestChecks.AreEqual(
            "newer-shared-marker",
            boundary.PendingProviderLogout.SignOutGeneration);
    }

    [TestMethod]
    public async Task RestoredCompletedLocalPublicationDoesNotRepublishAfterReload()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "completed-local-marker",
            LocalPublication = new ProviderLogoutPublicationState(
                "completed-local-marker",
                Completed: true)
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);

        TestChecks.IsTrue(await boundary.RestorePendingProviderLogoutAsync());
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsFalse(boundary.PendingProviderLogout.IsRemote);

        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        TestChecks.AreEqual(0, signal.PublishCount);
    }

    [TestMethod]
    public async Task CompletedPublicationDoesNotClearNewerDeferredLogout()
    {
        var signal = new ControllableAccountSessionSignal
        {
            LocalPublication = new ProviderLogoutPublicationState(
                "older-completed-marker",
                Completed: true),
            ProviderLogoutRecoveryMarker = "newer-recovery-marker"
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        boundary.DeferProviderLogout(null, "/settings");

        TestChecks.IsTrue(await boundary.RestorePendingProviderLogoutAsync());

        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsFalse(boundary.PendingProviderLogout.IsRemote);
        TestChecks.IsNull(boundary.PendingProviderLogout.SignOutGeneration);
        TestChecks.AreEqual(
            "newer-recovery-marker",
            signal.ProviderLogoutRecoveryMarker);
    }

    [TestMethod]
    public async Task NewDeferredLogoutCannotReusePreviousSuccessfulPublication()
    {
        var signal = new ControllableAccountSessionSignal();
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        boundary.DeferProviderLogout(null, "/settings");

        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        TestChecks.AreEqual(1, signal.PublishCount);
        Assert.IsNotNull(boundary.PendingProviderLogout?.LogoutUri);

        boundary.DeferProviderLogout(null, "/settings");
        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());

        TestChecks.AreEqual(2, signal.PublishCount);
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.AreEqual(
            "published-marker-2",
            boundary.PendingProviderLogout.SignOutGeneration);
        Assert.IsNotNull(boundary.PendingProviderLogout.LogoutUri);
    }

    [TestMethod]
    public async Task ClearPendingProviderLogoutDoesNotClearNewerGeneration()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            SignOutMarker = "newer-marker"
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        boundary.DeferProviderLogout(
            boundary.BuildLogoutUri("older-marker"),
            "/settings");

        TestChecks.IsFalse(
            await boundary.ClearPendingProviderLogoutAsync("older-marker"));
        TestChecks.IsTrue(signal.PendingProviderLogoutIntent);
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.AreEqual(0, signal.ClearPendingProviderLogoutCount);
    }

    [TestMethod]
    public async Task RemoteSignOutAcknowledgementRejectsIncompleteLocalCleanup()
    {
        var config = CreateRefreshConfig();
        var hub = new CrossTabAuthSessionHub();
        var tabA = new AccountSessionBoundary(
            config,
            new FixedTimeProvider(BaseTime),
            sessionSignal: hub.CreateEndpoint());
        var cleanupAttempts = 0;
        var tabB = new AccountSessionBoundary(
            config,
            new FixedTimeProvider(BaseTime),
            () =>
            {
                cleanupAttempts++;
                throw new InvalidOperationException("private state unavailable");
            },
            sessionSignal: hub.CreateEndpoint());
        tabB.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|bob", "Bob"),
            BaseTime.AddMinutes(10));

        await tabA.SignOutAsync("/settings");

        Assert.IsNotNull(tabA.LastCrossTabSignalError);
        TestChecks.AreEqual(1, cleanupAttempts);
        Assert.IsNotNull(tabB.PendingProviderLogout);
    }

    [TestMethod]
    public async Task ReloadedBoundaryRequiresRecoveryForPersistedIncompleteRevocation()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingCleanup = true
        };
        var reloadedBoundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);

        TestChecks.AreEqual(
            SignOutCleanupResult.RecoveryRequired,
            await reloadedBoundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
        TestChecks.AreEqual(0, signal.PublishCount);
        TestChecks.AreEqual(0, signal.ClearPendingCleanupCount);
        TestChecks.IsTrue(signal.PendingCleanup);
    }

    [TestMethod]
    public async Task NewRevocationDuringMarkerClearPersistsAReplacementMarker()
    {
        var signal = new ControllableAccountSessionSignal();
        var firstClearStarted = signal.ClearPendingCleanupStarted =
            new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstClear = signal.ReleaseClearPendingCleanup =
            new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRevocationStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondRevocation = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var revocationAttempts = 0;
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (_, _) =>
            {
                if (Interlocked.Increment(ref revocationAttempts) == 2)
                {
                    secondRevocationStarted.TrySetResult();
                    await releaseSecondRevocation.Task;
                }

                return CreateResponse(HttpStatusCode.OK);
            })),
            new FixedTimeProvider(BaseTime));
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            tokenClient: tokenClient,
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            refreshToken: "initial-refresh-token");

        var signOut = boundary.SignOutAsync().AsTask();
        await firstClearStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        boundary.RevokeRejectedTokenGrant(
            CreateRefreshConfig(),
            TokenExchangeResult.Failure(
                "invalid_grant",
                "rejected",
                "later-refresh-token"));
        await secondRevocationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        releaseFirstClear.TrySetResult();
        await signOut;

        TestChecks.IsTrue(signal.PendingCleanup);
        TestChecks.IsTrue(signal.MarkPendingCleanupCount >= 2);

        releaseSecondRevocation.TrySetResult();
        SignOutCleanupResult cleanupResult;
        do
        {
            await Task.Yield();
            cleanupResult =
                await boundary.WaitForSignOutRevocationAsync(
                    TimeSpan.FromSeconds(2));
        }
        while (cleanupResult == SignOutCleanupResult.RecoveryRequired);
        TestChecks.AreEqual(SignOutCleanupResult.Completed, cleanupResult);
        TestChecks.IsFalse(signal.PendingCleanup);
    }

    [TestMethod]
    public async Task RestoreInterruptedRevocationBlocksProviderRecoveryWithoutGrant()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingCleanup = true
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);

        TestChecks.IsTrue(await boundary.RestorePendingProviderLogoutAsync());
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsFalse(boundary.PendingProviderLogout.IsRemote);
        TestChecks.IsNull(boundary.PendingProviderLogout.LogoutUri);
        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        TestChecks.AreEqual(0, signal.PublishCount);
    }

    [TestMethod]
    public async Task InterruptedRevocationRecoveryRemainsPendingAfterProviderReturn()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingCleanup = true
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        await boundary.RestorePendingProviderLogoutAsync();
        var providerReturn = new Uri(
            "https://spellbook-ag4.pages.dev/settings" +
            "#spellbook-provider-logout-complete=interrupted-cleanup-recovery");

        TestChecks.IsFalse(
            await boundary.RestorePendingProviderLogoutAsync(providerReturn));
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsTrue(signal.PendingCleanup);
        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        Assert.IsNotNull(boundary.PendingProviderLogout?.LogoutUri);
        TestChecks.IsTrue(signal.PendingCleanup);
    }

    [TestMethod]
    public async Task InterruptedRevocationRecoveryRequiresUnpredictableOneUseMarker()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingCleanup = true,
            SignOutMarker = ""
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        var publicGuess = new Uri(
            "https://spellbook-ag4.pages.dev/settings" +
            "#spellbook-provider-logout-complete=interrupted-cleanup-recovery");

        TestChecks.IsFalse(
            await boundary.RestorePendingProviderLogoutAsync(publicGuess));
        TestChecks.IsTrue(signal.PendingCleanup);
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsNull(boundary.PendingProviderLogout.LogoutUri);

        TestChecks.IsTrue(await boundary.RetryCrossTabSignOutAsync());
        var recoveryMarker = signal.ProviderLogoutRecoveryMarker;
        Assert.IsNotNull(recoveryMarker);
        TestChecks.IsTrue(recoveryMarker.Length >= 32);
        TestChecks.AreNotEqual(
            "interrupted-cleanup-recovery",
            recoveryMarker);
        var providerReturn = new Uri(
            "https://spellbook-ag4.pages.dev/settings" +
            $"#spellbook-provider-logout-complete={recoveryMarker}");

        TestChecks.IsFalse(
            await boundary.RestorePendingProviderLogoutAsync(providerReturn));
        TestChecks.IsTrue(signal.PendingCleanup);
        TestChecks.AreEqual(
            recoveryMarker,
            signal.ProviderLogoutRecoveryMarker);
        Assert.IsNotNull(boundary.PendingProviderLogout);

        signal.PendingCleanup = true;
        TestChecks.IsFalse(
            await boundary.RestorePendingProviderLogoutAsync(providerReturn));
        TestChecks.IsTrue(signal.PendingCleanup);
    }

    [TestMethod]
    public async Task SignOutPersistsCleanupRecoveryDuringPendingCodeExchange()
    {
        var signal = new ControllableAccountSessionSignal();
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            tokenClient: new OidcTokenClient(
                new HttpClient(new StubHandler((_, _) =>
                    Task.FromResult(CreateResponse(HttpStatusCode.OK)))),
                new FixedTimeProvider(BaseTime)),
            sessionSignal: signal);
        using var pendingExchange = boundary.TrackPendingCodeExchange();

        await boundary.SignOutAsync("/settings");

        TestChecks.IsTrue(signal.PendingCleanup);
    }

    [TestMethod]
    public async Task MalformedIncompletePublicationStillRequiresProviderRecovery()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingCleanup = true,
            LocalPublication = new ProviderLogoutPublicationState(
                string.Empty,
                Completed: false)
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);

        TestChecks.IsTrue(await boundary.RestorePendingProviderLogoutAsync());

        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.IsNull(boundary.PendingProviderLogout.LogoutUri);
        Assert.IsNotNull(boundary.PendingProviderLogout.SignOutGeneration);
        TestChecks.IsFalse(boundary.PendingProviderLogout.IsRemote);
        TestChecks.IsTrue(signal.PendingCleanup);
    }

    [TestMethod]
    public async Task AccountControlsFailsClosedForReloadedIncompleteRevocation()
    {
        using var context = new BunitContext();
        var signal = new ControllableAccountSessionSignal
        {
            PendingCleanup = true
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        PkceAuthRequest? startedRequest = null;
        var controls = context.Render<AccountControls>(parameters => parameters
            .Add(component => component.Session, boundary)
            .Add(component => component.OnSignInRequested, request =>
                startedRequest = request));
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var initialUri = navigation.Uri;

        await controls.Find("button").ClickAsync();
        TestChecks.IsNull(startedRequest);
        TestChecks.Contains(
            "close this tab and reopen Spellbook",
            controls.Find("[role=alert]").TextContent);
        TestChecks.Contains("Retry sign-out", controls.Find("button").TextContent);
        TestChecks.AreEqual(initialUri, navigation.Uri);

        await controls.Find("button").ClickAsync();
        TestChecks.IsNull(startedRequest);
        TestChecks.IsTrue(signal.PendingCleanup);
        TestChecks.AreEqual(initialUri, navigation.Uri);
    }

    [TestMethod]
    public void LoginCallbackBlocksProviderNavigationForLostRefreshTokenRecovery()
    {
        using var context = new BunitContext();
        var signal = new ControllableAccountSessionSignal
        {
            PendingCleanup = true
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        var tokenCalled = false;
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
            {
                tokenCalled = true;
                return Task.FromResult(CreateResponse(HttpStatusCode.OK, "{}"));
            })),
            new FixedTimeProvider(BaseTime));
        context.Services.AddSingleton(boundary);
        context.Services.AddSingleton(tokenClient);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        var initialUri = navigation.Uri;

        var page = context.Render<LoginCallback>();

        TestChecks.IsFalse(tokenCalled);
        TestChecks.AreEqual(initialUri, navigation.Uri);
        TestChecks.Contains(
            "Close this tab and reopen Spellbook",
            page.Find("[role=alert]").TextContent);
        TestChecks.IsTrue(signal.PendingCleanup);
    }

    [TestMethod]
    public async Task RetryCrossTabSignOutRecordsJsBackedReadFailures()
    {
        foreach (var failure in new Exception[]
                 {
                     new Microsoft.JSInterop.JSException(
                         "sign-out storage unavailable"),
                     new InvalidOperationException(
                         "sign-out storage unavailable")
                 })
        {
            var signal = new ControllableAccountSessionSignal
            {
                SignOutMarkerFailure = failure
            };
            var boundary = new AccountSessionBoundary(
                CreateRefreshConfig(),
                new FixedTimeProvider(BaseTime),
                sessionSignal: signal);
            boundary.DeferProviderLogout(
                boundary.BuildLogoutUri("recovery-marker"),
                "/settings");

            TestChecks.IsFalse(
                await boundary.RetryCrossTabSignOutAsync());
            TestChecks.AreEqual(
                failure,
                boundary.LastCrossTabSignalError);
        }
    }

    [TestMethod]
    public async Task PkceCleanupDoesNotClearInheritedRefreshTokenRecovery()
    {
        var storage = new AccountAuthTests.FakeBrowserSessionStorage();
        var transactionStore =
            new BrowserPkceAuthRequestStore(storage);
        var signal = new ControllableAccountSessionSignal
        {
            PendingCleanup = true
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            transactionStore: transactionStore,
            sessionSignal: signal);
        var request = PkceAuthFlow.CreateAuthorizationRequest(
            CreateRefreshConfig(),
            "/settings",
            BaseTime);
        await transactionStore.SaveAsync(request);

        TestChecks.IsTrue(
            await boundary.RestorePendingProviderLogoutAsync());
        await boundary.SignOutAsync("/settings");

        TestChecks.IsNull(
            await new BrowserPkceAuthRequestStore(storage).TakeAsync());
        TestChecks.IsTrue(signal.PendingCleanup);
        TestChecks.AreEqual(
            0,
            signal.ClearPendingCleanupCount);
        TestChecks.AreEqual(
            SignOutCleanupResult.RecoveryRequired,
            await boundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public async Task ProviderLogoutCompletionDoesNotClearUnrevokedGrantRecovery()
    {
        var signal = new ControllableAccountSessionSignal
        {
            PendingProviderLogoutIntent = true,
            PendingCleanup = true,
            SignOutMarker = "interrupted-generation"
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        var returnUri = new Uri(
            "https://spellbook-ag4.pages.dev/settings" +
            "#spellbook-provider-logout-complete=interrupted-generation");

        TestChecks.IsFalse(
            await boundary.RestorePendingProviderLogoutAsync(returnUri));

        TestChecks.IsTrue(signal.PendingProviderLogoutIntent);
        TestChecks.IsTrue(signal.PendingCleanup);
        Assert.IsNotNull(boundary.PendingProviderLogout);
        TestChecks.AreEqual(
            SignOutCleanupResult.RecoveryRequired,
            await boundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public async Task CompletedRevocationClearsPersistedIncompleteCleanupMarker()
    {
        var signal = new ControllableAccountSessionSignal();
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(CreateResponse(HttpStatusCode.OK)))),
            new FixedTimeProvider(BaseTime));
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            tokenClient: tokenClient,
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            refreshToken: "refresh-token");

        await boundary.SignOutAsync();
        TestChecks.IsFalse(signal.PendingCleanup);

        TestChecks.AreEqual(
            SignOutCleanupResult.Completed,
            await boundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
        TestChecks.IsFalse(signal.PendingCleanup);

        var reloadedBoundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            tokenClient: tokenClient,
            sessionSignal: signal);
        TestChecks.AreEqual(
            SignOutCleanupResult.Completed,
            await reloadedBoundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public async Task SuccessfulRevocationPreservesCleanupMarkerForPrivateCleanupFailure()
    {
        var signal = new ControllableAccountSessionSignal();
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(CreateResponse(HttpStatusCode.OK)))),
            new FixedTimeProvider(BaseTime));
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            () => throw new InvalidOperationException("private cleanup failed"),
            tokenClient: tokenClient,
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            refreshToken: "refresh-token");

        await boundary.SignOutAsync();
        await Task.Yield();

        TestChecks.IsTrue(signal.PendingCleanup);
        TestChecks.AreEqual(
            SignOutCleanupResult.Failed,
            await boundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public async Task BackgroundCleanupPreservesMarkerWhenClearFails()
    {
        var signal = new ControllableAccountSessionSignal
        {
            FailClearPendingCleanup = true
        };
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(CreateResponse(HttpStatusCode.OK)))),
            new FixedTimeProvider(BaseTime));
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            tokenClient: tokenClient,
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            refreshToken: "refresh-token");

        await boundary.SignOutAsync();

        TestChecks.IsTrue(signal.PendingCleanup);
        TestChecks.AreEqual(
            SignOutCleanupResult.Failed,
            await boundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
        signal.FailClearPendingCleanup = false;
        TestChecks.AreEqual(
            SignOutCleanupResult.Completed,
            await boundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public async Task BackgroundCleanupReportsMarkerPersistenceFailure()
    {
        var signal = new ControllableAccountSessionSignal
        {
            ThrowMarkPendingCleanup = true
        };
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(CreateResponse(HttpStatusCode.OK)))),
            new FixedTimeProvider(BaseTime));
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            tokenClient: tokenClient,
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            refreshToken: "refresh-token");

        await boundary.SignOutAsync();
        await Task.Yield();

        TestChecks.AreEqual(
            SignOutCleanupResult.Failed,
            await boundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public async Task BackgroundCleanupPreservesMarkerWhenClearThrows()
    {
        var signal = new ControllableAccountSessionSignal
        {
            ThrowClearPendingCleanup = true
        };
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(CreateResponse(HttpStatusCode.OK)))),
            new FixedTimeProvider(BaseTime));
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            tokenClient: tokenClient,
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            refreshToken: "refresh-token");

        await boundary.SignOutAsync();

        TestChecks.AreEqual(
            SignOutCleanupResult.Failed,
            await boundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
        TestChecks.IsTrue(signal.PendingCleanup);
        TestChecks.IsType<Microsoft.JSInterop.JSException>(
            boundary.LastCrossTabSignalError);

        signal.ThrowClearPendingCleanup = false;
        TestChecks.AreEqual(
            SignOutCleanupResult.Completed,
            await boundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
        TestChecks.IsFalse(signal.PendingCleanup);
    }

    [TestMethod]
    public async Task ReloadedBoundaryWaitRetriesPrivateAndTransactionCleanup()
    {
        var cleanupAttempts = 0;
        var store = new RetryableTransactionStore();
        var signal = new ControllableAccountSessionSignal
        {
            PendingCleanup = true
        };
        store.FailAttempts = 2;
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            () =>
            {
                cleanupAttempts++;
                if (cleanupAttempts == 1)
                    throw new InvalidOperationException(
                        "private cleanup unavailable");
            },
            transactionStore: store,
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10));
        await boundary.SignOutAsync();

        TestChecks.AreEqual(
            SignOutCleanupResult.Failed,
            await boundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
        TestChecks.AreEqual(2, cleanupAttempts);
        TestChecks.AreEqual(2, store.ClearAttempts);
        TestChecks.AreEqual(
            SignOutCleanupResult.RecoveryRequired,
            await boundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
        TestChecks.AreEqual(3, store.ClearAttempts);
        TestChecks.AreEqual(0, signal.ClearPendingCleanupCount);
        TestChecks.IsTrue(signal.PendingCleanup);
    }

    [TestMethod]
    public async Task WaitForSignOutCleanupFailsClosedOnInvalidWaitAndStorageRead()
    {
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: new ControllableAccountSessionSignal());

        await TestChecks.ThrowsAsync<ArgumentOutOfRangeException>(
            () => boundary.WaitForSignOutRevocationAsync(TimeSpan.Zero));

        var signal = new ControllableAccountSessionSignal
        {
            FailRecoveryReads = true
        };
        var storageBoundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);

        TestChecks.AreEqual(
            SignOutCleanupResult.Failed,
            await storageBoundary.WaitForSignOutRevocationAsync(
                TimeSpan.FromSeconds(2)));
        TestChecks.IsType<Microsoft.JSInterop.JSException>(
            storageBoundary.LastCrossTabSignalError);
    }

    [TestMethod]
    public void RetainedRefreshGrantRedactsSensitiveValuesFromFormatting()
    {
        var type = typeof(AccountSessionBoundary)
            .GetNestedType(
                "RetainedRefreshGrant",
                System.Reflection.BindingFlags.NonPublic);
        Assert.IsNotNull(type);
        var grant = Activator.CreateInstance(
            type,
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic,
            binder: null,
            args: [CreateRefreshConfig(), "secret-refresh-token", "secret-account-key"],
            culture: null);
        Assert.IsNotNull(grant);

        var formatted = grant.ToString()!;
        TestChecks.DoesNotContain("secret-refresh-token", formatted);
        TestChecks.DoesNotContain("secret-account-key", formatted);
        TestChecks.Contains("RefreshToken=[REDACTED]", formatted);
    }

    [TestMethod]
    public async Task CrossTabSignOutPublishesRemoteRevocationFailureForRetry()
    {
        var config = CreateRefreshConfig();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var hub = new CrossTabAuthSessionHub();
        var signalA = hub.CreateEndpoint();
        var signalB = hub.CreateEndpoint();
        var failRemoteRevocation = true;
        var tokenClient = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, _) =>
            {
                var form = await request.Content!.ReadAsStringAsync();
                if (failRemoteRevocation &&
                    form.Contains("token=refresh-token-b", StringComparison.Ordinal))
                {
                    return CreateResponse(HttpStatusCode.ServiceUnavailable);
                }

                return CreateResponse(HttpStatusCode.OK);
            })),
            new FixedTimeProvider(BaseTime));
        var tabA = new AccountSessionBoundary(
            config,
            new FixedTimeProvider(BaseTime),
            tokenClient: tokenClient,
            sessionSignal: signalA);
        var tabB = new AccountSessionBoundary(
            config,
            new FixedTimeProvider(BaseTime),
            tokenClient: tokenClient,
            sessionSignal: signalB);
        tabA.CompleteSignIn(
            identity,
            BaseTime.AddMinutes(10),
            refreshToken: "refresh-token-a");
        tabB.CompleteSignIn(
            identity,
            BaseTime.AddMinutes(10),
            refreshToken: "refresh-token-b");

        await tabA.SignOutAsync("/settings");

        Assert.IsNotNull(tabA.LastCrossTabSignalError);
        Assert.IsNotNull(tabB.PendingProviderLogout);

        failRemoteRevocation = false;
        TestChecks.IsTrue(await tabA.RetryCrossTabSignOutAsync());
        TestChecks.AreEqual(
            SignOutCleanupResult.Completed,
            await tabB.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public async Task AccountControlsRetriesProviderRecoveryClearAfterSuccessfulPublish()
    {
        using var context = new BunitContext();
        var signal = new ControllableAccountSessionSignal
        {
            RemainingClearFailures = 1
        };
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10));
        string? signedOutPath = null;
        var controls = context.Render<AccountControls>(parameters => parameters
            .Add(component => component.Session, boundary)
            .Add(component => component.OnSignedOut, path => signedOutPath = path));

        await controls.Find("button").ClickAsync();
        TestChecks.IsNull(signedOutPath);
        TestChecks.AreEqual(1, signal.PublishCount);
        TestChecks.AreEqual(1, signal.ClearPendingProviderLogoutCount);

        await controls.Find("button").ClickAsync();
        TestChecks.AreEqual("/settings", signedOutPath);
        TestChecks.AreEqual(1, signal.PublishCount);
        TestChecks.AreEqual(2, signal.ClearPendingProviderLogoutCount);
        TestChecks.IsFalse(signal.PendingProviderLogoutIntent);
    }

    [TestMethod]
    public async Task LocalSignOutNotifiesPrivateStateBeforeCrossTabPublicationCompletes()
    {
        var publishStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublish = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var signal = new BlockingPublishSessionSignal(
            publishStarted,
            releasePublish);
        var privateStateCleared = false;
        var notificationObserved = false;
        var boundary = new AccountSessionBoundary(
            CreateRefreshConfig(),
            new FixedTimeProvider(BaseTime),
            () => privateStateCleared = true,
            sessionSignal: signal);
        boundary.CompleteSignIn(
            AccountIdentity.Create(Issuer, "auth0|alice", "Alice"),
            BaseTime.AddMinutes(10),
            accessToken: "access-token",
            refreshToken: "refresh-token");
        boundary.SessionChanged += () =>
        {
            if (boundary.GetSession().Status == AccountSessionStatus.Guest)
                notificationObserved = true;
        };

        var signOut = boundary.SignOutAsync().AsTask();
        await publishStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        TestChecks.IsTrue(privateStateCleared);
        TestChecks.IsTrue(notificationObserved);
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);

        releasePublish.TrySetResult();
        await signOut;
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
    [DataRow(true)]
    [DataRow(false)]
    public async Task LoginCallbackRevokesRefreshGrantWhenCodeExchangeIsStaleOrRejected(
        bool exchangeSucceeds)
    {
        using var ctx = new BunitContext();
        var clock = new FixedTimeProvider(BaseTime);
        var txStore = new MemoryTransactionStore();
        var exchangeConfiguration = CreateRefreshConfig();
        var replacementConfiguration = OidcClientConfiguration.Create(
            "https://replacement-tenant.example.test",
            "replacement_client_id",
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile offline_access",
            audience: Audience);
        AccountSessionBoundary? boundary = null;
        Uri? revocationUri = null;
        string? revocationForm = null;
        PkceAuthRequest? request = null;
        Task? signOutRevocationWait = null;
        var waitedForPendingExchange = false;

        var httpClient = new HttpClient(new StubHandler(async (httpRequest, cancellationToken) =>
        {
            if (httpRequest.RequestUri!.AbsoluteUri == $"{Authority}/oauth/token")
            {
                await boundary!.SignOutAsync();
                boundary.ApplyRuntimeConfig(new RuntimeAuthConfig(true, true, replacementConfiguration));
                signOutRevocationWait = boundary.WaitForSignOutRevocationAsync(
                    TimeSpan.FromSeconds(2));
                waitedForPendingExchange = !signOutRevocationWait.IsCompleted;
                return CreateResponse(
                    HttpStatusCode.OK,
                    CreateValidTokenResponseJson(
                        request!.Nonce,
                        BaseTime,
                        tokenType: exchangeSucceeds ? "Bearer" : null,
                        refreshToken: "refresh-token-from-invalidated-exchange"));
            }

            if (httpRequest.RequestUri.AbsoluteUri == $"{Authority}/oauth/revoke")
            {
                revocationUri = httpRequest.RequestUri;
                revocationForm = await httpRequest.Content!.ReadAsStringAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })) { BaseAddress = AppOrigin };
        var tokenClient = new OidcTokenClient(httpClient, clock);
        boundary = new AccountSessionBoundary(
            exchangeConfiguration,
            clock,
            transactionStore: txStore,
            tokenClient: tokenClient);
        request = await boundary.BeginSignInAsync("/settings");

        ctx.Services.AddSingleton(boundary);
        ctx.Services.AddSingleton(tokenClient);
        var nav = ctx.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo(
            $"https://spellbook-ag4.pages.dev/authentication/login-callback?code=c&state={Uri.EscapeDataString(request!.State)}");

        var page = ctx.Render<LoginCallback>();
        Assert.IsNotNull(signOutRevocationWait);
        await signOutRevocationWait;

        TestChecks.IsTrue(waitedForPendingExchange);
        TestChecks.Contains(
            exchangeSucceeds ? "session changed" : "token type",
            page.Find("[role=alert]").TextContent);
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.AreEqual($"{Authority}/oauth/revoke", revocationUri?.AbsoluteUri);
        TestChecks.Contains(
            "token=refresh-token-from-invalidated-exchange",
            revocationForm ?? string.Empty);
        TestChecks.DoesNotContain("refresh-token-from-invalidated-exchange", page.Markup);
        TestChecks.AreEqual(replacementConfiguration, boundary.Configuration);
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

    [TestMethod]
    [DataRow("disable", DisplayName = "Authentication disabled while TakeAsync is gated")]
    [DataRow("replace", DisplayName = "Provider changed while TakeAsync is gated")]
    [DataRow("sign-out", DisplayName = "Sign-out while TakeAsync is gated")]
    public async Task ValidateCallbackRaceRejectsCompletionWhenSessionChanges(string transition)
    {
        var clock = new FixedTimeProvider(BaseTime);
        var exchangeConfiguration = CreateRefreshConfig();
        var transactionStore = new GatedTransactionStore();
        var boundary = new AccountSessionBoundary(
            exchangeConfiguration,
            clock,
            transactionStore: transactionStore);
        var request = await boundary.BeginSignInAsync("/settings");
        Assert.IsNotNull(request);

        var validationTask = boundary.ValidateCallbackAsync(
            new AuthCallbackParameters("stale-code", request.State)).AsTask();
        await transactionStore.TakeStarted.WaitAsync(TimeSpan.FromSeconds(2));

        if (transition == "replace")
        {
            var replacementConfiguration = OidcClientConfiguration.Create(
                "https://replacement-tenant.example.test",
                "replacement_client_id",
                "https://spellbook-ag4.pages.dev/authentication/login-callback",
                "https://spellbook-ag4.pages.dev/settings",
                "openid profile offline_access",
                audience: Audience);
            boundary.ApplyRuntimeConfig(new RuntimeAuthConfig(
                true,
                true,
                replacementConfiguration));
        }
        else if (transition == "disable")
        {
            boundary.ApplyRuntimeConfig(RuntimeAuthConfig.Disabled);
        }
        else
        {
            await boundary.SignOutAsync();
        }

        transactionStore.ReleaseTake();
        var validation = await validationTask;
        TestChecks.IsFalse(validation.Succeeded);
        TestChecks.AreEqual("superseded_request", validation.ErrorCode);
        TestChecks.IsNull(validation.SignInAttemptGeneration);

        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
    }

    private sealed class ThrowingTransactionStore : IPkceAuthRequestStore
    {
        public ValueTask SaveAsync(PkceAuthRequest request, CancellationToken cancellationToken = default) =>
            throw new Microsoft.JSInterop.JSException("sessionStorage denied");
        public ValueTask<PkceAuthRequest?> TakeAsync(CancellationToken cancellationToken = default) =>
            throw new Microsoft.JSInterop.JSException("sessionStorage denied");
        public ValueTask ClearAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask DiscardAsync(
            PkceAuthRequest request,
            CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask RevokeAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class RetryableTransactionStore : IPkceAuthRequestStore
    {
        public int ClearAttempts { get; private set; }
        public int FailAttempts { get; set; } = 1;
        public ValueTask SaveAsync(
            PkceAuthRequest request,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
        public ValueTask<PkceAuthRequest?> TakeAsync(
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<PkceAuthRequest?>(null);
        public ValueTask ClearAsync(
            CancellationToken cancellationToken = default)
        {
            if (++ClearAttempts <= FailAttempts)
                throw new InvalidOperationException(
                    "transaction clear unavailable");
            return ValueTask.CompletedTask;
        }
        public ValueTask DiscardAsync(
            PkceAuthRequest request,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
        public ValueTask RevokeAsync(
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }

    private static async Task<bool> InvokeClearPendingSignOutCleanupAsync(
        AccountSessionBoundary boundary)
    {
        var clear = typeof(AccountSessionBoundary).GetMethod(
            "ClearPendingSignOutCleanupAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.IsNotNull(clear);
        return await (Task<bool>)clear.Invoke(boundary, null)!;
    }

    private static SemaphoreSlim GetRefreshGate(AccountSessionBoundary boundary)
    {
        var field = typeof(AccountSessionBoundary).GetField(
            "refreshGate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.IsNotNull(field);
        return (SemaphoreSlim)field.GetValue(boundary)!;
    }

    private static void SetPrivate(AccountSessionBoundary boundary, string fieldName, object value)
    {
        var field = typeof(AccountSessionBoundary).GetField(
            fieldName,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.IsNotNull(field);
        field.SetValue(boundary, value);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class CrossTabAuthSessionHub
    {
        private readonly List<CrossTabAuthSessionEndpoint> endpoints = [];
        private int publishCount;
        public bool PendingProviderLogoutIntent { get; set; }
        public bool PendingCleanup { get; set; }
        public string SignOutMarker { get; private set; } = "initial-marker";

        public IAccountSessionSignal CreateEndpoint()
        {
            var endpoint = new CrossTabAuthSessionEndpoint(this);
            endpoints.Add(endpoint);
            return endpoint;
        }

        public async Task PublishAsync(CrossTabAuthSessionEndpoint source)
        {
            PendingProviderLogoutIntent = true;
            SignOutMarker = $"cross-tab-marker-{++publishCount}";
            var callbacks = endpoints
                .Where(endpoint => !ReferenceEquals(endpoint, source))
                .Select(endpoint => endpoint.NotifyRemoteSignOutAsync())
                .ToArray();
            await Task.WhenAll(callbacks);
        }
    }

    private sealed class CrossTabAuthSessionEndpoint(CrossTabAuthSessionHub hub)
        : IAccountSessionSignal
    {
        private Func<Task>? callback;
        private string? recoveryMarker;

        public Task SubscribeAsync(
            Func<Task> onRemoteSignOut,
            CancellationToken cancellationToken = default)
        {
            callback = onRemoteSignOut;
            return Task.CompletedTask;
        }

        public async ValueTask<string> PublishSignOutAsync(
            CancellationToken cancellationToken = default)
        {
            await hub.PublishAsync(this);
            return hub.SignOutMarker;
        }

        public ValueTask<bool> HasPendingProviderLogoutAsync(
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(hub.PendingProviderLogoutIntent);

        public ValueTask<bool> ClearPendingProviderLogoutAsync(
            string expectedSignOutGeneration,
            CancellationToken cancellationToken = default)
        {
            if (!string.Equals(
                    hub.SignOutMarker,
                    expectedSignOutGeneration,
                    StringComparison.Ordinal))
            {
                return ValueTask.FromResult(false);
            }
            hub.PendingProviderLogoutIntent = false;
            return ValueTask.FromResult(true);
        }

        public ValueTask<string> GetSignOutMarkerAsync(
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(hub.SignOutMarker);

        public ValueTask<string?> GetProviderLogoutRecoveryMarkerAsync(
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(recoveryMarker);

        public ValueTask<string?> EnsureProviderLogoutRecoveryMarkerAsync(
            CancellationToken cancellationToken = default)
        {
            recoveryMarker ??= $"provider-recovery-{hub.SignOutMarker}";
            return ValueTask.FromResult<string?>(recoveryMarker);
        }

        public ValueTask<bool> ConsumeProviderLogoutRecoveryMarkerAsync(
            string expectedMarker,
            CancellationToken cancellationToken = default)
        {
            if (!string.Equals(
                    recoveryMarker,
                    expectedMarker,
                    StringComparison.Ordinal))
            {
                return ValueTask.FromResult(false);
            }

            recoveryMarker = null;
            return ValueTask.FromResult(true);
        }

        public Task NotifyRemoteSignOutAsync() =>
            callback?.Invoke() ?? Task.CompletedTask;
    }

    private sealed class ControllableAccountSessionSignal : IAccountSessionSignal
    {
        public bool FailSubscribe { get; set; }
        public bool FailPublish { get; set; }
        public bool FailRecoveryReads { get; set; }
        public Exception? SignOutMarkerFailure { get; set; }
        public bool FailEnsureRecoveryMarker { get; set; }
        public bool SuppressRecoveryMarker { get; set; }
        public bool FailConsumeRecoveryMarker { get; set; }
        public bool FailClearProviderLogout { get; set; }
        public bool FailClaimPendingProviderLogout { get; set; }
        public bool FailClearPendingCleanup { get; set; }
        public bool ThrowClearPendingCleanup { get; set; }
        public bool ThrowMarkPendingCleanup { get; set; }
        public TaskCompletionSource? ClearPendingCleanupStarted { get; set; }
        public TaskCompletionSource? ReleaseClearPendingCleanup { get; set; }
        public bool BlockNextPendingCleanupRead { get; set; }
        public TaskCompletionSource? PendingCleanupReadBlocked { get; set; }
        public Task? ReleaseBlockedPendingCleanupRead { get; set; }
        public bool PendingProviderLogoutIntent { get; set; }
        public bool? PendingProviderLogoutAfterClaim { get; set; }
        public int? PendingProviderLogoutDisappearOnRead { get; set; }
        public bool PendingCleanup { get; set; }
        public string? ProviderLogoutRecoveryMarker { get; set; }
        public int RemainingClearFailures { get; set; }
        public string SignOutMarker { get; set; } = "";
        public ProviderLogoutPublicationState? LocalPublication { get; set; }
        public int SubscribeCount { get; private set; }
        public int PublishCount { get; private set; }
        public int ClearPendingProviderLogoutCount { get; private set; }
        public int PendingProviderLogoutReadCount { get; private set; }
        public int ClaimPendingProviderLogoutCount { get; private set; }
        public int MarkPendingCleanupCount { get; private set; }
        public int ClearPendingCleanupCount { get; private set; }

        public Task SubscribeAsync(
            Func<Task> onRemoteSignOut,
            CancellationToken cancellationToken = default)
        {
            SubscribeCount++;
            if (FailSubscribe)
                throw new Microsoft.JSInterop.JSException("sign-out subscription unavailable");
            return Task.CompletedTask;
        }

        public ValueTask<string> PublishSignOutAsync(
            CancellationToken cancellationToken = default)
        {
            PublishCount++;
            if (FailPublish)
                throw new Microsoft.JSInterop.JSException("sign-out marker unavailable");
            PendingProviderLogoutIntent = true;
            SignOutMarker = $"published-marker-{PublishCount}";
            return ValueTask.FromResult(SignOutMarker);
        }

        public ValueTask<bool> HasPendingProviderLogoutAsync(
            CancellationToken cancellationToken = default)
        {
            if (FailRecoveryReads)
                throw new Microsoft.JSInterop.JSException("sessionStorage denied");
            PendingProviderLogoutReadCount++;
            if (PendingProviderLogoutDisappearOnRead ==
                PendingProviderLogoutReadCount)
            {
                PendingProviderLogoutIntent = false;
            }
            return ValueTask.FromResult(PendingProviderLogoutIntent);
        }

        public ValueTask<bool> ClearPendingProviderLogoutAsync(
            string expectedSignOutGeneration,
            CancellationToken cancellationToken = default)
        {
            ClearPendingProviderLogoutCount++;
            if (FailClearProviderLogout)
                return ValueTask.FromResult(false);
            if (RemainingClearFailures > 0)
            {
                RemainingClearFailures--;
                throw new Microsoft.JSInterop.JSException(
                    "provider logout recovery unavailable");
            }
            if (!string.Equals(
                    SignOutMarker,
                    expectedSignOutGeneration,
                    StringComparison.Ordinal))
            {
                return ValueTask.FromResult(false);
            }
            PendingProviderLogoutIntent = false;
            return ValueTask.FromResult(true);
        }

        public ValueTask<string> GetSignOutMarkerAsync(
            CancellationToken cancellationToken = default)
        {
            if (SignOutMarkerFailure is not null)
                throw SignOutMarkerFailure;
            return ValueTask.FromResult(SignOutMarker);
        }

        public ValueTask<ProviderLogoutPublicationState?> GetLocalProviderLogoutPublicationAsync(
            CancellationToken cancellationToken = default)
        {
            if (FailRecoveryReads)
                throw new Microsoft.JSInterop.JSException("sessionStorage denied");
            return ValueTask.FromResult(LocalPublication);
        }

        public ValueTask<bool> ClaimPendingProviderLogoutAsync(
            string expectedSignOutGeneration,
            CancellationToken cancellationToken = default)
        {
            ClaimPendingProviderLogoutCount++;
            if (FailClaimPendingProviderLogout)
                return ValueTask.FromResult(false);
            var claimed =
                PendingProviderLogoutIntent &&
                string.Equals(
                    SignOutMarker,
                    expectedSignOutGeneration,
                    StringComparison.Ordinal);
            if (claimed && PendingProviderLogoutAfterClaim is bool pending)
                PendingProviderLogoutIntent = pending;
            return ValueTask.FromResult(claimed);
        }

        public ValueTask<bool> MarkPendingSignOutCleanupAsync(
            CancellationToken cancellationToken = default)
        {
            MarkPendingCleanupCount++;
            if (ThrowMarkPendingCleanup)
                throw new Microsoft.JSInterop.JSException(
                    "cleanup recovery unavailable");
            PendingCleanup = true;
            return ValueTask.FromResult(true);
        }

        public async ValueTask<bool> HasPendingSignOutCleanupAsync(
            CancellationToken cancellationToken = default)
        {
            if (FailRecoveryReads)
                throw new Microsoft.JSInterop.JSException("sessionStorage denied");
            if (BlockNextPendingCleanupRead &&
                ReleaseBlockedPendingCleanupRead is { } release)
            {
                BlockNextPendingCleanupRead = false;
                PendingCleanupReadBlocked?.TrySetResult();
                await release.WaitAsync(cancellationToken);
            }

            return PendingCleanup;
        }

        public async ValueTask<bool> ClearPendingSignOutCleanupAsync(
            CancellationToken cancellationToken = default)
        {
            ClearPendingCleanupCount++;
            if (ClearPendingCleanupStarted is { } started)
            {
                started.TrySetResult();
                if (ReleaseClearPendingCleanup is { } release)
                    await release.Task.WaitAsync(cancellationToken);
                ClearPendingCleanupStarted = null;
                ReleaseClearPendingCleanup = null;
            }
            if (ThrowClearPendingCleanup)
                throw new Microsoft.JSInterop.JSException(
                    "cleanup marker unavailable");
            if (FailClearPendingCleanup)
                return false;
            PendingCleanup = false;
            return true;
        }

        public ValueTask<string?> GetProviderLogoutRecoveryMarkerAsync(
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(ProviderLogoutRecoveryMarker);

        public ValueTask<string?> EnsureProviderLogoutRecoveryMarkerAsync(
            CancellationToken cancellationToken = default)
        {
            if (FailEnsureRecoveryMarker)
                throw new Microsoft.JSInterop.JSException(
                    "recovery marker unavailable");
            if (SuppressRecoveryMarker)
                return ValueTask.FromResult<string?>(null);
            ProviderLogoutRecoveryMarker ??=
                Convert.ToHexString(
                    Guid.NewGuid().ToByteArray().Concat(
                        Guid.NewGuid().ToByteArray()).ToArray());
            return ValueTask.FromResult<string?>(
                ProviderLogoutRecoveryMarker);
        }

        public ValueTask<bool> ConsumeProviderLogoutRecoveryMarkerAsync(
            string expectedMarker,
            CancellationToken cancellationToken = default)
        {
            if (FailConsumeRecoveryMarker)
                return ValueTask.FromResult(false);
            if (!string.Equals(
                    ProviderLogoutRecoveryMarker,
                    expectedMarker,
                    StringComparison.Ordinal))
            {
                return ValueTask.FromResult(false);
            }

            ProviderLogoutRecoveryMarker = null;
            return ValueTask.FromResult(true);
        }
    }

    private sealed class BlockingPublishSessionSignal(
        TaskCompletionSource publishStarted,
        TaskCompletionSource releasePublish) : IAccountSessionSignal
    {
        private string? recoveryMarker;

        public Task SubscribeAsync(
            Func<Task> onRemoteSignOut,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public async ValueTask<string> PublishSignOutAsync(
            CancellationToken cancellationToken = default)
        {
            publishStarted.TrySetResult();
            await releasePublish.Task;
            return "published-marker";
        }

        public ValueTask<string?> EnsureProviderLogoutRecoveryMarkerAsync(
            CancellationToken cancellationToken = default)
        {
            recoveryMarker ??= "blocking-publish-recovery-marker";
            return ValueTask.FromResult<string?>(recoveryMarker);
        }
    }

    private sealed class BlockingMarkerSessionSignal : IAccountSessionSignal
    {
        private int markerReadCount;
        private readonly TaskCompletionSource markerReadStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseMarkerRead =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task MarkerReadStarted => markerReadStarted.Task;

        public Task SubscribeAsync(
            Func<Task> onRemoteSignOut,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public ValueTask<string> PublishSignOutAsync(
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult("published-marker");

        public async ValueTask<string> GetSignOutMarkerAsync(
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref markerReadCount) > 1)
                return "published-marker";
            markerReadStarted.TrySetResult();
            await releaseMarkerRead.Task.WaitAsync(cancellationToken);
            return "marker";
        }

        public ValueTask<string?> EnsureProviderLogoutRecoveryMarkerAsync(
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<string?>(
                "blocking-marker-provider-logout-recovery");

        public void ReleaseMarkerRead() => releaseMarkerRead.TrySetResult();
    }

    private sealed class GatedSaveTransactionStore : IPkceAuthRequestStore
    {
        private readonly TaskCompletionSource firstSaveStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseFirstSave =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int saveCount;
        private PkceAuthRequest? stored;

        public Task FirstSaveStarted => firstSaveStarted.Task;

        public async ValueTask SaveAsync(
            PkceAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            stored = request;
            if (Interlocked.Increment(ref saveCount) == 1)
            {
                firstSaveStarted.TrySetResult();
                await releaseFirstSave.Task.WaitAsync(cancellationToken);
            }
        }

        public ValueTask<PkceAuthRequest?> TakeAsync(
            CancellationToken cancellationToken = default)
        {
            var result = stored;
            stored = null;
            return ValueTask.FromResult(result);
        }

        public ValueTask ClearAsync(
            CancellationToken cancellationToken = default)
        {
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

        public ValueTask RevokeAsync(
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public void ReleaseFirstSave() => releaseFirstSave.TrySetResult();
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
            stored = null;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class GatedTransactionStore : IPkceAuthRequestStore
    {
        private readonly TaskCompletionSource takeStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseTake =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private PkceAuthRequest? stored;

        public Task TakeStarted => takeStarted.Task;

        public ValueTask SaveAsync(
            PkceAuthRequest request,
            CancellationToken cancellationToken = default)
        {
            stored = request;
            return ValueTask.CompletedTask;
        }

        public async ValueTask<PkceAuthRequest?> TakeAsync(
            CancellationToken cancellationToken = default)
        {
            takeStarted.TrySetResult();
            await releaseTake.Task.WaitAsync(cancellationToken);
            var result = stored;
            stored = null;
            return result;
        }

        public ValueTask ClearAsync(CancellationToken cancellationToken = default)
        {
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
            stored = null;
            return ValueTask.CompletedTask;
        }

        public void ReleaseTake() => releaseTake.TrySetResult();
    }

    private sealed class FixedTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => initialUtc;
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset currentUtc = initialUtc;
        private readonly List<FakeTimer> timers = [];

        public override DateTimeOffset GetUtcNow() => currentUtc;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state, dueTime, period);
            timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            currentUtc += delta;
            foreach (var timer in timers.ToArray())
                timer.FireIfDue(currentUtc);
        }

        public void AdvanceWithoutFiringTimers(TimeSpan delta) => currentUtc += delta;

        private sealed class FakeTimer(
            FakeTimeProvider provider,
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period) : ITimer
        {
            private DateTimeOffset? dueAt = dueTime == Timeout.InfiniteTimeSpan
                ? null
                : provider.GetUtcNow() + dueTime;
            private TimeSpan repeatPeriod = period;
            private bool disposed;

            public bool Change(TimeSpan newDueTime, TimeSpan newPeriod)
            {
                if (disposed)
                    return false;
                dueAt = newDueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : provider.GetUtcNow() + newDueTime;
                repeatPeriod = newPeriod;
                return true;
            }

            public void FireIfDue(DateTimeOffset now)
            {
                if (disposed || dueAt is not { } target || target > now)
                    return;

                dueAt = repeatPeriod == Timeout.InfiniteTimeSpan || repeatPeriod <= TimeSpan.Zero
                    ? null
                    : now + repeatPeriod;
                callback(state);
            }

            public void Dispose()
            {
                disposed = true;
                dueAt = null;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
