using Microsoft.JSInterop;

namespace Spellbook.Services;

public sealed class AnalyticsConsentService : IAsyncDisposable
{
    private readonly IJSRuntime js;
    private readonly AnalyticsConfiguration configuration;
    private DotNetObjectReference<AnalyticsConsentService>? selfReference;
    private int subscriptionId;
    private long operationVersion;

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
        var version = operationVersion;
        try
        {
            var reported = await js.InvokeAsync<AnalyticsConsentState?>(
                "spellbookPrivacy.configure",
                configuration.Ga4MeasurementId,
                configuration.EnhancedMeasurementDisabledConfirmed);
            if (version != operationVersion)
                return CurrentState;

            CurrentState = NormalizeState(reported);
            await EnsureSubscribedAsync();
            if (version != operationVersion)
                return CurrentState;
        }
        catch (JSException)
        {
            if (version != operationVersion)
                return CurrentState;

            CurrentState = new AnalyticsConsentState(Configured: IsGa4Configured);
        }

        IsInitialized = true;
        NotifyStateChanged();
        return CurrentState;
    }

    [JSInvokable]
    public void OnConsentStateChanged(AnalyticsConsentState? reported)
    {
        operationVersion++;
        CurrentState = NormalizeState(reported);
        IsInitialized = true;
        NotifyStateChanged();
    }

    public async Task<AnalyticsConsentUpdateResult> OptInUsageAsync()
    {
        var version = ++operationVersion;
        if (!IsGa4Configured)
        {
            CurrentState = new AnalyticsConsentState(Decided: CurrentState.Decided, Configured: false);
            NotifyStateChanged();
            return new AnalyticsConsentUpdateResult(Saved: false, State: CurrentState, Unavailable: true);
        }

        var wasActive = CurrentState.Active;
        try
        {
            await js.InvokeAsync<AnalyticsConsentState?>(
                "spellbookPrivacy.configure",
                configuration.Ga4MeasurementId,
                configuration.EnhancedMeasurementDisabledConfirmed);
            if (version != operationVersion)
                return new AnalyticsConsentUpdateResult(Saved: false, State: CurrentState);

            await EnsureSubscribedAsync();
            if (version != operationVersion)
                return new AnalyticsConsentUpdateResult(Saved: false, State: CurrentState);

            var saved = await js.InvokeAsync<bool>("spellbookPrivacy.setConsent", true, false);
            if (version != operationVersion)
                return new AnalyticsConsentUpdateResult(Saved: false, State: CurrentState);

            var reported = await js.InvokeAsync<AnalyticsConsentState?>("spellbookPrivacy.read");
            if (version != operationVersion)
                return new AnalyticsConsentUpdateResult(Saved: false, State: CurrentState);

            CurrentState = NormalizeState(reported);
            IsInitialized = true;
            NotifyStateChanged();
            if (!wasActive && saved && CurrentState.Active)
            {
                await TrackEventAsync(AnalyticsEventAllowlist.PageView);
            }
            return new AnalyticsConsentUpdateResult(Saved: saved, State: CurrentState);
        }
        catch (JSException)
        {
            if (version != operationVersion)
                return new AnalyticsConsentUpdateResult(Saved: false, State: CurrentState);

            CurrentState = new AnalyticsConsentState(Configured: IsGa4Configured);
            NotifyStateChanged();
            return new AnalyticsConsentUpdateResult(Saved: false, State: CurrentState, Unavailable: true);
        }
    }

    public async Task<AnalyticsConsentUpdateResult> DeclineOrRevokeAsync()
    {
        var version = ++operationVersion;
        try
        {
            var saved = await js.InvokeAsync<bool>("spellbookPrivacy.revoke");
            if (version != operationVersion)
                return new AnalyticsConsentUpdateResult(Saved: false, State: CurrentState);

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
            if (version != operationVersion)
                return new AnalyticsConsentUpdateResult(Saved: false, State: CurrentState);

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

    public async ValueTask DisposeAsync()
    {
        if (subscriptionId > 0)
        {
            var id = subscriptionId;
            subscriptionId = 0;
            try
            {
                await js.InvokeVoidAsync("spellbookPrivacy.unsubscribe", id);
            }
            catch (JSException)
            {
                // Ignore JS teardown errors when the browser context is already closing.
            }
        }

        selfReference?.Dispose();
        selfReference = null;
    }

    private async Task EnsureSubscribedAsync()
    {
        if (subscriptionId > 0) return;
        selfReference ??= DotNetObjectReference.Create(this);
        subscriptionId = await js.InvokeAsync<int>("spellbookPrivacy.subscribe", selfReference);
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
