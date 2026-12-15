using System.Text.Json;
using Microsoft.JSInterop;

namespace Spellbook.Services;

public interface IPkceAuthRequestStore
{
    ValueTask SaveAsync(PkceAuthRequest request, CancellationToken cancellationToken = default);
    ValueTask<PkceAuthRequest?> TakeAsync(CancellationToken cancellationToken = default);
    ValueTask ClearAsync(CancellationToken cancellationToken = default);
    ValueTask DiscardAsync(
        PkceAuthRequest request,
        CancellationToken cancellationToken = default);
    ValueTask RevokeAsync(CancellationToken cancellationToken = default);
}

public sealed class BrowserPkceAuthRequestStore(IJSRuntime js) : IPkceAuthRequestStore
{
    private const string StorageKey = "spellbook.pkce.transaction.v1";
    private const string GenerationKey = "spellbook.pkce.generation.v1";
    private const string SignOutGenerationKey = "spellbook.auth.session.sign-out-generation.v1";

    public ValueTask SaveAsync(PkceAuthRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var serialized = JsonSerializer.Serialize(request);
        return js.InvokeVoidAsync(
            "spellbookAuthTransaction.save",
            cancellationToken,
            StorageKey,
            serialized,
            GenerationKey,
            SignOutGenerationKey);
    }

    public async ValueTask<PkceAuthRequest?> TakeAsync(CancellationToken cancellationToken = default)
    {
        var serialized = await js.InvokeAsync<string?>(
            "spellbookAuthTransaction.take",
            cancellationToken,
            StorageKey,
            GenerationKey,
            SignOutGenerationKey);
        if (serialized is null)
            return null;

        try
        {
            var restored = JsonSerializer.Deserialize<PkceAuthRequest>(serialized);
            return IsValidRestoredRequest(restored) ? restored : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsValidRestoredRequest(PkceAuthRequest? request)
    {
        if (request is null ||
            request.AuthorizationUri is null ||
            string.IsNullOrWhiteSpace(request.State) ||
            string.IsNullOrWhiteSpace(request.Nonce) ||
            string.IsNullOrWhiteSpace(request.CodeVerifier) ||
            string.IsNullOrWhiteSpace(request.CodeChallenge))
            return false;

        return request.ExpiresAtUtc > request.CreatedAtUtc;
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken = default) =>
        js.InvokeVoidAsync("spellbookAuthTransaction.clear", cancellationToken, StorageKey);

    public ValueTask DiscardAsync(
        PkceAuthRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var serialized = JsonSerializer.Serialize(request);
        return js.InvokeVoidAsync(
            "spellbookAuthTransaction.discard",
            cancellationToken,
            StorageKey,
            serialized);
    }

    public ValueTask RevokeAsync(CancellationToken cancellationToken = default) =>
        js.InvokeVoidAsync("spellbookAuthTransaction.revoke", cancellationToken, GenerationKey);
}
