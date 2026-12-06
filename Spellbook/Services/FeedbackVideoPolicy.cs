using System.Globalization;
using System.Text.RegularExpressions;

namespace Spellbook.Services;

public sealed record FeedbackOpenResult(
    bool Enabled,
    bool VideoUploadsEnabled = false,
    long MaxVideoBytes = FeedbackVideoPolicy.MaxBytes,
    int MaxVideoDurationSeconds = FeedbackVideoPolicy.MaxDurationSeconds);

public sealed record FeedbackVideoSelection(
    bool Selected,
    bool Valid,
    string? Name = null,
    string? ContentType = null,
    long SizeBytes = 0,
    double? DurationSeconds = null,
    string? PreviewUrl = null,
    string? Error = null);

public sealed record AttachedFeedbackVideo(
    string DisplayName,
    string ContentType,
    long SizeBytes,
    double DurationSeconds,
    string PreviewUrl);

public static partial class FeedbackVideoPolicy
{
    public const long MaxBytes = 10L * 1024 * 1024;
    public const int MaxDurationSeconds = 60;

    public static IReadOnlyList<string> AllowedMimeTypes { get; } =
    [
        "video/mp4",
        "video/quicktime",
        "video/webm"
    ];

    public static string NormalizeMimeType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return string.Empty;
        }

        var semiIndex = contentType.IndexOf(';');
        var bare = semiIndex >= 0 ? contentType[..semiIndex] : contentType;
        return bare.Trim().ToLowerInvariant();
    }

    public static bool IsAllowedMimeType(string? contentType)
    {
        var normalized = NormalizeMimeType(contentType);
        return AllowedMimeTypes.Contains(normalized, StringComparer.Ordinal);
    }

    public static string? Validate(
        string? contentType,
        long sizeBytes,
        double? durationSeconds,
        long maxBytes = MaxBytes,
        int maxDurationSeconds = MaxDurationSeconds)
    {
        var effectiveMaxBytes = maxBytes > 0 ? maxBytes : MaxBytes;
        var effectiveMaxDuration = maxDurationSeconds > 0 ? maxDurationSeconds : MaxDurationSeconds;

        if (!IsAllowedMimeType(contentType))
        {
            return "Unsupported video format. Choose an MP4, MOV, or WebM clip.";
        }

        if (sizeBytes <= 0)
        {
            return "The selected video file is empty. Choose a different clip.";
        }

        if (sizeBytes > effectiveMaxBytes)
        {
            return $"Video is too large ({FormatSize(sizeBytes)}). Maximum allowed size is {FormatSize(effectiveMaxBytes)}.";
        }

        if (durationSeconds is null || !double.IsFinite(durationSeconds.Value) || durationSeconds.Value <= 0)
        {
            return "Could not read the video duration. Choose a supported MP4, MOV, or WebM clip.";
        }

        if (durationSeconds.Value > effectiveMaxDuration)
        {
            var seconds = (int)Math.Ceiling(durationSeconds.Value);
            return $"Video is too long ({seconds}s). Maximum allowed length is {effectiveMaxDuration} seconds.";
        }

        return null;
    }

    public static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024d * 1024d):0.##} MiB");
        }

        if (bytes >= 1024L)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024d:0.#} KiB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
    }

    public static string FormatDuration(double seconds)
    {
        var rounded = Math.Max(1, (int)Math.Round(seconds, MidpointRounding.AwayFromZero));
        return string.Create(CultureInfo.InvariantCulture, $"{rounded}s");
    }

    public static bool IsValidGitHubIssueUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && string.Equals(uri.Host, "github.com", StringComparison.Ordinal)
            && IssuePathRegex().IsMatch(uri.AbsolutePath)
            && string.IsNullOrEmpty(uri.Query)
            && string.IsNullOrEmpty(uri.Fragment);
    }

    public static string MapSubmitError(string? message, bool hasVideo)
    {
        var trimmed = string.IsNullOrWhiteSpace(message) ? string.Empty : message.Trim();
        if (trimmed.Contains("Complete the spam prevention challenge", StringComparison.OrdinalIgnoreCase))
        {
            return "Complete the spam prevention challenge before submitting. Your text is still here.";
        }

        if (hasVideo &&
            (trimmed.Contains("video", StringComparison.OrdinalIgnoreCase)
             || trimmed.Contains("format", StringComparison.OrdinalIgnoreCase)
             || trimmed.Contains("10 MiB", StringComparison.OrdinalIgnoreCase)
             || trimmed.Contains("duration", StringComparison.OrdinalIgnoreCase)
             || trimmed.Contains("public GitHub issue", StringComparison.OrdinalIgnoreCase)))
        {
            return $"Video attachment could not be submitted: {trimmed} Your text is still here; replace or remove the video and try again.";
        }

        return "Feedback could not be submitted. Your text is still here; please try again.";
    }

    [GeneratedRegex(@"^/Jamula/Spellbook/issues/\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex IssuePathRegex();
}
