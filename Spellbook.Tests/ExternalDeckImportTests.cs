using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spellbook.Components;
using Spellbook.Models;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class ExternalDeckImportTests
{
    private const string ScryfallUuid = "12345678-1234-1234-1234-123456789abc";

    [TestMethod]
    [DataRow(DeckProviderKind.Moxfield, "https://moxfield.com/decks/AbCdEf_12345", "AbCdEf_12345", "https://moxfield.com/decks/AbCdEf_12345")]
    [DataRow(DeckProviderKind.Moxfield, "https://www.moxfield.com/decks/AbCdEf-12345/", "AbCdEf-12345", "https://moxfield.com/decks/AbCdEf-12345")]
    [DataRow(DeckProviderKind.Moxfield, "AbCdEf_12345", "AbCdEf_12345", "https://moxfield.com/decks/AbCdEf_12345")]
    [DataRow(DeckProviderKind.Archidekt, "https://archidekt.com/decks/123456", "123456", "https://archidekt.com/decks/123456")]
    [DataRow(DeckProviderKind.Archidekt, "https://www.archidekt.com/decks/123456/angel-tribal", "123456", "https://archidekt.com/decks/123456")]
    [DataRow(DeckProviderKind.Archidekt, "987654", "987654", "https://archidekt.com/decks/987654")]
    [DataRow(DeckProviderKind.Scryfall, "https://scryfall.com/decks/12345678-1234-1234-1234-123456789ABC", ScryfallUuid, "https://scryfall.com/decks/12345678-1234-1234-1234-123456789abc")]
    [DataRow(DeckProviderKind.Scryfall, "https://www.scryfall.com/@Player_1/decks/12345678-1234-1234-1234-123456789abc", ScryfallUuid, "https://scryfall.com/decks/12345678-1234-1234-1234-123456789abc")]
    [DataRow(DeckProviderKind.Scryfall, "12345678-1234-1234-1234-123456789ABC", ScryfallUuid, "https://scryfall.com/decks/12345678-1234-1234-1234-123456789abc")]
    public void UrlParserExtractsCanonicalReferencesFromPublicUrlsAndIds(
        DeckProviderKind provider,
        string input,
        string expectedId,
        string expectedUrl)
    {
        var ok = DeckProviderUrlParser.TryParse(provider, input, out var reference, out var error);

        TestChecks.IsTrue(ok);
        TestChecks.AreEqual(string.Empty, error);
        TestChecks.AreEqual(provider, reference!.Provider);
        TestChecks.AreEqual(expectedId, reference.DeckId);
        TestChecks.AreEqual(expectedUrl, reference.CanonicalUrl);
    }

    [TestMethod]
    [DataRow(DeckProviderKind.Moxfield, null, "Enter a public deck URL")]
    [DataRow(DeckProviderKind.Moxfield, "   ", "Enter a public deck URL")]
    [DataRow(DeckProviderKind.Moxfield, "http://moxfield.com/decks/AbCdEf12", "Only HTTPS")]
    [DataRow(DeckProviderKind.Moxfield, "https://user:pass@moxfield.com/decks/AbCdEf12", "usernames or passwords")]
    [DataRow(DeckProviderKind.Moxfield, "https://moxfield.com:8443/decks/AbCdEf12", "custom port")]
    [DataRow(DeckProviderKind.Moxfield, "https://127.0.0.1/decks/AbCdEf12", "Local, private")]
    [DataRow(DeckProviderKind.Moxfield, "https://localhost/decks/AbCdEf12", "Local, private")]
    [DataRow(DeckProviderKind.Moxfield, "https://moxfield.com.evil.example/decks/AbCdEf12", "not allowed")]
    [DataRow(DeckProviderKind.Moxfield, "https://archidekt.com/decks/123456", "not allowed")]
    [DataRow(DeckProviderKind.Moxfield, "https://moxfield.com/users/alice", "not a supported")]
    [DataRow(DeckProviderKind.Moxfield, "https://moxfield.com/decks/AbCdEf12/extra", "not a supported")]
    [DataRow(DeckProviderKind.Moxfield, "bad", "Enter a valid Moxfield")]
    [DataRow(DeckProviderKind.Moxfield, "not a url/with/slash", "Enter a valid HTTPS")]
    [DataRow(DeckProviderKind.Archidekt, "https://archidekt.com/decks/0", "not a supported")]
    [DataRow(DeckProviderKind.Archidekt, "https://archidekt.com/decks/123/slug/extra", "not a supported")]
    [DataRow(DeckProviderKind.Archidekt, "abc123", "Enter a valid Archidekt")]
    [DataRow(DeckProviderKind.Scryfall, "https://scryfall.com/cards/12345678-1234-1234-1234-123456789abc", "not a supported")]
    [DataRow(DeckProviderKind.Scryfall, "https://scryfall.com/user/decks/12345678-1234-1234-1234-123456789abc", "not a supported")]
    [DataRow(DeckProviderKind.Scryfall, "https://scryfall.com/@user/decks/not-a-uuid", "not a supported")]
    [DataRow(DeckProviderKind.Scryfall, "not-a-uuid", "Enter a valid Scryfall")]
    public void UrlParserRejectsUnsafeMalformedAndMismatchedInputs(
        DeckProviderKind provider,
        string? input,
        string expectedError)
    {
        var ok = DeckProviderUrlParser.TryParse(provider, input, out var reference, out var error);

        TestChecks.IsFalse(ok);
        TestChecks.IsNull(reference);
        TestChecks.Contains(expectedError, error);
    }

    [TestMethod]
    public void UrlParserRejectsOversizedInputsAndValidatesSafeEndpoints()
    {
        var ok = DeckProviderUrlParser.TryParse(
            DeckProviderKind.Moxfield,
            "https://moxfield.com/decks/" + new string('a', 500),
            out _,
            out var error);
        TestChecks.IsFalse(ok);
        TestChecks.Contains("512 characters", error);

        string[] allowed = ["api.example.com"];
        TestChecks.IsTrue(DeckProviderUrlParser.IsSafeEndpointUri(new Uri("https://api.example.com/v1/decks/1"), allowed));
        TestChecks.IsFalse(DeckProviderUrlParser.IsSafeEndpointUri(new Uri("/relative", UriKind.Relative), allowed));
        TestChecks.IsFalse(DeckProviderUrlParser.IsSafeEndpointUri(new Uri("http://api.example.com/v1"), allowed));
        TestChecks.IsFalse(DeckProviderUrlParser.IsSafeEndpointUri(new Uri("https://user@api.example.com/v1"), allowed));
        TestChecks.IsFalse(DeckProviderUrlParser.IsSafeEndpointUri(new Uri("https://api.example.com:8443/v1"), allowed));
        TestChecks.IsFalse(DeckProviderUrlParser.IsSafeEndpointUri(new Uri("https://127.0.0.1/v1"), ["127.0.0.1"]));
        TestChecks.IsFalse(DeckProviderUrlParser.IsSafeEndpointUri(new Uri("https://localhost/v1"), ["localhost"]));
        TestChecks.IsFalse(DeckProviderUrlParser.IsSafeEndpointUri(new Uri("https://other.example.com/v1"), allowed));
    }

    [TestMethod]
    public void NormalizerPreservesZonesMergesDuplicatesAndRecordsWarnings()
    {
        var payload = DeckProviderNormalizer.ParseJsonPayload("""
            {
              "name": "  Boros Angels  ",
              "format": "cOmMaNdEr",
              "cards": [
                { "name": "Avacyn, Angel of Hope", "quantity": 1, "section": "Commanders", "categories": ["Finishers"], "hasPrintingDetails": true },
                { "name": "Lightning Bolt", "quantity": 2, "section": "Mainboard" },
                { "name": "lightning bolt", "quantity": 2, "categories": ["Main", "Removal"] },
                { "name": "Fire // Ice", "quantity": 1, "section": "Sideboard" },
                { "name": "Opt", "quantity": 1, "section": null, "categories": ["Considering", "  "] },
                { "name": "Plains", "quantity": 3, "categories": null }
              ]
            }
            """);

        var imported = DeckProviderNormalizer.Normalize(payload);
        TestChecks.AreEqual("Boros Angels", imported.Deck.Name);
        TestChecks.AreEqual("Commander", imported.Deck.Format);
        TestChecks.AreEqual(10, imported.Deck.CardCount);
        TestChecks.AreEqual("Commander", imported.Deck.Cards.Single(c => c.Name == "Avacyn, Angel of Hope").Section);
        TestChecks.AreEqual(4, imported.Deck.Cards.Single(c => c.Name == "Lightning Bolt" && c.Section == "Main").Quantity);
        TestChecks.AreEqual("Sideboard", imported.Deck.Cards.Single(c => c.Name == "Fire // Ice").Section);
        TestChecks.AreEqual("Maybeboard", imported.Deck.Cards.Single(c => c.Name == "Opt").Section);
        TestChecks.AreEqual("Main", imported.Deck.Cards.Single(c => c.Name == "Plains").Section);
        TestChecks.Contains(imported.Warnings, w => w.Contains("Non-board categories"));
        TestChecks.Contains(imported.Warnings, w => w.Contains("Set/collector and foil"));
        TestChecks.Contains(imported.Warnings, w => w.Contains("Duplicate card entries"));

        var overridden = DeckProviderNormalizer.Normalize(payload with { Format = null }, " Custom Title ");
        TestChecks.AreEqual("Custom Title", overridden.Deck.Name);
        TestChecks.AreEqual("Casual 60-card", overridden.Deck.Format);

        var unsupported = DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Deck", [new ExternalDeckEntry("Lutri", 1, "Companion")], "Pioneer"));
        TestChecks.AreEqual("Other", unsupported.Deck.Format);
        TestChecks.Contains(unsupported.Warnings, w => w.Contains("Pioneer") && w.Contains("Other"));
        TestChecks.Contains(unsupported.Warnings, w => w.Contains("Companion") && w.Contains("Main"));
    }

    [TestMethod]
    public void NormalizerRejectsInvalidNamesFormatsQuantitiesConflictsAndLimits()
    {
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("", [new ExternalDeckEntry("Opt", 1)])));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Bad\nName", [new ExternalDeckEntry("Opt", 1)])));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Deck", [new ExternalDeckEntry("Opt", 1)], new string('f', 81))));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Deck", [new ExternalDeckEntry("Opt", 1)], "Format\t1")));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Deck", [])));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Deck", [new ExternalDeckEntry("", 1)])));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Deck", [new ExternalDeckEntry("Opt\t1", 1)])));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Deck", [new ExternalDeckEntry("Opt", 0)])));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Deck", [new ExternalDeckEntry("Opt", 251)])));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Deck", [
                new ExternalDeckEntry("Opt", 200, "Main"),
                new ExternalDeckEntry("opt", 51, "Mainboard")
            ])));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Deck", [
                new ExternalDeckEntry("Opt", 1, "Mainboard", ["Sideboard"])
            ])));

        var tooManyCards = Enumerable.Range(0, 1001).Select(i => new ExternalDeckEntry($"Card {i}", 1)).ToList();
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Too Large", tooManyCards)));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("[]")]
    [DataRow("{}")]
    [DataRow("{\"name\":123,\"cards\":[]}")]
    [DataRow("{\"name\":\"Deck\",\"format\":42,\"cards\":[]}")]
    [DataRow("{\"name\":\"Deck\"}")]
    [DataRow("{\"name\":\"Deck\",\"cards\":[123]}")]
    [DataRow("{\"name\":\"Deck\",\"cards\":[{\"quantity\":1}]}")]
    [DataRow("{\"name\":\"Deck\",\"cards\":[{\"name\":\"Opt\",\"quantity\":\"4\"}]}")]
    [DataRow("{\"name\":\"Deck\",\"cards\":[{\"name\":\"Opt\",\"quantity\":1,\"section\":5}]}")]
    [DataRow("{\"name\":\"Deck\",\"cards\":[{\"name\":\"Opt\",\"quantity\":1,\"categories\":\"Main\"}]}")]
    [DataRow("{\"name\":\"Deck\",\"cards\":[{\"name\":\"Opt\",\"quantity\":1,\"categories\":[123]}]}")]
    public void NormalizerJsonParserRejectsMalformedPayloads(string json) =>
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.ParseJsonPayload(json));

    [TestMethod]
    public async Task HttpTransportOmitsCredentialsBlocksRedirectsParsesRetryAfterAndCapsSize()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        HttpRequestMessage? captured = null;
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            captured = request;
            return request.RequestUri!.AbsolutePath switch
            {
                "/ok" => CreateJsonResponse("{\"ok\":true}"),
                "/redirect" => CreateRedirectResponse("https://evil.example/steal"),
                "/rate-delta" => CreateRateLimitedResponse(deltaSeconds: 12),
                "/rate-zero" => CreateRateLimitedResponse(deltaSeconds: 0),
                "/rate-date" => CreateRateLimitedResponse(date: clock.GetUtcNow().AddSeconds(45)),
                "/rate-past-date" => CreateRateLimitedResponse(date: clock.GetUtcNow().AddSeconds(-5)),
                "/rate-stalled" => CreateRateLimitedResponseWithUnreadableBody(),
                "/large" => CreateJsonResponse(new string('x', 200)),
                _ => CreateStatusResponse(HttpStatusCode.NotFound)
            };
        });

        using var client = new HttpClient(handler, disposeHandler: false);
        var transport = new HttpDeckProviderTransport(client, clock);

        var ok = await transport.GetAsync(new Uri("https://api.example.com/ok"), 1024, TimeSpan.FromSeconds(5), CancellationToken.None);
        TestChecks.AreEqual(200, ok.StatusCode);
        TestChecks.AreEqual("{\"ok\":true}", ok.Body);
        TestChecks.IsFalse(ok.Truncated);
        TestChecks.IsNull(captured!.Headers.Authorization);
        TestChecks.Contains(captured.Headers.Accept, h => h.MediaType == "application/json");
        var fetchOptionsKey = new HttpRequestOptionsKey<Dictionary<string, object>>("WebAssemblyFetchOptions");
        TestChecks.IsTrue(captured.Options.TryGetValue(fetchOptionsKey, out var fetchOptions)
            && Equals(fetchOptions["redirect"], "error"));

        var redirect = await transport.GetAsync(new Uri("https://api.example.com/redirect"), 1024, TimeSpan.FromSeconds(5), CancellationToken.None);
        TestChecks.AreEqual(302, redirect.StatusCode);
        TestChecks.AreEqual("https://evil.example/steal", redirect.RedirectLocation!.AbsoluteUri);
        TestChecks.IsNull(redirect.Body);

        var delta = await transport.GetAsync(new Uri("https://api.example.com/rate-delta"), 1024, TimeSpan.FromSeconds(5), CancellationToken.None);
        TestChecks.AreEqual(TimeSpan.FromSeconds(12), delta.RetryAfter);

        var zeroDelta = await transport.GetAsync(new Uri("https://api.example.com/rate-zero"), 1024, TimeSpan.FromSeconds(5), CancellationToken.None);
        TestChecks.AreEqual(TimeSpan.FromSeconds(1), zeroDelta.RetryAfter);

        var date = await transport.GetAsync(new Uri("https://api.example.com/rate-date"), 1024, TimeSpan.FromSeconds(5), CancellationToken.None);
        TestChecks.AreEqual(TimeSpan.FromSeconds(45), date.RetryAfter);

        var pastDate = await transport.GetAsync(new Uri("https://api.example.com/rate-past-date"), 1024, TimeSpan.FromSeconds(5), CancellationToken.None);
        TestChecks.AreEqual(TimeSpan.FromSeconds(1), pastDate.RetryAfter);

        var stalled = await transport.GetAsync(new Uri("https://api.example.com/rate-stalled"), 1024, TimeSpan.FromSeconds(5), CancellationToken.None);
        TestChecks.AreEqual(429, stalled.StatusCode);
        TestChecks.AreEqual(TimeSpan.FromSeconds(12), stalled.RetryAfter);
        TestChecks.IsNull(stalled.Body);

        var large = await transport.GetAsync(new Uri("https://api.example.com/large"), 100, TimeSpan.FromSeconds(5), CancellationToken.None);
        TestChecks.IsTrue(large.Truncated);
        TestChecks.IsNull(large.Body);

        var missing = await transport.GetAsync(new Uri("https://api.example.com/missing"), 1024, TimeSpan.FromSeconds(5), CancellationToken.None);
        TestChecks.AreEqual(404, missing.StatusCode);
        TestChecks.IsNull(missing.Body);
    }

    [TestMethod]
    public async Task HttpTransportCancelsStalledHeadersOnTimeoutAndCallerCancellation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observedToken = default;
        using var handler = new AsyncStubHttpMessageHandler(async (_, ct) =>
        {
            observedToken = ct;
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return CreateStatusResponse(HttpStatusCode.OK);
        });
        using var client = new HttpClient(handler, disposeHandler: false);
        var transport = new HttpDeckProviderTransport(client);

        using var nonCancelledCaller = new CancellationTokenSource();
        await TestChecks.ThrowsAsync<TaskCanceledException>(() =>
            transport.GetAsync(new Uri("https://api.example.com/stalled-headers"), 1024, TimeSpan.FromMilliseconds(40), nonCancelledCaller.Token));
        TestChecks.IsTrue(started.Task.IsCompleted);
        TestChecks.IsTrue(observedToken.IsCancellationRequested);
        TestChecks.IsFalse(nonCancelledCaller.IsCancellationRequested);

        started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        observedToken = default;
        using var callerCts = new CancellationTokenSource();
        var pending = transport.GetAsync(new Uri("https://api.example.com/stalled-headers"), 1024, TimeSpan.FromSeconds(10), callerCts.Token);
        await started.Task;
        TestChecks.IsFalse(observedToken.IsCancellationRequested);
        callerCts.Cancel();

        await TestChecks.ThrowsAsync<TaskCanceledException>(() => pending);
        TestChecks.IsTrue(observedToken.IsCancellationRequested);
        TestChecks.IsTrue(callerCts.IsCancellationRequested);
    }

    [TestMethod]
    public async Task HttpTransportCancelsStalledSuccessBodyOnTimeoutAndCallerCancellation()
    {
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observedReadToken = default;
        using var handler = new AsyncStubHttpMessageHandler((_, _) =>
            Task.FromResult(CreateStalledSuccessResponse(token =>
            {
                observedReadToken = token;
                readStarted.TrySetResult();
            })));
        using var client = new HttpClient(handler, disposeHandler: false);
        var transport = new HttpDeckProviderTransport(client);

        using var nonCancelledCaller = new CancellationTokenSource();
        await TestChecks.ThrowsAsync<TaskCanceledException>(() =>
            transport.GetAsync(new Uri("https://api.example.com/stalled-body"), 1024, TimeSpan.FromMilliseconds(40), nonCancelledCaller.Token));
        TestChecks.IsTrue(readStarted.Task.IsCompleted);
        TestChecks.IsTrue(observedReadToken.IsCancellationRequested);
        TestChecks.IsFalse(nonCancelledCaller.IsCancellationRequested);

        readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        observedReadToken = default;
        using var callerCts = new CancellationTokenSource();
        var pending = transport.GetAsync(new Uri("https://api.example.com/stalled-body"), 1024, TimeSpan.FromSeconds(10), callerCts.Token);
        await readStarted.Task;
        TestChecks.IsFalse(observedReadToken.IsCancellationRequested);
        callerCts.Cancel();

        await TestChecks.ThrowsAsync<TaskCanceledException>(() => pending);
        TestChecks.IsTrue(observedReadToken.IsCancellationRequested);
        TestChecks.IsTrue(callerCts.IsCancellationRequested);
    }

    [TestMethod]
    public async Task DefaultServiceReportsUnavailableProvidersWithoutMakingNetworkRequests()
    {
        var transportCalls = 0;
        var transport = new StubTransport((_, _) =>
        {
            transportCalls++;
            throw new InvalidOperationException("Transport must not be invoked when providers are disabled.");
        });
        var service = new ExternalDeckImportService(transport, []);

        var providers = service.GetProviders();
        TestChecks.AreEqual(3, providers.Count);
        TestChecks.All(providers, provider => TestChecks.IsFalse(provider.IsDirectImportAvailable));
        TestChecks.AreEqual(3, ExternalDeckImportService.CreateDefault().GetProviders().Count);
        using var explicitClient = new HttpClient();
        TestChecks.AreEqual(3, ExternalDeckImportService.CreateDefault(explicitClient).GetProviders().Count);

        var moxfield = await service.FetchPreviewAsync(DeckProviderKind.Moxfield, "https://moxfield.com/decks/AbCdEf_12345");
        var archidekt = await service.FetchPreviewAsync(DeckProviderKind.Archidekt, "https://archidekt.com/decks/123456");
        var scryfall = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, $"https://scryfall.com/decks/{ScryfallUuid}");

        TestChecks.AreEqual(ExternalDeckImportErrorKind.ProviderUnavailable, moxfield.ErrorKind);
        TestChecks.AreEqual(ExternalDeckImportErrorKind.ProviderUnavailable, archidekt.ErrorKind);
        TestChecks.AreEqual(ExternalDeckImportErrorKind.ProviderUnavailable, scryfall.ErrorKind);
        TestChecks.Contains("paste or file import", moxfield.ErrorMessage!);
        TestChecks.AreEqual(0, transportCalls);
    }

    [TestMethod]
    public async Task ServiceHandlesEnabledAdapterSuccessRateLimitCooldownAndAllFailureModes()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        var calls = 0;
        Func<Uri, CancellationToken, Task<DeckProviderHttpResponse>> behavior = (_, _) =>
            Task.FromResult(new DeckProviderHttpResponse(200, """
                {
                  "name": "Angels",
                  "cards": [
                    { "name": "Avacyn, Angel of Hope", "quantity": 1, "section": "Commander" },
                    { "name": "Swords to Plowshares", "quantity": 1, "section": "Main" }
                  ]
                }
                """));

        var transport = new StubTransport((uri, ct) =>
        {
            calls++;
            return behavior(uri, ct);
        });
        var adapter = new StubProviderAdapter(DeckProviderKind.Scryfall, enabled: true);
        var service = new ExternalDeckImportService(transport, [adapter], clock);

        TestChecks.IsTrue(service.GetProviders().Single(p => p.Kind == DeckProviderKind.Scryfall).IsDirectImportAvailable);

        var ok = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
        TestChecks.IsTrue(ok.Succeeded);
        TestChecks.AreEqual("Angels", ok.Import!.Deck.Name);
        TestChecks.AreEqual(2, ok.Import.Deck.CardCount);

        // Rate limit enforces local cooldown until clock advances.
        behavior = (_, _) => Task.FromResult(new DeckProviderHttpResponse(429, null, RetryAfter: TimeSpan.FromSeconds(500)));
        var limited = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
        TestChecks.AreEqual(ExternalDeckImportErrorKind.RateLimited, limited.ErrorKind);
        TestChecks.AreEqual(TimeSpan.FromSeconds(500), limited.RetryAfter);

        var callsBeforeCooldownRetry = calls;
        var blockedDuringCooldown = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
        TestChecks.AreEqual(ExternalDeckImportErrorKind.RateLimited, blockedDuringCooldown.ErrorKind);
        TestChecks.AreEqual(callsBeforeCooldownRetry, calls);

        clock.Advance(TimeSpan.FromSeconds(301));
        var stillLimited = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
        TestChecks.AreEqual(TimeSpan.FromSeconds(199), stillLimited.RetryAfter);
        clock.Advance(TimeSpan.FromSeconds(199));

        // 429 without Retry-After uses the default 30s cooldown; zero Retry-After clamps to 1s.
        behavior = (_, _) => Task.FromResult(new DeckProviderHttpResponse(429, null));
        var defaultLimited = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
        TestChecks.AreEqual(ExternalDeckImportService.DefaultRateLimitCooldown, defaultLimited.RetryAfter);
        clock.Advance(TimeSpan.FromSeconds(31));

        behavior = (_, _) => Task.FromResult(new DeckProviderHttpResponse(429, null, RetryAfter: TimeSpan.Zero));
        var minLimited = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
        TestChecks.AreEqual(TimeSpan.FromSeconds(1), minLimited.RetryAfter);
        clock.Advance(TimeSpan.FromSeconds(2));

        var extremeCalls = 0;
        var extremeService = new ExternalDeckImportService(
            new StubTransport((_, _) =>
            {
                extremeCalls++;
                return Task.FromResult(new DeckProviderHttpResponse(429, null, RetryAfter: TimeSpan.MaxValue));
            }),
            [new StubProviderAdapter(DeckProviderKind.Scryfall, enabled: true)],
            clock);
        var extremeLimit = await extremeService.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
        TestChecks.AreEqual(TimeSpan.MaxValue, extremeLimit.RetryAfter);
        clock.Advance(TimeSpan.FromDays(1));
        var extremeCooldown = await extremeService.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
        TestChecks.AreEqual(TimeSpan.MaxValue - TimeSpan.FromDays(1), extremeCooldown.RetryAfter);
        TestChecks.AreEqual(1, extremeCalls);

        // Redirect blocked.
        behavior = (_, _) => Task.FromResult(new DeckProviderHttpResponse(302, null, new Uri("https://other.example/deck")));
        var redirect = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
        TestChecks.AreEqual(ExternalDeckImportErrorKind.RedirectBlocked, redirect.ErrorKind);

        // Not found / private.
        foreach (var status in new[] { 401, 403, 404 })
        {
            behavior = (_, _) => Task.FromResult(new DeckProviderHttpResponse(status, null));
            var denied = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
            TestChecks.AreEqual(ExternalDeckImportErrorKind.NotFoundOrPrivate, denied.ErrorKind);
        }

        // Unexpected 5xx and HttpRequestException.
        behavior = (_, _) => Task.FromResult(new DeckProviderHttpResponse(503, null));
        var serverError = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
        TestChecks.AreEqual(ExternalDeckImportErrorKind.NetworkError, serverError.ErrorKind);

        behavior = (_, _) => throw new HttpRequestException("CORS blocked");
        var networkError = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
        TestChecks.AreEqual(ExternalDeckImportErrorKind.NetworkError, networkError.ErrorKind);

        // Timeout vs caller cancellation.
        behavior = (_, _) => throw new TaskCanceledException("Timed out");
        var timeout = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
        TestChecks.AreEqual(ExternalDeckImportErrorKind.Timeout, timeout.ErrorKind);

        using var callerCts = new CancellationTokenSource();
        callerCts.Cancel();
        behavior = (_, ct) => Task.FromCanceled<DeckProviderHttpResponse>(ct);
        await TestChecks.ThrowsAsync<TaskCanceledException>(() =>
            service.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid, cancellationToken: callerCts.Token));

        // Oversized response.
        behavior = (_, _) => Task.FromResult(new DeckProviderHttpResponse(200, null, Truncated: true));
        var tooLarge = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
        TestChecks.AreEqual(ExternalDeckImportErrorKind.ResponseTooLarge, tooLarge.ErrorKind);

        // Malformed JSON payload.
        behavior = (_, _) => Task.FromResult(new DeckProviderHttpResponse(200, "{broken json"));
        var malformed = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, ScryfallUuid);
        TestChecks.AreEqual(ExternalDeckImportErrorKind.MalformedPayload, malformed.ErrorKind);

        // Unsafe adapter endpoint is blocked before calling transport.
        var unsafeAdapter = new StubProviderAdapter(
            DeckProviderKind.Moxfield,
            enabled: true,
            endpointOverride: new Uri("http://insecure.example/decks/1"));
        var unsafeService = new ExternalDeckImportService(transport, [unsafeAdapter], clock);
        var callsBeforeUnsafe = calls;
        var blocked = await unsafeService.FetchPreviewAsync(DeckProviderKind.Moxfield, "AbCdEf_12345");
        TestChecks.AreEqual(ExternalDeckImportErrorKind.InvalidInput, blocked.ErrorKind);
        TestChecks.AreEqual(callsBeforeUnsafe, calls);

        // Invalid input returns InvalidInput without hitting transport.
        var invalid = await service.FetchPreviewAsync(DeckProviderKind.Scryfall, "not-a-uuid");
        TestChecks.AreEqual(ExternalDeckImportErrorKind.InvalidInput, invalid.ErrorKind);
    }

    [TestMethod]
    public void ComponentRequiresReviewConfirmationPreservesExistingDecksAndRetriesSaveFailure()
    {
        using var context = new BunitContext();
        var transport = new StubTransport((_, _) => Task.FromResult(new DeckProviderHttpResponse(200, """
            {
              "name": "Service Deck",
              "cards": [
                { "name": "Avacyn, Angel of Hope", "quantity": 1, "section": "Commander", "hasPrintingDetails": true },
                { "name": "Plains", "quantity": 3, "section": "Main", "categories": ["Land"] }
              ]
            }
            """)));
        var service = new ExternalDeckImportService(transport, [new StubProviderAdapter(DeckProviderKind.Scryfall, enabled: true)]);
        context.Services.AddSingleton(service);

        var saved = new List<Deck> { new() { Name = "Existing Deck" } };
        var attempts = 0;
        var component = context.Render<ExternalDeckImport>(ps => ps
            .Add(p => p.OnImport, EventCallback.Factory.Create<Deck>(this, deck =>
            {
                if (attempts++ == 0)
                {
                    throw new JSException("Quota exceeded");
                }

                saved.Add(deck);
            })));

        // Moxfield is unavailable by default; valid ID surfaces fallback note without writing storage.
        component.Find("[aria-label='Public deck URL or ID']").Change("AbCdEf_12345");
        Button(component, "Fetch deck preview").Click();
        TestChecks.Contains("Direct browser import is unavailable", component.Markup);
        TestChecks.Single(saved);

        // Switch to enabled Scryfall adapter and fetch preview.
        component.Find("[aria-label='Deck service']").Change(nameof(DeckProviderKind.Scryfall));
        component.Find("[aria-label='Public deck URL or ID']").Change($"https://scryfall.com/decks/{ScryfallUuid}");
        component.Find("[aria-label='Optional deck name override']").Change("Reviewed Angels");
        Button(component, "Fetch deck preview").Click();

        TestChecks.Contains("Review: Reviewed Angels · 4 cards", component.Markup);
        TestChecks.Contains("1 × Avacyn, Angel of Hope · Commander", component.Markup);
        TestChecks.Contains("3 × Plains · Main", component.Markup);
        TestChecks.Contains("Non-board categories", component.Markup);
        TestChecks.IsTrue(Button(component, "Import reviewed service deck").HasAttribute("disabled"));
        TestChecks.Single(saved);

        // Editing input invalidates preview and confirmation.
        component.Find("input[type=checkbox]").Change(true);
        component.Find("[aria-label='Optional deck name override']").Change("Reviewed Angels v2");
        TestChecks.Empty(component.FindAll("ul[aria-label='Service deck preview']"));
        Button(component, "Fetch deck preview").Click();
        TestChecks.IsTrue(Button(component, "Import reviewed service deck").HasAttribute("disabled"));

        // Confirm import: first save attempt fails and preserves review; second succeeds.
        component.Find("input[type=checkbox]").Change(true);
        Button(component, "Import reviewed service deck").Click();
        TestChecks.Contains("Could not save the imported deck", component.Markup);
        TestChecks.Contains("Review: Reviewed Angels v2", component.Markup);
        TestChecks.Single(saved);

        Button(component, "Import reviewed service deck").Click();
        TestChecks.AreEqual(2, saved.Count);
        TestChecks.AreEqual("Reviewed Angels v2", saved[1].Name);
        TestChecks.AreEqual(4, saved[1].CardCount);
        TestChecks.Contains("Service deck imported as a new deck.", component.Markup);
        TestChecks.Empty(component.FindAll("ul[aria-label='Service deck preview']"));
    }

    [TestMethod]
    public async Task ComponentDiscardsPreviewWhenInputsChangeDuringFetch()
    {
        using var context = new BunitContext();
        var pendingResponse = new TaskCompletionSource<DeckProviderHttpResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ExternalDeckImportService(
            new StubTransport((_, _) => pendingResponse.Task),
            [new StubProviderAdapter(DeckProviderKind.Scryfall, enabled: true)]);
        context.Services.AddSingleton(service);

        var component = context.Render<ExternalDeckImport>();
        component.Find("[aria-label='Deck service']").Change(nameof(DeckProviderKind.Scryfall));
        component.Find("[aria-label='Public deck URL or ID']").Change(ScryfallUuid);
        component.Find("[aria-label='Optional deck name override']").Change("Old name");

        var fetchTask = component.FindAll("button").Single(button => button.TextContent.Contains("Fetch deck preview"))
            .ClickAsync();
        component.Find("[aria-label='Public deck URL or ID']").Change($"https://scryfall.com/decks/{ScryfallUuid}");
        component.Find("[aria-label='Deck service']").Change(nameof(DeckProviderKind.Archidekt));
        component.Find("[aria-label='Optional deck name override']").Change("New name");

        pendingResponse.SetResult(new DeckProviderHttpResponse(200, """
            {
              "name": "Old provider deck",
              "cards": [{ "name": "Plains", "quantity": 1 }]
            }
            """));
        await fetchTask;

        TestChecks.DoesNotContain("Review:", component.Markup);
        TestChecks.DoesNotContain("Old name", component.Markup);
    }

    [TestMethod]
    public void PagesProxyAdapterEnforcesOriginSafetyProviderAllowlistAndStatusParsing()
    {
        var origin = new Uri("https://spellbook-ag4.pages.dev/");
        TestChecks.IsTrue(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(origin));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(null));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(new Uri("/api", UriKind.Relative)));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(new Uri("http://spellbook-ag4.pages.dev/")));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(new Uri("https://user@spellbook-ag4.pages.dev/")));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(new Uri("https://spellbook-ag4.pages.dev:8443/")));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(new Uri("https://localhost/")));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(new Uri("https://127.0.0.1/")));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(new Uri("https://printer.local/")));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(new Uri("https://metadata.internal/")));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(new Uri("https://app.localhost/")));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(new Uri("https://intranet/")));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(new Uri("https://spellbook-ag4.pages.dev./")));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(new Uri("https://spellbook-ag4.pages.dev/sub")));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(new Uri("https://spellbook-ag4.pages.dev/?a=1")));
        TestChecks.IsFalse(PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(new Uri("https://spellbook-ag4.pages.dev/#frag")));

        TestChecks.Throws<ArgumentException>(() =>
            new PagesProxyDeckProviderAdapter(DeckProviderKind.Moxfield, new Uri("http://spellbook-ag4.pages.dev/"), true));

        var moxfield = new PagesProxyDeckProviderAdapter(DeckProviderKind.Moxfield, origin, isEnabled: true);
        var archidekt = new PagesProxyDeckProviderAdapter(DeckProviderKind.Archidekt, origin, isEnabled: true);
        var scryfall = new PagesProxyDeckProviderAdapter(DeckProviderKind.Scryfall, origin, isEnabled: true);

        TestChecks.IsTrue(moxfield.IsEnabled);
        TestChecks.IsFalse(archidekt.IsEnabled);
        TestChecks.IsFalse(scryfall.IsEnabled);
        TestChecks.AreEqual("spellbook-ag4.pages.dev", moxfield.AllowedApiHosts.Single());

        var reference = new DeckProviderReference(DeckProviderKind.Moxfield, "AbCdEf_12345", "https://moxfield.com/decks/AbCdEf_12345");
        var endpoint = moxfield.BuildEndpoint(reference);
        TestChecks.AreEqual("https://spellbook-ag4.pages.dev/api/deck-import?provider=moxfield&id=AbCdEf_12345", endpoint.AbsoluteUri);
        TestChecks.Throws<ArgumentException>(() =>
            moxfield.BuildEndpoint(new DeckProviderReference(DeckProviderKind.Archidekt, "123456", "https://archidekt.com/decks/123456")));

        var parsedEnabled = PagesProxyDeckProviderAdapter.ParseProxyAvailability("""
            {
              "proxyEnabled": true,
              "providers": {
                "moxfield": { "enabled": true },
                "archidekt": { "enabled": true },
                "scryfall": { "enabled": true }
              }
            }
            """);
        TestChecks.AreEqual(DeckProviderKind.Moxfield, parsedEnabled.Single());

        foreach (var disabledJson in new[]
        {
            "",
            "not-json",
            "[]",
            """{"proxyEnabled":false,"providers":{"moxfield":{"enabled":true}}}""",
            """{"proxyEnabled":true,"providers":"bad"}""",
            """{"proxyEnabled":true,"providers":{"moxfield":false}}""",
            """{"proxyEnabled":true,"providers":{"moxfield":{"enabled":false}}}"""
        })
        {
            TestChecks.Empty(PagesProxyDeckProviderAdapter.ParseProxyAvailability(disabledJson));
        }
    }

    [TestMethod]
    public async Task ServicePagesProxyFactoryAndAvailabilityRefreshFailClosedAndFetchThroughProxy()
    {
        var origin = new Uri("https://spellbook-ag4.pages.dev/");

        // Default CreateWithPagesProxy with no enabledProviders keeps all providers disabled.
        var defaultProxy = ExternalDeckImportService.CreateWithPagesProxy(null, origin);
        TestChecks.All(defaultProxy.GetProviders(), p => TestChecks.IsFalse(p.IsDirectImportAvailable));

        // Explicit Moxfield enable routes through /api/deck-import; Archidekt remains disabled.
        Uri? requestedUri = null;
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            requestedUri = request.RequestUri;
            return CreateJsonResponse("""
                {
                  "name": "Proxy Angels",
                  "format": "Commander",
                  "cards": [
                    { "name": "Avacyn, Angel of Hope", "quantity": 1, "section": "Commander", "hasPrintingDetails": true }
                  ]
                }
                """);
        });
        using var client = new HttpClient(handler, disposeHandler: false);
        var proxyService = ExternalDeckImportService.CreateWithPagesProxy(
            client,
            origin,
            [DeckProviderKind.Moxfield, DeckProviderKind.Archidekt]);

        var moxDescriptor = proxyService.GetProviders().Single(p => p.Kind == DeckProviderKind.Moxfield);
        TestChecks.IsTrue(moxDescriptor.IsDirectImportAvailable);
        TestChecks.Contains("Pages proxy", moxDescriptor.AvailabilitySummary);
        TestChecks.IsFalse(proxyService.GetProviders().Single(p => p.Kind == DeckProviderKind.Archidekt).IsDirectImportAvailable);

        var fetched = await proxyService.FetchPreviewAsync(DeckProviderKind.Moxfield, "https://moxfield.com/decks/AbCdEf_12345");
        TestChecks.IsTrue(fetched.Succeeded);
        TestChecks.AreEqual("Proxy Angels", fetched.Import!.Deck.Name);
        TestChecks.AreEqual("https://spellbook-ag4.pages.dev/api/deck-import?provider=moxfield&id=AbCdEf_12345", requestedUri!.AbsoluteUri);

        // RefreshProxyAvailabilityAsync enables only approved providers and fails closed on every error mode.
        var transportCalls = 0;
        Func<Uri, CancellationToken, Task<DeckProviderHttpResponse>> statusBehavior = (_, _) =>
            Task.FromResult(new DeckProviderHttpResponse(200, """
                {
                  "proxyEnabled": true,
                  "providers": {
                    "moxfield": { "enabled": true },
                    "archidekt": { "enabled": true }
                  }
                }
                """));
        var refreshService = new ExternalDeckImportService(
            new StubTransport((uri, ct) =>
            {
                transportCalls++;
                return statusBehavior(uri, ct);
            }),
            []);

        var active = await refreshService.RefreshProxyAvailabilityAsync(origin);
        TestChecks.AreEqual(DeckProviderKind.Moxfield, active.Single());
        TestChecks.IsTrue(refreshService.GetProviders().Single(p => p.Kind == DeckProviderKind.Moxfield).IsDirectImportAvailable);

        // 404 static-only deploy disables proxy adapters.
        statusBehavior = (_, _) => Task.FromResult(new DeckProviderHttpResponse(404, null));
        TestChecks.Empty(await refreshService.RefreshProxyAvailabilityAsync(origin));
        TestChecks.IsFalse(refreshService.GetProviders().Single(p => p.Kind == DeckProviderKind.Moxfield).IsDirectImportAvailable);

        // Re-enable, then verify truncated response, network error, timeout, and unsafe origin all fail closed.
        statusBehavior = (_, _) => Task.FromResult(new DeckProviderHttpResponse(200, """{"proxyEnabled":true,"providers":{"moxfield":{"enabled":true}}}"""));
        TestChecks.Single(await refreshService.RefreshProxyAvailabilityAsync(origin));

        statusBehavior = (_, _) => Task.FromResult(new DeckProviderHttpResponse(200, null, Truncated: true));
        TestChecks.Empty(await refreshService.RefreshProxyAvailabilityAsync(origin));

        statusBehavior = (_, _) => Task.FromResult(new DeckProviderHttpResponse(200, """{"proxyEnabled":true,"providers":{"moxfield":{"enabled":true}}}"""));
        TestChecks.Single(await refreshService.RefreshProxyAvailabilityAsync(origin));
        statusBehavior = (_, _) => throw new HttpRequestException("Offline");
        TestChecks.Empty(await refreshService.RefreshProxyAvailabilityAsync(origin));

        statusBehavior = (_, _) => Task.FromResult(new DeckProviderHttpResponse(200, """{"proxyEnabled":true,"providers":{"moxfield":{"enabled":true}}}"""));
        TestChecks.Single(await refreshService.RefreshProxyAvailabilityAsync(origin));
        statusBehavior = (_, _) => throw new TaskCanceledException("Timeout");
        TestChecks.Empty(await refreshService.RefreshProxyAvailabilityAsync(origin));

        statusBehavior = (_, _) => Task.FromResult(new DeckProviderHttpResponse(200, """{"proxyEnabled":true,"providers":{"moxfield":{"enabled":true}}}"""));
        TestChecks.Single(await refreshService.RefreshProxyAvailabilityAsync(origin));
        var callsBeforeUnsafe = transportCalls;
        TestChecks.Empty(await refreshService.RefreshProxyAvailabilityAsync(new Uri("http://localhost/")));
        TestChecks.AreEqual(callsBeforeUnsafe, transportCalls);
        TestChecks.IsFalse(refreshService.GetProviders().Single(p => p.Kind == DeckProviderKind.Moxfield).IsDirectImportAvailable);

        // Caller cancellation propagates.
        using var callerCts = new CancellationTokenSource();
        callerCts.Cancel();
        statusBehavior = (_, ct) => Task.FromCanceled<DeckProviderHttpResponse>(ct);
        await TestChecks.ThrowsAsync<TaskCanceledException>(() =>
            refreshService.RefreshProxyAvailabilityAsync(origin, callerCts.Token));
    }

    [TestMethod]
    public async Task CreateWithPagesProxyFallsBackToDisabledLocalServiceForUnsafeOrigins()
    {
        var requests = new List<Uri>();
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            requests.Add(request.RequestUri!);
            return CreateJsonResponse("""{"proxyEnabled":true,"providers":{"moxfield":{"enabled":true}}}""");
        });
        using var client = new HttpClient(handler, disposeHandler: false);

        foreach (var unsafeOrigin in new Uri?[]
        {
            null,
            new Uri("http://localhost:5000/"),
            new Uri("http://127.0.0.1:4173/"),
            new Uri("https://localhost:5001/"),
            new Uri("https://jamula.github.io/Spellbook/")
        })
        {
            var service = ExternalDeckImportService.CreateWithPagesProxy(
                client,
                unsafeOrigin,
                [DeckProviderKind.Moxfield]);
            TestChecks.IsNull(service.ProxyOrigin);
            TestChecks.All(service.GetProviders(), provider => TestChecks.IsFalse(provider.IsDirectImportAvailable));
            TestChecks.Empty(await service.RefreshProxyAvailabilityAsync());
        }

        var directUnsafe = new ExternalDeckImportService(
            new StubTransport((uri, _) =>
            {
                requests.Add(uri);
                return Task.FromResult(new DeckProviderHttpResponse(200, """{"proxyEnabled":true,"providers":{"moxfield":{"enabled":true}}}"""));
            }),
            [],
            proxyOrigin: new Uri("http://localhost/"));
        TestChecks.IsNull(directUnsafe.ProxyOrigin);
        TestChecks.Empty(await directUnsafe.RefreshProxyAvailabilityAsync());
        TestChecks.Empty(requests);

        var safeOrigin = new Uri("https://spellbook-ag4.pages.dev/");
        var safeService = ExternalDeckImportService.CreateWithPagesProxy(client, safeOrigin);
        TestChecks.AreEqual(safeOrigin, safeService.ProxyOrigin);
        TestChecks.All(safeService.GetProviders(), provider => TestChecks.IsFalse(provider.IsDirectImportAvailable));

        var enabled = await safeService.RefreshProxyAvailabilityAsync();
        TestChecks.AreEqual(DeckProviderKind.Moxfield, enabled.Single());
        TestChecks.Single(requests);
        TestChecks.AreEqual("https://spellbook-ag4.pages.dev/api/deck-import", requests[0].AbsoluteUri);
        TestChecks.IsTrue(safeService.GetProviders().Single(p => p.Kind == DeckProviderKind.Moxfield).IsDirectImportAvailable);
    }

    private static AngleSharp.Dom.IElement Button<T>(IRenderedComponent<T> component, string text)
        where T : IComponent =>
        component.FindAll("button").Single(b => b.TextContent == text);

    private static HttpResponseMessage CreateJsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static HttpResponseMessage CreateStatusResponse(HttpStatusCode statusCode) =>
        new(statusCode);

    private static HttpResponseMessage CreateStalledSuccessResponse(Action<CancellationToken> onRead) =>
        new(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingReadStream(onRead))
        };

    private static HttpResponseMessage CreateRedirectResponse(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location);
        return response;
    }

    private static HttpResponseMessage CreateRateLimitedResponse(int? deltaSeconds = null, DateTimeOffset? date = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = deltaSeconds.HasValue
            ? new RetryConditionHeaderValue(TimeSpan.FromSeconds(deltaSeconds.Value))
            : new RetryConditionHeaderValue(date!.Value);
        return response;
    }

    private static HttpResponseMessage CreateRateLimitedResponseWithUnreadableBody()
    {
        var response = CreateRateLimitedResponse(deltaSeconds: 12);
        response.Content = new StreamContent(new ThrowOnReadStream());
        return response;
    }

    private sealed class ThrowOnReadStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new InvalidOperationException("The response body must not be read."));
    }

    private sealed class StallingReadStream(Action<CancellationToken> onRead) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onRead(cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class AsyncStubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        private readonly List<HttpResponseMessage> responses = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await handler(request, cancellationToken);
            responses.Add(response);
            return response;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var response in responses)
                {
                    response.Dispose();
                }

                responses.Clear();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        private readonly List<HttpResponseMessage> responses = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = handler(request, cancellationToken);
            responses.Add(response);
            return Task.FromResult(response);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var response in responses)
                {
                    response.Dispose();
                }

                responses.Clear();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class StubTransport(Func<Uri, CancellationToken, Task<DeckProviderHttpResponse>> handler)
        : IDeckProviderTransport
    {
        public Task<DeckProviderHttpResponse> GetAsync(
            Uri endpoint,
            int maxBytes,
            TimeSpan timeout,
            CancellationToken cancellationToken) =>
            handler(endpoint, cancellationToken);
    }

    private sealed class StubProviderAdapter(
        DeckProviderKind provider,
        bool enabled,
        Uri? endpointOverride = null) : IDeckProviderAdapter
    {
        public DeckProviderKind Provider { get; } = provider;
        public bool IsEnabled { get; } = enabled;
        public IReadOnlyList<string> AllowedApiHosts => ["api.scryfall.com", "api.moxfield.com", "archidekt.com"];

        public Uri BuildEndpoint(DeckProviderReference reference) =>
            endpointOverride ?? new Uri($"https://api.scryfall.com/decks/{Uri.EscapeDataString(reference.DeckId)}");

        public ExternalDeckPayload ParseResponse(string responseBody, DeckProviderReference reference) =>
            DeckProviderNormalizer.ParseJsonPayload(responseBody);
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset current = start;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan delta) => current += delta;
    }
}
