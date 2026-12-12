using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace Spellbook.Services;

public static class DeckBackupFileName
{
    public static string Create(string? userIdentifier, string? appVersion, DateTime localDate) =>
        Create(userIdentifier, appVersion, localDate, Guid.NewGuid());

    public static string Create(string? userIdentifier, string? appVersion, DateTime localDate, Guid uniqueId)
    {
        var user = SanitizeUser(userIdentifier);
        var baseVersion = appVersion?.Split('+')[0];
        var version = Sanitize(baseVersion, "unknown");
        return $"{localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}-{user}-decks-{version}-{uniqueId:N}.json";
    }

    public static string CurrentAppVersion()
    {
        var version = typeof(DeckStore).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        return string.IsNullOrWhiteSpace(version) ? "unknown" : version.Split('+')[0];
    }

    private static string SanitizeUser(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "local";
        var trimmed = value.Trim();
        if (trimmed.Contains('@') ||
            trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            IsJwt(trimmed))
            return "local";
        return Sanitize(trimmed, "local");
    }

    private static bool IsJwt(string value)
    {
        var segments = value.Split('.');
        if (segments.Length != 3 ||
            segments.Any(segment => segment.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_')))
            return false;

        return IsJsonObjectSegment(segments[0]) && IsJsonObjectSegment(segments[1]);
    }

    private static bool IsJsonObjectSegment(string value)
    {
        if (value.Length == 0) return false;

        var base64 = value.Replace('-', '+').Replace('_', '/');
        base64 += (base64.Length % 4) switch
        {
            2 => "==",
            3 => "=",
            _ => ""
        };

        try
        {
            using var document = JsonDocument.Parse(Convert.FromBase64String(base64));
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Sanitize(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;

        var safe = new string(value
            .Trim()
            .Select(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '-')
            .Take(64)
            .ToArray())
            .Trim('.', '-', '_');

        return string.IsNullOrWhiteSpace(safe) ? fallback : safe;
    }
}
