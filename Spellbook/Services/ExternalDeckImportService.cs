using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Components.WebAssembly.Http;

namespace Spellbook.Services;

public sealed class HttpDeckProviderTransport(HttpClient httpClient, TimeProvider? timeProvider = null)
    : IDeckProviderTransport
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<DeckProviderHttpResponse> GetAsync(
        Uri endpoint,
        int maxBytes,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.SetBrowserRequestMode(BrowserRequestMode.Cors);
        request.SetBrowserRequestCredentials(BrowserRequestCredentials.Omit);
        request.SetBrowserRequestOption("redirect", "error");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeoutCts.Token);

        var statusCode = (int)response.StatusCode;
        var retryAfter = ResolveRetryAfter(response.Headers.RetryAfter);

        if (statusCode is >= 300 and < 400)
        {
            return new DeckProviderHttpResponse(statusCode, null, response.Headers.Location, retryAfter);
        }

        if (statusCode is < 200 or >= 300)
        {
            return new DeckProviderHttpResponse(statusCode, null, RetryAfter: retryAfter);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token);
        var buffer = new byte[8192];
        using var memory = new MemoryStream();
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, timeoutCts.Token);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return new DeckProviderHttpResponse(statusCode, null, null, retryAfter, Truncated: true);
            }

            memory.Write(buffer, 0, read);
        }

        var body = Encoding.UTF8.GetString(memory.ToArray());
        return new DeckProviderHttpResponse(statusCode, body, null, retryAfter);
    }

    private TimeSpan? ResolveRetryAfter(RetryConditionHeaderValue? header)
    {
        if (header is null)
        {
            return null;
        }

        var wait = header.Delta ?? (header.Date!.Value - clock.GetUtcNow());
        return wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(1);
    }
}

public sealed class ExternalDeckImportService
{
    public const int MaxResponseBytes = 2_000_000;
    public const int MaxStatusResponseBytes = 16_384;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultRateLimitCooldown = TimeSpan.FromSeconds(30);
    private static readonly HttpClient FallbackHttpClient = new();
    private readonly IDeckProviderTransport transport;
    private readonly Dictionary<DeckProviderKind, IDeckProviderAdapter> adapters;
    private readonly Dictionary<DeckProviderKind, (DateTimeOffset StartedAt, TimeSpan Duration)> rateLimitCooldowns = new();
    private readonly TimeProvider clock;

    public ExternalDeckImportService(
        IDeckProviderTransport transport,
        IEnumerable<IDeckProviderAdapter> adapters,
        TimeProvider? timeProvider = null,
        Uri? proxyOrigin = null)
    {
        this.transport = transport;
        this.adapters = adapters.ToDictionary(adapter => adapter.Provider);
        clock = timeProvider ?? TimeProvider.System;
        ProxyOrigin = PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(proxyOrigin) ? proxyOrigin : null;
    }

    public Uri? ProxyOrigin { get; }

    public static ExternalDeckImportService CreateDefault(HttpClient? httpClient = null) =>
        new(new HttpDeckProviderTransport(httpClient ?? FallbackHttpClient), []);

    public static ExternalDeckImportService CreateWithPagesProxy(
        HttpClient? httpClient,
        Uri? proxyOrigin,
        IEnumerable<DeckProviderKind>? enabledProviders = null,
        TimeProvider? timeProvider = null)
    {
        var transport = new HttpDeckProviderTransport(httpClient ?? FallbackHttpClient, timeProvider);
        if (!PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(proxyOrigin))
        {
            return new ExternalDeckImportService(transport, [], timeProvider);
        }

        var safeOrigin = proxyOrigin!;
        var enabledSet = enabledProviders is null
            ? new HashSet<DeckProviderKind>()
            : new HashSet<DeckProviderKind>(enabledProviders);
        var proxyAdapters = DeckProviderUrlParser.DefaultProviders
            .Select(descriptor => (IDeckProviderAdapter)new PagesProxyDeckProviderAdapter(
                descriptor.Kind,
                safeOrigin,
                enabledSet.Contains(descriptor.Kind)))
            .ToArray();
        return new ExternalDeckImportService(
            transport,
            proxyAdapters,
            timeProvider,
            safeOrigin);
    }

    public Task<IReadOnlySet<DeckProviderKind>> RefreshProxyAvailabilityAsync(
        CancellationToken cancellationToken = default) =>
        ProxyOrigin is null
            ? Task.FromResult<IReadOnlySet<DeckProviderKind>>(new HashSet<DeckProviderKind>())
            : RefreshProxyAvailabilityAsync(ProxyOrigin, cancellationToken);

    public async Task<IReadOnlySet<DeckProviderKind>> RefreshProxyAvailabilityAsync(
        Uri proxyOrigin,
        CancellationToken cancellationToken = default)
    {
        var empty = new HashSet<DeckProviderKind>();
        if (!PagesProxyDeckProviderAdapter.IsSafeProxyOrigin(proxyOrigin))
        {
            DisableProxyAdapters();
            return empty;
        }

        var statusEndpoint = new Uri(proxyOrigin, PagesProxyDeckProviderAdapter.ProxyPath);
        DeckProviderHttpResponse response;
        try
        {
            response = await transport.GetAsync(statusEndpoint, MaxStatusResponseBytes, DefaultTimeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
        {
            DisableProxyAdapters();
            return empty;
        }

        if (response.StatusCode != 200 || response.Truncated)
        {
            DisableProxyAdapters();
            return empty;
        }

        var enabled = PagesProxyDeckProviderAdapter.ParseProxyAvailability(response.Body ?? string.Empty);
        foreach (var descriptor in DeckProviderUrlParser.DefaultProviders)
        {
            adapters[descriptor.Kind] = new PagesProxyDeckProviderAdapter(
                descriptor.Kind,
                proxyOrigin,
                enabled.Contains(descriptor.Kind));
        }

        return enabled;
    }

    public IReadOnlyList<DeckProviderDescriptor> GetProviders() =>
        DeckProviderUrlParser.DefaultProviders
            .Select(descriptor =>
            {
                if (adapters.TryGetValue(descriptor.Kind, out var adapter) && adapter.IsEnabled)
                {
                    var summary = adapter is PagesProxyDeckProviderAdapter
                        ? $"Read-only public deck import is enabled via the Spellbook Pages proxy for {descriptor.DisplayName}. Spellbook previews cards before saving and never requests credentials."
                        : $"Read-only public deck import is enabled for {descriptor.DisplayName}. Spellbook previews cards before saving and never requests credentials.";
                    return descriptor with
                    {
                        IsDirectImportAvailable = true,
                        AvailabilitySummary = summary
                    };
                }

                return descriptor;
            })
            .ToList();

    public async Task<ExternalDeckImportResult> FetchPreviewAsync(
        DeckProviderKind provider,
        string? urlOrId,
        string? deckNameOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (!DeckProviderUrlParser.TryParse(provider, urlOrId, out var reference, out var parseError))
        {
            return Failure(ExternalDeckImportErrorKind.InvalidInput, parseError);
        }

        var descriptor = DeckProviderUrlParser.GetDescriptor(provider);
        if (!adapters.TryGetValue(provider, out var adapter) || !adapter.IsEnabled)
        {
            return Failure(
                ExternalDeckImportErrorKind.ProviderUnavailable,
                $"{descriptor.AvailabilitySummary} {descriptor.FallbackGuidance}");
        }

        var now = clock.GetUtcNow();
        if (rateLimitCooldowns.TryGetValue(provider, out var cooldown))
        {
            var elapsed = now > cooldown.StartedAt ? now - cooldown.StartedAt : TimeSpan.Zero;
            var remaining = elapsed < cooldown.Duration ? cooldown.Duration - elapsed : TimeSpan.Zero;
            if (remaining > TimeSpan.Zero)
            {
                return Failure(
                    ExternalDeckImportErrorKind.RateLimited,
                    $"{descriptor.DisplayName} rate limit is active. Wait {Math.Ceiling(remaining.TotalSeconds)} seconds before retrying, or paste a deck list instead.",
                    remaining);
            }

            rateLimitCooldowns.Remove(provider);
        }

        var endpoint = adapter.BuildEndpoint(reference!);
        if (!DeckProviderUrlParser.IsSafeEndpointUri(endpoint, adapter.AllowedApiHosts))
        {
            return Failure(
                ExternalDeckImportErrorKind.InvalidInput,
                $"{descriptor.DisplayName} endpoint failed safety validation. Export the deck list and paste it instead.");
        }

        DeckProviderHttpResponse response;
        try
        {
            response = await transport.GetAsync(endpoint, MaxResponseBytes, DefaultTimeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Failure(
                ExternalDeckImportErrorKind.Timeout,
                $"Timed out waiting for {descriptor.DisplayName}. Retry later or paste an exported deck list.");
        }
        catch (HttpRequestException)
        {
            return Failure(
                ExternalDeckImportErrorKind.NetworkError,
                $"Could not reach {descriptor.DisplayName} from this browser. {descriptor.FallbackGuidance}");
        }

        if (response.StatusCode is >= 300 and < 400)
        {
            return Failure(
                ExternalDeckImportErrorKind.RedirectBlocked,
                $"{descriptor.DisplayName} redirected the request; redirects are blocked for safety. {descriptor.FallbackGuidance}");
        }

        if (response.StatusCode is 401 or 403 or 404)
        {
            return Failure(
                ExternalDeckImportErrorKind.NotFoundOrPrivate,
                $"Could not access that {descriptor.DisplayName} deck. Confirm it is public (Spellbook never asks for third-party logins), or export and paste the deck list.");
        }

        if (response.StatusCode == 429)
        {
            var wait = ClampCooldown(response.RetryAfter ?? DefaultRateLimitCooldown);
            rateLimitCooldowns[provider] = (clock.GetUtcNow(), wait);
            return Failure(
                ExternalDeckImportErrorKind.RateLimited,
                $"{descriptor.DisplayName} rate-limited this request. Wait {Math.Ceiling(wait.TotalSeconds)} seconds before retrying, or paste an exported deck list.",
                wait);
        }

        if (response.StatusCode is < 200 or >= 300)
        {
            return Failure(
                ExternalDeckImportErrorKind.NetworkError,
                $"{descriptor.DisplayName} returned HTTP {response.StatusCode}. Retry later or paste an exported deck list.");
        }

        if (response.Truncated)
        {
            return Failure(
                ExternalDeckImportErrorKind.ResponseTooLarge,
                $"{descriptor.DisplayName} returned a response larger than 2 MB. Export the deck list and paste or upload it instead.");
        }

        try
        {
            var payload = adapter.ParseResponse(response.Body ?? string.Empty, reference!);
            var normalized = DeckProviderNormalizer.Normalize(payload, deckNameOverride);
            return new ExternalDeckImportResult(normalized, null, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return Failure(
                ExternalDeckImportErrorKind.MalformedPayload,
                $"Could not read the deck returned by {descriptor.DisplayName}: {ex.Message}");
        }
    }

    private static TimeSpan ClampCooldown(TimeSpan value)
    {
        return value < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : value;
    }

    private static ExternalDeckImportResult Failure(
        ExternalDeckImportErrorKind kind,
        string message,
        TimeSpan? retryAfter = null) =>
        new(null, kind, message, retryAfter);

    private void DisableProxyAdapters()
    {
        foreach (var key in adapters
            .Where(pair => pair.Value is PagesProxyDeckProviderAdapter)
            .Select(pair => pair.Key)
            .ToList())
        {
            adapters.Remove(key);
        }
    }
}
