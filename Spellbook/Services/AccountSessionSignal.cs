using Microsoft.JSInterop;

namespace Spellbook.Services;

public interface IAccountSessionSignal
{
    Task SubscribeAsync(Func<Task> onRemoteSignOut, CancellationToken cancellationToken = default);
    ValueTask PublishSignOutAsync(CancellationToken cancellationToken = default);
    ValueTask<bool> HasPendingProviderLogoutAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(false);
    ValueTask ClearPendingProviderLogoutAsync(CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
    ValueTask<string> GetSignOutMarkerAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(string.Empty);
}

public sealed class BrowserAccountSessionSignal(IJSRuntime js) : IAccountSessionSignal
{
    private readonly List<DotNetObjectReference<SignalRelay>> relays = [];

    public async Task SubscribeAsync(
        Func<Task> onRemoteSignOut,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onRemoteSignOut);
        var reference = DotNetObjectReference.Create(new SignalRelay(onRemoteSignOut));
        try
        {
            await js.InvokeVoidAsync(
                "spellbookAuthSession.subscribe",
                cancellationToken,
                reference);
            relays.Add(reference);
        }
        catch
        {
            reference.Dispose();
            throw;
        }
    }

    public ValueTask PublishSignOutAsync(CancellationToken cancellationToken = default) =>
        js.InvokeVoidAsync(
            "spellbookAuthSession.publishSignOut",
            cancellationToken);

    public ValueTask<bool> HasPendingProviderLogoutAsync(
        CancellationToken cancellationToken = default) =>
        js.InvokeAsync<bool>(
            "spellbookAuthSession.hasPendingProviderLogout",
            cancellationToken);

    public ValueTask ClearPendingProviderLogoutAsync(
        CancellationToken cancellationToken = default) =>
        js.InvokeVoidAsync(
            "spellbookAuthSession.clearPendingProviderLogout",
            cancellationToken);

    public ValueTask<string> GetSignOutMarkerAsync(
        CancellationToken cancellationToken = default) =>
        js.InvokeAsync<string>(
            "spellbookAuthSession.getSignOutGeneration",
            cancellationToken);

    private sealed class SignalRelay(Func<Task> onRemoteSignOut)
    {
        [JSInvokable]
        public Task HandleRemoteSignOutAsync() => onRemoteSignOut();
    }
}
