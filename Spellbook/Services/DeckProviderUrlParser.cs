using System.Text.RegularExpressions;

namespace Spellbook.Services;

public static partial class DeckProviderUrlParser
{
    private const int MaxInputLength = 512;

    public static IReadOnlyList<DeckProviderDescriptor> DefaultProviders { get; } =
    [
        new(
            DeckProviderKind.Moxfield,
            "moxfield",
            "Moxfield",
            ["moxfield.com", "www.moxfield.com"],
            false,
            "Direct browser import is unavailable: Moxfield does not publish an official public deck API and blocks cross-origin browser requests.",
            "Export your deck as TXT from Moxfield and use the deck-list paste or file import above."),
        new(
            DeckProviderKind.Archidekt,
            "archidekt",
            "Archidekt",
            ["archidekt.com", "www.archidekt.com"],
            false,
            "Direct browser import is unavailable: Archidekt has no documented public API terms for automated access and does not allow third-party browser CORS.",
            "Export your deck as TXT or CSV from Archidekt and use the deck-list paste or file import above."),
        new(
            DeckProviderKind.Scryfall,
            "scryfall",
            "Scryfall",
            ["scryfall.com", "www.scryfall.com"],
            false,
            "Direct browser import is unavailable: Scryfall's official REST API documents card data but does not expose a public deck endpoint.",
            "Export your deck as TXT or CSV from Scryfall and use the deck-list paste or file import above.")
    ];

    public static DeckProviderDescriptor GetDescriptor(DeckProviderKind provider) =>
        DefaultProviders.First(descriptor => descriptor.Kind == provider);

    public static bool TryParse(
        DeckProviderKind provider,
        string? input,
        out DeckProviderReference? reference,
        out string error)
    {
        reference = null;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(input))
        {
            error = "Enter a public deck URL or deck ID.";
            return false;
        }

        var trimmed = input.Trim();
        if (trimmed.Length > MaxInputLength)
        {
            error = "Deck URL or ID must be 512 characters or fewer.";
            return false;
        }

        var descriptor = GetDescriptor(provider);
        var looksLikeUrl = trimmed.Contains("://", StringComparison.Ordinal)
            || trimmed.IndexOfAny(['/', '.', ':', '?', '#']) >= 0;

        string? deckId;
        if (looksLikeUrl)
        {
            if (!TryExtractFromUrl(descriptor, trimmed, out deckId, out error))
            {
                return false;
            }
        }
        else
        {
            deckId = NormalizeRawId(provider, trimmed);
            if (deckId is null)
            {
                error = $"Enter a valid {descriptor.DisplayName} public deck URL or deck ID.";
                return false;
            }
        }

        var canonicalUrl = BuildCanonicalUrl(provider, deckId!);
        reference = new DeckProviderReference(provider, deckId!, canonicalUrl);
        return true;
    }

    public static bool IsSafeEndpointUri(Uri endpoint, IReadOnlyList<string> allowedHosts) =>
        endpoint.IsAbsoluteUri
        && endpoint.Scheme == Uri.UriSchemeHttps
        && string.IsNullOrEmpty(endpoint.UserInfo)
        && endpoint.IsDefaultPort
        && endpoint.HostNameType == UriHostNameType.Dns
        && !endpoint.IsLoopback
        && allowedHosts.Contains(endpoint.Host, StringComparer.OrdinalIgnoreCase);

    private static bool TryExtractFromUrl(
        DeckProviderDescriptor descriptor,
        string value,
        out string? deckId,
        out string error)
    {
        deckId = null;
        error = string.Empty;

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            error = $"Enter a valid HTTPS {descriptor.DisplayName} deck URL or raw deck ID.";
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            error = "Only HTTPS deck URLs are supported.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "Deck URLs cannot include usernames or passwords.";
            return false;
        }

        if (!uri.IsDefaultPort)
        {
            error = "Deck URLs cannot specify a custom port.";
            return false;
        }

        if (uri.HostNameType != UriHostNameType.Dns || uri.IsLoopback)
        {
            error = "Local, private, and IP-address URLs are not allowed.";
            return false;
        }

        if (!descriptor.AllowedHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
        {
            error = $"URL host '{uri.Host}' is not allowed for {descriptor.DisplayName}.";
            return false;
        }

        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        deckId = descriptor.Kind switch
        {
            DeckProviderKind.Moxfield => ExtractMoxfieldId(segments),
            DeckProviderKind.Archidekt => ExtractArchidektId(segments),
            _ => ExtractScryfallId(segments)
        };

        if (deckId is null)
        {
            error = $"URL path is not a supported {descriptor.DisplayName} public deck URL.";
            return false;
        }

        return true;
    }

    private static string? ExtractMoxfieldId(string[] segments) =>
        segments.Length == 2 && segments[0].Equals("decks", StringComparison.OrdinalIgnoreCase)
            ? NormalizeRawId(DeckProviderKind.Moxfield, segments[1])
            : null;

    private static string? ExtractArchidektId(string[] segments) =>
        segments.Length is 2 or 3 && segments[0].Equals("decks", StringComparison.OrdinalIgnoreCase)
            ? NormalizeRawId(DeckProviderKind.Archidekt, segments[1])
            : null;

    private static string? ExtractScryfallId(string[] segments)
    {
        if (segments.Length == 2 && segments[0].Equals("decks", StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeRawId(DeckProviderKind.Scryfall, segments[1]);
        }

        if (segments.Length == 3
            && ScryfallHandle().IsMatch(segments[0])
            && segments[1].Equals("decks", StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeRawId(DeckProviderKind.Scryfall, segments[2]);
        }

        return null;
    }

    private static string? NormalizeRawId(DeckProviderKind provider, string raw) => provider switch
    {
        DeckProviderKind.Moxfield when MoxfieldId().IsMatch(raw) => raw,
        DeckProviderKind.Archidekt when ArchidektId().IsMatch(raw) => raw,
        DeckProviderKind.Scryfall when ScryfallDeckId().IsMatch(raw) => raw.ToLowerInvariant(),
        _ => null
    };

    private static string BuildCanonicalUrl(DeckProviderKind provider, string deckId) => provider switch
    {
        DeckProviderKind.Moxfield => $"https://moxfield.com/decks/{deckId}",
        DeckProviderKind.Archidekt => $"https://archidekt.com/decks/{deckId}",
        _ => $"https://scryfall.com/decks/{deckId}"
    };

    [GeneratedRegex("^[A-Za-z0-9_-]{6,64}$")]
    private static partial Regex MoxfieldId();

    [GeneratedRegex("^[1-9][0-9]{0,11}$")]
    private static partial Regex ArchidektId();

    [GeneratedRegex("^@[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex ScryfallHandle();

    [GeneratedRegex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex ScryfallDeckId();
}
