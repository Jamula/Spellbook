using Microsoft.JSInterop;

namespace Spellbook.Services;

public interface IAccountSessionSignal
{
    Task SubscribeAsync(Func<Task> onRemoteSignOut, CancellationToken cancellationToken = default);
    ValueTask PublishSignOutAsync(CancellationToken cancellationToken = default);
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

    private sealed class SignalRelay(Func<Task> onRemoteSignOut)
    {
        [JSInvokable]
        public Task HandleRemoteSignOutAsync() => onRemoteSignOut();
    }
}
