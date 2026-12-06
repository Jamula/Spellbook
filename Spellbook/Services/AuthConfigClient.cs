using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Spellbook.Services;

public sealed record RuntimeAuthConfig(
    bool Enabled,
    bool StorageEnabled,
    OidcClientConfiguration? OidcConfiguration)
{
    public static RuntimeAuthConfig Disabled { get; } = new(false, false, null);
}

public sealed class AuthConfigClient
{
    public const string ConfigPath = "/api/auth/config";
    public const int MaxResponseBytes = 16 * 1024;

    private readonly HttpClient httpClient;
    private readonly Uri? appOrigin;
    private Task<RuntimeAuthConfig>? cachedLoad;

    public AuthConfigClient(HttpClient httpClient, Uri? appOrigin = null)
    {
        this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        this.appOrigin = appOrigin ?? httpClient.BaseAddress;
    }

    public Task<RuntimeAuthConfig> LoadAsync(CancellationToken cancellationToken = default) =>
        FetchConfigAsync(cancellationToken);

    public async Task<RuntimeAuthConfig> EnsureLoadedAsync(
        AccountSessionBoundary boundary,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(boundary);
        if (boundary.IsSignInConfigured && cachedLoad is null)
            return new RuntimeAuthConfig(true, boundary.IsStorageEnabled, boundary.Configuration);

        var loadTask = cachedLoad;
        if (loadTask is null)
        {
            loadTask = FetchConfigAsync(cancellationToken);
            cachedLoad = loadTask;
        }

        RuntimeAuthConfig config;
        try
        {
            config = await loadTask;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cachedLoad = null;
            throw;
        }

        boundary.ApplyRuntimeConfig(config);
        if (!config.Enabled)
            cachedLoad = null;
        return config;
    }

    public static RuntimeAuthConfig ParseConfig(string? json, Uri? appOrigin)
    {
        if (string.IsNullOrWhiteSpace(json) || appOrigin is null || !appOrigin.IsAbsoluteUri)
            return RuntimeAuthConfig.Disabled;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("enabled", out var enabledElement) ||
                enabledElement.ValueKind != JsonValueKind.True)
                return RuntimeAuthConfig.Disabled;

            if (!root.TryGetProperty("authority", out var authorityElement) ||
                authorityElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("clientId", out var clientIdElement) ||
                clientIdElement.ValueKind != JsonValueKind.String)
                return RuntimeAuthConfig.Disabled;

            string? audience = null;
            if (root.TryGetProperty("audience", out var audienceElement) &&
                audienceElement.ValueKind != JsonValueKind.Null)
            {
                if (audienceElement.ValueKind != JsonValueKind.String)
                    return RuntimeAuthConfig.Disabled;
                audience = audienceElement.GetString();
            }

            var storageEnabled = root.TryGetProperty("storageEnabled", out var storageElement) &&
                storageElement.ValueKind == JsonValueKind.True;

            var origin = appOrigin.GetLeftPart(UriPartial.Authority);
            var oidc = OidcClientConfiguration.Create(
                authorityElement.GetString()!,
                clientIdElement.GetString()!,
                $"{origin}/authentication/login-callback",
                $"{origin}/settings",
                scope: "openid profile",
                audience: audience);

            return new RuntimeAuthConfig(true, storageEnabled, oidc);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return RuntimeAuthConfig.Disabled;
        }
    }

    private async Task<RuntimeAuthConfig> FetchConfigAsync(CancellationToken cancellationToken)
    {
        if (appOrigin is null || !appOrigin.IsAbsoluteUri)
            return RuntimeAuthConfig.Disabled;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(appOrigin, ConfigPath));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK)
                return RuntimeAuthConfig.Disabled;

            if (response.Content.Headers.ContentLength is > MaxResponseBytes)
                return RuntimeAuthConfig.Disabled;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var body = await ReadBoundedUtf8Async(stream, MaxResponseBytes, cancellationToken);
            return body is null ? RuntimeAuthConfig.Disabled : ParseConfig(body, appOrigin);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return RuntimeAuthConfig.Disabled;
        }
    }

    private static async Task<string?> ReadBoundedUtf8Async(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
                return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            if (buffer.Length + read > maxBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }
    }
}
