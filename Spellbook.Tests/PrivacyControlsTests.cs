using AngleSharp.Html.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spellbook.Layout;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class PrivacyControlsTests
{
    [TestMethod]
    public void InitialDisclosureNeverCallsJavaScriptOrOffersUnavailableConsent()
    {
        using var context = new BunitContext();
        var panel = context.Render<PrivacyControls>();
        TestChecks.Empty(context.JSInterop.Invocations);
        TestChecks.AreEqual(2, panel.FindAll("input[disabled]").Count);
        TestChecks.Contains("does not load Google Analytics or Microsoft Clarity", panel.Markup);
        TestChecks.Contains("not configured", panel.Markup);
        TestChecks.Contains("IP address", panel.Markup);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void RefusalAndRevocationExplainWhetherLocalPreferenceWasSaved(bool saved)
    {
        using var context = new BunitContext();
        context.JSInterop.Setup<bool>("spellbookPrivacy.revoke").SetResult(saved);
        var panel = context.Render<PrivacyControls>();
        panel.Find("button").Click();
        TestChecks.Contains(saved ? "choice was saved" : "could not save", panel.Find("[role=status]").TextContent);
        TestChecks.AreEqual("spellbookPrivacy.revoke", TestChecks.Single(context.JSInterop.Invocations).Identifier);
    }

    [TestMethod]
    public void MissingOrBlockedScriptDoesNotBreakThePage()
    {
        using var context = new BunitContext();
        context.JSInterop.Setup<bool>("spellbookPrivacy.revoke").SetException(new JSException("blocked"));
        var panel = context.Render<PrivacyControls>();
        panel.Find("button").Click();
        TestChecks.Contains("analytics are off", panel.Find("[role=status]").TextContent);
        TestChecks.Contains("storage is unavailable", panel.Find("[role=status]").TextContent);
    }

    [TestMethod]
    public void ConfiguredDeploymentEnablesGa4OptInAndRevocationWhileKeepingClarityDisabled()
    {
        using var context = new BunitContext();
        context.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.configure", "G-ABC1234567", true)
            .SetResult(new AnalyticsConsentState(Usage: false, Recordings: false, Decided: false, Configured: true, Active: false));
        context.JSInterop.Setup<int>("spellbookPrivacy.subscribe", _ => true).SetResult(1);
        context.JSInterop.SetupVoid("spellbookPrivacy.unsubscribe", _ => true).SetVoidResult();
        context.JSInterop.Setup<bool>("spellbookPrivacy.setConsent", true, false).SetResult(true);
        context.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.read")
            .SetResult(new AnalyticsConsentState(Usage: true, Recordings: false, Decided: true, Configured: true, Active: true));
        context.JSInterop.Setup<bool>("spellbookPrivacy.track", AnalyticsEventAllowlist.PageView).SetResult(true);
        context.JSInterop.Setup<bool>("spellbookPrivacy.revoke").SetResult(true);

        var service = new AnalyticsConsentService(
            context.JSInterop.JSRuntime,
            new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: true));
        context.Services.AddSingleton(service);

        var panel = context.Render<PrivacyControls>();
        var checkboxes = panel.FindAll("input[type=checkbox]");
        TestChecks.AreEqual(2, checkboxes.Count);
        TestChecks.IsFalse(checkboxes[0].HasAttribute("disabled"));
        TestChecks.IsTrue(checkboxes[1].HasAttribute("disabled"));
        TestChecks.Contains("Microsoft Clarity is omitted", panel.Markup);
        TestChecks.Contains("first_visit", panel.Markup);

        checkboxes[0].Change(true);
        TestChecks.Contains("usage counts are on", panel.Find("[role=status]").TextContent);
        TestChecks.IsTrue(service.CurrentState.Active);
        // First-time off-to-on opt-in emits one sanitized page_view.
        TestChecks.Single(context.JSInterop.Invocations["spellbookPrivacy.track"]);

        panel.FindAll("input[type=checkbox]")[0].Change(false);
        TestChecks.Contains("Optional analytics are off", panel.Find("[role=status]").TextContent);
        TestChecks.IsFalse(service.CurrentState.Active);
    }

    [TestMethod]
    public void ConfiguredOptInFailurePathsKeepAnalyticsOffAndReconcileCheckboxUnchecked()
    {
        using var failedSaveContext = new BunitContext();
        failedSaveContext.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.configure", "G-ABC1234567", true)
            .SetResult(new AnalyticsConsentState(Configured: true));
        failedSaveContext.JSInterop.Setup<int>("spellbookPrivacy.subscribe", _ => true).SetResult(1);
        failedSaveContext.JSInterop.SetupVoid("spellbookPrivacy.unsubscribe", _ => true).SetVoidResult();
        failedSaveContext.JSInterop.Setup<bool>("spellbookPrivacy.setConsent", true, false).SetResult(false);
        failedSaveContext.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.read")
            .SetResult(new AnalyticsConsentState(Configured: true));
        failedSaveContext.Services.AddSingleton(
            new AnalyticsConsentService(
                failedSaveContext.JSInterop.JSRuntime,
                new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: true)));

        var panel = failedSaveContext.Render<PrivacyControls>();
        panel.FindAll("input[type=checkbox]")[0].Change(true);
        TestChecks.Contains("could not save your choice or load analytics", panel.Find("[role=status]").TextContent);
        TestChecks.IsFalse(((IHtmlInputElement)panel.FindAll("input[type=checkbox]")[0]).IsChecked);

        using var jsErrorContext = new BunitContext();
        jsErrorContext.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.configure", "G-ABC1234567", true)
            .SetResult(new AnalyticsConsentState(Configured: true));
        jsErrorContext.JSInterop.Setup<int>("spellbookPrivacy.subscribe", _ => true).SetResult(1);
        jsErrorContext.JSInterop.SetupVoid("spellbookPrivacy.unsubscribe", _ => true).SetVoidResult();
        jsErrorContext.JSInterop.Setup<bool>("spellbookPrivacy.setConsent", true, false)
            .SetException(new JSException("blocked"));
        jsErrorContext.Services.AddSingleton(
            new AnalyticsConsentService(
                jsErrorContext.JSInterop.JSRuntime,
                new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: true)));

        var errorPanel = jsErrorContext.Render<PrivacyControls>();
        errorPanel.FindAll("input[type=checkbox]")[0].Change(true);
        TestChecks.Contains("Privacy storage or analytics configuration is unavailable", errorPanel.Find("[role=status]").TextContent);
        TestChecks.IsFalse(((IHtmlInputElement)errorPanel.FindAll("input[type=checkbox]")[0]).IsChecked);
    }

    [TestMethod]
    public async Task ConfiguredPanelReflectsSavedOptInAndSavedRefusalAndCrossTabUpdates()
    {
        using var optedInContext = new BunitContext();
        optedInContext.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.configure", "G-ABC1234567", true)
            .SetResult(new AnalyticsConsentState(Usage: true, Recordings: false, Decided: true, Configured: true, Active: true));
        optedInContext.JSInterop.Setup<int>("spellbookPrivacy.subscribe", _ => true).SetResult(1);
        optedInContext.JSInterop.SetupVoid("spellbookPrivacy.unsubscribe", _ => true).SetVoidResult();
        var optedInService = new AnalyticsConsentService(
            optedInContext.JSInterop.JSRuntime,
            new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: true));
        await optedInService.InitializeAsync();
        optedInContext.Services.AddSingleton(optedInService);

        var optedInPanel = optedInContext.Render<PrivacyControls>();
        var banner = optedInContext.Render<PrivacyNoticeBanner>();
        TestChecks.Contains("usage counts are on", optedInPanel.Find("[role=status]").TextContent);
        TestChecks.Empty(banner.FindAll("aside.privacy-notice"));

        // Cross-tab revocation pushes updated snapshot to service and updates Settings UI.
        optedInService.OnConsentStateChanged(new AnalyticsConsentState(Usage: false, Recordings: false, Decided: true, Configured: true, Active: false));
        optedInPanel.WaitForAssertion(() =>
        {
            TestChecks.IsFalse(((IHtmlInputElement)optedInPanel.FindAll("input[type=checkbox]")[0]).IsChecked);
            TestChecks.Contains("Your choice is saved in this browser", optedInPanel.Find("[role=status]").TextContent);
        });
        TestChecks.Empty(banner.FindAll("aside.privacy-notice"));

        // Cross-tab storage clear resets Decided=false so Settings resets status and notice banner reappears.
        optedInService.OnConsentStateChanged(new AnalyticsConsentState(Usage: false, Recordings: false, Decided: false, Configured: true, Active: false));
        optedInPanel.WaitForAssertion(() => TestChecks.AreEqual("Optional analytics are off.", optedInPanel.Find("[role=status]").TextContent));
        banner.WaitForAssertion(() => TestChecks.Single(banner.FindAll("aside.privacy-notice")));

        using var declinedContext = new BunitContext();
        declinedContext.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.configure", "G-ABC1234567", true)
            .SetResult(new AnalyticsConsentState(Usage: false, Recordings: false, Decided: true, Configured: true, Active: false));
        declinedContext.JSInterop.Setup<int>("spellbookPrivacy.subscribe", _ => true).SetResult(1);
        declinedContext.JSInterop.SetupVoid("spellbookPrivacy.unsubscribe", _ => true).SetVoidResult();
        declinedContext.Services.AddSingleton(
            new AnalyticsConsentService(
                declinedContext.JSInterop.JSRuntime,
                new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: true)));

        var declinedPanel = declinedContext.Render<PrivacyControls>();
        TestChecks.Contains("Your choice is saved in this browser", declinedPanel.Find("[role=status]").TextContent);
    }

    [TestMethod]
    public async Task PrivacyNoticeBannerShowsOnlyWhenConfiguredAndUndecidedAndSupportsAllowOrDecline()
    {
        using var unconfiguredContext = new BunitContext();
        var hiddenBanner = unconfiguredContext.Render<PrivacyNoticeBanner>();
        TestChecks.Empty(hiddenBanner.FindAll("aside.privacy-notice"));

        using var context = new BunitContext();
        context.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.configure", "G-ABC1234567", true)
            .SetResult(new AnalyticsConsentState(Usage: false, Recordings: false, Decided: false, Configured: true, Active: false));
        context.JSInterop.Setup<int>("spellbookPrivacy.subscribe", _ => true).SetResult(1);
        context.JSInterop.SetupVoid("spellbookPrivacy.unsubscribe", _ => true).SetVoidResult();
        context.JSInterop.Setup<bool>("spellbookPrivacy.setConsent", true, false).SetResult(false);
        context.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.read")
            .SetResult(new AnalyticsConsentState(Usage: false, Recordings: false, Decided: false, Configured: true, Active: false));
        context.JSInterop.Setup<bool>("spellbookPrivacy.revoke").SetResult(true);

        var service = new AnalyticsConsentService(
            context.JSInterop.JSRuntime,
            new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: true));
        context.Services.AddSingleton(service);

        var banner = context.Render<PrivacyNoticeBanner>();
        TestChecks.Empty(banner.FindAll("aside.privacy-notice"));

        await service.InitializeAsync();
        banner.WaitForAssertion(() => TestChecks.Single(banner.FindAll("aside.privacy-notice")));

        // Failed opt-in keeps banner visible with status feedback.
        banner.Find(".privacy-notice-actions button").Click();
        TestChecks.Contains("could not save your choice", banner.Find("[role=status]").TextContent);
        TestChecks.Single(banner.FindAll("aside.privacy-notice"));

        // Clicking Keep off persists refusal and dismisses banner.
        banner.Find(".privacy-notice-actions button.secondary").Click();
        banner.WaitForAssertion(() => TestChecks.Empty(banner.FindAll("aside.privacy-notice")));
    }

    [TestMethod]
    public async Task PrivacyNoticeBannerAllowHidesBannerOnSuccessfulOptIn()
    {
        using var context = new BunitContext();
        context.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.configure", "G-ABC1234567", true)
            .SetResult(new AnalyticsConsentState(Usage: false, Recordings: false, Decided: false, Configured: true, Active: false));
        context.JSInterop.Setup<int>("spellbookPrivacy.subscribe", _ => true).SetResult(1);
        context.JSInterop.SetupVoid("spellbookPrivacy.unsubscribe", _ => true).SetVoidResult();
        context.JSInterop.Setup<bool>("spellbookPrivacy.setConsent", true, false).SetResult(true);
        context.JSInterop.Setup<AnalyticsConsentState?>("spellbookPrivacy.read")
            .SetResult(new AnalyticsConsentState(Usage: true, Recordings: false, Decided: true, Configured: true, Active: true));
        context.JSInterop.Setup<bool>("spellbookPrivacy.track", AnalyticsEventAllowlist.PageView).SetResult(true);

        var service = new AnalyticsConsentService(
            context.JSInterop.JSRuntime,
            new AnalyticsConfiguration("G-ABC1234567", enhancedMeasurementDisabledConfirmed: true));
        context.Services.AddSingleton(service);
        await service.InitializeAsync();

        var banner = context.Render<PrivacyNoticeBanner>();
        TestChecks.Single(banner.FindAll("aside.privacy-notice"));

        banner.Find(".privacy-notice-actions button").Click();
        banner.WaitForAssertion(() => TestChecks.Empty(banner.FindAll("aside.privacy-notice")));
        TestChecks.IsTrue(service.CurrentState.Active);
        TestChecks.Single(context.JSInterop.Invocations["spellbookPrivacy.track"]);
    }
}
