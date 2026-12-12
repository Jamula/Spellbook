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
    public async Task RevokeRefreshTokenAsync_PostsPublicClientFormAndTreatsFailuresAsBestEffort()
    {
        const string refreshToken = "refresh-token-to-revoke";
        var configuration = CreateRefreshConfiguration();
        string? capturedForm = null;
        Uri? capturedUri = null;
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                capturedUri = request.RequestUri;
                capturedForm = await request.Content!.ReadAsStringAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK);
            })),
            new FixedTimeProvider(Now));

        TestChecks.IsTrue(await client.RevokeRefreshTokenAsync(configuration, refreshToken));
        TestChecks.AreEqual($"{Authority}/oauth/revoke", capturedUri!.AbsoluteUri);
        TestChecks.Contains($"client_id={ClientId}", capturedForm!);
        TestChecks.Contains($"token={refreshToken}", capturedForm!);
        TestChecks.Contains("token_type_hint=refresh_token", capturedForm!);
        TestChecks.DoesNotContain("client_secret", capturedForm!);
        TestChecks.AreEqual("", capturedUri!.Query);
        TestChecks.AreEqual("", capturedUri.Fragment);
        TestChecks.IsFalse(await client.RevokeRefreshTokenAsync(configuration, "  "));

        using var rejectedResponse = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        var rejectedClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(rejectedResponse))),
            new FixedTimeProvider(Now));
        TestChecks.IsFalse(await rejectedClient.RevokeRefreshTokenAsync(configuration, refreshToken));

        var offlineClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
                Task.FromException<HttpResponseMessage>(new HttpRequestException("offline")))),
            new FixedTimeProvider(Now));
        TestChecks.IsFalse(await offlineClient.RevokeRefreshTokenAsync(configuration, refreshToken));
    }

    [TestMethod]
    public async Task SignOutAsync_RevokesCapturedAndRotatedTokensWithoutBlockingOrResurrectingSession()
    {
        var configuration = CreateRefreshConfiguration();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRevocationFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRevocationFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capturedRevocations = new List<string>();
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                if (request.RequestUri!.AbsoluteUri == $"{Authority}/oauth/token")
                {
                    refreshStarted.TrySetResult();
                    return await releaseRefresh.Task;
                }

                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                lock (capturedRevocations)
                {
                    capturedRevocations.Add(form);
                    (capturedRevocations.Count == 1
                        ? firstRevocationFinished
                        : secondRevocationFinished).TrySetResult();
                }

                return new HttpResponseMessage(HttpStatusCode.OK);
            })),
            new FixedTimeProvider(Now));
        var cleared = 0;
        var boundary = new AccountSessionBoundary(
            configuration,
            new FixedTimeProvider(Now),
            () => cleared++,
            tokenClient: client);
        boundary.CompleteSignIn(
            identity,
            Now.AddMinutes(10),
            accessToken: "access-token-1",
            refreshToken: "refresh-token-1");

        var pendingRefresh = boundary.RefreshSessionAsync();
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var returnPath = await boundary.SignOutAsync("/settings").AsTask()
            .WaitAsync(TimeSpan.FromSeconds(2));

        TestChecks.AreEqual("/settings", returnPath);
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
        TestChecks.AreEqual(1, cleared);

        releaseRefresh.TrySetResult(CreateResponse(JsonSerializer.Serialize(new
        {
            access_token = BuildJwt(new
            {
                iss = Issuer,
                sub = identity.Subject,
                aud = Audience,
                exp = Now.AddMinutes(10).ToUnixTimeSeconds()
            }),
            refresh_token = "refresh-token-2",
            token_type = "Bearer",
            expires_in = 300
        })));

        TestChecks.IsFalse(await pendingRefresh);
        await firstRevocationFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await secondRevocationFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));

        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
        TestChecks.IsTrue(capturedRevocations.Any(form => form.Contains(
            "token=refresh-token-1",
            StringComparison.Ordinal)));
        TestChecks.IsTrue(capturedRevocations.Any(form => form.Contains(
            "token=refresh-token-2",
            StringComparison.Ordinal)));
        TestChecks.AreEqual(1, cleared);
    }

    [TestMethod]
    public async Task SignOutAsync_DoesNotWaitForRevocationRequest()
    {
        var configuration = CreateRefreshConfiguration();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var revocationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRevocation = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler(async (_, _) =>
            {
                revocationStarted.TrySetResult();
                return await releaseRevocation.Task;
            })),
            new FixedTimeProvider(Now));
        var boundary = new AccountSessionBoundary(
            configuration,
            new FixedTimeProvider(Now),
            tokenClient: client);
        boundary.CompleteSignIn(
            identity,
            Now.AddMinutes(10),
            accessToken: "access-token",
            refreshToken: "refresh-token");

        await boundary.SignOutAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await revocationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
        var revocationDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var revocationResponse = new DisposalSignalingResponse(
            HttpStatusCode.ServiceUnavailable,
            revocationDisposed);
        releaseRevocation.TrySetResult(revocationResponse);
        await revocationDisposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [TestMethod]
    public async Task RefreshTokenAsync_ProviderEchoesSubmittedRefreshToken_ReturnsFailure()
    {
        const string refreshToken = "refresh-token-to-rotate";
        var configuration = CreateRefreshConfiguration();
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

    private static OidcClientConfiguration CreateRefreshConfiguration() =>
        OidcClientConfiguration.Create(
            Authority,
            ClientId,
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile offline_access",
            audience: Audience);

    [TestMethod]
    public async Task RefreshTokenAsync_TransportFailureOrCallerCancellation_ReturnsExpectedOutcome()
    {
        var configuration = CreateConfiguration();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var networkClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
                Task.FromException<HttpResponseMessage>(new HttpRequestException("offline")))),
            new FixedTimeProvider(Now));
        var timeoutClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
                Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout")))),
            new FixedTimeProvider(Now));

        TestChecks.AreEqual(
            "network_error",
            (await networkClient.RefreshTokenAsync(configuration, "refresh-token", identity)).ErrorCode);
        TestChecks.AreEqual(
            "network_error",
            (await timeoutClient.RefreshTokenAsync(configuration, "refresh-token", identity)).ErrorCode);

        using var cancellation = new CancellationTokenSource();
        var cancellingClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, token) =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<HttpResponseMessage>(token);
            })),
            new FixedTimeProvider(Now));

        var cancellationException = await TestChecks.ThrowsAsync<OperationCanceledException>(() =>
            cancellingClient.RefreshTokenAsync(
                configuration,
                "refresh-token",
                identity,
                cancellation.Token));
        TestChecks.AreEqual(cancellation.Token, cancellationException.CancellationToken);
    }

    [TestMethod]
    public async Task RefreshTokenAsync_OversizedResponse_ReturnsInvalidResponse()
    {
        var configuration = CreateConfiguration();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var knownLengthClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(
                CreateResponse(new string('a', OidcTokenClient.MaxTokenResponseBytes + 1))))),
            new FixedTimeProvider(Now));
        using var unknownLengthResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new UnboundedLengthStream(
                new byte[OidcTokenClient.MaxTokenResponseBytes + 16]))
        };
        var unknownLengthClient = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(
                unknownLengthResponse))),
            new FixedTimeProvider(Now));

        var knownLengthResult =
            await knownLengthClient.RefreshTokenAsync(configuration, "refresh-token", identity);
        var unknownLengthResult =
            await unknownLengthClient.RefreshTokenAsync(configuration, "refresh-token", identity);

        TestChecks.IsFalse(knownLengthResult.Succeeded);
        TestChecks.AreEqual("invalid_response", knownLengthResult.ErrorCode);
        TestChecks.IsFalse(unknownLengthResult.Succeeded);
        TestChecks.AreEqual("invalid_response", unknownLengthResult.ErrorCode);
    }

    [TestMethod]
    public async Task TokenGrants_InvalidConfigurationOrRefreshToken_FailBeforeRequest()
    {
        var requestCount = 0;
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
            {
                requestCount++;
                return Task.FromResult(CreateResponse("{}"));
            })),
            new FixedTimeProvider(Now));
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var noAudienceConfiguration = CreateConfiguration(audience: null);

        var exchangeResult = await client.ExchangeCodeAsync(
            noAudienceConfiguration,
            new AuthCallbackResult(true, "code", "/", null, "", "verifier", "nonce"));
        var refreshResult = await client.RefreshTokenAsync(
            noAudienceConfiguration,
            "refresh-token",
            identity);

        TestChecks.AreEqual("invalid_configuration", exchangeResult.ErrorCode);
        TestChecks.AreEqual("invalid_configuration", refreshResult.ErrorCode);

        foreach (var blankRefreshToken in new[] { "", " ", "\t" })
        {
            var blankResult = await client.RefreshTokenAsync(
                CreateConfiguration(),
                blankRefreshToken,
                identity);

            TestChecks.IsFalse(blankResult.Succeeded);
            TestChecks.AreEqual("invalid_refresh_token", blankResult.ErrorCode);
        }

        TestChecks.AreEqual(0, requestCount);
    }

    [TestMethod]
    public void Parsers_NullAudience_RejectTokens()
    {
        const string nonce = "expected-nonce";
        var configuration = CreateConfiguration(audience: null);
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");

        var exchangeResult = OidcTokenClient.ParseAndValidateTokenResponse(
            CreateAuthorizationCodeResponseJson(nonce, identity.Subject),
            configuration,
            nonce,
            Now);
        var refreshResult = OidcTokenClient.ParseAndValidateRefreshTokenResponse(
            CreateRefreshResponseJson(identity.Subject),
            configuration,
            identity,
            Now,
            "submitted-refresh-token");

        TestChecks.IsFalse(exchangeResult.Succeeded);
        TestChecks.AreEqual("invalid_audience", exchangeResult.ErrorCode);
        TestChecks.IsFalse(refreshResult.Succeeded);
        TestChecks.AreEqual("invalid_audience", refreshResult.ErrorCode);
    }

    [TestMethod]
    public void ParseAndValidateRefreshTokenResponse_MalformedPayload_ReturnsFailure()
    {
        var configuration = CreateConfiguration();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var invalidResponses = new (string Json, string ErrorCode)[]
        {
            ("", "invalid_response"),
            ("[]", "invalid_response"),
            ("{bad", "invalid_response"),
            ("{}", "missing_tokens"),
            ("""{"access_token":"token","refresh_token":" "}""", "missing_tokens"),
            ("""{"access_token":"not-a-jwt","refresh_token":"rotated","token_type":"Bearer"}""", "malformed_token")
        };

        foreach (var (json, errorCode) in invalidResponses)
        {
            var result = OidcTokenClient.ParseAndValidateRefreshTokenResponse(
                json,
                configuration,
                identity,
                Now,
                "submitted-refresh-token");

            TestChecks.IsFalse(result.Succeeded);
            TestChecks.AreEqual(errorCode, result.ErrorCode);
        }
    }

    private static OidcClientConfiguration CreateConfiguration(string? audience = Audience) =>
        OidcClientConfiguration.Create(
            Authority,
            ClientId,
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile offline_access",
            audience: audience);

    private static string CreateAuthorizationCodeResponseJson(string nonce, string subject) =>
        JsonSerializer.Serialize(new
        {
            access_token = BuildJwt(new
            {
                iss = Issuer,
                sub = subject,
                aud = Audience,
                exp = Now.AddMinutes(10).ToUnixTimeSeconds()
            }),
            id_token = BuildJwt(new
            {
                iss = Issuer,
                sub = subject,
                aud = ClientId,
                nonce,
                exp = Now.AddMinutes(10).ToUnixTimeSeconds()
            }),
            refresh_token = "initial-refresh-token",
            token_type = "Bearer",
            expires_in = 300
        });

    private static string CreateRefreshResponseJson(string subject) =>
        JsonSerializer.Serialize(new
        {
            access_token = BuildJwt(new
            {
                iss = Issuer,
                sub = subject,
                aud = Audience,
                exp = Now.AddMinutes(10).ToUnixTimeSeconds()
            }),
            refresh_token = "rotated-refresh-token",
            token_type = "Bearer",
            expires_in = 300
        });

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

    private sealed class UnboundedLengthStream(byte[] data) : Stream
    {
        private int position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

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

    private sealed class DisposalSignalingResponse(
        HttpStatusCode statusCode,
        TaskCompletionSource disposed) : HttpResponseMessage(statusCode)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
                disposed.TrySetResult();
        }
    }
}
