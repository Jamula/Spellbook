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

    async Task<PrivateDeckSyncService.RecoveryDraft> SaveAndReconcileRecoveryDraftAsync(
        string ownerId,
        PrivateDeckSyncService.RecoveryDraft draft,
        CancellationToken cancellationToken = default)
    {
        await SaveRecoveryDraftAsync(ownerId, draft, cancellationToken);
        return draft;
    }
}

public sealed class DeckStoreLocalBackingStore(DeckStore deckStore, IJSRuntime js) : ILocalDeckBackingStore, IRecoveryDraftBackingStore
{
    private static readonly JsonSerializerOptions DraftOptions = new(JsonSerializerDefaults.Web);
    private static readonly ConditionalWeakTable<IJSRuntime, SemaphoreSlim> StorageLocks = new();
    private sealed record StoredDraft(string OwnerId, PrivateDeckSyncService.RecoveryDraft Draft);

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Prefix(string ownerId) => $"spellbook.private-draft.v1.{Hash(ownerId)}.";
    private static string DraftKey(string ownerId, string retryKey) => Prefix(ownerId) + Hash(retryKey);

    private static PrivateDeckSyncService.RecoveryDraft DeserializeStoredDraft(string json, string ownerId, string key)
    {
        var stored = JsonSerializer.Deserialize<StoredDraft>(json, DraftOptions)
            ?? throw new InvalidDataException("A recovery draft is invalid.");
        if (!string.Equals(stored.OwnerId, ownerId, StringComparison.Ordinal) || stored.Draft is null ||
            string.IsNullOrEmpty(stored.Draft.Key) ||
            !string.Equals(key, DraftKey(ownerId, stored.Draft.Key), StringComparison.Ordinal))
            throw new InvalidDataException("A recovery draft does not match its owner or storage key.");
        return stored.Draft;
    }

    public async Task<IReadOnlyList<PrivateDeckSyncService.RecoveryDraft>> LoadRecoveryDraftsAsync(string ownerId, CancellationToken cancellationToken = default)
    {
        var keys = await js.InvokeAsync<string[]>("spellbookStorage.keys", cancellationToken, Prefix(ownerId));
        var drafts = new List<PrivateDeckSyncService.RecoveryDraft>(keys.Length);
        foreach (var key in keys)
        {
            var json = await js.InvokeAsync<string?>("spellbookStorage.get", cancellationToken, key);
            if (json is null) continue;
            drafts.Add(DeserializeStoredDraft(json, ownerId, key));
        }
        return drafts;
    }

    public Task SaveRecoveryDraftAsync(string ownerId, PrivateDeckSyncService.RecoveryDraft draft, CancellationToken cancellationToken = default) =>
        SaveAndReconcileRecoveryDraftAsync(ownerId, draft, cancellationToken);

    public async Task<PrivateDeckSyncService.RecoveryDraft> SaveAndReconcileRecoveryDraftAsync(
        string ownerId,
        PrivateDeckSyncService.RecoveryDraft draft,
        CancellationToken cancellationToken = default)
    {
        var key = DraftKey(ownerId, draft.Key);
        var gate = StorageLocks.GetValue(js, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var reconciled = draft;
            var existingJson = await js.InvokeAsync<string?>("spellbookStorage.get", cancellationToken, key);
            if (existingJson is not null)
            {
                var existing = DeserializeStoredDraft(existingJson, ownerId, key);
                reconciled = PrivateDeckSyncService.ReconcileDraft(existing, draft);
            }

            await js.InvokeVoidAsync("spellbookStorage.set", cancellationToken, key,
                JsonSerializer.Serialize(new StoredDraft(ownerId, reconciled), DraftOptions));
            return reconciled;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DeleteRecoveryDraftAsync(string ownerId, PrivateDeckSyncService.RecoveryDraft draft, CancellationToken cancellationToken = default)
    {
        var gate = StorageLocks.GetValue(js, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await js.InvokeVoidAsync("spellbookStorage.remove", cancellationToken, DraftKey(ownerId, draft.Key));
        }
        finally
        {
            gate.Release();
        }
    }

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
    private readonly HashSet<Guid> _deletedDeckIds = [];
    private readonly Dictionary<string, Dictionary<string, DraftEntry>> _drafts = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _inFlightMutations = [];
    private readonly Lock _mutationLock = new();
    private static readonly ConditionalWeakTable<MigrationPreview, PreviewIdentity> PreviewIdentities = new();
    private readonly object _instanceIdentity = new();
    private CancellationTokenSource _sessionCts = new();
    private long _generation;
    private long _mutationVersion;
    private long _refreshSequence;
    private long _appliedRefreshSequence;
    private bool _recoveryReady;
    private bool _deletionInProgress;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public sealed record RecoveryDraft(string Key, Guid? DeckId, long? ExpectedRevision, Deck Deck, DateTimeOffset CreatedUtc);
    private sealed record DraftEntry(RecoveryDraft Draft, bool Persisted);
    private sealed class PreviewIdentity(
        object service,
        long generation,
        DateTimeOffset createdUtc,
        IReadOnlyList<Deck> reviewedLocalSnapshot,
        string localSnapshotHash,
        string cloudSnapshotHash,
        IReadOnlyList<MigrationPlanItem> immutableItems,
        IReadOnlyDictionary<Guid, StoredDeckEnvelope> reviewedCloudById)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public object Service { get; } = service;
        public long Generation { get; } = generation;
        public DateTimeOffset CreatedUtc { get; } = createdUtc;
        public IReadOnlyList<Deck> ReviewedLocalSnapshot { get; } = reviewedLocalSnapshot;
        public string LocalSnapshotHash { get; } = localSnapshotHash;
        public string CloudSnapshotHash { get; } = cloudSnapshotHash;
        public IReadOnlyList<MigrationPlanItem> ImmutableItems { get; } = immutableItems;
        public IReadOnlyDictionary<Guid, StoredDeckEnvelope> ReviewedCloudById { get; } = reviewedCloudById;
        public bool ExecutionStarted { get; set; }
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
            ? drafts.Values.Select(entry => CloneDraft(entry.Draft)).ToList() : [];

    public async Task<IReadOnlyList<StoredDeckEnvelope>> SignInAsync(
        VerifiedOwnerContext owner,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        cancellationToken.ThrowIfCancellationRequested();

        // Always wipe the previous user's private cache before switching accounts.
        RotateSession();
        ClearPrivateState();
        ActiveOwner = owner;

        var generation = _generation;
        if (localStore is IRecoveryDraftBackingStore recoveryStore)
        {
            try
            {
                var loaded = await recoveryStore.LoadRecoveryDraftsAsync(owner.OwnerId, cancellationToken);
                EnsureCurrent(owner, generation);
                // Rehydrate from durable storage so externally retired drafts are removed, while preserving
                // any genuinely unpersisted local drafts from failed writes in this instance.
                var rehydrated = new Dictionary<string, DraftEntry>(StringComparer.Ordinal);
                foreach (var draft in loaded)
                {
                    if (draft is null || DeckValidation.ValidateIdempotencyKey(draft.Key) is not null ||
                        DeckValidation.ValidateDeck(draft.Deck) is not null || draft.CreatedUtc == default ||
                        (draft.DeckId.HasValue != draft.ExpectedRevision.HasValue) ||
                        (draft.DeckId.HasValue && (draft.DeckId == Guid.Empty || draft.ExpectedRevision < 1)))
                        throw new InvalidDataException("A recovery draft is invalid; no data was changed.");

                    MergeRehydratedDraft(rehydrated, new DraftEntry(CloneDraft(draft), Persisted: true));
                }

                if (_drafts.TryGetValue(owner.OwnerId, out var previousDrafts))
                {
                    foreach (var entry in previousDrafts.Values.Where(e => !e.Persisted))
                        MergeRehydratedDraft(rehydrated, new DraftEntry(CloneDraft(entry.Draft), Persisted: false));
                }

                _drafts[owner.OwnerId] = rehydrated;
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
        RotateSession();
        ClearPrivateState();
        ActiveOwner = null;
        State = StorageSyncState.GuestLocalOnly;
    }

    public async Task<IReadOnlyList<StoredDeckEnvelope>> RefreshFromCloudAsync(CancellationToken cancellationToken = default)
    {
        var owner = ActiveOwner ?? throw new UnauthorizedAccessException("Sign in to load cloud decks.");
        if (_deletionInProgress)
            return CachedCloudDecks;
        var generation = _generation;

        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var refreshSequence = Interlocked.Increment(ref _refreshSequence);
                var startMutationVersion = Volatile.Read(ref _mutationVersion);
                var all = await LoadAllCloudDecksAsync(owner, generation, cancellationToken);
                EnsureCurrent(owner, generation);
                if (Volatile.Read(ref _mutationVersion) != startMutationVersion)
                {
                    if (!HasInFlightMutations() && attempt < 2)
                        continue;
                    return CachedCloudDecks;
                }
                if (refreshSequence < Volatile.Read(ref _appliedRefreshSequence))
                    return CachedCloudDecks;

                Volatile.Write(ref _appliedRefreshSequence, refreshSequence);
                _cachedCloudDecks.Clear();
                foreach (var envelope in all)
                    _cachedCloudDecks[envelope.DeckId] = DeckValidation.CloneEnvelope(envelope);

                LastError = null;
                State = _pendingConflicts.Count > 0 ? StorageSyncState.ConflictPending : StorageSyncState.SignedInSynced;
                return CachedCloudDecks;
            }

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
        if (deckId == Guid.Empty)
        {
            var notFound = DeckWriteResult.NotFound();
            ApplyWriteOutcome(notFound);
            return notFound;
        }
        if (expectedRevision < 1)
        {
            var invalidRevision = DeckWriteResult.Invalid("Expected revision must be at least 1.");
            ApplyWriteOutcome(invalidRevision);
            return invalidRevision;
        }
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
        if (!_drafts.TryGetValue(owner.OwnerId, out var drafts) || !drafts.TryGetValue(key, out var entry))
            return Task.FromResult(DeckWriteResult.NotFound("Recovery draft not found."));
        if (IsRetryExpired(entry.Draft.CreatedUtc))
            return Task.FromResult(DeckWriteResult.Invalid("The retry safety window has expired. Keep this draft and reconcile it with cloud data before saving again."));
        return WriteDraftAsync(owner, _generation, CloneDraft(entry.Draft), cancellationToken);
    }

    public async Task<DeckDeleteResult> DiscardRecoveryDraftAsync(
        string key,
        bool userConfirmed,
        bool exportBeforeDiscard = true,
        CancellationToken cancellationToken = default)
    {
        var owner = ActiveOwner;
        if (owner is null)
            return new DeckDeleteResult(DeckWriteStatus.Unauthorized, ErrorMessage: "Sign in to manage recovery drafts.");
        if (!userConfirmed)
            return new DeckDeleteResult(DeckWriteStatus.InvalidInput, ErrorMessage: "Explicit confirmation is required before discarding a recovery draft.");
        if (!_drafts.TryGetValue(owner.OwnerId, out var drafts) || !drafts.TryGetValue(key, out var entry))
            return new DeckDeleteResult(DeckWriteStatus.NotFound, ErrorMessage: "Recovery draft not found.");

        var draft = entry.Draft;
        var generation = _generation;
        if (exportBeforeDiscard)
        {
            try
            {
                var json = JsonSerializer.Serialize(new List<Deck> { DeckValidation.CloneDeck(draft.Deck) }, ExportOptions);
                EnsureRestorableBackup(json, 1);
                await localStore.ExportRecoveryBackupAsync(owner.DisplayHandle ?? "draft", json, cancellationToken);
                EnsureCurrent(owner, generation);
            }
            catch (Exception ex) when (IsLocalStorageFailure(ex))
            {
                EnsureCurrent(owner, generation);
                LastError = "Recovery draft was kept because exporting a backup failed.";
                State = StorageSyncState.ErrorPreservingLocal;
                return new DeckDeleteResult(DeckWriteStatus.InvalidInput, ErrorMessage: LastError);
            }
        }

        if (localStore is IRecoveryDraftBackingStore recoveryStore)
        {
            try
            {
                await recoveryStore.DeleteRecoveryDraftAsync(owner.OwnerId, draft, cancellationToken);
                EnsureCurrent(owner, generation);
            }
            catch (Exception ex) when (IsLocalStorageFailure(ex))
            {
                EnsureCurrent(owner, generation);
                LastError = "Recovery draft could not be removed from local storage.";
                State = StorageSyncState.ErrorPreservingLocal;
                return new DeckDeleteResult(DeckWriteStatus.InvalidInput, ErrorMessage: LastError);
            }
        }

        drafts.Remove(key);
        return new DeckDeleteResult(DeckWriteStatus.Succeeded, Deleted: true);
    }

    private Task<DeckWriteResult> WriteDraftAsync(VerifiedOwnerContext owner, long generation, RecoveryDraft draft, CancellationToken cancellationToken) =>
        TrackMutationAsync(() => WriteDraftCoreAsync(owner, generation, draft, cancellationToken));

    private async Task<DeckWriteResult> WriteDraftCoreAsync(VerifiedOwnerContext owner, long generation, RecoveryDraft draft, CancellationToken cancellationToken)
    {
        if (_deletionInProgress)
            return DeckWriteResult.Invalid("Account deletion is in progress; cloud saves are paused.");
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
        var wasPersisted = false;
        if (drafts.TryGetValue(draft.Key, out var previousEntry))
        {
            var previous = previousEntry.Draft;
            if (previous.DeckId != draft.DeckId || previous.ExpectedRevision != draft.ExpectedRevision ||
                PayloadHash(previous.Deck) != PayloadHash(draft.Deck))
                return DeckWriteResult.Invalid("Recovery key is already associated with a different save.");
            if (IsRetryExpired(previous.CreatedUtc))
                return DeckWriteResult.Invalid("The retry safety window has expired. Keep this draft and reconcile it with cloud data before saving again.");
            draft = CloneDraft(previous);
            wasPersisted = previousEntry.Persisted;
        }
        try
        {
            var reconciled = await recoveryStore.SaveAndReconcileRecoveryDraftAsync(owner.OwnerId, draft, cancellationToken);
            EnsureCurrent(owner, generation);
            draft = CloneDraft(reconciled);
            drafts[draft.Key] = new DraftEntry(CloneDraft(draft), Persisted: true);
        }
        catch (Exception ex) when (IsLocalStorageFailure(ex))
        {
            EnsureCurrent(owner, generation);
            if (!drafts.ContainsKey(draft.Key) && ex is not InvalidDataException)
                drafts[draft.Key] = new DraftEntry(CloneDraft(draft), wasPersisted);
            var failure = DeckWriteResult.Invalid(ex is InvalidDataException
                ? ex.Message
                : "Recovery draft could not be saved locally; cloud save was not attempted.");
            ApplyWriteOutcome(failure);
            return failure;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _sessionCts.Token);
        var result = await ExecuteWriteWithRetryAsync(
            ct =>
            {
                EnsureCurrent(owner, generation);
                if (IsRetryExpired(draft.CreatedUtc))
                    return Task.FromResult(DeckWriteResult.Invalid("The retry safety window has expired. Keep this draft and reconcile it with cloud data before saving again."));
                return draft.DeckId is Guid id
                    ? repository.UpdateAsync(owner, id, draft.ExpectedRevision!.Value, draft.Deck, draft.Key, ct)
                    : repository.CreateAsync(owner, draft.Deck, draft.Key, ct);
            }, linked.Token);
        EnsureCurrent(owner, generation);
        result = NormalizeWriteResult(result, owner);
        if (result.Succeeded && drafts.TryGetValue(draft.Key, out var stored) &&
            PayloadHash(stored.Draft.Deck) == PayloadHash(draft.Deck))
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

    public Task<DeckDeleteResult> DeleteCloudDeckAsync(
        Guid deckId,
        long expectedRevision,
        bool userConfirmed,
        CancellationToken cancellationToken = default) =>
        TrackMutationAsync(() => DeleteCloudDeckCoreAsync(deckId, expectedRevision, userConfirmed, cancellationToken));

    private async Task<DeckDeleteResult> DeleteCloudDeckCoreAsync(
        Guid deckId,
        long expectedRevision,
        bool userConfirmed,
        CancellationToken cancellationToken)
    {
        var owner = ActiveOwner;
        if (owner is null)
            return new DeckDeleteResult(DeckWriteStatus.Unauthorized, ErrorMessage: "Sign in to delete cloud decks.");
        if (_deletionInProgress)
            return new DeckDeleteResult(DeckWriteStatus.InvalidInput, ErrorMessage: "Account deletion is in progress.");
        if (!userConfirmed)
            return new DeckDeleteResult(DeckWriteStatus.InvalidInput, ErrorMessage: "Explicit confirmation is required before deleting a deck.");

        var generation = _generation;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _sessionCts.Token);
        try
        {
            var result = await repository.DeleteAsync(owner, deckId, expectedRevision, linked.Token);
            EnsureCurrent(owner, generation);
            if (result.Succeeded)
            {
                _deletedDeckIds.Add(deckId);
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
        catch (Exception ex) when (IsTransient(ex, linked.Token))
        {
            EnsureCurrent(owner, generation);
            LastError = "Cloud deletion failed due to a network issue. Local decks remain intact.";
            State = StorageSyncState.SignedInOfflineFallback;
            return new DeckDeleteResult(DeckWriteStatus.Offline, ErrorMessage: LastError, IsRetryable: true);
        }
    }

    public Task<DeckWriteResult> ResolveConflictAsync(
        DeckConflictDetails conflict,
        ConflictResolutionChoice choice,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        return TrackMutationAsync(() => ResolveConflictCoreAsync(conflict, choice, cancellationToken));
    }

    private async Task<DeckWriteResult> ResolveConflictCoreAsync(
        DeckConflictDetails conflict,
        ConflictResolutionChoice choice,
        CancellationToken cancellationToken)
    {
        var owner = ActiveOwner;
        if (owner is null)
            return DeckWriteResult.Unauthorized("Sign in to resolve sync conflicts.");
        if (_deletionInProgress)
            return DeckWriteResult.Invalid("Account deletion is in progress; conflict resolution is paused.");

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
            var currentServer = await SyncCurrentServerDeckAsync(owner, generation, conflict.DeckId, cancellationToken);
            RemoveMatchingPendingConflict(conflict);
            await RetireConflictDraftsAsync(owner, generation, conflict, cancellationToken);
            LastError = null;
            State = _pendingConflicts.Count > 0 ? StorageSyncState.ConflictPending : StorageSyncState.SignedInSynced;
            return currentServer is null
                ? DeckWriteResult.NotFound("The deck was deleted on another device.")
                : DeckWriteResult.Ok(DeckValidation.CloneEnvelope(currentServer));
        }

        if (choice == ConflictResolutionChoice.OverwriteServerWithLocal)
        {
            var overwriteResult = await SaveCloudDeckAsync(
                conflict.DeckId,
                conflict.CurrentRevision,
                conflict.LocalAttempt,
                $"resolve-overwrite-{conflict.DeckId:N}-{conflict.CurrentRevision}-{PayloadHash(conflict.LocalAttempt)}",
                cancellationToken);
            if (overwriteResult.Succeeded)
            {
                EnsureCurrent(owner, generation);
                await RetireConflictDraftsAsync(owner, generation, conflict, cancellationToken);
            }
            return overwriteResult;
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
            await SyncCurrentServerDeckAsync(owner, generation, conflict.DeckId, cancellationToken);
            RemoveMatchingPendingConflict(conflict);
            await RetireConflictDraftsAsync(owner, generation, conflict, cancellationToken);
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
        var immutableItems = new List<MigrationPlanItem>(localDecks.Count);
        var reviewedLocalSnapshot = localDecks.Select(DeckValidation.CloneDeck).ToList();
        int newCount = 0, identicalCount = 0, idConflictCount = 0, nameCollisionCount = 0;

        for (var index = 0; index < localDecks.Count; index++)
        {
            var local = localDecks[index];
            var clonedLocal = DeckValidation.CloneDeck(local);
            cloudById.TryGetValue(local.Id, out var byId);
            var sameNameCloud = cloudDecks
                .Where(c => c.DeckId != local.Id &&
                    string.Equals(c.Deck.Name.Trim(), local.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();
            // Prefer an identical-content match among all same-name decks before classifying a collision.
            var byName = sameNameCloud.FirstOrDefault(c => DeckValidation.AreDecksContentEqual(local, c.Deck))
                ?? sameNameCloud.FirstOrDefault();

            MigrationPlanItem item;
            if (byId is not null && DeckValidation.AreDecksContentEqual(local, byId.Deck))
            {
                identicalCount++;
                item = new MigrationPlanItem(clonedLocal, DeckValidation.CloneEnvelope(byId), null, MigrationAction.SkipIdentical,
                    "Identical deck already exists in cloud storage.", index);
            }
            else if (byId is not null)
            {
                idConflictCount++;
                item = new MigrationPlanItem(clonedLocal, DeckValidation.CloneEnvelope(byId), null, MigrationAction.KeepBothAsCopy,
                    "Cloud already has a different version with the same deck ID.", index);
            }
            else if (byName is not null && DeckValidation.AreDecksContentEqual(local, byName.Deck))
            {
                identicalCount++;
                item = new MigrationPlanItem(clonedLocal, null, DeckValidation.CloneEnvelope(byName), MigrationAction.SkipIdentical,
                    "An identical deck with the same name already exists in cloud storage.", index);
            }
            else if (byName is not null)
            {
                // Never merge by display name alone; surface explicit name collision.
                nameCollisionCount++;
                item = new MigrationPlanItem(clonedLocal, null, DeckValidation.CloneEnvelope(byName), MigrationAction.KeepBothAsCopy,
                    "Another cloud deck shares this display name. Choose explicitly rather than merging by name.", index);
            }
            else
            {
                newCount++;
                item = new MigrationPlanItem(clonedLocal, null, null, MigrationAction.UploadNew,
                    "New local deck ready to upload.", index);
            }

            items.Add(item);
            immutableItems.Add(ClonePlanItem(item));
        }

        var reviewedCloudSnapshot = cloudDecks.Select(DeckValidation.CloneEnvelope).ToList();
        var preview = new MigrationPreview(
            owner.OwnerId,
            items,
            newCount,
            identicalCount,
            idConflictCount,
            nameCollisionCount,
            reviewedCloudSnapshot);
        PreviewIdentities.Add(preview, new PreviewIdentity(
            _instanceIdentity,
            generation,
            _time.GetUtcNow(),
            reviewedLocalSnapshot,
            LocalSnapshotHash(reviewedLocalSnapshot),
            CloudSnapshotHash(cloudDecks),
            immutableItems,
            cloudDecks.ToDictionary(d => d.DeckId, DeckValidation.CloneEnvelope)));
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
        if (owner is null || _deletionInProgress || !string.Equals(owner.OwnerId, preview.OwnerId, StringComparison.Ordinal) ||
            !PreviewIdentities.TryGetValue(preview, out var previewIdentity) ||
            !ReferenceEquals(previewIdentity.Service, _instanceIdentity) || previewIdentity.Generation != _generation ||
            IsRetryExpired(previewIdentity.CreatedUtc))
            return new MigrationResult(false, false, true, 0, 0, 0, 0, ["Active account changed or signed out. Preview migration again before uploading."]);

        if (!MatchesReviewedPreview(preview, previewIdentity))
            return new MigrationResult(false, false, true, 0, 0, 0, 0, ["Migration preview was modified after review. Preview migration again before uploading."]);

        var (decisionMap, decisionError) = BuildDecisionMap(previewIdentity.ImmutableItems, decisions);
        if (decisionError is not null)
            return new MigrationResult(false, false, true, 0, 0, 0, 0, [decisionError]);

        var generation = _generation;
        // Verify local decks have not drifted since review, and export the immutable reviewed snapshot BEFORE any cloud writes.
        try
        {
            var currentLocal = await localStore.LoadDecksAsync(cancellationToken);
            EnsureCurrent(owner, generation);
            if (!string.Equals(LocalSnapshotHash(currentLocal), previewIdentity.LocalSnapshotHash, StringComparison.Ordinal))
                return new MigrationResult(false, false, true, 0, 0, 0, 0, ["Local decks changed after preview. Preview migration again before uploading."]);

            if (!previewIdentity.ExecutionStarted)
            {
                var currentCloud = await LoadAllCloudDecksAsync(owner, generation, cancellationToken);
                EnsureCurrent(owner, generation);
                if (!string.Equals(CloudSnapshotHash(currentCloud), previewIdentity.CloudSnapshotHash, StringComparison.Ordinal))
                    return new MigrationResult(false, false, true, 0, 0, 0, 0, ["Cloud decks changed after preview. Preview migration again before uploading."]);
            }

            var recoveryJson = JsonSerializer.Serialize(previewIdentity.ReviewedLocalSnapshot, ExportOptions);
            EnsureRestorableBackup(recoveryJson, previewIdentity.ReviewedLocalSnapshot.Count);
            await localStore.ExportRecoveryBackupAsync(owner.DisplayHandle, recoveryJson, cancellationToken);
            EnsureCurrent(owner, generation);
            previewIdentity.ExecutionStarted = true;
        }
        catch (Exception ex) when (IsLocalStorageFailure(ex))
        {
            EnsureCurrent(owner, generation);
            LastError = "Migration aborted because the recovery backup could not be created. Local decks were not changed.";
            State = StorageSyncState.ErrorPreservingLocal;
            return new MigrationResult(false, false, true, 0, 0, 0, 0, [$"{LastError} ({ex.Message})"]);
        }
        catch (Exception ex) when (IsTransient(ex, cancellationToken))
        {
            EnsureCurrent(owner, generation);
            LastError = "Cloud storage is temporarily unreachable. Local decks remain intact.";
            State = StorageSyncState.SignedInOfflineFallback;
            return new MigrationResult(false, false, true, 0, 0, 0, 0, [LastError]);
        }

        var errors = new List<string>();
        int uploaded = 0, updated = 0, copied = 0, skipped = 0;

        for (var index = 0; index < previewIdentity.ImmutableItems.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureCurrent(owner, generation);
            var item = previewIdentity.ImmutableItems[index];
            var decision = decisionMap.TryGetValue(index, out var chosen)
                ? chosen
                : new MigrationDeckDecision(item.LocalDeck.Id, item.RecommendedAction, ItemIndex: index);

            var targetCloudDeck = ResolveUpdateTarget(item, decision, previewIdentity.ReviewedCloudById);
            var idempotencyKey = $"migrate-{previewIdentity.Id}-{index}-{decision.Action}-{PayloadHash(item.LocalDeck, decision.CopyName, targetCloudDeck?.Revision, targetCloudDeck?.DeckId)}";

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
                    if (targetCloudDeck is null)
                    {
                        errors.Add($"Cannot update cloud deck for '{item.LocalDeck.Name}' without a matching or selected cloud deck target.");
                        break;
                    }

                    var write = await SaveCloudDeckAsync(
                        targetCloudDeck.DeckId,
                        targetCloudDeck.Revision,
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

        await ExportChunkedDecksAsync(owner, generation, export.Decks, cancellationToken);
        return export;
    }

    public async Task<AccountExportSummary> ExportAccountDataStreamingAsync(CancellationToken cancellationToken = default)
    {
        var owner = ActiveOwner ?? throw new UnauthorizedAccessException("Sign in to export account decks.");
        var generation = _generation;
        if (repository is not IStreamingPrivateDeckExporter streamingExporter)
        {
            var export = await ExportAccountDataAsync(cancellationToken);
            return new AccountExportSummary(export.SchemaVersion, export.ExportedUtc, export.OwnerId, export.Decks.Count);
        }

        // Stream bounded restorable JSON chunks (<= 2 MB and <= 500 decks each) directly as decks arrive
        // without materializing the full account in memory.
        var writer = new ChunkedExportWriter(this, localStore, owner, generation);
        var summary = await streamingExporter.StreamExportAsync(
            owner,
            async (envelope, ct) =>
            {
                EnsureCurrent(owner, generation);
                await writer.AddAsync(NormalizeOwnedEnvelope(envelope, owner), ct);
            },
            cancellationToken);
        EnsureCurrent(owner, generation);
        if (!string.Equals(summary.OwnerId, owner.OwnerId, StringComparison.Ordinal) ||
            summary.SchemaVersion != PrivateStorageLimits.CurrentSchemaVersion)
            throw new InvalidDataException("Invalid account export owner or schema.");

        await writer.CompleteAsync(cancellationToken);
        return summary;
    }

    private async Task ExportChunkedDecksAsync(
        VerifiedOwnerContext owner,
        long generation,
        IReadOnlyList<StoredDeckEnvelope> decks,
        CancellationToken cancellationToken)
    {
        var writer = new ChunkedExportWriter(this, localStore, owner, generation);
        foreach (var envelope in decks)
            await writer.AddAsync(envelope, cancellationToken);
        await writer.CompleteAsync(cancellationToken);
    }

    private sealed class ChunkedExportWriter(
        PrivateDeckSyncService sync,
        ILocalDeckBackingStore localStore,
        VerifiedOwnerContext owner,
        long generation)
    {
        private readonly string baseHandle = owner.DisplayHandle ?? "account";
        private readonly StringBuilder chunk = new("[");
        private int chunkBytes = 1;
        private int chunkCount;
        private int partNumber;

        public async ValueTask AddAsync(StoredDeckEnvelope envelope, CancellationToken cancellationToken)
        {
            var deckJson = JsonSerializer.Serialize(envelope.Deck, ExportOptions);
            var deckBytes = Encoding.UTF8.GetByteCount(deckJson);
            if (chunkCount > 0 && (chunkCount >= 500 || chunkBytes + deckBytes + 4 > 2_000_000))
            {
                chunk.Append("\n]");
                var chunkJson = chunk.ToString();
                EnsureRestorableBackup(chunkJson, chunkCount);
                await localStore.ExportRecoveryBackupAsync($"part-{++partNumber}-{baseHandle}", chunkJson, cancellationToken);
                sync.EnsureCurrent(owner, generation);
                chunk.Clear();
                chunk.Append('[');
                chunkBytes = 1;
                chunkCount = 0;
            }

            chunk.Append(chunkCount == 0 ? "\n" : ",\n");
            chunkBytes += chunkCount == 0 ? 1 : 2;
            chunk.Append(deckJson);
            chunkBytes += deckBytes;
            chunkCount++;
        }

        public async ValueTask CompleteAsync(CancellationToken cancellationToken)
        {
            chunk.Append(chunkCount == 0 ? "]" : "\n]");
            var finalJson = chunk.ToString();
            EnsureRestorableBackup(finalJson, chunkCount);
            var finalHandle = partNumber == 0 ? baseHandle : $"part-{++partNumber}-{baseHandle}";
            await localStore.ExportRecoveryBackupAsync(finalHandle, finalJson, cancellationToken);
            sync.EnsureCurrent(owner, generation);
        }
    }

    public async Task<AccountDeletionResult> DeleteAccountDataAsync(bool userConfirmed, CancellationToken cancellationToken = default)
    {
        var owner = ActiveOwner;
        if (owner is null)
            return new AccountDeletionResult(false, 0, LocalGuestDataPreserved: true, "Sign in to delete account data.");
        if (!userConfirmed)
            return new AccountDeletionResult(false, 0, LocalGuestDataPreserved: true, "Explicit confirmation is required before deleting account data.");
        if (_deletionInProgress)
            return new AccountDeletionResult(false, 0, LocalGuestDataPreserved: true, "Account deletion is already in progress.");

        _deletionInProgress = true;
        Interlocked.Increment(ref _mutationVersion);
        // Cancel in-flight session mutations and invalidate pre-deletion refreshes/previews before deleting.
        RotateSession();
        var deletionGeneration = _generation;
        try
        {
            await DrainInFlightMutationsAsync();
            EnsureCurrent(owner, deletionGeneration);

            var result = await repository.DeleteAllForOwnerAsync(owner, confirmed: true, cancellationToken);
            EnsureCurrent(owner, deletionGeneration);
            if (result.Succeeded)
            {
                _cachedCloudDecks.Clear();
                _pendingConflicts.Clear();
                _deletedDeckIds.Clear();
                var retired = await RetireAllOwnerDraftsAsync(owner, deletionGeneration, cancellationToken);
                _recoveryReady = retired && localStore is IRecoveryDraftBackingStore;
                if (retired)
                {
                    LastError = null;
                    State = StorageSyncState.SignedInSynced;
                }
                else
                {
                    LastError = "Cloud account data was deleted, but local recovery drafts could not be cleared.";
                    State = StorageSyncState.ErrorPreservingLocal;
                }
            }

            return result;
        }
        finally
        {
            Interlocked.Increment(ref _mutationVersion);
            _deletionInProgress = false;
        }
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
            UpsertCachedEnvelopeMonotonic(result.Envelope);
            if (_pendingConflicts.TryGetValue(result.Envelope.DeckId, out var pendingConflict) &&
                result.Envelope.Revision > pendingConflict.CurrentRevision)
            {
                _pendingConflicts.Remove(result.Envelope.DeckId);
            }
            LastError = null;
            State = _pendingConflicts.Count > 0 ? StorageSyncState.ConflictPending : StorageSyncState.SignedInSynced;
            return;
        }

        if (result.Status == DeckWriteStatus.Conflict && result.ConflictDetails is not null)
        {
            if (_deletedDeckIds.Contains(result.ConflictDetails.DeckId))
                return;
            if (!_pendingConflicts.TryGetValue(result.ConflictDetails.DeckId, out var existingConflict) ||
                result.ConflictDetails.CurrentRevision >= existingConflict.CurrentRevision)
            {
                _pendingConflicts[result.ConflictDetails.DeckId] = CloneConflict(result.ConflictDetails);
            }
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

    private void RemoveMatchingPendingConflict(DeckConflictDetails resolved)
    {
        if (_pendingConflicts.TryGetValue(resolved.DeckId, out var current) &&
            current.CurrentRevision == resolved.CurrentRevision &&
            current.ExpectedRevision == resolved.ExpectedRevision &&
            PayloadHash(current.LocalAttempt) == PayloadHash(resolved.LocalAttempt))
        {
            _pendingConflicts.Remove(resolved.DeckId);
        }
    }

    private void UpsertCachedEnvelopeMonotonic(StoredDeckEnvelope envelope)
    {
        if (_deletedDeckIds.Contains(envelope.DeckId))
            return;
        if (!_cachedCloudDecks.TryGetValue(envelope.DeckId, out var existing) || envelope.Revision >= existing.Revision)
            _cachedCloudDecks[envelope.DeckId] = DeckValidation.CloneEnvelope(envelope);
    }

    private async Task<StoredDeckEnvelope?> SyncCurrentServerDeckAsync(
        VerifiedOwnerContext owner,
        long generation,
        Guid deckId,
        CancellationToken cancellationToken)
    {
        var latest = await repository.GetAsync(owner, deckId, cancellationToken);
        EnsureCurrent(owner, generation);
        if (latest is null)
        {
            _deletedDeckIds.Add(deckId);
            _cachedCloudDecks.Remove(deckId);
            return null;
        }

        var normalized = NormalizeOwnedEnvelope(latest, owner);
        UpsertCachedEnvelopeMonotonic(normalized);
        return normalized;
    }

    private async Task RetireConflictDraftsAsync(
        VerifiedOwnerContext owner,
        long generation,
        DeckConflictDetails conflict,
        CancellationToken cancellationToken)
    {
        if (!_drafts.TryGetValue(owner.OwnerId, out var drafts))
            return;

        var attemptHash = PayloadHash(conflict.LocalAttempt);
        var matching = drafts.Values
            .Select(e => e.Draft)
            .Where(d => d.DeckId == conflict.DeckId &&
                        d.ExpectedRevision == conflict.ExpectedRevision &&
                        PayloadHash(d.Deck) == attemptHash)
            .ToList();

        foreach (var draft in matching)
        {
            if (localStore is IRecoveryDraftBackingStore recoveryStore)
            {
                try
                {
                    await recoveryStore.DeleteRecoveryDraftAsync(owner.OwnerId, draft, cancellationToken);
                    EnsureCurrent(owner, generation);
                }
                catch (Exception ex) when (IsLocalStorageFailure(ex))
                {
                    EnsureCurrent(owner, generation);
                    continue;
                }
            }
            drafts.Remove(draft.Key);
        }
    }

    private async Task<bool> RetireAllOwnerDraftsAsync(
        VerifiedOwnerContext owner,
        long generation,
        CancellationToken cancellationToken)
    {
        var allCleared = true;
        if (_drafts.TryGetValue(owner.OwnerId, out var drafts))
        {
            foreach (var draft in drafts.Values.Select(entry => entry.Draft).ToList())
            {
                if (localStore is IRecoveryDraftBackingStore recoveryStore)
                {
                    try
                    {
                        await recoveryStore.DeleteRecoveryDraftAsync(owner.OwnerId, draft, cancellationToken);
                        EnsureCurrent(owner, generation);
                    }
                    catch (Exception ex) when (IsLocalStorageFailure(ex))
                    {
                        EnsureCurrent(owner, generation);
                        allCleared = false;
                        continue;
                    }
                }
                drafts.Remove(draft.Key);
            }
            if (drafts.Count == 0)
                _drafts.Remove(owner.OwnerId);
        }
        return allCleared;
    }

    internal static RecoveryDraft ReconcileDraft(RecoveryDraft existing, RecoveryDraft incoming)
    {
        if (existing.DeckId != incoming.DeckId ||
            existing.ExpectedRevision != incoming.ExpectedRevision ||
            PayloadHash(existing.Deck) != PayloadHash(incoming.Deck))
            throw new InvalidDataException("Recovery key is already associated with a different save.");

        var earliest = incoming.CreatedUtc < existing.CreatedUtc
            ? incoming.CreatedUtc
            : existing.CreatedUtc;
        return CloneDraft(existing) with { CreatedUtc = earliest };
    }

    private static void MergeRehydratedDraft(Dictionary<string, DraftEntry> target, DraftEntry incoming)
    {
        if (target.TryGetValue(incoming.Draft.Key, out var existing))
        {
            target[incoming.Draft.Key] = new DraftEntry(
                ReconcileDraft(existing.Draft, incoming.Draft),
                existing.Persisted || incoming.Persisted);
            return;
        }

        target[incoming.Draft.Key] = incoming;
    }

    private bool HasInFlightMutations()
    {
        lock (_mutationLock)
            return _inFlightMutations.Count > 0;
    }

    private async Task<T> TrackMutationAsync<T>(Func<Task<T>> action)
    {
        Interlocked.Increment(ref _mutationVersion);
        var task = action();
        lock (_mutationLock)
            _inFlightMutations.Add(task);
        try
        {
            return await task;
        }
        finally
        {
            lock (_mutationLock)
                _inFlightMutations.Remove(task);
            Interlocked.Increment(ref _mutationVersion);
        }
    }

    private async Task DrainInFlightMutationsAsync()
    {
        Task[] snapshot;
        lock (_mutationLock)
            snapshot = _inFlightMutations.ToArray();
        foreach (var task in snapshot)
            await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private void RotateSession()
    {
        _generation++;
        var previousCts = _sessionCts;
        _sessionCts = new CancellationTokenSource();
        previousCts.Cancel();
        previousCts.Dispose();
    }

    private void ClearPrivateState()
    {
        _cachedCloudDecks.Clear();
        _pendingConflicts.Clear();
        _deletedDeckIds.Clear();
        _recoveryReady = false;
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

    private static MigrationPlanItem ClonePlanItem(MigrationPlanItem item) =>
        new(
            DeckValidation.CloneDeck(item.LocalDeck),
            item.MatchingCloudById is null ? null : DeckValidation.CloneEnvelope(item.MatchingCloudById),
            item.MatchingCloudByName is null ? null : DeckValidation.CloneEnvelope(item.MatchingCloudByName),
            item.RecommendedAction,
            item.Reason,
            item.ItemIndex);

    private static bool MatchesReviewedPreview(MigrationPreview preview, PreviewIdentity identity)
    {
        if (preview.Items.Count != identity.ImmutableItems.Count)
            return false;
        for (var i = 0; i < preview.Items.Count; i++)
        {
            if (preview.Items[i].ItemIndex != identity.ImmutableItems[i].ItemIndex ||
                preview.Items[i].LocalDeck.Id != identity.ImmutableItems[i].LocalDeck.Id ||
                PayloadHash(preview.Items[i].LocalDeck) != PayloadHash(identity.ImmutableItems[i].LocalDeck))
                return false;
        }
        return true;
    }

    private static (Dictionary<int, MigrationDeckDecision> Map, string? Error) BuildDecisionMap(
        IReadOnlyList<MigrationPlanItem> items,
        IReadOnlyList<MigrationDeckDecision> decisions)
    {
        var map = new Dictionary<int, MigrationDeckDecision>();
        foreach (var decision in decisions)
        {
            if (!Enum.IsDefined(decision.Action))
                return (map, "Migration decision specifies an unsupported action.");

            int resolvedIndex;
            if (decision.ItemIndex is int explicitIndex)
            {
                if (explicitIndex < 0 || explicitIndex >= items.Count || items[explicitIndex].LocalDeck.Id != decision.LocalDeckId)
                    return (map, "Migration decision does not match a reviewed preview item.");
                resolvedIndex = explicitIndex;
            }
            else
            {
                var matches = items.Where(i => i.LocalDeck.Id == decision.LocalDeckId).ToList();
                if (matches.Count > 1)
                    return (map, "Duplicate local deck IDs require an explicit ItemIndex for each migration decision.");
                if (matches.Count == 0)
                    continue;
                resolvedIndex = matches[0].ItemIndex;
            }

            if (!map.TryAdd(resolvedIndex, decision))
                return (map, "Duplicate migration decisions were supplied for the same preview item.");
        }
        return (map, null);
    }

    private static string LocalSnapshotHash(IReadOnlyList<Deck> decks) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            decks.Select(d => new { d.Id, d.Name, d.Format, d.Cards }), ExportOptions)));

    private static string CloudSnapshotHash(IReadOnlyList<StoredDeckEnvelope> decks) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            decks.Select(d => new { d.DeckId, d.Revision }), ExportOptions)));

    private static DeckConflictDetails CloneConflict(DeckConflictDetails conflict) =>
        conflict with { ServerVersion = DeckValidation.CloneEnvelope(conflict.ServerVersion), LocalAttempt = DeckValidation.CloneDeck(conflict.LocalAttempt) };

    private static RecoveryDraft CloneDraft(RecoveryDraft draft) => draft with { Deck = DeckValidation.CloneDeck(draft.Deck) };

    private static StoredDeckEnvelope? ResolveUpdateTarget(
        MigrationPlanItem item,
        MigrationDeckDecision decision,
        IReadOnlyDictionary<Guid, StoredDeckEnvelope> reviewedCloudById)
    {
        if (decision.TargetCloudDeckId is Guid explicitTargetId)
        {
            if (!reviewedCloudById.TryGetValue(explicitTargetId, out var target))
                return null;
            if (decision.ExpectedCloudRevision is long expectedRev && target.Revision != expectedRev)
                return null;
            return target;
        }

        return item.MatchingCloudById;
    }

    private static string PayloadHash(Deck deck, string? copyName = null, long? revision = null, Guid? targetDeckId = null) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { deck, copyName, revision, targetDeckId }, ExportOptions)))[..32];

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
