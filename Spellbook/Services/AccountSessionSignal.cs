using System.Security.Cryptography;
using Microsoft.JSInterop;

namespace Spellbook.Services;

public interface IAccountSessionSignal
{
    Task SubscribeAsync(Func<Task> onRemoteSignOut, CancellationToken cancellationToken = default);
    ValueTask<string> PublishSignOutAsync(
        CancellationToken cancellationToken = default);
    ValueTask<bool> HasPendingProviderLogoutAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(false);
    ValueTask<bool> ClearPendingProviderLogoutAsync(
        string expectedSignOutGeneration,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(true);
    ValueTask<string> GetSignOutMarkerAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(string.Empty);
    ValueTask<ProviderLogoutPublicationState?> GetLocalProviderLogoutPublicationAsync(
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<ProviderLogoutPublicationState?>(null);
    ValueTask<bool> ClaimPendingProviderLogoutAsync(
        string expectedSignOutGeneration,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(true);
    ValueTask<bool> MarkPendingSignOutCleanupAsync(
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(true);
    ValueTask<bool> HasPendingSignOutCleanupAsync(
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(false);
    ValueTask<bool> ClearPendingSignOutCleanupAsync(
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(true);
    ValueTask<string?> GetProviderLogoutRecoveryMarkerAsync(
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<string?>(null);
    ValueTask<string?> EnsureProviderLogoutRecoveryMarkerAsync(
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<string?>(null);
    ValueTask<bool> ConsumeProviderLogoutRecoveryMarkerAsync(
        string expectedMarker,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(true);
}

public sealed record ProviderLogoutPublicationState(
    string SignOutGeneration,
    bool Completed);

public sealed class BrowserAccountSessionSignal(IJSRuntime js) : IAccountSessionSignal
{
    private const string PendingSignOutCleanupKey =
        "spellbook.auth.session.pending-revocation-cleanup.v1";
    private const string ProviderLogoutRecoveryMarkerKey =
        "spellbook.auth.session.provider-logout-recovery.v1";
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

    public ValueTask<string> PublishSignOutAsync(
        CancellationToken cancellationToken = default) =>
        js.InvokeAsync<string>(
            "spellbookAuthSession.publishSignOut",
            cancellationToken);

    public ValueTask<bool> HasPendingProviderLogoutAsync(
        CancellationToken cancellationToken = default) =>
        js.InvokeAsync<bool>(
            "spellbookAuthSession.hasPendingProviderLogout",
            cancellationToken);

    public ValueTask<bool> ClearPendingProviderLogoutAsync(
        string expectedSignOutGeneration,
        CancellationToken cancellationToken = default) =>
        js.InvokeAsync<bool>(
            "spellbookAuthSession.clearPendingProviderLogout",
            cancellationToken,
            expectedSignOutGeneration);

    public ValueTask<string> GetSignOutMarkerAsync(
        CancellationToken cancellationToken = default) =>
        js.InvokeAsync<string>(
            "spellbookAuthSession.getSignOutGeneration",
            cancellationToken);

    public ValueTask<ProviderLogoutPublicationState?> GetLocalProviderLogoutPublicationAsync(
        CancellationToken cancellationToken = default) =>
        js.InvokeAsync<ProviderLogoutPublicationState?>(
            "spellbookAuthSession.getLocalProviderLogoutPublication",
            cancellationToken);

    public ValueTask<bool> ClaimPendingProviderLogoutAsync(
        string expectedSignOutGeneration,
        CancellationToken cancellationToken = default) =>
        js.InvokeAsync<bool>(
            "spellbookAuthSession.claimPendingProviderLogout",
            cancellationToken,
            expectedSignOutGeneration);

    public async ValueTask<bool> MarkPendingSignOutCleanupAsync(
        CancellationToken cancellationToken = default)
    {
        await js.InvokeVoidAsync(
            "sessionStorage.setItem",
            cancellationToken,
            PendingSignOutCleanupKey,
            "1");
        return string.Equals(
            await js.InvokeAsync<string?>(
                "sessionStorage.getItem",
                cancellationToken,
                PendingSignOutCleanupKey),
            "1",
            StringComparison.Ordinal);
    }

    public async ValueTask<bool> HasPendingSignOutCleanupAsync(
        CancellationToken cancellationToken = default) =>
        await js.InvokeAsync<string?>(
            "sessionStorage.getItem",
            cancellationToken,
            PendingSignOutCleanupKey) is not null;

    public async ValueTask<bool> ClearPendingSignOutCleanupAsync(
        CancellationToken cancellationToken = default)
    {
        await js.InvokeVoidAsync(
            "sessionStorage.removeItem",
            cancellationToken,
            PendingSignOutCleanupKey);
        return !await HasPendingSignOutCleanupAsync(cancellationToken);
    }

    public ValueTask<string?> GetProviderLogoutRecoveryMarkerAsync(
        CancellationToken cancellationToken = default) =>
        js.InvokeAsync<string?>(
            "sessionStorage.getItem",
            cancellationToken,
            ProviderLogoutRecoveryMarkerKey);

    public async ValueTask<string?> EnsureProviderLogoutRecoveryMarkerAsync(
        CancellationToken cancellationToken = default)
    {
        var existing = await GetProviderLogoutRecoveryMarkerAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(existing))
            return existing;

        var marker = Convert.ToHexString(
            RandomNumberGenerator.GetBytes(32));
        await js.InvokeVoidAsync(
            "sessionStorage.setItem",
            cancellationToken,
            ProviderLogoutRecoveryMarkerKey,
            marker);
        var persisted = await GetProviderLogoutRecoveryMarkerAsync(cancellationToken);
        return string.Equals(persisted, marker, StringComparison.Ordinal)
            ? marker
            : null;
    }

    public async ValueTask<bool> ConsumeProviderLogoutRecoveryMarkerAsync(
        string expectedMarker,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedMarker);
        var persisted = await GetProviderLogoutRecoveryMarkerAsync(cancellationToken);
        if (!string.Equals(persisted, expectedMarker, StringComparison.Ordinal))
            return false;

        await js.InvokeVoidAsync(
            "sessionStorage.removeItem",
            cancellationToken,
            ProviderLogoutRecoveryMarkerKey);
        return await GetProviderLogoutRecoveryMarkerAsync(cancellationToken) is null;
    }

    private sealed class SignalRelay(Func<Task> onRemoteSignOut)
    {
        [JSInvokable]
        public Task HandleRemoteSignOutAsync() => onRemoteSignOut();
    }
}
