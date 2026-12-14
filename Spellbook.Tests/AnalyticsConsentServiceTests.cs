using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spellbook.Layout;
using Spellbook.Models;
using Spellbook.Pages;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class AnalyticsConsentServiceTests
{
    [TestMethod]
    [DataRow(null, null)]
    [DataRow("", null)]
    [DataRow("   ", null)]
    [DataRow("UA-123456-1", null)]
    [DataRow("GTM-ABC1234", null)]
    [DataRow("G-12345", null)]
    [DataRow("G-ABCDEFGHIJKLMNOPQRSTU", null)]
    [DataRow("g-abc1234567", null)]
    [DataRow("G-ABC1234567&evil=1", null)]
    [DataRow("G-ABC1234567", "G-ABC1234567")]
    [DataRow("  G-123456  ", "G-123456")]
    public void MeasurementIdValidatorNormalizesValidIdsAndRejectsInvalidValues(string? raw, string? expected)
    {
        TestChecks.AreEqual(expected, Ga4MeasurementIdValidator.Normalize(raw));
        var config = new AnalyticsConfiguration(raw, enhancedMeasurementDisabledConfirmed: true);
        TestChecks.AreEqual(expected is not null, config.IsGa4Configured);
        TestChecks.AreEqual(expected, config.Ga4MeasurementId);
        TestChecks.IsTrue(config.EnhancedMeasurementDisabledConfirmed);
        TestChecks.IsFalse(config.IsClarityEnabled);

        // Even a valid Measurement ID stays disabled unless Enhanced Measurement is confirmed disabled.
        var unconfirmed = new AnalyticsConfiguration(raw, enhancedMeasurementDisabledConfirmed: false);
        TestChecks.IsFalse(unconfirmed.IsGa4Configured);
        TestChecks.IsFalse(unconfirmed.EnhancedMeasurementDisabledConfirmed);
    }

    [TestMethod]
    public void EventAllowlistPermitsOnlyDocumentedEventsWithoutPayloads()
    {
        foreach (var allowed in new[]
        {
            AnalyticsEventAllowlist.PageView,
            AnalyticsEventAllowlist.DeckCreated,
            AnalyticsEventAllowlist.CardAdded,
            AnalyticsEventAllowlist.BackupExported,
            AnalyticsEventAllowlist.FeedbackOpened
        })
        {
            TestChecks.IsTrue(AnalyticsEventAllowlist.IsAllowed(allowed));
            TestChecks.IsTrue(AnalyticsEventAllowlist.TryValidate(allowed, null, out var safeName));
            TestChecks.AreEqual(allowed, safeName);
            TestChecks.IsTrue(AnalyticsEventAllowlist.TryValidate(allowed, new Dictionary<string, object?>(), out var emptyPayloadSafe));
            TestChecks.AreEqual(allowed, emptyPayloadSafe);

            var piiPayload = new Dictionary<string, object?>
            {
                ["card_name"] = "Black Lotus",
                ["deck_name"] = "Private Elves",
                ["email"] = "player@example.com"
            };
            TestChecks.IsFalse(AnalyticsEventAllowlist.TryValidate(allowed, piiPayload, out var rejected));
            TestChecks.IsNull(rejected);
        }

        foreach (var disallowed in new[] { null, "", " ", "PAGE_VIEW", "deck_deleted", "page_view?id=123", "click" })
        {
            TestChecks.IsFalse(AnalyticsEventAllowlist.IsAllowed(disallowed));
            TestChecks.IsFalse(AnalyticsEventAllowlist.TryValidate(disallowed, null, out var rejected));
            TestChecks.IsNull(rejected);
        }
    }

    [TestMethod]
    public async Task UnconfiguredOrUnconfirmedServiceBlocksOptInAndNeverCallsTrack()
    {
        using var context = new BunitContext();
        foreach (var config in new[]
        {
            new AnalyticsConfiguration("", enhancedMeasurementDisabledConfirmed: true),
            new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: false)
        })
        {
            var service = new AnalyticsConsentService(context.JSInterop.JSRuntime, config);

            TestChecks.IsFalse(service.IsGa4Configured);
            TestChecks.IsFalse(service.IsClarityEnabled);
            TestChecks.AreEqual(config.EnhancedMeasurementDisabledConfirmed, service.EnhancedMeasurementDisabledConfirmed);

            var optIn = await service.OptInUsageAsync();
            TestChecks.IsTrue(optIn.Unavailable);
            TestChecks.IsFalse(optIn.Saved);
            TestChecks.IsFalse(optIn.State.Active);
            TestChecks.Empty(context.JSInterop.Invocations);

            TestChecks.IsFalse(await service.TrackEventAsync(AnalyticsEventAllowlist.PageView));
            TestChecks.Empty(context.JSInterop.Invocations);
        }
    }

    [TestMethod]
    public async Task ServiceInitializesNormalizesClarityFalseTracksOnlyWhenActiveAndFailsClosedOnErrors()
    {
        using var context = new BunitContext();
        context.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.configure", "G-ABC1234567", true)
            .SetResult(new AnalyticsConsentState(Usage: true, Recordings: true, Decided: true, Configured: true, Active: true));
        context.JSInterop.Setup<int>("spellbookPrivacy.subscribe", _ => true).SetResult(1);
        context.JSInterop.SetupVoid("spellbookPrivacy.unsubscribe", _ => true).SetVoidResult();
        context.JSInterop.Setup<bool>("spellbookPrivacy.track", AnalyticsEventAllowlist.PageView).SetResult(true);
        context.JSInterop.Setup<bool>("spellbookPrivacy.track", AnalyticsEventAllowlist.DeckCreated)
            .SetException(new JSException("blocked"));
        context.JSInterop.Setup<bool>("spellbookPrivacy.revoke").SetResult(true);

        var service = new AnalyticsConsentService(
            context.JSInterop.JSRuntime,
            new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: true));
        var notifications = 0;
        service.StateChanged += () => notifications++;

        // Before initialization/opt-in, tracking makes zero JS calls.
        TestChecks.IsFalse(await service.TrackEventAsync(AnalyticsEventAllowlist.PageView));
        TestChecks.Empty(context.JSInterop.Invocations);

        var state = await service.InitializeAsync();
        TestChecks.IsTrue(service.IsInitialized);
        TestChecks.IsTrue(state.Usage);
        TestChecks.IsFalse(state.Recordings);
        TestChecks.IsTrue(state.Active);
        TestChecks.AreEqual("G-ABC1234567", service.Ga4MeasurementId);
        TestChecks.IsTrue(service.EnhancedMeasurementDisabledConfirmed);
        TestChecks.AreEqual(1, notifications);

        // Allowlisted event without payload sends through JS.
        TestChecks.IsTrue(await service.TrackEventAsync(AnalyticsEventAllowlist.PageView));

        // Disallowed events and payload-bearing calls are dropped before JS interop.
        var invocationsBefore = context.JSInterop.Invocations.Count;
        TestChecks.IsFalse(await service.TrackEventAsync("custom_event"));
        TestChecks.IsFalse(await service.TrackEventAsync(
            AnalyticsEventAllowlist.CardAdded,
            new Dictionary<string, object?> { ["card"] = "Lightning Bolt" }));
        TestChecks.AreEqual(invocationsBefore, context.JSInterop.Invocations.Count);

        // JSException during tracking fails closed without throwing.
        TestChecks.IsFalse(await service.TrackEventAsync(AnalyticsEventAllowlist.DeckCreated));

        // Revocation stops further tracking without calling JS track again.
        var revoked = await service.DeclineOrRevokeAsync();
        TestChecks.IsTrue(revoked.Saved);
        TestChecks.IsFalse(revoked.State.Usage);
        TestChecks.IsFalse(revoked.State.Active);
        TestChecks.IsTrue(revoked.State.Decided);

        var afterRevokeCount = context.JSInterop.Invocations.Count;
        TestChecks.IsFalse(await service.TrackEventAsync(AnalyticsEventAllowlist.PageView));
        TestChecks.AreEqual(afterRevokeCount, context.JSInterop.Invocations.Count);

        await service.DisposeAsync();
        TestChecks.Single(context.JSInterop.Invocations["spellbookPrivacy.unsubscribe"]);
    }

    [TestMethod]
    public async Task ServiceHandlesNullOrThrowingConfigureAndRevokeGracefully()
    {
        using var nullContext = new BunitContext();
        nullContext.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.configure", "G-ABC1234567", true)
            .SetResult(null);
        nullContext.JSInterop.Setup<int>("spellbookPrivacy.subscribe", _ => true).SetResult(7);
        nullContext.JSInterop.SetupVoid("spellbookPrivacy.unsubscribe", _ => true).SetException(new JSException("closing"));
        var nullService = new AnalyticsConsentService(
            nullContext.JSInterop.JSRuntime,
            new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: true));
        var nullState = await nullService.InitializeAsync();
        TestChecks.IsFalse(nullState.Active);
        TestChecks.IsTrue(nullState.Configured);
        // Dispose ignores JSException when tearing down subscription.
        await nullService.DisposeAsync();

        using var errorContext = new BunitContext();
        errorContext.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.configure", "G-ABC1234567", true)
            .SetException(new JSException("blocked"));
        errorContext.JSInterop.Setup<bool>("spellbookPrivacy.revoke")
            .SetException(new JSException("blocked"));
        var errorService = new AnalyticsConsentService(
            errorContext.JSInterop.JSRuntime,
            new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: true));

        var initState = await errorService.InitializeAsync();
        TestChecks.IsFalse(initState.Usage);
        TestChecks.IsFalse(initState.Active);

        // If JS reports stored usage=true but active=false (e.g. script blocked/offline), service reports Usage=false and Active=false.
        using var inactiveContext = new BunitContext();
        inactiveContext.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.configure", "G-ABC1234567", true)
            .SetResult(new AnalyticsConsentState(Usage: true, Recordings: false, Decided: true, Configured: true, Active: false));
        inactiveContext.JSInterop.Setup<int>("spellbookPrivacy.subscribe", _ => true).SetResult(2);
        inactiveContext.JSInterop.SetupVoid("spellbookPrivacy.unsubscribe", _ => true).SetVoidResult();
        var inactiveService = new AnalyticsConsentService(
            inactiveContext.JSInterop.JSRuntime,
            new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: true));
        var inactiveState = await inactiveService.InitializeAsync();
        TestChecks.IsFalse(inactiveState.Usage);
        TestChecks.IsFalse(inactiveState.Active);
        TestChecks.IsTrue(inactiveState.Decided);
        await inactiveService.DisposeAsync();

        var revokeResult = await errorService.DeclineOrRevokeAsync();
        TestChecks.IsTrue(revokeResult.Unavailable);
        TestChecks.IsFalse(revokeResult.Saved);
        TestChecks.IsTrue(revokeResult.State.Decided);
        await errorService.DisposeAsync();
    }

    [TestMethod]
    public async Task OverlappingAllowAllowKeepOffCannotReEnableAnalyticsOrEmitPageView()
    {
        using var context = new BunitContext();
        var configureSetup = context.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.configure", "G-ABC1234567", true);
        configureSetup.SetResult(new AnalyticsConsentState(Usage: false, Recordings: false, Decided: false, Configured: true, Active: false));
        context.JSInterop.Setup<int>("spellbookPrivacy.subscribe", _ => true).SetResult(1);
        context.JSInterop.SetupVoid("spellbookPrivacy.unsubscribe", _ => true).SetVoidResult();
        var setConsentSetup = context.JSInterop.Setup<bool>("spellbookPrivacy.setConsent", true, false);
        context.JSInterop.Setup<bool>("spellbookPrivacy.revoke").SetResult(true);

        var service = new AnalyticsConsentService(
            context.JSInterop.JSRuntime,
            new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: true));

        // Allow #1 starts and suspends inside setConsent(true, false) while script loads.
        var allow1 = service.OptInUsageAsync();

        // Allow #2 starts and suspends inside configure() awaiting the in-flight load.
        var deferredConfigure = context.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.configure", "G-ABC1234567", true);
        var allow2 = service.OptInUsageAsync();

        // User clicks Keep off before either opt-in completes.
        var declineResult = await service.DeclineOrRevokeAsync();
        TestChecks.IsTrue(declineResult.Saved);
        TestChecks.IsFalse(service.CurrentState.Usage);
        TestChecks.IsFalse(service.CurrentState.Active);
        TestChecks.IsTrue(service.CurrentState.Decided);

        // Release both stale opt-ins; neither may call setConsent again, overwrite refusal, or emit page_view.
        setConsentSetup.SetResult(false);
        deferredConfigure.SetResult(new AnalyticsConsentState(Usage: false, Recordings: false, Decided: true, Configured: true, Active: false));

        var allow1Result = await allow1;
        var allow2Result = await allow2;
        TestChecks.IsFalse(allow1Result.Saved);
        TestChecks.IsFalse(allow2Result.Saved);
        TestChecks.IsFalse(service.CurrentState.Usage);
        TestChecks.IsFalse(service.CurrentState.Active);
        TestChecks.IsTrue(service.CurrentState.Decided);
        TestChecks.Single(context.JSInterop.Invocations["spellbookPrivacy.setConsent"]);
        TestChecks.Empty(context.JSInterop.Invocations["spellbookPrivacy.track"]);
        await service.DisposeAsync();
    }

    [TestMethod]
    public async Task AppFlowsTrackOnlyAllowlistedEventNamesWithZeroUserPayloadWhenOptedIn()
    {
        using var context = new BunitContext();
        var deck = new Deck { Name = "Secret Vintage Deck" };
        var storedJson = JsonSerializer.Serialize(new[] { deck }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        context.JSInterop.Setup<string?>("spellbookStorage.get", "spellbook.decks.v1").SetResult(storedJson);
        context.JSInterop.SetupVoid("spellbookStorage.set", _ => true).SetVoidResult();
        context.JSInterop.SetupVoid("spellbookStorage.download", _ => true).SetVoidResult();
        context.JSInterop.Setup<int>("spellbookStorage.subscribe", _ => true).SetResult(1);
        context.JSInterop.SetupVoid("spellbookStorage.unsubscribe", _ => true).SetVoidResult();
        context.JSInterop.Setup<FeedbackOpenResult>("spellbookFeedback.open", _ => true)
            .SetResult(new FeedbackOpenResult(false));
        context.JSInterop.Setup<string[]?>("spellbookTheme.load").SetResult(null);
        context.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.configure", "G-ABC1234567", true)
            .SetResult(new AnalyticsConsentState(Usage: true, Recordings: false, Decided: true, Configured: true, Active: true));
        context.JSInterop.Setup<int>("spellbookPrivacy.subscribe", _ => true).SetResult(1);
        context.JSInterop.SetupVoid("spellbookPrivacy.unsubscribe", _ => true).SetVoidResult();
        context.JSInterop.Setup<bool>("spellbookPrivacy.track", _ => true).SetResult(true);

        var analytics = new AnalyticsConsentService(
            context.JSInterop.JSRuntime,
            new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: true));
        context.Services.AddSingleton(analytics);
        context.Services.AddScoped<DeckStore>();

        // MainLayout initializes analytics and tracks page_view on initial render and SPA navigation.
        var layout = context.Render<MainLayout>(p => p.Add(x => x.Body,
            (RenderFragment)(b => b.AddContent(0, "Body"))));
        var nav = context.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/settings");

        // Decks page tracks deck_created without deck name or ID.
        var decksPage = context.Render<Decks>();
        decksPage.Find("input[aria-label='New deck name']").Change("Confidential Deck");
        decksPage.Find("button").Click();

        // Home deck editor tracks card_added without card name or deck ID.
        var homePage = context.Render<Home>(p => p.Add(c => c.DeckId, deck.Id));
        homePage.Find("input[aria-label='Card name']").Change("Black Lotus");
        homePage.Find("button:contains('Add')").Click();

        // Settings page tracks backup_exported without filename or deck JSON.
        var settingsPage = context.Render<Settings>();
        settingsPage.Find("button:contains('Export JSON backup')").Click();

        // Feedback link tracks feedback_opened without feedback text.
        var feedback = context.Render<FeedbackLink>();
        feedback.Find(".feedback-link").Click();

        await Task.Yield();
        var tracked = context.JSInterop.Invocations["spellbookPrivacy.track"];
        var trackedNames = tracked.Select(inv => (string)inv.Arguments[0]!).ToList();

        TestChecks.All(tracked, inv => TestChecks.AreEqual(1, inv.Arguments.Count));
        TestChecks.Contains(trackedNames, AnalyticsEventAllowlist.PageView);
        TestChecks.Contains(trackedNames, AnalyticsEventAllowlist.DeckCreated);
        TestChecks.Contains(trackedNames, AnalyticsEventAllowlist.CardAdded);
        TestChecks.Contains(trackedNames, AnalyticsEventAllowlist.BackupExported);
        TestChecks.Contains(trackedNames, AnalyticsEventAllowlist.FeedbackOpened);
        TestChecks.IsTrue(trackedNames.Count(n => n == AnalyticsEventAllowlist.PageView) >= 2);

        // Ensure no tracked invocation ever contains private deck or card names.
        TestChecks.All(tracked, inv =>
        {
            var arg = (string)inv.Arguments[0]!;
            TestChecks.DoesNotContain("Secret Vintage Deck", arg);
            TestChecks.DoesNotContain("Confidential Deck", arg);
            TestChecks.DoesNotContain("Black Lotus", arg);
        });
    }
}
