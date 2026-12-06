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
