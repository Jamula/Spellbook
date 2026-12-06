using Spellbook.Models;

namespace Spellbook.Services;

/// <summary>
/// Server-enforced per-user deck storage contract. All operations derive ownership exclusively
/// from <see cref="VerifiedOwnerContext"/> and fail closed when unauthenticated.
/// </summary>
public interface IPrivateDeckRepository
{
    Task<DeckPageResult> ListAsync(
        VerifiedOwnerContext? owner,
        DeckPageRequest? page = null,
        CancellationToken cancellationToken = default);

    Task<StoredDeckEnvelope?> GetAsync(
        VerifiedOwnerContext? owner,
        Guid deckId,
        CancellationToken cancellationToken = default);

    Task<DeckWriteResult> CreateAsync(
        VerifiedOwnerContext? owner,
        Deck deck,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default);

    Task<DeckWriteResult> UpdateAsync(
        VerifiedOwnerContext? owner,
        Guid deckId,
        long expectedRevision,
        Deck deck,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default);

    Task<DeckDeleteResult> DeleteAsync(
        VerifiedOwnerContext? owner,
        Guid deckId,
        long expectedRevision,
        CancellationToken cancellationToken = default);

    Task<UserAccountExport> ExportAllAsync(
        VerifiedOwnerContext? owner,
        CancellationToken cancellationToken = default);

    Task<AccountDeletionResult> DeleteAllForOwnerAsync(
        VerifiedOwnerContext? owner,
        bool confirmed,
        CancellationToken cancellationToken = default);
}

public sealed record AccountExportSummary(
    int SchemaVersion,
    DateTimeOffset ExportedUtc,
    string OwnerId,
    int DeckCount);

public interface IStreamingPrivateDeckExporter
{
    Task<AccountExportSummary> StreamExportAsync(
        VerifiedOwnerContext? owner,
        Func<StoredDeckEnvelope, CancellationToken, ValueTask> onDeck,
        CancellationToken cancellationToken = default);
}

public interface ILocalDeckBackingStore
{
    Task<List<Deck>> LoadDecksAsync(CancellationToken cancellationToken = default);
    Task SaveDecksAsync(List<Deck> decks, CancellationToken cancellationToken = default);
    Task ExportRecoveryBackupAsync(string? ownerHandle, string jsonPayload, CancellationToken cancellationToken = default);
}
