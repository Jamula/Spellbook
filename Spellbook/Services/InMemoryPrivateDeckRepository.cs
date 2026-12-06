using System.Security.Cryptography;
using System.Text.Json;
using Spellbook.Models;

namespace Spellbook.Services;

/// <summary>
/// Thread-safe reference implementation of the server-enforced per-user deck storage contract.
/// Enforces strict (OwnerId, DeckId) isolation, zero existence disclosure across users,
/// server-assigned IDs on creation, idempotent retries, and atomic revision compare-and-swap.
/// </summary>
public sealed class InMemoryPrivateDeckRepository(TimeProvider? timeProvider = null) : IPrivateDeckRepository
{
    private static readonly JsonSerializerOptions HashOptions = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Lock _sync = new();
    private readonly Dictionary<(string OwnerId, Guid DeckId), StoredDeckEnvelope> _decks = new();
    private readonly Dictionary<(string OwnerId, string IdempotencyKey), IdempotencyEntry> _idempotency = new();

    private sealed record IdempotencyEntry(string Operation, Guid DeckId, string RequestHash, StoredDeckEnvelope? Envelope, DateTimeOffset ExpiresUtc);

    public Task<DeckPageResult> ListAsync(
        VerifiedOwnerContext? owner,
        DeckPageRequest? page = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var verified = RequireOwner(owner);
        var request = page ?? new DeckPageRequest();
        if (request.Offset < 0)
            throw new ArgumentOutOfRangeException(nameof(page), "Page offset cannot be negative.");
        if (request.Limit is < 1 or > PrivateStorageLimits.MaxPageSize)
            throw new ArgumentOutOfRangeException(nameof(page), $"Page limit must be between 1 and {PrivateStorageLimits.MaxPageSize}.");
        if (request.AfterDeckId.HasValue && request.Offset != 0)
            throw new ArgumentException("A cursor cannot be combined with an offset.", nameof(page));

        lock (_sync)
        {
            var owned = _decks
                .Where(kv => string.Equals(kv.Key.OwnerId, verified.OwnerId, StringComparison.Ordinal))
                .Select(kv => kv.Value)
                .OrderBy(e => e.DeckId)
                .ToList();

            var items = owned
                .Where(e => !request.AfterDeckId.HasValue || e.DeckId.CompareTo(request.AfterDeckId.Value) > 0)
                .Skip(request.Offset)
                .Take(request.Limit)
                .Select(DeckValidation.CloneEnvelope)
                .ToList();

            var hasMore = items.Count > 0 && owned.Any(e => e.DeckId.CompareTo(items[^1].DeckId) > 0);
            return Task.FromResult(new DeckPageResult(items, owned.Count, request.Offset, request.Limit, hasMore));
        }
    }

    public Task<StoredDeckEnvelope?> GetAsync(
        VerifiedOwnerContext? owner,
        Guid deckId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var verified = RequireOwner(owner);

        if (deckId == Guid.Empty)
            return Task.FromResult<StoredDeckEnvelope?>(null);

        lock (_sync)
        {
            return Task.FromResult(_decks.TryGetValue((verified.OwnerId, deckId), out var found)
                ? DeckValidation.CloneEnvelope(found)
                : null);
        }
    }

    public Task<DeckWriteResult> CreateAsync(
        VerifiedOwnerContext? owner,
        Deck deck,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (owner is null)
            return Task.FromResult(DeckWriteResult.Unauthorized());

        var deckError = DeckValidation.ValidateDeck(deck);
        if (deckError is not null)
            return Task.FromResult(DeckWriteResult.Invalid(deckError));

        var keyError = DeckValidation.ValidateIdempotencyKey(idempotencyKey);
        if (keyError is not null)
            return Task.FromResult(DeckWriteResult.Invalid(keyError));

        var requestHash = idempotencyKey is not null ? ComputeRequestHash("create", null, null, deck) : null;

        lock (_sync)
        {
            PruneExpiredReceipts();
            if (idempotencyKey is not null &&
                _idempotency.TryGetValue((owner.OwnerId, idempotencyKey), out var prior))
            {
                if (!string.Equals(prior.Operation, "create", StringComparison.Ordinal) ||
                    !string.Equals(prior.RequestHash, requestHash, StringComparison.Ordinal))
                    return Task.FromResult(DeckWriteResult.Invalid("Idempotency key was already used for a different request."));

                if (prior.Envelope is null)
                    return Task.FromResult(DeckWriteResult.NotFound("The previously saved deck was deleted."));
                return Task.FromResult(DeckWriteResult.Ok(DeckValidation.CloneEnvelope(prior.Envelope), idempotentReplay: true));
            }

            var ownerCount = _decks.Keys.Count(k => string.Equals(k.OwnerId, owner.OwnerId, StringComparison.Ordinal));
            if (ownerCount >= PrivateStorageLimits.MaxDecksPerOwner)
                return Task.FromResult(DeckWriteResult.Invalid($"Account deck limit of {PrivateStorageLimits.MaxDecksPerOwner} has been reached."));

            // Server always assigns the persisted deck ID to prevent cross-user ID tampering.
            var assignedId = Guid.NewGuid();
            var now = _time.GetUtcNow();
            var storedDeck = DeckValidation.CloneDeck(deck);
            storedDeck.Id = assignedId;
            storedDeck.UpdatedUtc = now;

            // Validate the final stored clone after server-assigned ID and timestamp.
            var storedError = DeckValidation.ValidateDeck(storedDeck);
            if (storedError is not null)
                return Task.FromResult(DeckWriteResult.Invalid(storedError));

            var envelope = new StoredDeckEnvelope
            {
                SchemaVersion = PrivateStorageLimits.CurrentSchemaVersion,
                DeckId = assignedId,
                OwnerId = owner.OwnerId,
                Revision = 1,
                CreatedUtc = now,
                UpdatedUtc = now,
                Deck = storedDeck,
                ClientRequestId = idempotencyKey
            };

            _decks[(owner.OwnerId, assignedId)] = envelope;
            if (idempotencyKey is not null)
                _idempotency[(owner.OwnerId, idempotencyKey)] = new IdempotencyEntry("create", assignedId, requestHash!, DeckValidation.CloneEnvelope(envelope), now.AddHours(24));

            return Task.FromResult(DeckWriteResult.Ok(DeckValidation.CloneEnvelope(envelope)));
        }
    }

    public Task<DeckWriteResult> UpdateAsync(
        VerifiedOwnerContext? owner,
        Guid deckId,
        long expectedRevision,
        Deck deck,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (owner is null)
            return Task.FromResult(DeckWriteResult.Unauthorized());
        if (deckId == Guid.Empty)
            return Task.FromResult(DeckWriteResult.NotFound());
        if (expectedRevision < 1)
            return Task.FromResult(DeckWriteResult.Invalid("Expected revision must be at least 1."));

        var deckError = DeckValidation.ValidateDeck(deck);
        if (deckError is not null)
            return Task.FromResult(DeckWriteResult.Invalid(deckError));

        var keyError = DeckValidation.ValidateIdempotencyKey(idempotencyKey);
        if (keyError is not null)
            return Task.FromResult(DeckWriteResult.Invalid(keyError));

        var requestHash = idempotencyKey is not null ? ComputeRequestHash("update", deckId, expectedRevision, deck) : null;

        lock (_sync)
        {
            PruneExpiredReceipts();
            if (idempotencyKey is not null &&
                _idempotency.TryGetValue((owner.OwnerId, idempotencyKey), out var prior))
            {
                if (!string.Equals(prior.Operation, "update", StringComparison.Ordinal) ||
                    prior.DeckId != deckId ||
                    !string.Equals(prior.RequestHash, requestHash, StringComparison.Ordinal))
                    return Task.FromResult(DeckWriteResult.Invalid("Idempotency key was already used for a different request."));

                if (prior.Envelope is null)
                    return Task.FromResult(DeckWriteResult.NotFound("The previously saved deck was deleted."));
                return Task.FromResult(DeckWriteResult.Ok(DeckValidation.CloneEnvelope(prior.Envelope), idempotentReplay: true));
            }

            if (!_decks.TryGetValue((owner.OwnerId, deckId), out var existing))
                return Task.FromResult(DeckWriteResult.NotFound());

            if (existing.Revision != expectedRevision)
            {
                var conflict = new DeckConflictDetails(
                    deckId,
                    expectedRevision,
                    existing.Revision,
                    DeckValidation.CloneEnvelope(existing),
                    DeckValidation.CloneDeck(deck));
                return Task.FromResult(DeckWriteResult.Conflict(conflict));
            }

            var now = _time.GetUtcNow();
            var updatedDeck = DeckValidation.CloneDeck(deck);
            updatedDeck.Id = deckId;
            updatedDeck.UpdatedUtc = now;

            // Validate the final stored clone after server timestamp assignment.
            var storedError = DeckValidation.ValidateDeck(updatedDeck);
            if (storedError is not null)
                return Task.FromResult(DeckWriteResult.Invalid(storedError));

            var updated = new StoredDeckEnvelope
            {
                SchemaVersion = PrivateStorageLimits.CurrentSchemaVersion,
                DeckId = deckId,
                OwnerId = owner.OwnerId,
                Revision = existing.Revision + 1,
                CreatedUtc = existing.CreatedUtc,
                UpdatedUtc = now,
                Deck = updatedDeck,
                ClientRequestId = idempotencyKey
            };

            _decks[(owner.OwnerId, deckId)] = updated;
            if (idempotencyKey is not null)
                _idempotency[(owner.OwnerId, idempotencyKey)] = new IdempotencyEntry("update", deckId, requestHash!, DeckValidation.CloneEnvelope(updated), now.AddHours(24));

            return Task.FromResult(DeckWriteResult.Ok(DeckValidation.CloneEnvelope(updated)));
        }
    }

    public Task<DeckDeleteResult> DeleteAsync(
        VerifiedOwnerContext? owner,
        Guid deckId,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (owner is null)
            return Task.FromResult(new DeckDeleteResult(DeckWriteStatus.Unauthorized, ErrorMessage: "Authentication is required."));
        if (deckId == Guid.Empty)
            return Task.FromResult(new DeckDeleteResult(DeckWriteStatus.NotFound, ErrorMessage: "Deck not found."));
        if (expectedRevision < 1)
            return Task.FromResult(new DeckDeleteResult(DeckWriteStatus.InvalidInput, ErrorMessage: "Expected revision must be at least 1."));

        lock (_sync)
        {
            if (!_decks.TryGetValue((owner.OwnerId, deckId), out var existing))
                return Task.FromResult(new DeckDeleteResult(DeckWriteStatus.NotFound, ErrorMessage: "Deck not found."));

            if (existing.Revision != expectedRevision)
            {
                return Task.FromResult(new DeckDeleteResult(
                    DeckWriteStatus.Conflict,
                    Deleted: false,
                    CurrentRevision: existing.Revision,
                    ErrorMessage: "The deck was updated on another device."));
            }

            _decks.Remove((owner.OwnerId, deckId));
            foreach (var key in _idempotency.Where(kv => kv.Key.OwnerId == owner.OwnerId && kv.Value.DeckId == deckId).Select(kv => kv.Key).ToList())
                _idempotency[key] = _idempotency[key] with { Envelope = null };
            return Task.FromResult(new DeckDeleteResult(DeckWriteStatus.Succeeded, Deleted: true));
        }
    }

    public Task<UserAccountExport> ExportAllAsync(
        VerifiedOwnerContext? owner,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var verified = RequireOwner(owner);

        lock (_sync)
        {
            var owned = _decks
                .Where(kv => string.Equals(kv.Key.OwnerId, verified.OwnerId, StringComparison.Ordinal))
                .Select(kv => DeckValidation.CloneEnvelope(kv.Value))
                .OrderByDescending(e => e.UpdatedUtc)
                .ThenBy(e => e.DeckId)
                .ToList();

            return Task.FromResult(new UserAccountExport(
                PrivateStorageLimits.CurrentSchemaVersion,
                _time.GetUtcNow(),
                verified.OwnerId,
                owned));
        }
    }

    public Task<AccountDeletionResult> DeleteAllForOwnerAsync(
        VerifiedOwnerContext? owner,
        bool confirmed,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (owner is null)
            return Task.FromResult(new AccountDeletionResult(false, 0, LocalGuestDataPreserved: true, "Authentication is required."));
        if (!confirmed)
            return Task.FromResult(new AccountDeletionResult(false, 0, LocalGuestDataPreserved: true, "Explicit confirmation is required before deleting account data."));

        lock (_sync)
        {
            var deckKeys = _decks.Keys.Where(k => string.Equals(k.OwnerId, owner.OwnerId, StringComparison.Ordinal)).ToList();
            foreach (var key in deckKeys)
                _decks.Remove(key);

            // Retain non-payload tombstones until expiry so delayed create retries cannot recreate deleted data.
            foreach (var key in _idempotency.Keys.Where(k => string.Equals(k.OwnerId, owner.OwnerId, StringComparison.Ordinal)).ToList())
                _idempotency[key] = _idempotency[key] with { Envelope = null };

            return Task.FromResult(new AccountDeletionResult(true, deckKeys.Count, LocalGuestDataPreserved: true));
        }
    }

    private static VerifiedOwnerContext RequireOwner(VerifiedOwnerContext? owner) =>
        owner ?? throw new UnauthorizedAccessException("An authenticated user session is required.");

    private static string ComputeRequestHash(string operation, Guid? deckId, long? expectedRevision, Deck deck) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            operation,
            deckId,
            expectedRevision,
            deck.Name,
            deck.Format,
            deck.Cards
        }, HashOptions)));

    private void PruneExpiredReceipts()
    {
        var now = _time.GetUtcNow();
        foreach (var key in _idempotency.Where(kv => kv.Value.ExpiresUtc <= now).Select(kv => kv.Key).ToList())
            _idempotency.Remove(key);
    }
}
