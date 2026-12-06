using System.Text.Json;

namespace Spellbook.Services;

public sealed class PagesProxyDeckProviderAdapter : IDeckProviderAdapter
{
    public const string ProxyPath = "/api/deck-import";
    private readonly Uri proxyOrigin;

    public PagesProxyDeckProviderAdapter(DeckProviderKind provider, Uri proxyOrigin, bool isEnabled)
    {
        if (!IsSafeProxyOrigin(proxyOrigin))
        {
            throw new ArgumentException(
                "Proxy origin must be an absolute HTTPS origin without credentials, custom ports, paths, or local addresses.",
                nameof(proxyOrigin));
        }

        Provider = provider;
        this.proxyOrigin = new Uri(proxyOrigin.GetLeftPart(UriPartial.Authority), UriKind.Absolute);
        IsEnabled = isEnabled && SupportsProxy(provider);
        AllowedApiHosts = [this.proxyOrigin.Host];
    }

    public DeckProviderKind Provider { get; }

    public bool IsEnabled { get; }

    public IReadOnlyList<string> AllowedApiHosts { get; }

    public static bool SupportsProxy(DeckProviderKind provider) =>
        provider == DeckProviderKind.Moxfield;

    public static bool IsSafeProxyOrigin(Uri? origin) =>
        origin is not null
        && origin.IsAbsoluteUri
        && DeckProviderUrlParser.IsSafeEndpointUri(origin, [origin.Host])
        && !IsLocalOrInternalHost(origin.Host)
        && string.IsNullOrEmpty(origin.Query)
        && string.IsNullOrEmpty(origin.Fragment)
        && origin.AbsolutePath == "/";

    private static bool IsLocalOrInternalHost(string host) =>
        string.IsNullOrEmpty(host)
        || host.EndsWith('.')
        || !host.Contains('.')
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);

    public Uri BuildEndpoint(DeckProviderReference reference)
    {
        if (reference.Provider != Provider)
        {
            throw new ArgumentException(
                $"Reference provider '{reference.Provider}' does not match adapter '{Provider}'.",
                nameof(reference));
        }

        var descriptor = DeckProviderUrlParser.GetDescriptor(Provider);
        return new Uri(proxyOrigin, $"{ProxyPath}?provider={descriptor.Id}&id={Uri.EscapeDataString(reference.DeckId)}");
    }

    public ExternalDeckPayload ParseResponse(string responseBody, DeckProviderReference reference) =>
        DeckProviderNormalizer.ParseJsonPayload(responseBody);

    public static IReadOnlySet<DeckProviderKind> ParseProxyAvailability(string json)
    {
        var enabled = new HashSet<DeckProviderKind>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return enabled;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("proxyEnabled", out var proxyEnabledElement)
                || proxyEnabledElement.ValueKind != JsonValueKind.True
                || !root.TryGetProperty("providers", out var providersElement)
                || providersElement.ValueKind != JsonValueKind.Object)
            {
                return enabled;
            }

            foreach (var descriptor in DeckProviderUrlParser.DefaultProviders)
            {
                if (!SupportsProxy(descriptor.Kind))
                {
                    continue;
                }

                if (providersElement.TryGetProperty(descriptor.Id, out var providerElement)
                    && providerElement.ValueKind == JsonValueKind.Object
                    && providerElement.TryGetProperty("enabled", out var enabledElement)
                    && enabledElement.ValueKind == JsonValueKind.True)
                {
                    enabled.Add(descriptor.Kind);
                }
            }
        }
        catch (JsonException)
        {
            return new HashSet<DeckProviderKind>();
        }

        return enabled;
    }
}
