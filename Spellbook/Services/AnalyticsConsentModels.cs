using System.Text.RegularExpressions;

namespace Spellbook.Services;

public static partial class Ga4MeasurementIdValidator
{
    [GeneratedRegex("^G-[A-Z0-9]{6,20}$", RegexOptions.CultureInvariant)]
    private static partial Regex MeasurementIdPattern();

    public static string? Normalize(string? measurementId)
    {
        if (string.IsNullOrWhiteSpace(measurementId))
            return null;

        var trimmed = measurementId.Trim();
        return MeasurementIdPattern().IsMatch(trimmed) ? trimmed : null;
    }
}

public sealed record AnalyticsConfiguration
{
    public AnalyticsConfiguration(string? ga4MeasurementId = null, bool enhancedMeasurementDisabledConfirmed = false)
    {
        Ga4MeasurementId = Ga4MeasurementIdValidator.Normalize(ga4MeasurementId);
        EnhancedMeasurementDisabledConfirmed = enhancedMeasurementDisabledConfirmed;
    }

    public string? Ga4MeasurementId { get; }

    public bool EnhancedMeasurementDisabledConfirmed { get; }

    // GA4 stays disabled unless a valid Measurement ID is supplied AND stream Enhanced Measurement
    // (such as outbound link click tracking on Scryfall card links) is confirmed disabled.
    public bool IsGa4Configured => Ga4MeasurementId is not null && EnhancedMeasurementDisabledConfirmed;

    // Microsoft Clarity remains omitted unless explicitly approved after real iPhone masking verification.
    public bool IsClarityEnabled => false;
}

public static class AnalyticsEventAllowlist
{
    public const string PageView = "page_view";
    public const string DeckCreated = "deck_created";
    public const string CardAdded = "card_added";
    public const string BackupExported = "backup_exported";
    public const string FeedbackOpened = "feedback_opened";

    public static IReadOnlySet<string> AllowedEvents { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        PageView,
        DeckCreated,
        CardAdded,
        BackupExported,
        FeedbackOpened
    };

    public static bool IsAllowed(string? eventName) =>
        !string.IsNullOrEmpty(eventName) && AllowedEvents.Contains(eventName);

    public static bool TryValidate(string? eventName, IReadOnlyDictionary<string, object?>? payload, out string? safeEventName)
    {
        if (!IsAllowed(eventName) || (payload is not null && payload.Count > 0))
        {
            safeEventName = null;
            return false;
        }

        safeEventName = eventName;
        return true;
    }
}

public sealed record AnalyticsConsentState(
    bool Usage = false,
    bool Recordings = false,
    bool Decided = false,
    bool Configured = false,
    bool Active = false);

public sealed record AnalyticsConsentUpdateResult(
    bool Saved,
    AnalyticsConsentState State,
    bool Unavailable = false);
