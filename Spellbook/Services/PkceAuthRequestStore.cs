using System.Text.Json;
using Microsoft.JSInterop;

namespace Spellbook.Services;

public interface IPkceAuthRequestStore
{
    ValueTask SaveAsync(PkceAuthRequest request, CancellationToken cancellationToken = default);
    ValueTask<PkceAuthRequest?> TakeAsync(CancellationToken cancellationToken = default);
    ValueTask ClearAsync(CancellationToken cancellationToken = default);
    ValueTask RevokeAsync(CancellationToken cancellationToken = default);
}

public sealed class BrowserPkceAuthRequestStore(IJSRuntime js) : IPkceAuthRequestStore
{
    private const string StorageKey = "spellbook.pkce.transaction.v1";
    private const string GenerationKey = "spellbook.pkce.generation.v1";

    public ValueTask SaveAsync(PkceAuthRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var serialized = JsonSerializer.Serialize(request);
        return js.InvokeVoidAsync("spellbookAuthTransaction.save", cancellationToken, StorageKey, serialized, GenerationKey);
    }

    public async ValueTask<PkceAuthRequest?> TakeAsync(CancellationToken cancellationToken = default)
    {
        var serialized = await js.InvokeAsync<string?>(
            "spellbookAuthTransaction.take",
            cancellationToken,
            StorageKey,
            GenerationKey);
        if (serialized is null)
            return null;

        try
        {
            return JsonSerializer.Deserialize<PkceAuthRequest>(serialized);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken = default) =>
        js.InvokeVoidAsync("spellbookAuthTransaction.clear", cancellationToken, StorageKey);

    public ValueTask RevokeAsync(CancellationToken cancellationToken = default) =>
        js.InvokeVoidAsync("spellbookAuthTransaction.revoke", cancellationToken, GenerationKey);
}
