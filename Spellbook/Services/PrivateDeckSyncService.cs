using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using Microsoft.JSInterop;
using Spellbook.Models;

namespace Spellbook.Services;

/// <summary>
/// Adapts the existing browser <see cref="DeckStore"/> to <see cref="ILocalDeckBackingStore"/>
/// without altering guest localStorage semantics or existing backup file naming.
/// </summary>
public interface IRecoveryDraftBackingStore
{
    Task<IReadOnlyList<PrivateDeckSyncService.RecoveryDraft>> LoadRecoveryDraftsAsync(string ownerId, CancellationToken cancellationToken = default);
    Task SaveRecoveryDraftAsync(string ownerId, PrivateDeckSyncService.RecoveryDraft draft, CancellationToken cancellationToken = default);
    Task DeleteRecoveryDraftAsync(string ownerId, PrivateDeckSyncService.RecoveryDraft draft, CancellationToken cancellationToken = default);
}

public sealed class DeckStoreLocalBackingStore(DeckStore deckStore, IJSRuntime js) : ILocalDeckBackingStore, IRecoveryDraftBackingStore
{
    private static readonly JsonSerializerOptions DraftOptions = new(JsonSerializerDefaults.Web);
    private sealed record StoredDraft(string OwnerId, PrivateDeckSyncService.RecoveryDraft Draft);

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Prefix(string ownerId) => $"spellbook.private-draft.v1.{Hash(ownerId)}.";
    private static string DraftKey(string ownerId, PrivateDeckSyncService.RecoveryDraft draft) =>
        Prefix(ownerId) + Hash(JsonSerializer.Serialize(draft, DraftOptions));

    public async Task<IReadOnlyList<PrivateDeckSyncService.RecoveryDraft>> LoadRecoveryDraftsAsync(string ownerId, CancellationToken cancellationToken = default)
    {
        var keys = await js.InvokeAsync<string[]>("spellbookStorage.keys", cancellationToken, Prefix(ownerId));
        var drafts = new List<PrivateDeckSyncService.RecoveryDraft>(keys.Length);
        foreach (var key in keys)
        {
            var json = await js.InvokeAsync<string?>("spellbookStorage.get", cancellationToken, key);
            if (json is null) continue;
            var stored = JsonSerializer.Deserialize<StoredDraft>(json, DraftOptions)
                ?? throw new InvalidDataException("A recovery draft is invalid.");
            if (!string.Equals(stored.OwnerId, ownerId, StringComparison.Ordinal) || stored.Draft is null ||
                !string.Equals(key, DraftKey(ownerId, stored.Draft), StringComparison.Ordinal))
                throw new InvalidDataException("A recovery draft does not match its owner or storage key.");
            drafts.Add(stored.Draft);
        }
        return drafts;
    }

    public Task SaveRecoveryDraftAsync(string ownerId, PrivateDeckSyncService.RecoveryDraft draft, CancellationToken cancellationToken = default) =>
        js.InvokeVoidAsync("spellbookStorage.set", cancellationToken, DraftKey(ownerId, draft),
            JsonSerializer.Serialize(new StoredDraft(ownerId, draft), DraftOptions)).AsTask();

    public Task DeleteRecoveryDraftAsync(string ownerId, PrivateDeckSyncService.RecoveryDraft draft, CancellationToken cancellationToken = default) =>
        js.InvokeVoidAsync("spellbookStorage.remove", cancellationToken, DraftKey(ownerId, draft)).AsTask();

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
    int maxTransientRetries = 2,
    TimeProvider? timeProvider = null)
{
    private static readonly JsonSerializerOptions ExportOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly int _maxTransientRetries = maxTransientRetries is >= 0 and <= 5
        ? maxTransientRetries
        : throw new ArgumentOutOfRangeException(nameof(maxTransientRetries), "Max transient retries must be between 0 and 5.");

    private readonly Dictionary<Guid, StoredDeckEnvelope> _cachedCloudDecks = new();
    private readonly Dictionary<Guid, DeckConflictDetails> _pendingConflicts = new();
    private readonly Dictionary<string, Dictionary<string, RecoveryDraft>> _drafts = new(StringComparer.Ordinal);
    private static readonly ConditionalWeakTable<MigrationPreview, PreviewIdentity> PreviewIdentities = new();
    private readonly object _instanceIdentity = new();
    private long _generation;
    private bool _recoveryReady;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public sealed record RecoveryDraft(string Key, Guid? DeckId, long? ExpectedRevision, Deck Deck, DateTimeOffset CreatedUtc);
    private sealed class PreviewIdentity(object service, long generation, DateTimeOffset createdUtc)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public object Service { get; } = service;
        public long Generation { get; } = generation;
        public DateTimeOffset CreatedUtc { get; } = createdUtc;
    }

    public StorageSyncState State { get; private set; } = StorageSyncState.GuestLocalOnly;
    public VerifiedOwnerContext? ActiveOwner { get; private set; }
    public string? LastError { get; private set; }

    public IReadOnlyList<StoredDeckEnvelope> CachedCloudDecks =>
        _cachedCloudDecks.Values
            .OrderByDescending(d => d.UpdatedUtc)
            .ThenBy(d => d.DeckId)
            .Select(DeckValidation.CloneEnvelope)
            .ToList();

    public IReadOnlyList<DeckConflictDetails> PendingConflicts => _pendingConflicts.Values.Select(CloneConflict).ToList();

    public IReadOnlyList<RecoveryDraft> RecoveryDrafts =>
        ActiveOwner is not null && _drafts.TryGetValue(ActiveOwner.OwnerId, out var drafts)
            ? drafts.Values.Select(CloneDraft).ToList() : [];

    public async Task<IReadOnlyList<StoredDeckEnvelope>> SignInAsync(
        VerifiedOwnerContext owner,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        cancellationToken.ThrowIfCancellationRequested();

        // Always wipe the previous user's private cache before switching accounts.
        _generation++;
        ClearPrivateState();
        ActiveOwner = owner;

        var generation = _generation;
        if (localStore is IRecoveryDraftBackingStore recoveryStore)
        {
            try
            {
                var loaded = await recoveryStore.LoadRecoveryDraftsAsync(owner.OwnerId, cancellationToken);
                EnsureCurrent(owner, generation);
                if (!_drafts.TryGetValue(owner.OwnerId, out var drafts))
                    _drafts[owner.OwnerId] = drafts = new(StringComparer.Ordinal);
                foreach (var draft in loaded)
                {
                    if (draft is null || DeckValidation.ValidateIdempotencyKey(draft.Key) is not null ||
                        DeckValidation.ValidateDeck(draft.Deck) is not null || draft.CreatedUtc == default ||
                        (draft.DeckId.HasValue != draft.ExpectedRevision.HasValue) ||
                        (draft.DeckId.HasValue && (draft.DeckId == Guid.Empty || draft.ExpectedRevision < 1)))
                        throw new InvalidDataException("A recovery draft is invalid; no data was changed.");
                    if (drafts.TryGetValue(draft.Key, out var existing) &&
                        (existing.CreatedUtc != draft.CreatedUtc || existing.DeckId != draft.DeckId ||
                         existing.ExpectedRevision != draft.ExpectedRevision || PayloadHash(existing.Deck) != PayloadHash(draft.Deck)))
                        throw new InvalidDataException("Conflicting recovery drafts share a retry key; no data was changed.");
                    drafts[draft.Key] = CloneDraft(draft);
                }
                _recoveryReady = true;
            }
            catch (Exception ex) when (IsLocalStorageFailure(ex))
            {
                EnsureCurrent(owner, generation);
                LastError = "Recovery drafts could not be loaded; cloud saves are disabled.";
                State = StorageSyncState.ErrorPreservingLocal;
                throw;
            }
        }
        return await RefreshFromCloudAsync(cancellationToken);
    }

    public void SignOut()
    {
        _generation++;
        ClearPrivateState();
        ActiveOwner = null;
        State = StorageSyncState.GuestLocalOnly;
    }

    public async Task<IReadOnlyList<StoredDeckEnvelope>> RefreshFromCloudAsync(CancellationToken cancellationToken = default)
    {
        var owner = ActiveOwner ?? throw new UnauthorizedAccessException("Sign in to load cloud decks.");
        var generation = _generation;

        try
        {
            var all = await LoadAllCloudDecksAsync(owner, generation, cancellationToken);
            EnsureCurrent(owner, generation);
            _cachedCloudDecks.Clear();
            foreach (var envelope in all)
                _cachedCloudDecks[envelope.DeckId] = DeckValidation.CloneEnvelope(envelope);

            LastError = null;
            State = _pendingConflicts.Count > 0 ? StorageSyncState.ConflictPending : StorageSyncState.SignedInSynced;
            return CachedCloudDecks;
        }
        catch (Exception ex) when (IsTransient(ex, cancellationToken))
        {
            EnsureCurrent(owner, generation);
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
        var owner = ActiveOwner;
        if (owner is null)
            return DeckWriteResult.Unauthorized("Sign in to save decks to your account.");
        var error = DeckValidation.ValidateDeck(deck);
        if (error is not null)
        {
            var invalid = DeckWriteResult.Invalid(error);
            ApplyWriteOutcome(invalid);
            return invalid;
        }

        var effectiveKey = idempotencyKey ?? $"create-{Guid.NewGuid():N}";
        return await WriteDraftAsync(owner, _generation, new RecoveryDraft(effectiveKey, null, null, DeckValidation.CloneDeck(deck), _time.GetUtcNow()), cancellationToken);
    }

    public async Task<DeckWriteResult> SaveCloudDeckAsync(
        Guid deckId,
        long expectedRevision,
        Deck deck,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        var owner = ActiveOwner;
        if (owner is null)
            return DeckWriteResult.Unauthorized("Sign in to update cloud decks.");
        var error = DeckValidation.ValidateDeck(deck);
        if (error is not null)
        {
            var invalid = DeckWriteResult.Invalid(error);
            ApplyWriteOutcome(invalid);
            return invalid;
        }

        var effectiveKey = idempotencyKey ?? $"update-{deckId:N}-{expectedRevision}-{Guid.NewGuid():N}";
        return await WriteDraftAsync(owner, _generation, new RecoveryDraft(effectiveKey, deckId, expectedRevision, DeckValidation.CloneDeck(deck), _time.GetUtcNow()), cancellationToken);
    }

    public Task<DeckWriteResult> RetryRecoveryDraftAsync(string key, CancellationToken cancellationToken = default)
    {
        var owner = ActiveOwner;
        if (owner is null)
            return Task.FromResult(DeckWriteResult.Unauthorized("Sign in to retry a cloud save."));
        if (!_drafts.TryGetValue(owner.OwnerId, out var drafts) || !drafts.TryGetValue(key, out var draft))
            return Task.FromResult(DeckWriteResult.NotFound("Recovery draft not found."));
        if (IsRetryExpired(draft.CreatedUtc))
            return Task.FromResult(DeckWriteResult.Invalid("The retry safety window has expired. Keep this draft and reconcile it with cloud data before saving again."));
        return WriteDraftAsync(owner, _generation, CloneDraft(draft), cancellationToken);
    }

    private async Task<DeckWriteResult> WriteDraftAsync(VerifiedOwnerContext owner, long generation, RecoveryDraft draft, CancellationToken cancellationToken)
    {
        if (!_recoveryReady || localStore is not IRecoveryDraftBackingStore recoveryStore)
        {
            var unavailable = DeckWriteResult.Invalid("Durable recovery storage is unavailable; cloud save was not attempted.");
            ApplyWriteOutcome(unavailable);
            return unavailable;
        }
        var keyError = DeckValidation.ValidateIdempotencyKey(draft.Key);
        if (keyError is not null)
            return DeckWriteResult.Invalid(keyError);
        if (!_drafts.TryGetValue(owner.OwnerId, out var drafts))
            _drafts[owner.OwnerId] = drafts = new(StringComparer.Ordinal);
        if (drafts.TryGetValue(draft.Key, out var previous) &&
            (previous.DeckId != draft.DeckId || previous.ExpectedRevision != draft.ExpectedRevision ||
             PayloadHash(previous.Deck) != PayloadHash(draft.Deck)))
            return DeckWriteResult.Invalid("Recovery key is already associated with a different save.");
        if (previous is not null)
        {
            if (IsRetryExpired(previous.CreatedUtc))
                return DeckWriteResult.Invalid("The retry safety window has expired. Keep this draft and reconcile it with cloud data before saving again.");
            draft = CloneDraft(previous);
        }
        drafts[draft.Key] = CloneDraft(draft);
        try
        {
            await recoveryStore.SaveRecoveryDraftAsync(owner.OwnerId, draft, cancellationToken);
            EnsureCurrent(owner, generation);
        }
        catch (Exception ex) when (IsLocalStorageFailure(ex))
        {
            EnsureCurrent(owner, generation);
            var failure = DeckWriteResult.Invalid("Recovery draft could not be saved locally; cloud save was not attempted.");
            ApplyWriteOutcome(failure);
            return failure;
        }
        var result = await ExecuteWriteWithRetryAsync(
            ct =>
            {
                EnsureCurrent(owner, generation);
                if (IsRetryExpired(draft.CreatedUtc))
                    return Task.FromResult(DeckWriteResult.Invalid("The retry safety window has expired. Keep this draft and reconcile it with cloud data before saving again."));
                return draft.DeckId is Guid id
                    ? repository.UpdateAsync(owner, id, draft.ExpectedRevision!.Value, draft.Deck, draft.Key, ct)
                    : repository.CreateAsync(owner, draft.Deck, draft.Key, ct);
            }, cancellationToken);
        EnsureCurrent(owner, generation);
        result = NormalizeWriteResult(result, owner);
        if (result.Succeeded && drafts.TryGetValue(draft.Key, out var stored) &&
            PayloadHash(stored.Deck) == PayloadHash(draft.Deck))
        {
            try
            {
                await recoveryStore.DeleteRecoveryDraftAsync(owner.OwnerId, draft, cancellationToken);
                EnsureCurrent(owner, generation);
                drafts.Remove(draft.Key);
            }
            catch (Exception ex) when (IsLocalStorageFailure(ex))
            {
                EnsureCurrent(owner, generation);
                LastError = "Cloud save succeeded, but its local recovery draft could not be removed.";
                State = StorageSyncState.ErrorPreservingLocal;
                return result;
            }
        }
        ApplyWriteOutcome(result);
        return result;
    }

    public async Task<DeckDeleteResult> DeleteCloudDeckAsync(
        Guid deckId,
        long expectedRevision,
        bool userConfirmed,
        CancellationToken cancellationToken = default)
    {
        var owner = ActiveOwner;
        if (owner is null)
            return new DeckDeleteResult(DeckWriteStatus.Unauthorized, ErrorMessage: "Sign in to delete cloud decks.");
        if (!userConfirmed)
            return new DeckDeleteResult(DeckWriteStatus.InvalidInput, ErrorMessage: "Explicit confirmation is required before deleting a deck.");

        var generation = _generation;
        try
        {
            var result = await repository.DeleteAsync(owner, deckId, expectedRevision, cancellationToken);
            EnsureCurrent(owner, generation);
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
            EnsureCurrent(owner, generation);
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
        var owner = ActiveOwner;
        if (owner is null)
            return DeckWriteResult.Unauthorized("Sign in to resolve sync conflicts.");

        var generation = _generation;
        if (!string.Equals(conflict.ServerVersion.OwnerId, owner.OwnerId, StringComparison.Ordinal))
            return DeckWriteResult.Unauthorized("Conflict does not belong to the active account.");
        var server = NormalizeOwnedEnvelope(conflict.ServerVersion, owner);
        if (server.DeckId != conflict.DeckId || server.Revision != conflict.CurrentRevision ||
            !_pendingConflicts.TryGetValue(conflict.DeckId, out var pending) ||
            pending.CurrentRevision != conflict.CurrentRevision ||
            PayloadHash(pending.ServerVersion.Deck) != PayloadHash(server.Deck) ||
            PayloadHash(pending.LocalAttempt) != PayloadHash(conflict.LocalAttempt))
            return DeckWriteResult.Invalid("Conflict is not pending for the active account.");
        if (!Enum.IsDefined(choice))
            return DeckWriteResult.Invalid("Unknown conflict resolution choice.");
        conflict = CloneConflict(pending);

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
                $"resolve-overwrite-{conflict.DeckId:N}-{conflict.CurrentRevision}-{PayloadHash(conflict.LocalAttempt)}",
                cancellationToken);
        }

        var copyDeck = DeckValidation.CloneDeck(conflict.LocalAttempt);
        copyDeck.Name = BuildCopyName(copyDeck.Name, " (Local copy)");
        var copyResult = await CreateCloudDeckAsync(
            copyDeck,
            $"resolve-copy-{conflict.DeckId:N}-{conflict.CurrentRevision}-{PayloadHash(copyDeck)}",
            cancellationToken);

        EnsureCurrent(owner, generation);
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
        var generation = _generation;
        var localDecks = await localStore.LoadDecksAsync(cancellationToken);
        EnsureCurrent(owner, generation);
        var cloudDecks = await LoadAllCloudDecksAsync(owner, generation, cancellationToken);
        EnsureCurrent(owner, generation);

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

        var preview = new MigrationPreview(owner.OwnerId, items, newCount, identicalCount, idConflictCount, nameCollisionCount);
        PreviewIdentities.Add(preview, new PreviewIdentity(_instanceIdentity, generation, _time.GetUtcNow()));
        return preview;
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

        var owner = ActiveOwner;
        if (owner is null || !string.Equals(owner.OwnerId, preview.OwnerId, StringComparison.Ordinal) ||
            !PreviewIdentities.TryGetValue(preview, out var previewIdentity) ||
            !ReferenceEquals(previewIdentity.Service, _instanceIdentity) || previewIdentity.Generation != _generation ||
            IsRetryExpired(previewIdentity.CreatedUtc))
            return new MigrationResult(false, false, true, 0, 0, 0, 0, ["Active account changed or signed out. Preview migration again before uploading."]);

        var generation = _generation;
        // Always produce a local JSON recovery backup BEFORE writing anything to cloud storage.
        try
        {
            var localSnapshot = await localStore.LoadDecksAsync(cancellationToken);
            EnsureCurrent(owner, generation);
            var recoveryJson = JsonSerializer.Serialize(localSnapshot, ExportOptions);
            EnsureRestorableBackup(recoveryJson, localSnapshot.Count);
            await localStore.ExportRecoveryBackupAsync(owner.DisplayHandle, recoveryJson, cancellationToken);
            EnsureCurrent(owner, generation);
        }
        catch (Exception ex) when (IsLocalStorageFailure(ex))
        {
            EnsureCurrent(owner, generation);
            LastError = "Migration aborted because the recovery backup could not be created. Local decks were not changed.";
            State = StorageSyncState.ErrorPreservingLocal;
            return new MigrationResult(false, false, true, 0, 0, 0, 0, [$"{LastError} ({ex.Message})"]);
        }

        var decisionMap = decisions.ToDictionary(d => d.LocalDeckId);
        var errors = new List<string>();
        int uploaded = 0, updated = 0, copied = 0, skipped = 0;

        for (var index = 0; index < preview.Items.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCurrent(owner, generation);
            var item = preview.Items[index];
            var decision = decisionMap.TryGetValue(item.LocalDeck.Id, out var chosen)
                ? chosen
                : new MigrationDeckDecision(item.LocalDeck.Id, item.RecommendedAction);

            var idempotencyKey = $"migrate-{previewIdentity.Id}-{index}-{decision.Action}-{PayloadHash(item.LocalDeck, decision.CopyName, item.MatchingCloudById?.Revision)}";

            switch (decision.Action)
            {
                case MigrationAction.SkipIdentical:
                case MigrationAction.KeepCloud:
                    skipped++;
                    break;

                case MigrationAction.UploadNew:
                {
                    var write = await CreateCloudDeckAsync(item.LocalDeck, idempotencyKey, cancellationToken);
                    EnsureCurrent(owner, generation);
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
                    EnsureCurrent(owner, generation);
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
                    EnsureCurrent(owner, generation);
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
        var generation = _generation;
        var export = await repository.ExportAllAsync(owner, cancellationToken);
        EnsureCurrent(owner, generation);
        if (!string.Equals(export.OwnerId, owner.OwnerId, StringComparison.Ordinal) ||
            export.SchemaVersion != PrivateStorageLimits.CurrentSchemaVersion)
            throw new InvalidDataException("Invalid account export owner or schema.");
        export = export with { Decks = export.Decks.Select(d => NormalizeOwnedEnvelope(d, owner)).ToList() };
        var json = JsonSerializer.Serialize(export.Decks.Select(d => d.Deck).ToList(), ExportOptions);
        EnsureRestorableBackup(json, export.Decks.Count);
        await localStore.ExportRecoveryBackupAsync(owner.DisplayHandle ?? "account", json, cancellationToken);
        EnsureCurrent(owner, generation);
        return export;
    }

    public async Task<AccountDeletionResult> DeleteAccountDataAsync(bool userConfirmed, CancellationToken cancellationToken = default)
    {
        var owner = ActiveOwner;
        if (owner is null)
            return new AccountDeletionResult(false, 0, LocalGuestDataPreserved: true, "Sign in to delete account data.");
        if (!userConfirmed)
            return new AccountDeletionResult(false, 0, LocalGuestDataPreserved: true, "Explicit confirmation is required before deleting account data.");

        var generation = _generation;
        var result = await repository.DeleteAllForOwnerAsync(owner, confirmed: true, cancellationToken);
        EnsureCurrent(owner, generation);
        if (result.Succeeded)
        {
            _cachedCloudDecks.Clear();
            _pendingConflicts.Clear();
            _recoveryReady = false;
            LastError = null;
            State = StorageSyncState.SignedInSynced;
        }

        return result;
    }

    private async Task<List<StoredDeckEnvelope>> LoadAllCloudDecksAsync(VerifiedOwnerContext owner, long generation, CancellationToken cancellationToken)
    {
        var all = new List<StoredDeckEnvelope>();
        Guid? cursor = null;

        while (true)
        {
            var page = await repository.ListAsync(
                owner,
                new DeckPageRequest(Limit: PrivateStorageLimits.DefaultPageSize, AfterDeckId: cursor),
                cancellationToken);
            EnsureCurrent(owner, generation);
            if (page.Items.Count > PrivateStorageLimits.DefaultPageSize || (page.HasMore && page.Items.Count == 0))
                throw new InvalidDataException("Cloud deck pagination did not make progress.");

            foreach (var normalized in page.Items.Select(item => NormalizeOwnedEnvelope(item, owner)))
            {
                if (cursor.HasValue && normalized.DeckId.CompareTo(cursor.Value) <= 0)
                    throw new InvalidDataException("Cloud deck pagination is not strictly ordered by deck ID.");
                cursor = normalized.DeckId;
                all.Add(normalized);
            }

            if (!page.HasMore)
                break;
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
            _pendingConflicts[result.ConflictDetails.DeckId] = CloneConflict(result.ConflictDetails);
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

    private void EnsureCurrent(VerifiedOwnerContext owner, long generation)
    {
        if (_generation != generation || !ReferenceEquals(ActiveOwner, owner))
            throw new OperationCanceledException("The active account session changed.");
    }

    private bool IsRetryExpired(DateTimeOffset createdUtc)
    {
        var now = _time.GetUtcNow();
        return now < createdUtc || now - createdUtc >= TimeSpan.FromHours(24);
    }

    private static StoredDeckEnvelope NormalizeOwnedEnvelope(StoredDeckEnvelope envelope, VerifiedOwnerContext owner)
    {
        var normalized = DeckValidation.NormalizeEnvelope(envelope);
        if (!string.Equals(normalized.OwnerId, owner.OwnerId, StringComparison.Ordinal))
            throw new InvalidDataException("Cloud deck does not belong to the active account.");
        return normalized;
    }

    private static DeckWriteResult NormalizeWriteResult(DeckWriteResult result, VerifiedOwnerContext owner)
    {
        if (result.Envelope is not null)
            result = result with { Envelope = NormalizeOwnedEnvelope(result.Envelope, owner) };
        if (result.ConflictDetails is { } conflict)
        {
            var server = NormalizeOwnedEnvelope(conflict.ServerVersion, owner);
            if (server.DeckId != conflict.DeckId || server.Revision != conflict.CurrentRevision)
                throw new InvalidDataException("Cloud conflict does not match its server deck.");
            result = result with { ConflictDetails = conflict with { ServerVersion = server, LocalAttempt = DeckValidation.CloneDeck(conflict.LocalAttempt) } };
        }
        return result;
    }

    private static DeckConflictDetails CloneConflict(DeckConflictDetails conflict) =>
        conflict with { ServerVersion = DeckValidation.CloneEnvelope(conflict.ServerVersion), LocalAttempt = DeckValidation.CloneDeck(conflict.LocalAttempt) };

    private static RecoveryDraft CloneDraft(RecoveryDraft draft) => draft with { Deck = DeckValidation.CloneDeck(draft.Deck) };

    private static string PayloadHash(Deck deck, string? copyName = null, long? revision = null) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { deck, copyName, revision }, ExportOptions)))[..32];

    private static void EnsureRestorableBackup(string json, int count)
    {
        if (count > 500 || Encoding.UTF8.GetByteCount(json) > 2_000_000)
            throw new InvalidDataException("Recovery backup exceeds the restore limit.");
        _ = new DeckStore(null!).ParseImport(json);
    }

    private static bool IsLocalStorageFailure(Exception ex) =>
        ex is IOException or InvalidDataException or JsonException or JSException;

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
