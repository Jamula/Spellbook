using Microsoft.JSInterop;

namespace Spellbook.Services;

public sealed class AnalyticsConsentService
{
    private readonly IJSRuntime js;
    private readonly AnalyticsConfiguration configuration;

    public AnalyticsConsentService(IJSRuntime js, AnalyticsConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(js);
        this.js = js;
        this.configuration = configuration ?? new AnalyticsConfiguration();
        CurrentState = new AnalyticsConsentState(Configured: this.configuration.IsGa4Configured);
    }

    public bool IsGa4Configured => configuration.IsGa4Configured;

    public bool EnhancedMeasurementDisabledConfirmed => configuration.EnhancedMeasurementDisabledConfirmed;

    public bool IsClarityEnabled => configuration.IsClarityEnabled;

    public string? Ga4MeasurementId => configuration.Ga4MeasurementId;

    public bool IsInitialized { get; private set; }

    public AnalyticsConsentState CurrentState { get; private set; }

    public event Action? StateChanged;

    public async Task<AnalyticsConsentState> InitializeAsync()
    {
        try
        {
            var reported = await js.InvokeAsync<AnalyticsConsentState?>(
                "spellbookPrivacy.configure",
                configuration.Ga4MeasurementId,
                configuration.EnhancedMeasurementDisabledConfirmed);
            CurrentState = NormalizeState(reported);
        }
        catch (JSException)
        {
            CurrentState = new AnalyticsConsentState(Configured: IsGa4Configured);
        }

        IsInitialized = true;
        NotifyStateChanged();
        return CurrentState;
    }

    public async Task<AnalyticsConsentUpdateResult> OptInUsageAsync()
    {
        if (!IsGa4Configured)
        {
            CurrentState = new AnalyticsConsentState(Decided: CurrentState.Decided, Configured: false);
            NotifyStateChanged();
            return new AnalyticsConsentUpdateResult(Saved: false, State: CurrentState, Unavailable: true);
        }

        try
        {
            await js.InvokeAsync<AnalyticsConsentState?>(
                "spellbookPrivacy.configure",
                configuration.Ga4MeasurementId,
                configuration.EnhancedMeasurementDisabledConfirmed);
            var saved = await js.InvokeAsync<bool>("spellbookPrivacy.setConsent", true, false);
            var reported = await js.InvokeAsync<AnalyticsConsentState?>("spellbookPrivacy.read");
            CurrentState = NormalizeState(reported);
            IsInitialized = true;
            NotifyStateChanged();
            return new AnalyticsConsentUpdateResult(Saved: saved, State: CurrentState);
        }
        catch (JSException)
        {
            CurrentState = new AnalyticsConsentState(Configured: IsGa4Configured);
            NotifyStateChanged();
            return new AnalyticsConsentUpdateResult(Saved: false, State: CurrentState, Unavailable: true);
        }
    }

    public async Task<AnalyticsConsentUpdateResult> DeclineOrRevokeAsync()
    {
        try
        {
            var saved = await js.InvokeAsync<bool>("spellbookPrivacy.revoke");
            CurrentState = new AnalyticsConsentState(
                Usage: false,
                Recordings: false,
                Decided: true,
                Configured: IsGa4Configured,
                Active: false);
            IsInitialized = true;
            NotifyStateChanged();
            return new AnalyticsConsentUpdateResult(Saved: saved, State: CurrentState);
        }
        catch (JSException)
        {
            CurrentState = new AnalyticsConsentState(
                Usage: false,
                Recordings: false,
                Decided: true,
                Configured: IsGa4Configured,
                Active: false);
            NotifyStateChanged();
            return new AnalyticsConsentUpdateResult(Saved: false, State: CurrentState, Unavailable: true);
        }
    }

    public async Task<bool> TrackEventAsync(string eventName, IReadOnlyDictionary<string, object?>? payload = null)
    {
        if (!AnalyticsEventAllowlist.TryValidate(eventName, payload, out var safeEventName))
            return false;

        if (!IsGa4Configured || !CurrentState.Usage || !CurrentState.Active)
            return false;

        try
        {
            return await js.InvokeAsync<bool>("spellbookPrivacy.track", safeEventName!);
        }
        catch (JSException)
        {
            return false;
        }
    }

    private AnalyticsConsentState NormalizeState(AnalyticsConsentState? reported)
    {
        if (reported is null)
            return new AnalyticsConsentState(Configured: IsGa4Configured);

        var active = IsGa4Configured && reported.Usage && reported.Active;
        return new AnalyticsConsentState(
            Usage: active,
            Recordings: false,
            Decided: reported.Decided,
            Configured: IsGa4Configured,
            Active: active);
    }

    private void NotifyStateChanged() => StateChanged?.Invoke();
}
