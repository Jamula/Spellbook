using System.Net;
using System.Text;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spellbook.Components;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class ExternalDeckImportComponentTests
{
    private const string ScryfallUuidOne = "11111111-2222-3333-4444-555555555555";
    private const string ScryfallUuidTwo = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";

    [TestMethod]
    public async Task ChangingInputsDuringDelayedFetchReenablesFetchCancelsAndDiscardsStaleResult()
    {
        using var context = new BunitContext();
        var calls = new List<(TaskCompletionSource<DeckProviderHttpResponse> Response, CancellationToken Token)>();
        var transport = new StubTransport((_, token) =>
        {
            var tcs = new TaskCompletionSource<DeckProviderHttpResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            calls.Add((tcs, token));
            if (calls.Count == 3)
            {
                token.Register(() => tcs.TrySetCanceled(token));
            }

            return tcs.Task;
        });
        var service = new ExternalDeckImportService(
            transport,
            [
                new StubProviderAdapter(DeckProviderKind.Scryfall, enabled: true),
                new StubProviderAdapter(DeckProviderKind.Archidekt, enabled: true)
            ]);
        context.Services.AddSingleton(service);

        var component = context.Render<ExternalDeckImport>();
        component.Find("[aria-label='Deck service']").Change(nameof(DeckProviderKind.Scryfall));
        component.Find("[aria-label='Public deck URL or ID']").Change(ScryfallUuidOne);

        // 1. Changing URL while a delayed success response is pending re-enables fetching and discards stale preview.
        var urlFetchTask = FetchButton(component).ClickAsync();
        TestChecks.AreEqual(1, calls.Count);
        TestChecks.IsTrue(FetchButton(component).HasAttribute("disabled"));
        TestChecks.AreEqual("Fetching deck…", FetchButton(component).TextContent);
        TestChecks.IsFalse(calls[0].Token.IsCancellationRequested);

        component.Find("[aria-label='Public deck URL or ID']").Change(ScryfallUuidTwo);
        TestChecks.IsTrue(calls[0].Token.IsCancellationRequested);
        TestChecks.IsFalse(FetchButton(component).HasAttribute("disabled"));
        TestChecks.AreEqual("Fetch deck preview", FetchButton(component).TextContent);

        calls[0].Response.SetResult(DeckResponse("Stale URL Deck", "Island", 4));
        await urlFetchTask;

        TestChecks.DoesNotContain("Review:", component.Markup);
        TestChecks.DoesNotContain("Stale URL Deck", component.Markup);
        TestChecks.Empty(component.FindAll("[role='status']"));
        TestChecks.IsFalse(FetchButton(component).HasAttribute("disabled"));

        // 2. Changing deck name override while a delayed failure is pending re-enables fetching and discards stale error.
        var nameFetchTask = FetchButton(component).ClickAsync();
        TestChecks.AreEqual(2, calls.Count);
        TestChecks.IsTrue(FetchButton(component).HasAttribute("disabled"));

        component.Find("[aria-label='Optional deck name override']").Change("Updated Deck Name");
        TestChecks.IsTrue(calls[1].Token.IsCancellationRequested);
        TestChecks.IsFalse(FetchButton(component).HasAttribute("disabled"));

        calls[1].Response.SetResult(new DeckProviderHttpResponse(500, null));
        await nameFetchTask;

        TestChecks.DoesNotContain("Review:", component.Markup);
        TestChecks.Empty(component.FindAll("[role='status']"));
        TestChecks.IsFalse(FetchButton(component).HasAttribute("disabled"));

        // 3. Changing provider cancels an in-flight request that observes CancellationToken without throwing.
        var providerFetchTask = FetchButton(component).ClickAsync();
        TestChecks.AreEqual(3, calls.Count);
        TestChecks.IsTrue(FetchButton(component).HasAttribute("disabled"));

        component.Find("[aria-label='Deck service']").Change(nameof(DeckProviderKind.Archidekt));
        TestChecks.IsTrue(calls[2].Token.IsCancellationRequested);
        TestChecks.IsFalse(FetchButton(component).HasAttribute("disabled"));

        await providerFetchTask;

        TestChecks.DoesNotContain("Review:", component.Markup);
        TestChecks.Empty(component.FindAll("[role='status']"));
        TestChecks.IsFalse(FetchButton(component).HasAttribute("disabled"));
    }

    [TestMethod]
    public async Task SecondFetchAfterInputChangeDisplaysOnlySecondPreviewEvenWhenFirstResolvesLater()
    {
        using var context = new BunitContext();
        var calls = new List<(TaskCompletionSource<DeckProviderHttpResponse> Response, CancellationToken Token)>();
        var transport = new StubTransport((_, token) =>
        {
            var tcs = new TaskCompletionSource<DeckProviderHttpResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            calls.Add((tcs, token));
            return tcs.Task;
        });
        var service = new ExternalDeckImportService(
            transport,
            [new StubProviderAdapter(DeckProviderKind.Scryfall, enabled: true)]);
        context.Services.AddSingleton(service);

        var component = context.Render<ExternalDeckImport>();
        component.Find("[aria-label='Deck service']").Change(nameof(DeckProviderKind.Scryfall));
        component.Find("[aria-label='Public deck URL or ID']").Change(ScryfallUuidOne);
        component.Find("[aria-label='Optional deck name override']").Change("First Override");

        // Start fetch 1, then change inputs and start fetch 2 before fetch 1 resolves.
        var firstFetch = FetchButton(component).ClickAsync();
        TestChecks.AreEqual(1, calls.Count);
        TestChecks.IsTrue(FetchButton(component).HasAttribute("disabled"));

        component.Find("[aria-label='Public deck URL or ID']").Change(ScryfallUuidTwo);
        component.Find("[aria-label='Optional deck name override']").Change("Second Override");
        TestChecks.IsTrue(calls[0].Token.IsCancellationRequested);
        TestChecks.IsFalse(FetchButton(component).HasAttribute("disabled"));

        var secondFetch = FetchButton(component).ClickAsync();
        TestChecks.AreEqual(2, calls.Count);
        TestChecks.IsTrue(FetchButton(component).HasAttribute("disabled"));
        TestChecks.IsFalse(calls[1].Token.IsCancellationRequested);

        // Fetch 2 resolves first and displays its preview.
        calls[1].Response.SetResult(DeckResponse("Second Service Deck", "Forest", 2));
        await secondFetch;

        TestChecks.Contains("Review: Second Override · 2 cards", component.Markup);
        TestChecks.Contains("2 × Forest · Main", component.Markup);
        TestChecks.IsFalse(FetchButton(component).HasAttribute("disabled"));

        // Fetch 1 resolves later and must not overwrite fetch 2's preview or message.
        calls[0].Response.SetResult(DeckResponse("First Service Deck", "Island", 4));
        await firstFetch;

        TestChecks.Contains("Review: Second Override · 2 cards", component.Markup);
        TestChecks.Contains("2 × Forest · Main", component.Markup);
        TestChecks.DoesNotContain("First Override", component.Markup);
        TestChecks.DoesNotContain("First Service Deck", component.Markup);
        TestChecks.DoesNotContain("Island", component.Markup);
        TestChecks.IsFalse(FetchButton(component).HasAttribute("disabled"));
    }

    [TestMethod]
    public async Task StaleFetchResolvingWhileSecondFetchIsInFlightDoesNotClearFetchingState()
    {
        using var context = new BunitContext();
        var calls = new List<TaskCompletionSource<DeckProviderHttpResponse>>();
        var transport = new StubTransport((_, _) =>
        {
            var tcs = new TaskCompletionSource<DeckProviderHttpResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            calls.Add(tcs);
            return tcs.Task;
        });
        var service = new ExternalDeckImportService(
            transport,
            [new StubProviderAdapter(DeckProviderKind.Scryfall, enabled: true)]);
        context.Services.AddSingleton(service);

        var component = context.Render<ExternalDeckImport>();
        component.Find("[aria-label='Deck service']").Change(nameof(DeckProviderKind.Scryfall));
        component.Find("[aria-label='Public deck URL or ID']").Change(ScryfallUuidOne);

        var firstFetch = FetchButton(component).ClickAsync();
        component.Find("[aria-label='Public deck URL or ID']").Change(ScryfallUuidTwo);
        var secondFetch = FetchButton(component).ClickAsync();
        TestChecks.AreEqual(2, calls.Count);
        TestChecks.IsTrue(FetchButton(component).HasAttribute("disabled"));

        // First fetch resolves while second fetch is still pending; fetching must stay active.
        calls[0].SetResult(DeckResponse("Stale Deck", "Swamp", 1));
        await firstFetch;

        TestChecks.IsTrue(FetchButton(component).HasAttribute("disabled"));
        TestChecks.AreEqual("Fetching deck…", FetchButton(component).TextContent);
        TestChecks.DoesNotContain("Stale Deck", component.Markup);

        // Second fetch resolves and finishes cleanly.
        calls[1].SetResult(DeckResponse("Fresh Deck", "Mountain", 3));
        await secondFetch;

        TestChecks.IsFalse(FetchButton(component).HasAttribute("disabled"));
        TestChecks.Contains("Review: Fresh Deck · 3 cards", component.Markup);
        TestChecks.Contains("3 × Mountain · Main", component.Markup);
    }

    [TestMethod]
    public async Task DisposingComponentDuringInFlightFetchCancelsCleanlyWithoutThrowing()
    {
        using var context = new BunitContext();
        var tcs = new TaskCompletionSource<DeckProviderHttpResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observedToken = default;
        var transport = new StubTransport((_, token) =>
        {
            observedToken = token;
            token.Register(() => tcs.TrySetCanceled(token));
            return tcs.Task;
        });
        var service = new ExternalDeckImportService(
            transport,
            [new StubProviderAdapter(DeckProviderKind.Scryfall, enabled: true)]);
        context.Services.AddSingleton(service);

        var component = context.Render<ExternalDeckImport>();
        component.Find("[aria-label='Deck service']").Change(nameof(DeckProviderKind.Scryfall));
        component.Find("[aria-label='Public deck URL or ID']").Change(ScryfallUuidOne);

        var fetchTask = FetchButton(component).ClickAsync();
        TestChecks.IsFalse(observedToken.IsCancellationRequested);
        TestChecks.IsFalse(tcs.Task.IsCompleted);

        component.Instance.Dispose();

        TestChecks.IsTrue(observedToken.IsCancellationRequested);
        await fetchTask;
        TestChecks.IsTrue(tcs.Task.IsCanceled);
    }

    [TestMethod]
    public async Task DelayedImportDisablesConfirmationPreventsDuplicateInvocationsAndRetainsPreviewOnFailure()
    {
        using var context = new BunitContext();
        var fetchCalls = 0;
        var transport = new StubTransport((_, _) =>
        {
            fetchCalls++;
            return Task.FromResult(DeckResponse("Delayed Save Deck", "Plains", 4));
        });
        var service = new ExternalDeckImportService(
            transport,
            [new StubProviderAdapter(DeckProviderKind.Scryfall, enabled: true)]);
        context.Services.AddSingleton(service);

        var saveAttempts = new List<TaskCompletionSource>();
        var saved = new List<Spellbook.Models.Deck>();
        var component = context.Render<ExternalDeckImport>(ps => ps
            .Add(p => p.OnImport, Microsoft.AspNetCore.Components.EventCallback.Factory.Create<Spellbook.Models.Deck>(
                this,
                async deck =>
                {
                    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    saveAttempts.Add(tcs);
                    await tcs.Task;
                    saved.Add(deck);
                })));

        component.Find("[aria-label='Deck service']").Change(nameof(DeckProviderKind.Scryfall));
        component.Find("[aria-label='Public deck URL or ID']").Change(ScryfallUuidOne);
        await FetchButton(component).ClickAsync();
        TestChecks.AreEqual(1, fetchCalls);

        component.Find("input[type=checkbox]").Change(true);
        var importButton = () => component.FindAll("button").Single(button =>
            button.TextContent is "Import reviewed service deck" or "Importing deck…");

        var firstSave = importButton().ClickAsync();
        TestChecks.AreEqual(1, saveAttempts.Count);
        TestChecks.IsTrue(importButton().HasAttribute("disabled"));
        TestChecks.IsTrue(component.Find("input[type=checkbox]").HasAttribute("disabled"));
        TestChecks.IsTrue(component.Find("[aria-label='Deck service']").HasAttribute("disabled"));
        TestChecks.IsTrue(component.Find("[aria-label='Public deck URL or ID']").HasAttribute("disabled"));
        TestChecks.IsTrue(component.Find("[aria-label='Optional deck name override']").HasAttribute("disabled"));
        TestChecks.IsTrue(FetchButton(component).HasAttribute("disabled"));
        TestChecks.AreEqual("Importing deck…", importButton().TextContent);

        // Repeated clicks or input/fetch attempts while the async save is pending must be ignored.
        await importButton().ClickAsync();
        component.Find("[aria-label='Public deck URL or ID']").Change(ScryfallUuidTwo);
        await FetchButton(component).ClickAsync();
        TestChecks.AreEqual(1, saveAttempts.Count);
        TestChecks.AreEqual(1, fetchCalls);
        TestChecks.Contains("Review: Delayed Save Deck · 4 cards", component.Markup);

        // Failing the pending save re-enables controls and keeps the preview for retry.
        saveAttempts[0].SetException(new Microsoft.JSInterop.JSException("Quota exceeded"));
        await firstSave;

        TestChecks.Empty(saved);
        TestChecks.Contains("Could not save the imported deck", component.Markup);
        TestChecks.Contains("Review: Delayed Save Deck · 4 cards", component.Markup);
        TestChecks.IsFalse(importButton().HasAttribute("disabled"));
        TestChecks.IsFalse(component.Find("input[type=checkbox]").HasAttribute("disabled"));
        TestChecks.IsFalse(component.Find("[aria-label='Deck service']").HasAttribute("disabled"));
        TestChecks.IsFalse(component.Find("[aria-label='Public deck URL or ID']").HasAttribute("disabled"));
        TestChecks.IsFalse(component.Find("[aria-label='Optional deck name override']").HasAttribute("disabled"));
        TestChecks.IsFalse(FetchButton(component).HasAttribute("disabled"));

        // Retry succeeds and clears the preview.
        var retrySave = importButton().ClickAsync();
        TestChecks.AreEqual(2, saveAttempts.Count);
        TestChecks.IsTrue(importButton().HasAttribute("disabled"));
        saveAttempts[1].SetResult();
        await retrySave;

        TestChecks.Single(saved);
        TestChecks.AreEqual("Delayed Save Deck", saved[0].Name);
        TestChecks.Contains("Service deck imported as a new deck.", component.Markup);
        TestChecks.Empty(component.FindAll("ul[aria-label='Service deck preview']"));
        TestChecks.IsFalse(FetchButton(component).HasAttribute("disabled"));
    }

    [TestMethod]
    public async Task ImportingServiceDeckIntoFullSettingsCollectionDisplaysLimitAndPreservesReview()
    {
        var maxDecks = Enumerable.Range(0, DeckStore.MaxDeckCount)
            .Select(i => new Spellbook.Models.Deck { Name = $"Deck {i}" })
            .ToList();
        using var context = new BunitContext();
        context.JSInterop.Setup<string[]?>("spellbookTheme.load", _ => true).SetResult(null);
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(System.Text.Json.JsonSerializer.Serialize(maxDecks));
        context.JSInterop.Setup<int>("spellbookStorage.subscribe", _ => true).SetResult(1);
        context.JSInterop.SetupVoid("spellbookStorage.unsubscribe", _ => true).SetVoidResult();
        context.JSInterop.SetupVoid("spellbookStorage.set", _ => true).SetVoidResult();
        context.Services.AddScoped<DeckStore>();
        context.Services.AddSingleton(new ExternalDeckImportService(
            new StubTransport((_, _) => Task.FromResult(DeckResponse("Service Deck 501", "Sol Ring", 1))),
            [new StubProviderAdapter(DeckProviderKind.Scryfall, enabled: true)]));

        var page = context.Render<Spellbook.Pages.Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Import from deck service URL or ID", page.Markup));
        var external = page.FindComponent<ExternalDeckImport>();
        external.Find("[aria-label='Deck service']").Change(nameof(DeckProviderKind.Scryfall));
        external.Find("[aria-label='Public deck URL or ID']").Change(ScryfallUuidOne);
        await FetchButton(external).ClickAsync();
        TestChecks.Contains("Review: Service Deck 501 · 1 cards", external.Markup);

        external.Find("input[type=checkbox]").Change(true);
        await external.FindAll("button").Single(b => b.TextContent == "Import reviewed service deck").ClickAsync();

        TestChecks.Contains("Could not save the imported deck: A backup can contain at most 500 decks.", external.Markup);
        TestChecks.Contains("Review: Service Deck 501 · 1 cards", external.Markup);
        TestChecks.Empty(context.JSInterop.Invocations["spellbookStorage.set"]);
    }

    [TestMethod]
    public async Task ProxyAvailabilityDiscoveryEnablesMoxfieldFetchPreviewAndImportWhileKeepingOtherProvidersDisabled()
    {
        var origin = new Uri("https://spellbook-ag4.pages.dev/");
        var requests = new List<Uri>();
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            requests.Add(request.RequestUri!);
            if (request.RequestUri!.AbsoluteUri == "https://spellbook-ag4.pages.dev/api/deck-import")
            {
                return JsonResponse("""
                    {
                      "proxyEnabled": true,
                      "providers": {
                        "moxfield": { "enabled": true },
                        "archidekt": { "enabled": true },
                        "scryfall": { "enabled": false }
                      }
                    }
                    """);
            }

            if (request.RequestUri.AbsoluteUri == "https://spellbook-ag4.pages.dev/api/deck-import?provider=moxfield&id=AbCdEf_12345")
            {
                return JsonResponse("""
                    {
                      "name": "Proxy Angels",
                      "format": "Commander",
                      "cards": [
                        { "name": "Avacyn, Angel of Hope", "quantity": 1, "section": "Commander", "hasPrintingDetails": true },
                        { "name": "Plains", "quantity": 35, "section": "Main", "hasPrintingDetails": false }
                      ]
                    }
                    """);
            }

            return StatusResponse(HttpStatusCode.NotFound);
        });
        using var client = new HttpClient(handler, disposeHandler: false) { BaseAddress = origin };
        using var context = new BunitContext();
        context.Services.AddSingleton(ExternalDeckImportService.CreateWithPagesProxy(client, client.BaseAddress));

        var imported = new List<Spellbook.Models.Deck>();
        var component = context.Render<ExternalDeckImport>(ps => ps
            .Add(p => p.OnImport, Microsoft.AspNetCore.Components.EventCallback.Factory.Create<Spellbook.Models.Deck>(
                this,
                deck => imported.Add(deck))));

        component.WaitForAssertion(() =>
            TestChecks.Contains("Read-only public deck import is enabled via the Spellbook Pages proxy for Moxfield.", component.Markup));
        TestChecks.Single(requests);
        TestChecks.AreEqual("https://spellbook-ag4.pages.dev/api/deck-import", requests[0].AbsoluteUri);

        // Archidekt and Scryfall remain permanently disabled even if the status payload claims otherwise.
        component.Find("[aria-label='Deck service']").Change(nameof(DeckProviderKind.Archidekt));
        TestChecks.Contains("Direct browser import is unavailable", component.Markup);
        TestChecks.Contains("Export your deck as TXT or CSV from Archidekt", component.Markup);

        component.Find("[aria-label='Deck service']").Change(nameof(DeckProviderKind.Scryfall));
        TestChecks.Contains("Direct browser import is unavailable", component.Markup);
        TestChecks.Contains("Export your deck as TXT or CSV from Scryfall", component.Markup);

        // Fetch, preview, confirm, and import a public Moxfield deck through the same-origin proxy.
        component.Find("[aria-label='Deck service']").Change(nameof(DeckProviderKind.Moxfield));
        component.Find("[aria-label='Public deck URL or ID']").Change("https://moxfield.com/decks/AbCdEf_12345");
        await FetchButton(component).ClickAsync();

        TestChecks.AreEqual(2, requests.Count);
        TestChecks.AreEqual("https://spellbook-ag4.pages.dev/api/deck-import?provider=moxfield&id=AbCdEf_12345", requests[1].AbsoluteUri);
        TestChecks.Empty(imported);
        TestChecks.Contains("Review: Proxy Angels · 36 cards", component.Markup);
        TestChecks.Contains("1 × Avacyn, Angel of Hope · Commander", component.Markup);
        TestChecks.Contains("35 × Plains · Main", component.Markup);

        component.Find("input[type=checkbox]").Change(true);
        await component.FindAll("button").Single(b => b.TextContent == "Import reviewed service deck").ClickAsync();

        TestChecks.Single(imported);
        TestChecks.AreEqual("Proxy Angels", imported[0].Name);
        TestChecks.AreEqual(36, imported[0].CardCount);
        TestChecks.Contains("Service deck imported as a new deck.", component.Markup);
    }

    [TestMethod]
    public async Task ProxyAvailabilityDiscoveryFailsClosedWithPasteFallbackWhenDisabledUnreachableOrLocal()
    {
        var origin = new Uri("https://spellbook-ag4.pages.dev/");

        Func<HttpRequestMessage, CancellationToken, HttpResponseMessage>[] failureHandlers =
        [
            (_, _) => JsonResponse("""{"proxyEnabled":false,"providers":{"moxfield":{"enabled":false}}}"""),
            (_, _) => StatusResponse(HttpStatusCode.NotFound),
            (_, _) => throw new HttpRequestException("Offline")
        ];

        foreach (var behavior in failureHandlers)
        {
            var calls = 0;
            using var handler = new StubHttpMessageHandler((request, ct) =>
            {
                calls++;
                return behavior(request, ct);
            });
            using var client = new HttpClient(handler, disposeHandler: false) { BaseAddress = origin };
            using var context = new BunitContext();
            context.Services.AddSingleton(ExternalDeckImportService.CreateWithPagesProxy(client, client.BaseAddress));

            var component = context.Render<ExternalDeckImport>();
            component.WaitForAssertion(() => TestChecks.AreEqual(1, calls));
            TestChecks.Contains("Direct browser import is unavailable", component.Markup);
            TestChecks.Contains("Export your deck as TXT from Moxfield", component.Markup);

            component.Find("[aria-label='Public deck URL or ID']").Change("AbCdEf_12345");
            await FetchButton(component).ClickAsync();

            TestChecks.AreEqual(1, calls);
            TestChecks.Contains("Export your deck as TXT from Moxfield", component.Find("[role='status']").TextContent);
        }

        // Local/non-HTTPS host origin falls back cleanly to disabled local-only state with zero HTTP requests.
        var localCalls = 0;
        using var localHandler = new StubHttpMessageHandler((_, _) =>
        {
            localCalls++;
            return JsonResponse("""{"proxyEnabled":true,"providers":{"moxfield":{"enabled":true}}}""");
        });
        using var localClient = new HttpClient(localHandler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://localhost:5000/")
        };
        using var localContext = new BunitContext();
        localContext.Services.AddSingleton(ExternalDeckImportService.CreateWithPagesProxy(localClient, localClient.BaseAddress));

        var localComponent = localContext.Render<ExternalDeckImport>();
        TestChecks.AreEqual(0, localCalls);
        TestChecks.Contains("Direct browser import is unavailable", localComponent.Markup);
        TestChecks.Contains("Export your deck as TXT from Moxfield", localComponent.Markup);
    }

    [TestMethod]
    public async Task DelayedProxyAvailabilityDiscoveryDisablesFetchUntilCompleteThenPreviewsCleanly()
    {
        var origin = new Uri("https://spellbook-ag4.pages.dev/");
        var requests = new List<Uri>();
        var statusResponseTcs = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            requests.Add(request.RequestUri!);
            if (request.RequestUri!.AbsoluteUri == "https://spellbook-ag4.pages.dev/api/deck-import")
            {
                return statusResponseTcs.Task;
            }

            if (request.RequestUri.AbsoluteUri == "https://spellbook-ag4.pages.dev/api/deck-import?provider=moxfield&id=AbCdEf_12345")
            {
                return Task.FromResult(JsonResponse("""
                    {
                      "name": "Delayed Proxy Angels",
                      "format": "Commander",
                      "cards": [
                        { "name": "Avacyn, Angel of Hope", "quantity": 1, "section": "Commander", "hasPrintingDetails": true },
                        { "name": "Plains", "quantity": 35, "section": "Main", "hasPrintingDetails": false }
                      ]
                    }
                    """));
            }

            return Task.FromResult(StatusResponse(HttpStatusCode.NotFound));
        });
        using var client = new HttpClient(handler, disposeHandler: false) { BaseAddress = origin };
        using var context = new BunitContext();
        context.Services.AddSingleton(ExternalDeckImportService.CreateWithPagesProxy(client, client.BaseAddress));

        var component = context.Render<ExternalDeckImport>();
        TestChecks.Single(requests);
        TestChecks.AreEqual("https://spellbook-ag4.pages.dev/api/deck-import", requests[0].AbsoluteUri);
        TestChecks.IsTrue(FetchButton(component).HasAttribute("disabled"));

        // Clicking Fetch while discovery is pending must not trigger an unavailable-provider error.
        component.Find("[aria-label='Public deck URL or ID']").Change("https://moxfield.com/decks/AbCdEf_12345");
        await FetchButton(component).ClickAsync();
        TestChecks.Single(requests);
        TestChecks.Empty(component.FindAll("[role='status']"));
        TestChecks.IsTrue(FetchButton(component).HasAttribute("disabled"));

        statusResponseTcs.SetResult(JsonResponse("""
            {
              "proxyEnabled": true,
              "providers": {
                "moxfield": { "enabled": true }
              }
            }
            """));

        component.WaitForAssertion(() =>
        {
            TestChecks.Contains("Read-only public deck import is enabled via the Spellbook Pages proxy for Moxfield.", component.Markup);
            TestChecks.IsFalse(FetchButton(component).HasAttribute("disabled"));
        });
        TestChecks.Empty(component.FindAll("[role='status']"));

        await FetchButton(component).ClickAsync();

        TestChecks.AreEqual(2, requests.Count);
        TestChecks.AreEqual("https://spellbook-ag4.pages.dev/api/deck-import?provider=moxfield&id=AbCdEf_12345", requests[1].AbsoluteUri);
        TestChecks.Empty(component.FindAll("[role='status']"));
        TestChecks.Contains("Review: Delayed Proxy Angels · 36 cards", component.Markup);
        TestChecks.Contains("1 × Avacyn, Angel of Hope · Commander", component.Markup);
        TestChecks.Contains("35 × Plains · Main", component.Markup);
    }

    [TestMethod]
    public void DisposingComponentDuringPendingProxyAvailabilityRefreshCancelsCleanlyWithoutThrowing()
    {
        var origin = new Uri("https://spellbook-ag4.pages.dev/");
        var tcs = new TaskCompletionSource<DeckProviderHttpResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        Uri? observedUri = null;
        CancellationToken observedToken = default;

        var transport = new StubTransport((uri, token) =>
        {
            observedUri = uri;
            observedToken = token;
            token.Register(() => tcs.TrySetCanceled(token));
            return tcs.Task;
        });

        using var context = new BunitContext();
        context.Services.AddSingleton(new ExternalDeckImportService(transport, [], proxyOrigin: origin));

        var component = context.Render<ExternalDeckImport>();
        TestChecks.AreEqual("https://spellbook-ag4.pages.dev/api/deck-import", observedUri?.AbsoluteUri);
        TestChecks.IsFalse(observedToken.IsCancellationRequested);
        TestChecks.IsFalse(tcs.Task.IsCompleted);
        TestChecks.Contains("Direct browser import is unavailable", component.Markup);

        component.Instance.Dispose();

        TestChecks.IsTrue(observedToken.IsCancellationRequested);
        TestChecks.IsTrue(tcs.Task.IsCanceled);
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static HttpResponseMessage StatusResponse(HttpStatusCode statusCode) =>
        new(statusCode);

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        private readonly List<HttpResponseMessage> responses = [];

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
            : this((request, cancellationToken) => Task.FromResult(handler(request, cancellationToken)))
        {
        }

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

    private static AngleSharp.Dom.IElement FetchButton(IRenderedComponent<ExternalDeckImport> component) =>
        component.FindAll("button").Single(button =>
            button.TextContent is "Fetch deck preview" or "Fetching deck…");

    private static DeckProviderHttpResponse DeckResponse(string name, string cardName, int quantity) =>
        new(200, $$"""
            {
              "name": "{{name}}",
              "cards": [
                { "name": "{{cardName}}", "quantity": {{quantity}}, "section": "Main" }
              ]
            }
            """);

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

    private sealed class StubProviderAdapter(DeckProviderKind provider, bool enabled) : IDeckProviderAdapter
    {
        public DeckProviderKind Provider { get; } = provider;
        public bool IsEnabled { get; } = enabled;
        public IReadOnlyList<string> AllowedApiHosts => ["api.scryfall.com", "archidekt.com"];

        public Uri BuildEndpoint(DeckProviderReference reference) =>
            new($"https://api.scryfall.com/decks/{Uri.EscapeDataString(reference.DeckId)}");

        public ExternalDeckPayload ParseResponse(string responseBody, DeckProviderReference reference) =>
            DeckProviderNormalizer.ParseJsonPayload(responseBody);
    }
}
