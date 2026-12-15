using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spellbook.Layout;
using Spellbook.Models;
using Spellbook.Pages;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class AccountAuthTests
{
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.Parse("2026-12-05T12:00:00Z");

    private static OidcClientConfiguration CreateTestConfig() =>
        OidcClientConfiguration.Create(
            "https://auth.example.test/tenant/",
            "spellbook-public-spa",
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile openid");

    [TestMethod]
    [DataRow("/", "/")]
    [DataRow("/settings", "/settings")]
    [DataRow(" /decks/123?view=list#top ", "/decks/123?view=list#top")]
    public void SafeReturnUrlAcceptsLocalRelativePaths(string input, string expected)
    {
        TestChecks.IsTrue(SafeReturnUrl.IsSafe(input));
        TestChecks.AreEqual(expected, SafeReturnUrl.Normalize(input));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("https://evil.example/settings")]
    [DataRow("http://evil.example/")]
    [DataRow("//evil.example/settings")]
    [DataRow("/\\evil.example/settings")]
    [DataRow("javascript:alert(1)")]
    [DataRow("settings")]
    [DataRow("/settings\\..\\secret")]
    [DataRow("/settings\r\nSet-Cookie: a=b")]
    [DataRow("/settings\x7f")]
    [DataRow("/authentication")]
    [DataRow("/authentication/login-callback")]
    [DataRow("/auth/callback?code=123")]
    public void SafeReturnUrlRejectsOpenRedirectsControlCharsAndCallbackLoops(string? unsafeUrl)
    {
        TestChecks.IsFalse(SafeReturnUrl.IsSafe(unsafeUrl));
        TestChecks.AreEqual("/", SafeReturnUrl.Normalize(unsafeUrl));
        TestChecks.AreEqual("/settings", SafeReturnUrl.Normalize(unsafeUrl, "/settings"));
        TestChecks.AreEqual("/", SafeReturnUrl.Normalize(unsafeUrl, "https://evil.example"));
    }

    [TestMethod]
    public void SafeReturnUrlRejectsOversizedPaths()
    {
        var oversized = "/" + new string('a', SafeReturnUrl.MaxLength);
        TestChecks.IsFalse(SafeReturnUrl.IsSafe(oversized));
        TestChecks.AreEqual("/", SafeReturnUrl.Normalize(oversized));
    }

    [TestMethod]
    public void AccountIdentityDerivesCanonicalKeyFromIssuerAndSubjectOnly()
    {
        var userA = AccountIdentity.Create("https://issuer-one.example/", "user-123", "Alice");
        var userASame = AccountIdentity.Create("https://issuer-one.example/", "user-123");
        var userB = AccountIdentity.Create("https://issuer-one.example", "user-456", "Alice");
        var userOtherIssuer = AccountIdentity.Create("https://issuer-two.example", "user-123", "Alice");
        var userPaddedSubject = AccountIdentity.Create("https://issuer-one.example/", " user-123 ");
        var userDistinctIssuer = AccountIdentity.Create("https://issuer-one.example", "user-123");

        TestChecks.AreEqual("https://issuer-one.example/", userA.Issuer);
        TestChecks.AreEqual(userA.AccountKey, userASame.AccountKey);
        TestChecks.AreNotEqual(userA.AccountKey, userB.AccountKey);
        TestChecks.AreNotEqual(userA.AccountKey, userOtherIssuer.AccountKey);
        TestChecks.AreNotEqual(userA.AccountKey, userPaddedSubject.AccountKey);
        TestChecks.AreNotEqual(userA.AccountKey, userDistinctIssuer.AccountKey);
        TestChecks.AreEqual("Alice", userA.PublicLabel);
        TestChecks.Contains("Account ", userASame.PublicLabel);
        TestChecks.DoesNotContain("user-123", userA.ToString());
        TestChecks.DoesNotContain("Alice", userA.ToString());
    }

    [TestMethod]
    public void AccountIdentityRejectsInvalidIssuersSubjectsAndHandles()
    {
        TestChecks.Throws<ArgumentException>(() => AccountIdentity.Create("", "sub"));
        TestChecks.Throws<ArgumentException>(() => AccountIdentity.Create("http://insecure.example", "sub"));
        TestChecks.Throws<ArgumentException>(() => AccountIdentity.Create("https://user:pass@issuer.example", "sub"));
        TestChecks.Throws<ArgumentException>(() => AccountIdentity.Create("https://issuer.example?a=1", "sub"));
        TestChecks.Throws<ArgumentException>(() => AccountIdentity.Create("https://issuer.example#frag", "sub"));
        TestChecks.Throws<ArgumentException>(() => AccountIdentity.Create("https://issuer.example", " "));
        TestChecks.Throws<ArgumentException>(() => AccountIdentity.Create("https://issuer.example", new string('s', 256)));
        TestChecks.Throws<ArgumentException>(() => AccountIdentity.Create("https://issuer.example", "bad\nsub"));
        TestChecks.Throws<ArgumentException>(() => AccountIdentity.Create("https://issuer.example", "bad\x7fsub"));
        TestChecks.Throws<ArgumentException>(() => AccountIdentity.Create(" https://issuer.example", "sub"));
        TestChecks.Throws<ArgumentException>(() => AccountIdentity.Create("https://issuer.example", "sub", new string('h', 65)));
        TestChecks.Throws<ArgumentException>(() => AccountIdentity.Create("https://issuer.example", "sub", "bad\thandle"));
    }

    [TestMethod]
    public void OidcClientConfigurationEnforcesHttpsExactOriginsOpenIdScopeAndNoSecrets()
    {
        var config = CreateTestConfig();
        TestChecks.AreEqual("https://auth.example.test/tenant", config.Authority);
        TestChecks.AreEqual("https://auth.example.test/tenant/authorize", config.AuthorizationEndpoint.AbsoluteUri);
        TestChecks.AreEqual("spellbook-public-spa", config.ClientId);
        TestChecks.AreEqual("openid profile", config.Scope);
        TestChecks.IsNull(config.Audience);
        TestChecks.IsNull(typeof(OidcClientConfiguration).GetProperty("ClientSecret"));

        var localDev = OidcClientConfiguration.Create(
            "https://auth.example.test",
            "local-spa",
            "http://127.0.0.1:5000/authentication/login-callback",
            "http://127.0.0.1:5000/");
        TestChecks.AreEqual("127.0.0.1", localDev.RedirectUri.Host);

        var localhostDev = OidcClientConfiguration.Create(
            "https://auth.example.test",
            "local-spa",
            "http://localhost:5000/authentication/login-callback",
            "http://localhost:5000/");
        TestChecks.AreEqual("localhost", localhostDev.RedirectUri.Host);

        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", " ", "https://app.test/cb", "https://app.test/"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "bad id", "https://app.test/cb", "https://app.test/"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", new string('c', 201), "https://app.test/cb", "https://app.test/"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "bad\nid", "https://app.test/cb", "https://app.test/"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "http://insecure.example/cb", "http://insecure.example/"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb*", "https://app.test/"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb?x=1", "https://app.test/"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb#f", "https://app.test/"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://u:p@app.test/cb", "https://app.test/"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "", "https://app.test/"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "not-a-uri", "https://app.test/"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://other.test/"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", "profile email"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", " "));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", "openid\nprofile"));
    }

    [TestMethod]
    public void OidcClientConfigurationValidatesOptionalAuthorizationEndpointAndAudience()
    {
        const string entraEndpoint = "https://tenant.ciamlogin.com/00000000-0000-0000-0000-000000000000/oauth2/v2.0/authorize";
        var configured = OidcClientConfiguration.Create(
            "https://tenant.ciamlogin.com/00000000-0000-0000-0000-000000000000/v2.0",
            "spellbook-public-spa",
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile",
            authorizationEndpoint: $" {entraEndpoint} ",
            audience: " https://api.spellbook.example ");

        TestChecks.AreEqual(entraEndpoint, configured.AuthorizationEndpoint.AbsoluteUri);
        TestChecks.AreEqual("https://api.spellbook.example", configured.Audience);

        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", authorizationEndpoint: ""));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", authorizationEndpoint: "   "));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", authorizationEndpoint: "not-a-uri"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", authorizationEndpoint: "http://auth.example.test/authorize"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", authorizationEndpoint: "https://u:p@auth.example.test/authorize"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", authorizationEndpoint: "https://auth.example.test/authorize?x=1"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", authorizationEndpoint: "https://auth.example.test/authorize#frag"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", authorizationEndpoint: "https://auth.example.test/authorize*"));

        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", audience: ""));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", audience: "   "));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", audience: new string('a', 201)));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", audience: "https://api.example\nx"));
        TestChecks.Throws<ArgumentException>(() => OidcClientConfiguration.Create("https://auth.example.test", "spa", "https://app.test/cb", "https://app.test/", audience: "https://api.example bad"));
    }

    [TestMethod]
    public void PkceChallengeMatchesRfc7636VectorAndValidatesBounds()
    {
        // RFC 7636 Appendix B test vector.
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        TestChecks.AreEqual("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", PkceAuthFlow.CreateChallenge(verifier));

        TestChecks.Throws<ArgumentException>(() => PkceAuthFlow.CreateChallenge("too-short"));
        TestChecks.Throws<ArgumentException>(() => PkceAuthFlow.CreateChallenge(" "));
        TestChecks.Throws<ArgumentException>(() => PkceAuthFlow.CreateChallenge(new string('v', 129)));
    }

    [TestMethod]
    public void PkceAuthorizationRequestUsesCodeFlowS256SafeReturnUrlAndRedactsSecrets()
    {
        var config = CreateTestConfig();
        var request = PkceAuthFlow.CreateAuthorizationRequest(config, "https://evil.example/steal", BaseTime);

        TestChecks.AreEqual("https://auth.example.test/tenant/authorize", request.AuthorizationUri.GetLeftPart(UriPartial.Path));
        TestChecks.AreEqual("/", request.ReturnUrl);
        TestChecks.AreEqual(BaseTime + PkceAuthFlow.DefaultRequestLifetime, request.ExpiresAtUtc);
        var query = request.AuthorizationUri.Query;
        TestChecks.Contains("response_type=code", query);
        TestChecks.Contains("code_challenge_method=S256", query);
        TestChecks.Contains($"code_challenge={Uri.EscapeDataString(request.CodeChallenge)}", query);
        TestChecks.Contains($"state={Uri.EscapeDataString(request.State)}", query);
        TestChecks.Contains($"nonce={Uri.EscapeDataString(request.Nonce)}", query);
        TestChecks.DoesNotContain("audience=", query);
        TestChecks.DoesNotContain("client_secret", query);
        TestChecks.DoesNotContain(request.CodeVerifier, query);
        TestChecks.DoesNotContain(request.CodeVerifier, request.ToString());
        TestChecks.DoesNotContain(request.State, request.ToString());
        TestChecks.DoesNotContain(request.Nonce, request.ToString());

        const string entraEndpoint = "https://tenant.ciamlogin.com/00000000-0000-0000-0000-000000000000/oauth2/v2.0/authorize";
        const string apiAudience = "https://api.spellbook.example";
        var providerConfig = OidcClientConfiguration.Create(
            "https://tenant.ciamlogin.com/00000000-0000-0000-0000-000000000000/v2.0",
            "spellbook-public-spa",
            "https://spellbook-ag4.pages.dev/authentication/login-callback",
            "https://spellbook-ag4.pages.dev/settings",
            "openid profile",
            authorizationEndpoint: entraEndpoint,
            audience: apiAudience);
        var providerRequest = PkceAuthFlow.CreateAuthorizationRequest(providerConfig, "/settings", BaseTime);
        TestChecks.AreEqual(entraEndpoint, providerRequest.AuthorizationUri.GetLeftPart(UriPartial.Path));
        TestChecks.Contains($"audience={Uri.EscapeDataString(apiAudience)}", providerRequest.AuthorizationUri.Query);

        TestChecks.Throws<ArgumentNullException>(() => PkceAuthFlow.CreateAuthorizationRequest(null!, "/", BaseTime));
        TestChecks.Throws<ArgumentOutOfRangeException>(() => PkceAuthFlow.CreateAuthorizationRequest(config, "/", BaseTime, TimeSpan.Zero));
        TestChecks.Throws<ArgumentOutOfRangeException>(() => PkceAuthFlow.CreateAuthorizationRequest(config, "/", BaseTime, TimeSpan.FromMinutes(16)));
    }

    [TestMethod]
    public void PkceCallbackValidationEnforcesSingleUseStateExpiryErrorsAndCode()
    {
        var config = CreateTestConfig();
        var pending = PkceAuthFlow.CreateAuthorizationRequest(config, "/settings", BaseTime);

        var ok = PkceAuthFlow.ValidateCallback(pending, new AuthCallbackParameters("auth-code-1", pending.State), BaseTime.AddMinutes(1));
        TestChecks.IsTrue(ok.Succeeded);
        TestChecks.AreEqual("auth-code-1", ok.Code);
        TestChecks.AreEqual(pending.CodeVerifier, ok.CodeVerifier);
        TestChecks.AreEqual(pending.Nonce, ok.Nonce);
        TestChecks.AreEqual(pending.CodeChallenge, PkceAuthFlow.CreateChallenge(ok.CodeVerifier!));
        TestChecks.AreEqual("/settings", ok.ReturnUrl);
        TestChecks.Contains("Succeeded=True", ok.ToString());
        TestChecks.DoesNotContain("auth-code-1", ok.ToString());
        TestChecks.DoesNotContain(pending.CodeVerifier, ok.ToString());
        TestChecks.DoesNotContain(pending.Nonce, ok.ToString());

        var missingPending = PkceAuthFlow.ValidateCallback(null, new AuthCallbackParameters("code", pending.State), BaseTime);
        TestChecks.IsFalse(missingPending.Succeeded);
        TestChecks.AreEqual("missing_request", missingPending.ErrorCode);

        var expired = PkceAuthFlow.ValidateCallback(pending, new AuthCallbackParameters("code", pending.State), pending.ExpiresAtUtc);
        TestChecks.IsFalse(expired.Succeeded);
        TestChecks.AreEqual("expired_request", expired.ErrorCode);

        var badState = PkceAuthFlow.ValidateCallback(pending, new AuthCallbackParameters("code", "wrong-state"), BaseTime.AddMinutes(1));
        TestChecks.IsFalse(badState.Succeeded);
        TestChecks.AreEqual("invalid_state", badState.ErrorCode);

        var emptyState = PkceAuthFlow.ValidateCallback(pending, new AuthCallbackParameters("code", null), BaseTime.AddMinutes(1));
        TestChecks.IsFalse(emptyState.Succeeded);
        TestChecks.AreEqual("invalid_state", emptyState.ErrorCode);

        var cancelled = PkceAuthFlow.ValidateCallback(pending, new AuthCallbackParameters(null, pending.State, "access_denied", "raw provider text"), BaseTime.AddMinutes(1));
        TestChecks.IsFalse(cancelled.Succeeded);
        TestChecks.AreEqual("access_denied", cancelled.ErrorCode);
        TestChecks.Contains("cancelled", cancelled.Message);
        TestChecks.DoesNotContain("raw provider text", cancelled.Message);
        TestChecks.DoesNotContain("auth-code-1", new AuthCallbackParameters("auth-code-1", pending.State, null, "raw provider text").ToString());
        TestChecks.DoesNotContain(pending.State, new AuthCallbackParameters("auth-code-1", pending.State).ToString());
        TestChecks.DoesNotContain("raw provider text", new AuthCallbackParameters("auth-code-1", pending.State, null, "raw provider text").ToString());

        var providerError = PkceAuthFlow.ValidateCallback(pending, new AuthCallbackParameters(null, pending.State, "temporarily_unavailable"), BaseTime.AddMinutes(1));
        TestChecks.IsFalse(providerError.Succeeded);
        TestChecks.AreEqual("temporarily_unavailable", providerError.ErrorCode);
        TestChecks.Contains("guest mode", providerError.Message);
        TestChecks.Contains("ErrorCode=[REDACTED]", providerError.ToString());

        var untrustedProviderError = PkceAuthFlow.ValidateCallback(
            pending,
            new AuthCallbackParameters(null, pending.State, "token_leak_alice@example.test"),
            BaseTime.AddMinutes(1));
        TestChecks.IsFalse(untrustedProviderError.Succeeded);
        TestChecks.AreEqual("provider_error", untrustedProviderError.ErrorCode);
        TestChecks.DoesNotContain("token_leak_alice@example.test", untrustedProviderError.ErrorCode!);
        TestChecks.DoesNotContain("token_leak_alice@example.test", untrustedProviderError.Message);
        TestChecks.DoesNotContain("token_leak_alice@example.test", untrustedProviderError.ToString());

        var missingCode = PkceAuthFlow.ValidateCallback(pending, new AuthCallbackParameters("  ", pending.State), BaseTime.AddMinutes(1));
        TestChecks.IsFalse(missingCode.Succeeded);
        TestChecks.AreEqual("missing_code", missingCode.ErrorCode);
    }

    [TestMethod]
    public async Task BrowserPkceRequestStoreRestoresAndConsumesTheTabTransactionOnce()
    {
        var storage = new FakeBrowserSessionStorage();
        var store = new BrowserPkceAuthRequestStore(storage);
        var request = PkceAuthFlow.CreateAuthorizationRequest(CreateTestConfig(), "/settings", BaseTime);

        await store.SaveAsync(request);
        var restored = await new BrowserPkceAuthRequestStore(storage).TakeAsync();
        Assert.IsNotNull(restored);
        TestChecks.AreEqual(request.AuthorizationUri, restored.AuthorizationUri);
        TestChecks.AreEqual(request.CodeVerifier, restored.CodeVerifier);
        TestChecks.AreEqual(request.State, restored.State);
        TestChecks.AreEqual(request.Nonce, restored.Nonce);
        TestChecks.IsNull(await store.TakeAsync());

        await store.SaveAsync(request);
        await store.RevokeAsync();
        TestChecks.IsNull(await new BrowserPkceAuthRequestStore(storage).TakeAsync());
        await store.ClearAsync();

        // Malformed inner JSON and valid JSON with null/omitted transaction secrets must fail closed as missing_request.
        var validUri = request.AuthorizationUri.AbsoluteUri;
        var created = BaseTime.ToString("O");
        var expires = BaseTime.AddMinutes(10).ToString("O");
        foreach (var badPayload in new[]
        {
            "{not-json",
            "null",
            $$"""{"AuthorizationUri":null,"State":"s","Nonce":"n","CodeVerifier":"{{request.CodeVerifier}}","CodeChallenge":"{{request.CodeChallenge}}","ReturnUrl":"/","CreatedAtUtc":"{{created}}","ExpiresAtUtc":"{{expires}}"}""",
            $$"""{"AuthorizationUri":"{{validUri}}","State":null,"Nonce":"n","CodeVerifier":"{{request.CodeVerifier}}","CodeChallenge":"{{request.CodeChallenge}}","ReturnUrl":"/","CreatedAtUtc":"{{created}}","ExpiresAtUtc":"{{expires}}"}""",
            $$"""{"AuthorizationUri":"{{validUri}}","State":"{{request.State}}","Nonce":"","CodeVerifier":"{{request.CodeVerifier}}","CodeChallenge":"{{request.CodeChallenge}}","ReturnUrl":"/","CreatedAtUtc":"{{created}}","ExpiresAtUtc":"{{expires}}"}""",
            $$"""{"AuthorizationUri":"{{validUri}}","State":"{{request.State}}","Nonce":"{{request.Nonce}}","CodeChallenge":"{{request.CodeChallenge}}","ReturnUrl":"/","CreatedAtUtc":"{{created}}","ExpiresAtUtc":"{{expires}}"}""",
            $$"""{"AuthorizationUri":"{{validUri}}","State":"{{request.State}}","Nonce":"{{request.Nonce}}","CodeVerifier":"{{request.CodeVerifier}}","ReturnUrl":"/","CreatedAtUtc":"{{created}}","ExpiresAtUtc":"{{expires}}"}""",
            $$"""{"AuthorizationUri":"{{validUri}}","State":"{{request.State}}","Nonce":"{{request.Nonce}}","CodeVerifier":"{{request.CodeVerifier}}","CodeChallenge":"{{request.CodeChallenge}}","ReturnUrl":"/","CreatedAtUtc":"{{created}}"}"""
        })
        {
            storage.SeedRawTransaction("spellbook.pkce.transaction.v1", "spellbook.pkce.generation.v1", badPayload);
            var boundaryWithCorruptStore = new AccountSessionBoundary(
                CreateTestConfig(),
                new FakeTimeProvider(BaseTime),
                transactionStore: store);
            var corruptCallback = await boundaryWithCorruptStore.ValidateCallbackAsync(
                new AuthCallbackParameters("code-corrupt", request.State));
            TestChecks.IsFalse(corruptCallback.Succeeded);
            TestChecks.AreEqual("missing_request", corruptCallback.ErrorCode);
        }
    }

    [TestMethod]
    public async Task BrowserAccountSessionSignalForwardsMethodsAndRelaysSubscriptionCallback()
    {
        var runtime = new RecordingAccountSessionJsRuntime
        {
            PublishResult = "published-generation",
            HasPendingResult = true,
            ExpectedClearGeneration = "expected-generation",
            SignOutMarker = "marker-generation",
            Publication = new ProviderLogoutPublicationState("local-generation", true)
        };
        var signal = new BrowserAccountSessionSignal(runtime);
        var callbackCount = 0;
        using var cancellation = new CancellationTokenSource();

        await signal.SubscribeAsync(() =>
        {
            callbackCount++;
            return Task.CompletedTask;
        }, cancellation.Token);

        var subscription = TestChecks.Single(runtime.Invocations);
        TestChecks.AreEqual("spellbookAuthSession.subscribe", subscription.Identifier);
        TestChecks.AreEqual(cancellation.Token, subscription.CancellationToken);
        var reference = TestChecks.Single(subscription.Arguments);
        Assert.IsNotNull(reference);
        await InvokeRemoteSignOutAsync(reference);
        TestChecks.AreEqual(1, callbackCount);

        TestChecks.AreEqual("published-generation", await signal.PublishSignOutAsync());
        TestChecks.IsTrue(await signal.HasPendingProviderLogoutAsync());
        TestChecks.IsFalse(await signal.ClearPendingProviderLogoutAsync("stale-generation"));
        TestChecks.IsTrue(await signal.ClearPendingProviderLogoutAsync("expected-generation"));
        TestChecks.AreEqual("marker-generation", await signal.GetSignOutMarkerAsync());
        TestChecks.AreEqual(runtime.Publication, await signal.GetLocalProviderLogoutPublicationAsync());
        TestChecks.IsTrue(
            await signal.ClaimPendingProviderLogoutAsync(
                "claim-generation"));
        TestChecks.IsTrue(await signal.MarkPendingSignOutCleanupAsync());
        TestChecks.IsTrue(await signal.HasPendingSignOutCleanupAsync());
        TestChecks.IsTrue(await signal.ClearPendingSignOutCleanupAsync());
        TestChecks.IsFalse(await signal.HasPendingSignOutCleanupAsync());
        var recoveryMarker =
            await signal.EnsureProviderLogoutRecoveryMarkerAsync();
        Assert.IsNotNull(recoveryMarker);
        TestChecks.IsTrue(recoveryMarker.Length >= 32);
        TestChecks.AreEqual(
            recoveryMarker,
            await signal.GetProviderLogoutRecoveryMarkerAsync());
        TestChecks.AreEqual(
            recoveryMarker,
            await signal.EnsureProviderLogoutRecoveryMarkerAsync());
        TestChecks.IsTrue(
            await signal.ConsumeProviderLogoutRecoveryMarkerAsync(
                recoveryMarker));
        TestChecks.IsNull(
            await signal.GetProviderLogoutRecoveryMarkerAsync());
        TestChecks.IsFalse(
            await signal.ConsumeProviderLogoutRecoveryMarkerAsync(
                recoveryMarker));

        var identifiers = runtime.Invocations.Select(call => call.Identifier).ToArray();
        CollectionAssert.AreEqual(
            new[]
            {
                "spellbookAuthSession.subscribe",
                "spellbookAuthSession.publishSignOut",
                "spellbookAuthSession.hasPendingProviderLogout",
                "spellbookAuthSession.clearPendingProviderLogout",
                "spellbookAuthSession.clearPendingProviderLogout",
                "spellbookAuthSession.getSignOutGeneration",
                "spellbookAuthSession.getLocalProviderLogoutPublication",
                "spellbookAuthSession.claimPendingProviderLogout",
                "sessionStorage.setItem",
                "sessionStorage.getItem",
                "sessionStorage.getItem",
                "sessionStorage.removeItem",
                "sessionStorage.getItem",
                "sessionStorage.getItem",
                "sessionStorage.getItem",
                "sessionStorage.setItem",
                "sessionStorage.getItem",
                "sessionStorage.getItem",
                "sessionStorage.getItem",
                "sessionStorage.getItem",
                "sessionStorage.removeItem",
                "sessionStorage.getItem",
                "sessionStorage.getItem",
                "sessionStorage.getItem"
            },
            identifiers);
        var clearInvocations = runtime.Invocations.Where(
            call => call.Identifier == "spellbookAuthSession.clearPendingProviderLogout");
        CollectionAssert.AreEqual(
            new[] { "stale-generation", "expected-generation" },
            clearInvocations
                .Select(call => TestChecks.Single(call.Arguments))
                .ToArray());
        TestChecks.AreEqual(
            "claim-generation",
            TestChecks.Single(
                runtime.Invocations.Single(call =>
                    call.Identifier ==
                    "spellbookAuthSession.claimPendingProviderLogout").Arguments));
    }

    [TestMethod]
    public async Task AccountSessionSignalDefaultsRemainSafeForLegacyAdapters()
    {
        IAccountSessionSignal signal = new LegacyAccountSessionSignal();

        TestChecks.IsFalse(await signal.HasPendingProviderLogoutAsync());
        TestChecks.IsTrue(
            await signal.ClearPendingProviderLogoutAsync("legacy-generation"));
        TestChecks.AreEqual(
            string.Empty,
            await signal.GetSignOutMarkerAsync());
        TestChecks.IsNull(
            await signal.GetLocalProviderLogoutPublicationAsync());
        TestChecks.IsTrue(
            await signal.ClaimPendingProviderLogoutAsync(
                "legacy-generation"));
        TestChecks.IsTrue(await signal.MarkPendingSignOutCleanupAsync());
        TestChecks.IsFalse(await signal.HasPendingSignOutCleanupAsync());
        TestChecks.IsTrue(await signal.ClearPendingSignOutCleanupAsync());
        TestChecks.IsNull(
            await signal.GetProviderLogoutRecoveryMarkerAsync());
        TestChecks.IsNull(
            await signal.EnsureProviderLogoutRecoveryMarkerAsync());
        TestChecks.IsTrue(
            await signal.ConsumeProviderLogoutRecoveryMarkerAsync(
                "legacy-marker"));
    }

    [TestMethod]
    public async Task BrowserAccountSessionSignalDisposesFailedAndCancelledSubscriptions()
    {
        var failureRuntime = new RecordingAccountSessionJsRuntime
        {
            SubscribeException = new JSException("subscription failed")
        };
        var failedSignal = new BrowserAccountSessionSignal(failureRuntime);

        await TestChecks.ThrowsAsync<JSException>(
            () => failedSignal.SubscribeAsync(() => Task.CompletedTask));
        AssertSubscriptionReferenceDisposed(
            TestChecks.Single(
                TestChecks.Single(failureRuntime.Invocations).Arguments));

        var cancellationRuntime = new RecordingAccountSessionJsRuntime();
        var cancelledSignal = new BrowserAccountSessionSignal(cancellationRuntime);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await TestChecks.ThrowsAsync<OperationCanceledException>(
            () => cancelledSignal.SubscribeAsync(
                () => Task.CompletedTask,
                cancellation.Token));
        AssertSubscriptionReferenceDisposed(
            TestChecks.Single(
                TestChecks.Single(cancellationRuntime.Invocations).Arguments));
    }

    [TestMethod]
    public async Task SessionBoundarySupportsTwoIndependentUsersIsolationExpiryAndGuestFallback()
    {
        var clock = new FakeTimeProvider(BaseTime);
        var privateCacheCleared = 0;
        var transactionStore = new MemoryPkceAuthRequestStore();
        var boundary = new AccountSessionBoundary(CreateTestConfig(), clock, () => privateCacheCleared++, transactionStore);

        // Guest mode by default: unauthenticated calls fail closed without affecting guest decks.
        var guestSession = boundary.GetSession();
        TestChecks.AreEqual(AccountSessionStatus.Guest, guestSession.Status);
        TestChecks.Contains("Identity=none", guestSession.ToString());
        TestChecks.DoesNotContain("Decks stay", guestSession.ToString());
        TestChecks.IsNull(boundary.BackupUserIdentifier);
        TestChecks.Throws<UnauthorizedAccessException>(() => boundary.RequireAuthorizedOwner());

        // User A completes PKCE sign-in across reload and receives CodeVerifier/Nonce for exchange, while replay fails.
        var reqA = await boundary.BeginSignInAsync("/settings");
        Assert.IsNotNull(reqA);
        var reloadedBoundary = new AccountSessionBoundary(CreateTestConfig(), clock, transactionStore: transactionStore);
        var callbackA = await reloadedBoundary.ValidateCallbackAsync(new AuthCallbackParameters("code-a", reqA.State));
        TestChecks.IsTrue(callbackA.Succeeded);
        TestChecks.AreEqual("code-a", callbackA.Code);
        TestChecks.AreEqual(reqA.CodeVerifier, callbackA.CodeVerifier);
        TestChecks.AreEqual(reqA.Nonce, callbackA.Nonce);
        TestChecks.AreEqual(reqA.CodeChallenge, PkceAuthFlow.CreateChallenge(callbackA.CodeVerifier!));
        TestChecks.DoesNotContain(reqA.CodeVerifier, callbackA.ToString());
        TestChecks.DoesNotContain(reqA.Nonce, callbackA.ToString());
        var replayA = await reloadedBoundary.ValidateCallbackAsync(new AuthCallbackParameters("code-a", reqA.State));
        TestChecks.IsFalse(replayA.Succeeded);
        TestChecks.AreEqual("missing_request", replayA.ErrorCode);

        var userA = AccountIdentity.Create("https://auth.example.test/tenant", "sub-alice", "Alice");
        var userB = AccountIdentity.Create("https://auth.example.test/tenant", "sub-bob");
        var sessionA = boundary.CompleteSignIn(userA, BaseTime.AddMinutes(30));
        TestChecks.Contains("Status=Authenticated", sessionA.ToString());
        TestChecks.DoesNotContain("Alice", sessionA.ToString());
        TestChecks.DoesNotContain("sub-alice", sessionA.ToString());
        TestChecks.DoesNotContain("Signed in as", sessionA.ToString());

        var ownerA = boundary.RequireAuthorizedOwner();
        TestChecks.IsTrue(ownerA.Owns(userA.AccountKey));
        TestChecks.IsFalse(ownerA.Owns(userB.AccountKey));
        TestChecks.IsFalse(ownerA.Owns("short-key"));
        TestChecks.IsFalse(ownerA.Owns(null));
        TestChecks.DoesNotContain("sub-alice", ownerA.ToString());
        TestChecks.AreEqual("Alice", boundary.BackupUserIdentifier);
        TestChecks.AreEqual(userA.AccountKey, boundary.RequireAuthorizedOwner(userA.AccountKey).AccountKey);
        TestChecks.Throws<UnauthorizedAccessException>(() => boundary.RequireAuthorizedOwner(userB.AccountKey));

        // Switching to User B clears User A's private cached state before User B becomes active.
        var clearsBeforeSwitch = privateCacheCleared;
        boundary.CompleteSignIn(userB, BaseTime.AddMinutes(45));
        TestChecks.AreEqual(clearsBeforeSwitch + 1, privateCacheCleared);
        TestChecks.AreEqual(userB.AccountKey[..12], boundary.BackupUserIdentifier);
        TestChecks.Throws<UnauthorizedAccessException>(() => boundary.RequireAuthorizedOwner(userA.AccountKey));
        TestChecks.AreEqual(userB.AccountKey, boundary.RequireAuthorizedOwner(userB.AccountKey).AccountKey);

        // Re-signing in as the same user does not unnecessarily purge state, while expired token is rejected.
        boundary.CompleteSignIn(userB, BaseTime.AddMinutes(60));
        TestChecks.AreEqual(clearsBeforeSwitch + 1, privateCacheCleared);
        TestChecks.Throws<InvalidOperationException>(() => boundary.CompleteSignIn(userB, BaseTime));

        // Advancing past expiry transitions to Expired, clears private state, and fails closed.
        clock.Advance(TimeSpan.FromMinutes(61));
        var expiredState = boundary.GetSession();
        TestChecks.AreEqual(AccountSessionStatus.Expired, expiredState.Status);
        TestChecks.IsFalse(expiredState.IsAuthenticatedAt(clock.GetUtcNow()));
        TestChecks.AreEqual(clearsBeforeSwitch + 2, privateCacheCleared);
        TestChecks.IsNull(boundary.BackupUserIdentifier);
        TestChecks.Throws<UnauthorizedAccessException>(() => boundary.RequireAuthorizedOwner());

        // Sign out returns safely to Guest mode and sanitizes post-logout return path.
        var returnPath = await boundary.SignOutAsync("https://evil.example/phish");
        TestChecks.AreEqual("/", returnPath);
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.AreEqual(clearsBeforeSwitch + 3, privateCacheCleared);
    }

    [TestMethod]
    public async Task UnconfiguredBoundaryStaysInGuestModeSafely()
    {
        var boundary = new AccountSessionBoundary();
        TestChecks.IsFalse(boundary.IsSignInConfigured);
        TestChecks.IsNull(await boundary.BeginSignInAsync("/settings"));
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.Contains("unavailable", boundary.GetSession().Message);
    }

    [TestMethod]
    public void ExpiryIsProcessedBeforeSameUserRenewalAndCleanupFailureRevokesAccess()
    {
        var clock = new FakeTimeProvider(BaseTime);
        var failCleanup = false;
        var cleanupCalls = 0;
        var boundary = new AccountSessionBoundary(
            CreateTestConfig(),
            clock,
            () =>
            {
                cleanupCalls++;
                if (failCleanup)
                    throw new InvalidOperationException("private cache unavailable");
            });
        var alice = AccountIdentity.Create("https://auth.example.test/tenant", "sub-alice");
        boundary.CompleteSignIn(alice, BaseTime.AddMinutes(5));

        clock.AdvanceWithoutFiringTimers(TimeSpan.FromMinutes(6));
        boundary.CompleteSignIn(alice, clock.GetUtcNow().AddMinutes(10));
        TestChecks.AreEqual(1, cleanupCalls);
        TestChecks.AreEqual(AccountSessionStatus.Authenticated, boundary.GetSession().Status);

        failCleanup = true;
        clock.Advance(TimeSpan.FromMinutes(11));
        TestChecks.AreEqual(AccountSessionStatus.Expired, boundary.GetSession().Status);
        TestChecks.Throws<UnauthorizedAccessException>(() => boundary.RequireAuthorizedOwner());
        TestChecks.Throws<InvalidOperationException>(
            () => boundary.CompleteSignIn(alice, clock.GetUtcNow().AddMinutes(10)));

        var signOut = boundary.SignOutAsync().AsTask().GetAwaiter().GetResult();
        TestChecks.AreEqual("/", signOut);
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);
        TestChecks.Throws<UnauthorizedAccessException>(() => boundary.RequireAuthorizedOwner());
        TestChecks.Throws<InvalidOperationException>(
            () => boundary.CompleteSignIn(alice, clock.GetUtcNow().AddMinutes(10)));

        failCleanup = false;
        TestChecks.AreEqual(
            AccountSessionStatus.Authenticated,
            boundary.CompleteSignIn(alice, clock.GetUtcNow().AddMinutes(10)).Status);
    }

    [TestMethod]
    public void AccountControlsRendersGuestUnconfiguredConfiguredAuthenticatedAndExpiredStates()
    {
        using var context = new BunitContext();

        // Default unconfigured guest view makes zero JS calls and disables sign-in.
        var guestPanel = context.Render<AccountControls>();
        TestChecks.Empty(context.JSInterop.Invocations);
        TestChecks.IsTrue(guestPanel.Find("button").HasAttribute("disabled"));
        TestChecks.Contains("guest mode", guestPanel.Markup);
        TestChecks.Contains("Sign in (unavailable)", guestPanel.Markup);

        var productionSignalRuntime = new RecordingAccountSessionJsRuntime
        {
            HasPendingResult = true
        };
        var unconfiguredProductionBoundary = new AccountSessionBoundary(
            sessionSignal: new BrowserAccountSessionSignal(
                productionSignalRuntime));
        context.Render<AccountControls>(
            p => p.Add(x => x.Session, unconfiguredProductionBoundary));
        TestChecks.Empty(productionSignalRuntime.Invocations);

        // Configured guest view starts a PKCE request and supports sign-in -> sign-out -> expired states.
        var clock = new FakeTimeProvider(BaseTime);
        var boundary = new AccountSessionBoundary(CreateTestConfig(), clock);
        PkceAuthRequest? startedRequest = null;
        string? signedOutPath = null;

        var panel = context.Render<AccountControls>(p => p
            .Add(x => x.Session, boundary)
            .Add(x => x.OnSignInRequested, req => startedRequest = req)
            .Add(x => x.OnSignedOut, path => signedOutPath = path));

        TestChecks.IsFalse(panel.Find("button").HasAttribute("disabled"));
        panel.Find("button").Click();
        Assert.IsNotNull(startedRequest);
        TestChecks.AreEqual("/settings", startedRequest.ReturnUrl);

        var alice = AccountIdentity.Create("https://auth.example.test/tenant", "sub-alice", "Alice");
        boundary.CompleteSignIn(alice, BaseTime.AddMinutes(10));
        panel.Render();
        TestChecks.Contains("Signed in as", panel.Markup);
        TestChecks.Contains("Alice", panel.Markup);

        // Session expiry shows alert and Sign in again button.
        clock.Advance(TimeSpan.FromMinutes(11));
        TestChecks.Contains("session expired", panel.Find("[role=alert]").TextContent);
        TestChecks.Contains("Sign in again", panel.Find("button").TextContent);

        // Re-authenticate and sign out cleanly.
        boundary.CompleteSignIn(alice, clock.GetUtcNow().AddMinutes(10));
        panel.Render();
        panel.Find("button").Click();
        TestChecks.AreEqual("/settings", signedOutPath);
        TestChecks.AreEqual(AccountSessionStatus.Guest, boundary.GetSession().Status);

        // Expired state when provider is unconfigured still disables sign-in safely.
        var unconfiguredExpired = new AccountSessionBoundary(null, clock);
        unconfiguredExpired.CompleteSignIn(alice, clock.GetUtcNow().AddMinutes(5));
        clock.Advance(TimeSpan.FromMinutes(6));
        var expiredUnconfiguredPanel = context.Render<AccountControls>(p => p.Add(x => x.Session, unconfiguredExpired));
        TestChecks.IsTrue(expiredUnconfiguredPanel.Find("button").HasAttribute("disabled"));
        TestChecks.Contains("Sign in (unavailable)", expiredUnconfiguredPanel.Find("button").TextContent);
    }

    [TestMethod]
    public async Task SettingsBackupUsesAuthenticatedHandleAndFallsBackToLocalForGuests()
    {
        using var context = new BunitContext();
        var storage = new FakeSettingsStorage();
        var clock = new FakeTimeProvider(BaseTime);
        var boundary = new AccountSessionBoundary(CreateTestConfig(), clock);
        boundary.CompleteSignIn(
            AccountIdentity.Create("https://auth.example.test/tenant", "sub-alice", "Alice_7"),
            BaseTime.AddMinutes(30));

        context.Services.AddSingleton<IJSRuntime>(storage);
        context.Services.AddScoped<DeckStore>();
        context.Services.AddSingleton(boundary);
        context.JSInterop.Mode = JSRuntimeMode.Loose;

        var page = context.Render<Settings>();
        page.FindAll("button").Single(b => b.TextContent.Contains("Export JSON backup")).Click();
        TestChecks.Contains("-Alice_7-decks-", storage.LastDownloadFileName!);

        // Signing out returns export naming to local without deleting local decks.
        await boundary.SignOutAsync();
        page.Render();
        page.FindAll("button").Single(b => b.TextContent.Contains("Export JSON backup")).Click();
        TestChecks.Contains("-local-decks-", storage.LastDownloadFileName!);
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset currentUtc = initialUtc;
        private readonly List<FakeTimer> timers = [];
        public override DateTimeOffset GetUtcNow() => currentUtc;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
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
                dueAt = newDueTime == Timeout.InfiniteTimeSpan ? null : provider.GetUtcNow() + newDueTime;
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

    private sealed class MemoryPkceAuthRequestStore : IPkceAuthRequestStore
    {
        private PkceAuthRequest? request;
        private long savedGeneration;
        private long currentGeneration;

        public ValueTask SaveAsync(PkceAuthRequest value, CancellationToken cancellationToken = default)
        {
            request = value;
            savedGeneration = currentGeneration;
            return ValueTask.CompletedTask;
        }

        public ValueTask<PkceAuthRequest?> TakeAsync(CancellationToken cancellationToken = default)
        {
            var value = savedGeneration == currentGeneration ? request : null;
            request = null;
            return ValueTask.FromResult(value);
        }

        public ValueTask ClearAsync(CancellationToken cancellationToken = default)
        {
            request = null;
            return ValueTask.CompletedTask;
        }

        public ValueTask DiscardAsync(
            PkceAuthRequest value,
            CancellationToken cancellationToken = default)
        {
            if (request?.State == value.State)
                request = null;
            return ValueTask.CompletedTask;
        }

        public ValueTask RevokeAsync(CancellationToken cancellationToken = default)
        {
            currentGeneration++;
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class FakeBrowserSessionStorage : IJSRuntime
    {
        private readonly Dictionary<string, (long Generation, string Payload)> transactions = [];
        private readonly Dictionary<string, long> generations = [];

        public void SeedRawTransaction(string key, string generationKey, string rawPayload)
        {
            generations.TryGetValue(generationKey, out var generation);
            transactions[key] = (generation, rawPayload);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args)
        {
            var key = args?[0]?.ToString() ?? string.Empty;
            object? result = null;
            if (identifier == "spellbookAuthTransaction.save")
            {
                var generationKey = args?[2]?.ToString() ?? string.Empty;
                generations.TryGetValue(generationKey, out var generation);
                transactions[key] = (generation, args?[1]?.ToString() ?? string.Empty);
            }
            else if (identifier == "spellbookAuthTransaction.take")
            {
                var generationKey = args?[1]?.ToString() ?? string.Empty;
                generations.TryGetValue(generationKey, out var currentGeneration);
                if (transactions.Remove(key, out var entry) && entry.Generation == currentGeneration)
                    result = entry.Payload;
            }
            else if (identifier == "spellbookAuthTransaction.revoke")
            {
                generations.TryGetValue(key, out var currentGeneration);
                generations[key] = currentGeneration + 1;
            }
            else if (identifier == "spellbookAuthTransaction.clear")
                transactions.Remove(key);

            return ValueTask.FromResult(result is null ? default! : (TValue)result);
        }
    }

    private static async Task InvokeRemoteSignOutAsync(object reference)
    {
        var value = reference.GetType().GetProperty("Value")!.GetValue(reference)!;
        var method = value.GetType().GetMethod("HandleRemoteSignOutAsync")!;
        await (Task)method.Invoke(value, null)!;
    }

    private static void AssertSubscriptionReferenceDisposed(object? reference)
    {
        Assert.IsNotNull(reference);
        var exception = TestChecks.Throws<System.Reflection.TargetInvocationException>(
            () => reference.GetType().GetProperty("Value")!.GetValue(reference));
        TestChecks.IsType<ObjectDisposedException>(exception.InnerException);
    }

    private sealed class RecordingAccountSessionJsRuntime : IJSRuntime
    {
        public List<JsInvocation> Invocations { get; } = [];
        public Exception? SubscribeException { get; set; }
        public string PublishResult { get; set; } = string.Empty;
        public bool HasPendingResult { get; set; }
        public string? ExpectedClearGeneration { get; set; }
        public string SignOutMarker { get; set; } = string.Empty;
        public ProviderLogoutPublicationState? Publication { get; set; }
        public bool PendingCleanup { get; set; }
        public string? ProviderLogoutRecoveryMarker { get; set; }

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            object?[]? args) =>
            InvokeAsync<TValue>(
                identifier,
                CancellationToken.None,
                args);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args)
        {
            var arguments = args ?? [];
            Invocations.Add(new JsInvocation(
                identifier,
                cancellationToken,
                arguments));
            cancellationToken.ThrowIfCancellationRequested();
            if (identifier == "spellbookAuthSession.subscribe" &&
                SubscribeException is not null)
            {
                throw SubscribeException;
            }

            object? result = identifier switch
            {
                "spellbookAuthSession.publishSignOut" => PublishResult,
                "spellbookAuthSession.hasPendingProviderLogout" => HasPendingResult,
                "spellbookAuthSession.clearPendingProviderLogout" =>
                    arguments.FirstOrDefault()?.ToString() == ExpectedClearGeneration,
                "spellbookAuthSession.claimPendingProviderLogout" => true,
                "spellbookAuthSession.getSignOutGeneration" => SignOutMarker,
                "spellbookAuthSession.getLocalProviderLogoutPublication" => Publication,
                "sessionStorage.getItem" =>
                    arguments.FirstOrDefault()?.ToString() ==
                        "spellbook.auth.session.provider-logout-recovery.v1"
                        ? ProviderLogoutRecoveryMarker
                        : PendingCleanup ? "1" : null,
                _ => null
            };
            if (identifier == "sessionStorage.setItem")
            {
                if (arguments.FirstOrDefault()?.ToString() ==
                    "spellbook.auth.session.provider-logout-recovery.v1")
                {
                    ProviderLogoutRecoveryMarker =
                        arguments.Skip(1).FirstOrDefault()?.ToString();
                }
                else
                {
                    PendingCleanup = true;
                }
            }
            else if (identifier == "sessionStorage.removeItem")
            {
                if (arguments.FirstOrDefault()?.ToString() ==
                    "spellbook.auth.session.provider-logout-recovery.v1")
                {
                    ProviderLogoutRecoveryMarker = null;
                }
                else
                {
                    PendingCleanup = false;
                }
            }
            return ValueTask.FromResult(result is null ? default! : (TValue)result);
        }
    }

    private sealed record JsInvocation(
        string Identifier,
        CancellationToken CancellationToken,
        object?[] Arguments);

    private sealed class LegacyAccountSessionSignal : IAccountSessionSignal
    {
        public Task SubscribeAsync(
            Func<Task> onRemoteSignOut,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public ValueTask<string> PublishSignOutAsync(
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult("legacy-generation");
    }

    private sealed class FakeSettingsStorage : IJSRuntime
    {
        public string? LastDownloadFileName { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "spellbookStorage.get")
                return ValueTask.FromResult((TValue)(object?)"[]"!)!;
            if (identifier == "spellbookStorage.download")
                LastDownloadFileName = args?[0]?.ToString();
            return ValueTask.FromResult(default(TValue)!);
        }
    }
}
