using System.Text.Json;
using Microsoft.JSInterop;
using Spellbook.Models;

namespace Spellbook.Services;

/// <summary>
/// Adapts the existing browser <see cref="DeckStore"/> to <see cref="ILocalDeckBackingStore"/>
/// without altering guest localStorage semantics or existing backup file naming.
/// </summary>
public sealed class DeckStoreLocalBackingStore(DeckStore deckStore, IJSRuntime js) : ILocalDeckBackingStore
{
    public Task<List<Deck>> LoadDecksAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return deckStore.LoadAsync();
    }

    public Task SaveDecksAsync(List<Deck> decks, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return deckStore.SaveAsync(decks);
    }

    public Task ExportRecoveryBackupAsync(string? ownerHandle, string jsonPayload, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fileName = DeckBackupFileName.Create(ownerHandle, DeckBackupFileName.CurrentAppVersion(), DateTime.Now);
        return js.InvokeVoidAsync("spellbookStorage.download", fileName, jsonPayload).AsTask();
    }
}

/// <summary>
/// Coordinates per-user cloud persistence, account-switch isolation, bounded idempotent retries,
/// offline local fallback, optimistic concurrency resolution, explicit local-to-cloud migration,
/// and user export/deletion while guaranteeing local guest decks are never erased on failure.
/// </summary>
public sealed class PrivateDeckSyncService(
    IPrivateDeckRepository repository,
    ILocalDeckBackingStore localStore,
    int maxTransientRetries = 2)
{
    private static readonly JsonSerializerOptions ExportOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly int _maxTransientRetries = maxTransientRetries is >= 0 and <= 5
        ? maxTransientRetries
        : throw new ArgumentOutOfRangeException(nameof(maxTransientRetries), "Max transient retries must be between 0 and 5.");

    private readonly Dictionary<Guid, StoredDeckEnvelope> _cachedCloudDecks = new();
    private readonly Dictionary<Guid, DeckConflictDetails> _pendingConflicts = new();

    public StorageSyncState State { get; private set; } = StorageSyncState.GuestLocalOnly;
    public VerifiedOwnerContext? ActiveOwner { get; private set; }
    public string? LastError { get; private set; }

    public IReadOnlyList<StoredDeckEnvelope> CachedCloudDecks =>
        _cachedCloudDecks.Values
            .OrderByDescending(d => d.UpdatedUtc)
            .ThenBy(d => d.DeckId)
            .Select(DeckValidation.CloneEnvelope)
            .ToList();

    public IReadOnlyList<DeckConflictDetails> PendingConflicts => _pendingConflicts.Values.ToList();

    public async Task<IReadOnlyList<StoredDeckEnvelope>> SignInAsync(
        VerifiedOwnerContext owner,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        cancellationToken.ThrowIfCancellationRequested();

        // Always wipe the previous user's private cache before switching accounts.
        ClearPrivateState();
        ActiveOwner = owner;

        return await RefreshFromCloudAsync(cancellationToken);
    }

    public void SignOut()
    {
        ClearPrivateState();
        ActiveOwner = null;
        State = StorageSyncState.GuestLocalOnly;
    }

    public async Task<IReadOnlyList<StoredDeckEnvelope>> RefreshFromCloudAsync(CancellationToken cancellationToken = default)
    {
        var owner = ActiveOwner ?? throw new UnauthorizedAccessException("Sign in to load cloud decks.");

        try
        {
            var all = await LoadAllCloudDecksAsync(owner, cancellationToken);
            _cachedCloudDecks.Clear();
            foreach (var envelope in all)
                _cachedCloudDecks[envelope.DeckId] = DeckValidation.CloneEnvelope(envelope);

            LastError = null;
            State = _pendingConflicts.Count > 0 ? StorageSyncState.ConflictPending : StorageSyncState.SignedInSynced;
            return CachedCloudDecks;
        }
        catch (Exception ex) when (IsTransient(ex, cancellationToken))
        {
            LastError = "Cloud storage is temporarily unreachable. Your local decks remain intact.";
            State = StorageSyncState.SignedInOfflineFallback;
            return CachedCloudDecks;
        }
    }

    public async Task<DeckWriteResult> CreateCloudDeckAsync(
        Deck deck,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        if (ActiveOwner is null)
            return DeckWriteResult.Unauthorized("Sign in to save decks to your account.");

        var effectiveKey = idempotencyKey ?? $"create-{Guid.NewGuid():N}";
        var result = await ExecuteWriteWithRetryAsync(
            ct => repository.CreateAsync(ActiveOwner, deck, effectiveKey, ct),
            cancellationToken);

        ApplyWriteOutcome(result);
        return result;
    }

    public async Task<DeckWriteResult> SaveCloudDeckAsync(
        Guid deckId,
        long expectedRevision,
        Deck deck,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        if (ActiveOwner is null)
            return DeckWriteResult.Unauthorized("Sign in to update cloud decks.");

        var effectiveKey = idempotencyKey ?? $"update-{deckId:N}-{expectedRevision}-{Guid.NewGuid():N}";
        var result = await ExecuteWriteWithRetryAsync(
            ct => repository.UpdateAsync(ActiveOwner, deckId, expectedRevision, deck, effectiveKey, ct),
            cancellationToken);

        ApplyWriteOutcome(result);
        return result;
    }

    public async Task<DeckDeleteResult> DeleteCloudDeckAsync(
        Guid deckId,
        long expectedRevision,
        bool userConfirmed,
        CancellationToken cancellationToken = default)
    {
        if (ActiveOwner is null)
            return new DeckDeleteResult(DeckWriteStatus.Unauthorized, ErrorMessage: "Sign in to delete cloud decks.");
        if (!userConfirmed)
            return new DeckDeleteResult(DeckWriteStatus.InvalidInput, ErrorMessage: "Explicit confirmation is required before deleting a deck.");

        try
        {
            var result = await repository.DeleteAsync(ActiveOwner, deckId, expectedRevision, cancellationToken);
            if (result.Succeeded)
            {
                _cachedCloudDecks.Remove(deckId);
                _pendingConflicts.Remove(deckId);
                LastError = null;
                State = _pendingConflicts.Count > 0 ? StorageSyncState.ConflictPending : StorageSyncState.SignedInSynced;
            }
            else
            {
                LastError = result.ErrorMessage;
            }

            return result;
        }
        catch (Exception ex) when (IsTransient(ex, cancellationToken))
        {
            LastError = "Cloud deletion failed due to a network issue. Local decks remain intact.";
            State = StorageSyncState.SignedInOfflineFallback;
            return new DeckDeleteResult(DeckWriteStatus.Offline, ErrorMessage: LastError, IsRetryable: true);
        }
    }

    public async Task<DeckWriteResult> ResolveConflictAsync(
        DeckConflictDetails conflict,
        ConflictResolutionChoice choice,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        if (ActiveOwner is null)
            return DeckWriteResult.Unauthorized("Sign in to resolve sync conflicts.");

        if (choice == ConflictResolutionChoice.KeepServer)
        {
            var serverCopy = DeckValidation.CloneEnvelope(conflict.ServerVersion);
            _cachedCloudDecks[serverCopy.DeckId] = serverCopy;
            _pendingConflicts.Remove(conflict.DeckId);
            LastError = null;
            State = _pendingConflicts.Count > 0 ? StorageSyncState.ConflictPending : StorageSyncState.SignedInSynced;
            return DeckWriteResult.Ok(DeckValidation.CloneEnvelope(serverCopy));
        }

        if (choice == ConflictResolutionChoice.OverwriteServerWithLocal)
        {
            return await SaveCloudDeckAsync(
                conflict.DeckId,
                conflict.CurrentRevision,
                conflict.LocalAttempt,
                $"resolve-overwrite-{conflict.DeckId:N}-{conflict.CurrentRevision}",
                cancellationToken);
        }

        var copyDeck = DeckValidation.CloneDeck(conflict.LocalAttempt);
        copyDeck.Name = BuildCopyName(copyDeck.Name, " (Local copy)");
        var copyResult = await CreateCloudDeckAsync(
            copyDeck,
            $"resolve-copy-{conflict.DeckId:N}-{conflict.CurrentRevision}",
            cancellationToken);

        if (copyResult.Succeeded)
        {
            _cachedCloudDecks[conflict.DeckId] = DeckValidation.CloneEnvelope(conflict.ServerVersion);
            _pendingConflicts.Remove(conflict.DeckId);
            State = _pendingConflicts.Count > 0 ? StorageSyncState.ConflictPending : StorageSyncState.SignedInSynced;
        }

        return copyResult;
    }

    public async Task<MigrationPreview> PreviewMigrationAsync(CancellationToken cancellationToken = default)
    {
        var owner = ActiveOwner ?? throw new UnauthorizedAccessException("Sign in before previewing migration.");
        var localDecks = await localStore.LoadDecksAsync(cancellationToken);
        var cloudDecks = await LoadAllCloudDecksAsync(owner, cancellationToken);

        var cloudById = cloudDecks.ToDictionary(d => d.DeckId);
        var items = new List<MigrationPlanItem>(localDecks.Count);
        int newCount = 0, identicalCount = 0, idConflictCount = 0, nameCollisionCount = 0;

        foreach (var local in localDecks)
        {
            var clonedLocal = DeckValidation.CloneDeck(local);
            cloudById.TryGetValue(local.Id, out var byId);
            var byName = cloudDecks.FirstOrDefault(c =>
                c.DeckId != local.Id &&
                string.Equals(c.Deck.Name.Trim(), local.Name.Trim(), StringComparison.OrdinalIgnoreCase));

            if (byId is not null && DeckValidation.AreDecksContentEqual(local, byId.Deck))
            {
                identicalCount++;
                items.Add(new MigrationPlanItem(clonedLocal, DeckValidation.CloneEnvelope(byId), null, MigrationAction.SkipIdentical,
                    "Identical deck already exists in cloud storage."));
            }
            else if (byId is not null)
            {
                idConflictCount++;
                items.Add(new MigrationPlanItem(clonedLocal, DeckValidation.CloneEnvelope(byId), null, MigrationAction.KeepBothAsCopy,
                    "Cloud already has a different version with the same deck ID."));
            }
            else if (byName is not null && DeckValidation.AreDecksContentEqual(local, byName.Deck))
            {
                identicalCount++;
                items.Add(new MigrationPlanItem(clonedLocal, null, DeckValidation.CloneEnvelope(byName), MigrationAction.SkipIdentical,
                    "An identical deck with the same name already exists in cloud storage."));
            }
            else if (byName is not null)
            {
                // Never merge by display name alone; surface explicit name collision.
                nameCollisionCount++;
                items.Add(new MigrationPlanItem(clonedLocal, null, DeckValidation.CloneEnvelope(byName), MigrationAction.KeepBothAsCopy,
                    "Another cloud deck shares this display name. Choose explicitly rather than merging by name."));
            }
            else
            {
                newCount++;
                items.Add(new MigrationPlanItem(clonedLocal, null, null, MigrationAction.UploadNew,
                    "New local deck ready to upload."));
            }
        }

        return new MigrationPreview(owner.OwnerId, items, newCount, identicalCount, idConflictCount, nameCollisionCount);
    }

    public async Task<MigrationResult> ExecuteMigrationAsync(
        MigrationPreview preview,
        IReadOnlyList<MigrationDeckDecision> decisions,
        bool userConfirmed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(decisions);

        if (!userConfirmed)
            return new MigrationResult(false, false, true, 0, 0, 0, 0, ["Explicit user confirmation is required before migrating local decks."]);

        if (ActiveOwner is null || !string.Equals(ActiveOwner.OwnerId, preview.OwnerId, StringComparison.Ordinal))
            return new MigrationResult(false, false, true, 0, 0, 0, 0, ["Active account changed or signed out. Preview migration again before uploading."]);

        // Always produce a local JSON recovery backup BEFORE writing anything to cloud storage.
        try
        {
            var localSnapshot = await localStore.LoadDecksAsync(cancellationToken);
            var recoveryJson = JsonSerializer.Serialize(localSnapshot, ExportOptions);
            await localStore.ExportRecoveryBackupAsync(ActiveOwner.DisplayHandle, recoveryJson, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastError = "Migration aborted because the recovery backup could not be created. Local decks were not changed.";
            State = StorageSyncState.ErrorPreservingLocal;
            return new MigrationResult(false, false, true, 0, 0, 0, 0, [$"{LastError} ({ex.Message})"]);
        }

        var decisionMap = decisions.ToDictionary(d => d.LocalDeckId);
        var errors = new List<string>();
        int uploaded = 0, updated = 0, copied = 0, skipped = 0;

        foreach (var item in preview.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var decision = decisionMap.TryGetValue(item.LocalDeck.Id, out var chosen)
                ? chosen
                : new MigrationDeckDecision(item.LocalDeck.Id, item.RecommendedAction);

            var idempotencyKey = $"migrate-{item.LocalDeck.Id:N}-{decision.Action}";

            switch (decision.Action)
            {
                case MigrationAction.SkipIdentical:
                case MigrationAction.KeepCloud:
                    skipped++;
                    break;

                case MigrationAction.UploadNew:
                {
                    var write = await CreateCloudDeckAsync(item.LocalDeck, idempotencyKey, cancellationToken);
                    if (write.Succeeded) uploaded++;
                    else errors.Add($"Failed to upload '{item.LocalDeck.Name}': {write.ErrorMessage}");
                    break;
                }

                case MigrationAction.UpdateCloud:
                {
                    if (item.MatchingCloudById is null)
                    {
                        errors.Add($"Cannot update cloud deck for '{item.LocalDeck.Name}' without a matching cloud deck ID.");
                        break;
                    }

                    var write = await SaveCloudDeckAsync(
                        item.MatchingCloudById.DeckId,
                        item.MatchingCloudById.Revision,
                        item.LocalDeck,
                        idempotencyKey,
                        cancellationToken);
                    if (write.Succeeded) updated++;
                    else errors.Add($"Failed to update '{item.LocalDeck.Name}': {write.ErrorMessage}");
                    break;
                }

                case MigrationAction.KeepBothAsCopy:
                {
                    var copy = DeckValidation.CloneDeck(item.LocalDeck);
                    copy.Name = string.IsNullOrWhiteSpace(decision.CopyName)
                        ? BuildCopyName(copy.Name, " (Migrated copy)")
                        : decision.CopyName.Trim();
                    var write = await CreateCloudDeckAsync(copy, idempotencyKey, cancellationToken);
                    if (write.Succeeded) copied++;
                    else errors.Add($"Failed to copy '{item.LocalDeck.Name}': {write.ErrorMessage}");
                    break;
                }
            }
        }

        if (errors.Count > 0)
        {
            LastError = "Some decks could not be migrated. Local decks remain intact.";
            State = StorageSyncState.ErrorPreservingLocal;
        }

        // Local browser decks are NEVER deleted by migration; user retains full local recovery.
        return new MigrationResult(errors.Count == 0, true, true, uploaded, updated, copied, skipped, errors);
    }

    public async Task<UserAccountExport> ExportAccountDataAsync(CancellationToken cancellationToken = default)
    {
        var owner = ActiveOwner ?? throw new UnauthorizedAccessException("Sign in to export account decks.");
        var export = await repository.ExportAllAsync(owner, cancellationToken);
        var json = JsonSerializer.Serialize(export, ExportOptions);
        await localStore.ExportRecoveryBackupAsync(owner.DisplayHandle ?? "account", json, cancellationToken);
        return export;
    }

    public async Task<AccountDeletionResult> DeleteAccountDataAsync(bool userConfirmed, CancellationToken cancellationToken = default)
    {
        if (ActiveOwner is null)
            return new AccountDeletionResult(false, 0, LocalGuestDataPreserved: true, "Sign in to delete account data.");
        if (!userConfirmed)
            return new AccountDeletionResult(false, 0, LocalGuestDataPreserved: true, "Explicit confirmation is required before deleting account data.");

        var result = await repository.DeleteAllForOwnerAsync(ActiveOwner, confirmed: true, cancellationToken);
        if (result.Succeeded)
        {
            _cachedCloudDecks.Clear();
            _pendingConflicts.Clear();
            LastError = null;
            State = StorageSyncState.SignedInSynced;
        }

        return result;
    }

    private async Task<List<StoredDeckEnvelope>> LoadAllCloudDecksAsync(VerifiedOwnerContext owner, CancellationToken cancellationToken)
    {
        var all = new List<StoredDeckEnvelope>();
        var offset = 0;

        while (true)
        {
            var page = await repository.ListAsync(
                owner,
                new DeckPageRequest(offset, PrivateStorageLimits.DefaultPageSize),
                cancellationToken);
            all.AddRange(page.Items);
            if (!page.HasMore || page.Items.Count == 0)
                break;

            offset += page.Items.Count;
        }

        return all;
    }

    private async Task<DeckWriteResult> ExecuteWriteWithRetryAsync(
        Func<CancellationToken, Task<DeckWriteResult>> operation,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var result = await operation(cancellationToken);
                if (!result.IsRetryable || attempt == _maxTransientRetries)
                    return result;
            }
            catch (Exception ex) when (IsTransient(ex, cancellationToken))
            {
                if (attempt == _maxTransientRetries)
                    return DeckWriteResult.Offline($"Network error during cloud save: {ex.Message}");
            }
        }
    }

    private void ApplyWriteOutcome(DeckWriteResult result)
    {
        if (result.Succeeded && result.Envelope is not null)
        {
            _cachedCloudDecks[result.Envelope.DeckId] = DeckValidation.CloneEnvelope(result.Envelope);
            _pendingConflicts.Remove(result.Envelope.DeckId);
            LastError = null;
            State = _pendingConflicts.Count > 0 ? StorageSyncState.ConflictPending : StorageSyncState.SignedInSynced;
            return;
        }

        if (result.Status == DeckWriteStatus.Conflict && result.ConflictDetails is not null)
        {
            _pendingConflicts[result.ConflictDetails.DeckId] = result.ConflictDetails;
            LastError = result.ErrorMessage;
            State = StorageSyncState.ConflictPending;
            return;
        }

        if (result.Status is DeckWriteStatus.Offline or DeckWriteStatus.TransientFailure)
        {
            LastError = result.ErrorMessage;
            State = StorageSyncState.SignedInOfflineFallback;
            return;
        }

        LastError = result.ErrorMessage;
        State = StorageSyncState.ErrorPreservingLocal;
    }

    private void ClearPrivateState()
    {
        _cachedCloudDecks.Clear();
        _pendingConflicts.Clear();
        LastError = null;
    }

    private static bool IsTransient(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException or TimeoutException ||
        (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private static string BuildCopyName(string originalName, string suffix)
    {
        var trimmed = originalName.Trim();
        var maxBase = 160 - suffix.Length;
        return (trimmed.Length > maxBase ? trimmed[..maxBase].TrimEnd() : trimmed) + suffix;
    }
}
