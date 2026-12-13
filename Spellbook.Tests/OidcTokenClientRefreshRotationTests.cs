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
    [DataRow(true)]
    [DataRow(false)]
    public async Task SignOutAsync_RevokesCapturedAndRotatedTokensWithoutBlockingOrResurrectingSession(
        bool responseIsValid)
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

        releaseRefresh.TrySetResult(CreateResponse(
            CreateRefreshResponseJson(
                identity.Subject,
                tokenType: responseIsValid ? "Bearer" : null,
                refreshToken: "refresh-token-2")));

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
        var releaseFailedRevocations = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var revocationAttempts = 0;
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler(async (_, _) =>
            {
                revocationStarted.TrySetResult();
                if (Interlocked.Increment(ref revocationAttempts) <= 2)
                {
                    await releaseFailedRevocations.Task;
                    return CreateEmptyResponse(HttpStatusCode.ServiceUnavailable);
                }
                return CreateEmptyResponse(HttpStatusCode.OK);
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
            refreshToken: "refresh-token-old");
        boundary.CompleteSignIn(
            identity,
            Now.AddMinutes(20),
            accessToken: "access-token-current",
            refreshToken: "refresh-token-current");

        await boundary.SignOutAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await revocationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
        releaseFailedRevocations.TrySetResult();
        TestChecks.AreEqual(
            SignOutCleanupResult.Failed,
            await boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2)));
        TestChecks.AreEqual(
            SignOutCleanupResult.Completed,
            await boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2)));
        TestChecks.AreEqual(4, revocationAttempts);
    }

    [TestMethod]
    public async Task SupersededExchangeDoesNotRevokeWhenReplacementSessionExists()
    {
        var configuration = CreateRefreshConfiguration();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var revocationForms = new List<string>();
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                lock (revocationForms)
                    revocationForms.Add(form);
                return CreateEmptyResponse(HttpStatusCode.OK);
            })),
            new FixedTimeProvider(Now));
        var boundary = new AccountSessionBoundary(
            configuration,
            new FixedTimeProvider(Now),
            tokenClient: client);
        var staleAttempt = CreateValidatedAttempt(boundary);
        CreateValidatedAttempt(boundary);
        boundary.CompleteSignIn(
            identity,
            Now.AddMinutes(10),
            accessToken: "replacement-access-token",
            refreshToken: "replacement-refresh-token",
            exchangeConfiguration: configuration);

        TestChecks.Throws<InvalidOperationException>(() =>
            boundary.CompleteSignIn(
                identity,
                Now.AddMinutes(10),
                staleAttempt,
                "stale-access-token",
                "stale-refresh-token",
                configuration));
        await boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2));

        TestChecks.AreEqual(AccountSessionStatus.Authenticated, boundary.GetSession().Status);
        TestChecks.AreEqual("replacement-access-token", boundary.GetAccessToken());
        TestChecks.AreEqual(0, revocationForms.Count);

        await boundary.SignOutAsync();
        await boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2));
        TestChecks.AreEqual(2, revocationForms.Count);
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=stale-refresh-token", StringComparison.Ordinal)));
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=replacement-refresh-token", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task SupersededExchangeWaitsForReplacementExchangeBeforeRevoking()
    {
        var configuration = CreateRefreshConfiguration();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var revocationForms = new List<string>();
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                lock (revocationForms)
                    revocationForms.Add(form);
                return CreateEmptyResponse(HttpStatusCode.OK);
            })),
            new FixedTimeProvider(Now));
        var boundary = new AccountSessionBoundary(
            configuration,
            new FixedTimeProvider(Now),
            tokenClient: client);
        var staleAttempt = CreateValidatedAttempt(boundary);
        var replacementTracker = boundary.TrackPendingCodeExchange();
        CreateValidatedAttempt(boundary);

        TestChecks.Throws<InvalidOperationException>(() =>
            boundary.CompleteSignIn(
                identity,
                Now.AddMinutes(10),
                staleAttempt,
                "stale-access-token",
                "stale-refresh-token",
                configuration));
        boundary.CompleteSignIn(
            identity,
            Now.AddMinutes(10),
            accessToken: "replacement-access-token",
            refreshToken: "replacement-refresh-token",
            exchangeConfiguration: configuration);
        replacementTracker.Dispose();
        await boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2));

        TestChecks.AreEqual(AccountSessionStatus.Authenticated, boundary.GetSession().Status);
        TestChecks.AreEqual("replacement-access-token", boundary.GetAccessToken());
        TestChecks.AreEqual(0, revocationForms.Count);

        await boundary.SignOutAsync();
        await boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2));
        TestChecks.AreEqual(2, revocationForms.Count);
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=stale-refresh-token", StringComparison.Ordinal)));
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=replacement-refresh-token", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task SameAccountReauthenticationRetainsPriorGrantUntilSignOut()
    {
        var configuration = CreateRefreshConfiguration();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var revocationForms = new List<string>();
        string? revocationForm = null;
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                revocationForm = await request.Content!.ReadAsStringAsync(cancellationToken);
                lock (revocationForms)
                    revocationForms.Add(revocationForm);
                return CreateEmptyResponse(HttpStatusCode.OK);
            })),
            new FixedTimeProvider(Now));
        var boundary = new AccountSessionBoundary(
            configuration,
            new FixedTimeProvider(Now),
            tokenClient: client);
        boundary.CompleteSignIn(
            identity,
            Now.AddMinutes(10),
            accessToken: "access-token-old",
            refreshToken: "refresh-token-old");
        boundary.CompleteSignIn(
            identity,
            Now.AddMinutes(20),
            accessToken: "access-token-new",
            refreshToken: "refresh-token-new");

        await boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2));
        TestChecks.AreEqual(0, revocationForms.Count);

        await boundary.SignOutAsync();
        await boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2));
        TestChecks.AreEqual(2, revocationForms.Count);
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=refresh-token-old", StringComparison.Ordinal)));
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=refresh-token-new", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow("expired")]
    [DataRow("cleanup-failure")]
    public async Task CompletionRejectionRevokesIssuedRefreshGrant(string rejection)
    {
        var configuration = CreateRefreshConfiguration();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var revocationStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        string? revocationForm = null;
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                revocationForm = await request.Content!.ReadAsStringAsync(cancellationToken);
                revocationStarted.TrySetResult();
                return CreateEmptyResponse(HttpStatusCode.OK);
            })),
            new FixedTimeProvider(Now));
        var failCleanup = false;
        var boundary = new AccountSessionBoundary(
            configuration,
            new FixedTimeProvider(Now),
            () =>
            {
                if (failCleanup)
                    throw new InvalidOperationException("private cleanup unavailable");
            },
            tokenClient: client);

        if (rejection == "cleanup-failure")
        {
            failCleanup = true;
            await boundary.SignOutAsync();
        }

        var expiry = rejection == "expired" ? Now.AddMinutes(-1) : Now.AddMinutes(10);
        TestChecks.Throws<InvalidOperationException>(() =>
            boundary.CompleteSignIn(
                identity,
                expiry,
                refreshToken: "issued-refresh-token",
                exchangeConfiguration: configuration));

        await revocationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        TestChecks.Contains("token=issued-refresh-token", revocationForm!);
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RuntimeConfigChangeRevokesIdleRefreshGrant(bool replaceProvider)
    {
        var configuration = CreateRefreshConfiguration();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var revocationForms = new List<string>();
        var revocationsFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                lock (revocationForms)
                {
                    revocationForms.Add(form);
                    if (revocationForms.Count == 2)
                        revocationsFinished.TrySetResult();
                }
                return CreateEmptyResponse(HttpStatusCode.OK);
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
            refreshToken: "refresh-token-old");
        boundary.CompleteSignIn(
            identity,
            Now.AddMinutes(20),
            accessToken: "access-token-current",
            refreshToken: "refresh-token-current");

        if (replaceProvider)
        {
            boundary.ApplyRuntimeConfig(new RuntimeAuthConfig(
                true,
                true,
                OidcClientConfiguration.Create(
                    "https://replacement-tenant.example.test",
                    ClientId,
                    "https://spellbook-ag4.pages.dev/authentication/login-callback",
                    "https://spellbook-ag4.pages.dev/settings",
                    "openid profile offline_access",
                    audience: Audience)));
        }
        else
        {
            boundary.ApplyRuntimeConfig(RuntimeAuthConfig.Disabled);
        }

        await revocationsFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await boundary.WaitForSignOutRevocationAsync(TimeSpan.FromSeconds(2));
        TestChecks.AreEqual(2, revocationForms.Count);
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=refresh-token-old", StringComparison.Ordinal)));
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=refresh-token-current", StringComparison.Ordinal)));
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AccountSwitchRevokesPriorGrantWhenCleanupSucceedsOrFails(bool cleanupFails)
    {
        var configuration = CreateRefreshConfiguration();
        var alice = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var bob = AccountIdentity.Create(Issuer, "auth0|bob", "Bob");
        var revocationForms = new List<string>();
        var revocationsFinished = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                lock (revocationForms)
                {
                    revocationForms.Add(form);
                    if (revocationForms.Count == 2)
                        revocationsFinished.TrySetResult();
                }
                return CreateEmptyResponse(HttpStatusCode.OK);
            })),
            new FixedTimeProvider(Now));
        var boundary = new AccountSessionBoundary(
            configuration,
            new FixedTimeProvider(Now),
            () =>
            {
                if (cleanupFails)
                    throw new InvalidOperationException("private cleanup unavailable");
            },
            tokenClient: client);
        boundary.CompleteSignIn(
            alice,
            Now.AddMinutes(10),
            accessToken: "access-token-alice",
            refreshToken: "refresh-token-alice-old");
        boundary.CompleteSignIn(
            alice,
            Now.AddMinutes(20),
            accessToken: "access-token-alice-current",
            refreshToken: "refresh-token-alice-current");

        if (cleanupFails)
        {
            TestChecks.Throws<InvalidOperationException>(() =>
                boundary.CompleteSignIn(
                    bob,
                    Now.AddMinutes(20),
                    accessToken: "access-token-bob",
                    refreshToken: "refresh-token-bob"));
        }
        else
        {
            boundary.CompleteSignIn(
                bob,
                Now.AddMinutes(20),
                accessToken: "access-token-bob",
                refreshToken: "refresh-token-bob");
        }

        await revocationsFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        TestChecks.AreEqual(2, revocationForms.Count);
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=refresh-token-alice-old", StringComparison.Ordinal)));
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=refresh-token-alice-current", StringComparison.Ordinal)));
        TestChecks.AreEqual(
            cleanupFails ? AccountSessionStatus.Guest : AccountSessionStatus.Authenticated,
            boundary.GetSession().Status);
    }

    [TestMethod]
    [DataRow("refresh-failure")]
    [DataRow("suspension")]
    public async Task SessionExpiryRevokesStillValidRefreshGrant(string trigger)
    {
        var configuration = CreateRefreshConfiguration();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var revocationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? revocationForm = null;
        var clock = new MutableTimeProvider(Now);
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler(async (request, cancellationToken) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith(
                    "/oauth/revoke",
                    StringComparison.Ordinal))
                {
                    revocationForm = await request.Content!.ReadAsStringAsync(cancellationToken);
                    revocationStarted.TrySetResult();
                    return CreateEmptyResponse(HttpStatusCode.OK);
                }

                throw new HttpRequestException("refresh endpoint unavailable");
            })),
            clock);
        var boundary = new AccountSessionBoundary(
            configuration,
            clock,
            tokenClient: client);
        boundary.CompleteSignIn(
            identity,
            Now.AddMinutes(10),
            accessToken: "access-token",
            refreshToken: "refresh-token");

        if (trigger == "refresh-failure")
        {
            TestChecks.IsFalse(await boundary.RefreshSessionAsync());
        }
        else
        {
            clock.Advance(TimeSpan.FromMinutes(11));
            TestChecks.AreEqual(AccountSessionStatus.Expired, boundary.GetSession().Status);
        }

        await revocationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        TestChecks.Contains("token=refresh-token", revocationForm!);
        TestChecks.AreEqual(AccountSessionStatus.Expired, boundary.GetSession().Status);
        TestChecks.IsNull(boundary.GetAccessToken());
    }

    [TestMethod]
    public async Task RefreshDeadlineCrossingRevokesSubmittedAndRotatedGrants()
    {
        var configuration = CreateRefreshConfiguration();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var clock = new MutableTimeProvider(Now);
        var revocationForms = new List<string>();
        var allRevoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new OidcTokenClient(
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
                            allRevoked.TrySetResult();
                    }
                    return CreateEmptyResponse(HttpStatusCode.OK);
                }

                clock.AdvanceAfterReads(2, TimeSpan.FromMinutes(11));
                return CreateResponse(CreateRefreshResponseJson(
                    identity.Subject,
                    refreshToken: "rotated-refresh-token"));
            })),
            clock);
        var boundary = new AccountSessionBoundary(
            configuration,
            clock,
            tokenClient: client);
        boundary.CompleteSignIn(
            identity,
            Now.AddMinutes(10),
            accessToken: "access-token",
            refreshToken: "submitted-refresh-token");

        TestChecks.IsFalse(await boundary.RefreshSessionAsync());
        await allRevoked.Task.WaitAsync(TimeSpan.FromSeconds(2));

        TestChecks.AreEqual(AccountSessionStatus.Expired, boundary.GetSession().Status);
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=submitted-refresh-token", StringComparison.Ordinal)));
        TestChecks.IsTrue(revocationForms.Any(form =>
            form.Contains("token=rotated-refresh-token", StringComparison.Ordinal)));
        TestChecks.IsNull(boundary.GetAccessToken());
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

    [TestMethod]
    public async Task TokenClients_RetainRejectedIssuedRefreshTokensWithoutAccessTokens()
    {
        var configuration = CreateRefreshConfiguration();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");
        var responses = new Queue<string>(
        [
            CreateAuthorizationCodeResponseJson(
                "expected-nonce",
                identity.Subject,
                tokenType: null),
            CreateRefreshResponseJson(identity.Subject, tokenType: null)
        ]);
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) =>
                Task.FromResult(CreateResponse(responses.Dequeue())))),
            new FixedTimeProvider(Now));

        var exchanged = await client.ExchangeCodeAsync(
            configuration,
            new AuthCallbackResult(
                true,
                "code",
                "/",
                null,
                "",
                "verifier",
                "expected-nonce"));
        var refreshed = await client.RefreshTokenAsync(
            configuration,
            "submitted-refresh-token",
            identity);

        foreach (var (result, expectedRefreshToken) in new[]
                 {
                     (exchanged, "initial-refresh-token"),
                     (refreshed, "rotated-refresh-token")
                 })
        {
            TestChecks.IsFalse(result.Succeeded);
            TestChecks.AreEqual("invalid_token_type", result.ErrorCode);
            TestChecks.IsNull(result.AccessToken);
            TestChecks.AreEqual(expectedRefreshToken, result.RefreshToken);
            TestChecks.DoesNotContain(expectedRefreshToken, result.ToString());
        }
    }

    private static OidcClientConfiguration CreateRefreshConfiguration() =>
        OidcClientConfiguration.Create(
            Authority,
            ClientId,
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile offline_access",
            audience: Audience);

    private static long CreateValidatedAttempt(AccountSessionBoundary boundary)
    {
        var request = boundary.BeginSignInAsync().AsTask().GetAwaiter().GetResult();
        var callback = boundary.ValidateCallbackAsync(
            new AuthCallbackParameters("code", request!.State)).AsTask().GetAwaiter().GetResult();
        return callback.SignInAttemptGeneration ??
            throw new AssertFailedException("A successful callback must include a sign-in attempt generation.");
    }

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
    public async Task RefreshTokenAsync_StalledBodyUsesConfiguredTimeout()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StalledBodyStream())
        };
        var client = new OidcTokenClient(
            new HttpClient(new StubHandler((_, _) => Task.FromResult(response)))
            {
                Timeout = TimeSpan.FromMilliseconds(50)
            },
            new FixedTimeProvider(Now));
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");

        var result = await client.RefreshTokenAsync(
            CreateConfiguration(),
            "refresh-token",
            identity);

        TestChecks.IsFalse(result.Succeeded);
        TestChecks.AreEqual("network_error", result.ErrorCode);
        TestChecks.IsNull(result.AccessToken);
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

    [TestMethod]
    public void TokenParsers_RetainOnlyNewIssuedRefreshTokensOnFailure()
    {
        var configuration = CreateRefreshConfiguration();
        var identity = AccountIdentity.Create(Issuer, "auth0|alice", "Alice");

        var exchangeResult = OidcTokenClient.ParseAndValidateTokenResponse(
            CreateAuthorizationCodeResponseJson(
                "expected-nonce",
                identity.Subject,
                tokenType: null),
            configuration,
            "expected-nonce",
            Now);
        var refreshResult = OidcTokenClient.ParseAndValidateRefreshTokenResponse(
            CreateRefreshResponseJson(identity.Subject, tokenType: null),
            configuration,
            identity,
            Now,
            "submitted-refresh-token");
        var partialResult = OidcTokenClient.ParseAndValidateTokenResponse(
            """{"refresh_token":"orphaned-refresh-token"}""",
            configuration,
            "expected-nonce",
            Now);
        var unchangedResult = OidcTokenClient.ParseAndValidateRefreshTokenResponse(
            CreateRefreshResponseJson(
                identity.Subject,
                refreshToken: "submitted-refresh-token"),
            configuration,
            identity,
            Now,
            "submitted-refresh-token");
        var invalidNonceResult = OidcTokenClient.ParseAndValidateTokenResponse(
            CreateAuthorizationCodeResponseJson(
                "actual-nonce",
                identity.Subject),
            configuration,
            "expected-nonce",
            Now);
        var invalidExpiryResult = OidcTokenClient.ParseAndValidateTokenResponse(
            CreateAuthorizationCodeResponseJson(
                "expected-nonce",
                identity.Subject,
                expiresIn: 0),
            configuration,
            "expected-nonce",
            Now);

        TestChecks.AreEqual("invalid_token_type", exchangeResult.ErrorCode);
        TestChecks.AreEqual("initial-refresh-token", exchangeResult.RefreshToken);
        TestChecks.AreEqual(identity.AccountKey, exchangeResult.RevocationAccountKey);
        TestChecks.AreEqual("invalid_token_type", refreshResult.ErrorCode);
        TestChecks.AreEqual("rotated-refresh-token", refreshResult.RefreshToken);
        TestChecks.AreEqual(identity.AccountKey, refreshResult.RevocationAccountKey);
        TestChecks.AreEqual("missing_tokens", partialResult.ErrorCode);
        TestChecks.AreEqual("orphaned-refresh-token", partialResult.RefreshToken);
        TestChecks.AreEqual("invalid_response", unchangedResult.ErrorCode);
        TestChecks.IsNull(unchangedResult.AccessToken);
        TestChecks.IsNull(unchangedResult.RefreshToken);
        TestChecks.AreEqual("invalid_nonce", invalidNonceResult.ErrorCode);
        TestChecks.AreEqual("initial-refresh-token", invalidNonceResult.RefreshToken);
        TestChecks.AreEqual(identity.AccountKey, invalidNonceResult.RevocationAccountKey);
        TestChecks.AreEqual("invalid_expiry", invalidExpiryResult.ErrorCode);
        TestChecks.AreEqual("initial-refresh-token", invalidExpiryResult.RefreshToken);
        TestChecks.AreEqual(identity.AccountKey, invalidExpiryResult.RevocationAccountKey);
        TestChecks.IsNull(exchangeResult.AccessToken);
        TestChecks.IsNull(refreshResult.AccessToken);
        TestChecks.DoesNotContain(exchangeResult.RefreshToken!, exchangeResult.ToString());
        TestChecks.DoesNotContain(refreshResult.RefreshToken!, refreshResult.ToString());
    }

    private static OidcClientConfiguration CreateConfiguration(string? audience = Audience) =>
        OidcClientConfiguration.Create(
            Authority,
            ClientId,
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile offline_access",
            audience: audience);

    private static string CreateAuthorizationCodeResponseJson(
        string nonce,
        string subject,
        string? tokenType = "Bearer",
        int expiresIn = 300)
    {
        var body = new Dictionary<string, object?>
        {
            ["access_token"] = BuildJwt(new
            {
                iss = Issuer,
                sub = subject,
                aud = Audience,
                exp = Now.AddMinutes(10).ToUnixTimeSeconds()
            }),
            ["id_token"] = BuildJwt(new
            {
                iss = Issuer,
                sub = subject,
                aud = ClientId,
                nonce,
                exp = Now.AddMinutes(10).ToUnixTimeSeconds()
            }),
            ["refresh_token"] = "initial-refresh-token",
            ["expires_in"] = expiresIn
        };
        if (tokenType is not null)
            body["token_type"] = tokenType;
        return JsonSerializer.Serialize(body);
    }

    private static string CreateRefreshResponseJson(
        string subject,
        string? tokenType = "Bearer",
        string? refreshToken = "rotated-refresh-token")
    {
        var body = new Dictionary<string, object?>
        {
            ["access_token"] = BuildJwt(new
            {
                iss = Issuer,
                sub = subject,
                aud = Audience,
                exp = Now.AddMinutes(10).ToUnixTimeSeconds()
            }),
            ["expires_in"] = 300
        };
        if (tokenType is not null)
            body["token_type"] = tokenType;
        if (refreshToken is not null)
            body["refresh_token"] = refreshToken;
        return JsonSerializer.Serialize(body);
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

    private static HttpResponseMessage CreateEmptyResponse(HttpStatusCode statusCode) =>
        new(statusCode);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        private int readsBeforeAdvance;
        private TimeSpan? scheduledAdvance;

        public override DateTimeOffset GetUtcNow()
        {
            if (scheduledAdvance is { } duration)
            {
                if (readsBeforeAdvance == 0)
                {
                    current += duration;
                    scheduledAdvance = null;
                }
                else
                {
                    readsBeforeAdvance--;
                }
            }
            return current;
        }

        public void Advance(TimeSpan duration) => current += duration;
        public void AdvanceAfterReads(int reads, TimeSpan duration)
        {
            readsBeforeAdvance = reads;
            scheduledAdvance = duration;
        }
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

    private sealed class StalledBodyStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override async Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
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
