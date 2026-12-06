namespace Spellbook.Models;

public static class PrivateStorageLimits
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxDecksPerOwner = 500;
    public const int MaxCardsPerDeck = 1000;
    public const int MaxDeckPayloadBytes = 256 * 1024;
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;
    public const int MaxOwnerIdLength = 128;
    public const int MaxIdempotencyKeyLength = 128;
}

/// <summary>
/// Server-verified canonical account identity (derived from OIDC issuer + subject, never email or untrusted input).
/// </summary>
public sealed record VerifiedOwnerContext
{
    private VerifiedOwnerContext(string ownerId, string? displayHandle)
    {
        OwnerId = ownerId;
        DisplayHandle = displayHandle;
    }

    public string OwnerId { get; }
    public string? DisplayHandle { get; }

    public static VerifiedOwnerContext Create(string ownerId, string? displayHandle = null)
    {
        if (string.IsNullOrWhiteSpace(ownerId))
            throw new ArgumentException("Verified owner ID is required.", nameof(ownerId));

        var trimmed = ownerId.Trim();
        if (trimmed.Length > PrivateStorageLimits.MaxOwnerIdLength)
            throw new ArgumentException($"Verified owner ID cannot exceed {PrivateStorageLimits.MaxOwnerIdLength} characters.", nameof(ownerId));

        foreach (var ch in trimmed)
        {
            if (ch < 0x21 || ch > 0x7E)
                throw new ArgumentException("Verified owner ID must contain only visible ASCII characters.", nameof(ownerId));
        }

        var handle = string.IsNullOrWhiteSpace(displayHandle) ? null : displayHandle.Trim();
        return new VerifiedOwnerContext(trimmed, handle);
    }

    public override string ToString() => $"VerifiedOwner({OwnerId})";
}

public sealed class StoredDeckEnvelope
{
    public int SchemaVersion { get; set; } = PrivateStorageLimits.CurrentSchemaVersion;
    public Guid DeckId { get; set; }
    public string OwnerId { get; set; } = "";
    public long Revision { get; set; } = 1;
    public DateTimeOffset CreatedUtc { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
    public Deck Deck { get; set; } = new();
    public string? ClientRequestId { get; set; }
}

public sealed record DeckPageRequest(int Offset = 0, int Limit = PrivateStorageLimits.DefaultPageSize, Guid? AfterDeckId = null);

public sealed record DeckPageResult(
    IReadOnlyList<StoredDeckEnvelope> Items,
    int TotalCount,
    int Offset,
    int Limit,
    bool HasMore);

public enum DeckWriteStatus
{
    Succeeded,
    Conflict,
    NotFound,
    Unauthorized,
    InvalidInput,
    TransientFailure,
    Offline
}

public sealed record DeckConflictDetails(
    Guid DeckId,
    long ExpectedRevision,
    long CurrentRevision,
    StoredDeckEnvelope ServerVersion,
    Deck LocalAttempt);

public sealed record DeckWriteResult(
    DeckWriteStatus Status,
    StoredDeckEnvelope? Envelope = null,
    DeckConflictDetails? ConflictDetails = null,
    string? ErrorMessage = null,
    bool IsRetryable = false,
    bool IdempotentReplay = false)
{
    public bool Succeeded => Status == DeckWriteStatus.Succeeded;

    public static DeckWriteResult Ok(StoredDeckEnvelope envelope, bool idempotentReplay = false) =>
        new(DeckWriteStatus.Succeeded, Envelope: envelope, IdempotentReplay: idempotentReplay);

    public static DeckWriteResult Conflict(DeckConflictDetails conflict, string? message = null) =>
        new(DeckWriteStatus.Conflict, ConflictDetails: conflict, ErrorMessage: message ?? "The deck was updated on another device.");

    public static DeckWriteResult NotFound(string? message = null) =>
        new(DeckWriteStatus.NotFound, ErrorMessage: message ?? "Deck not found.");

    public static DeckWriteResult Unauthorized(string? message = null) =>
        new(DeckWriteStatus.Unauthorized, ErrorMessage: message ?? "Authentication is required.");

    public static DeckWriteResult Invalid(string message) =>
        new(DeckWriteStatus.InvalidInput, ErrorMessage: message);

    public static DeckWriteResult TransientError(string message) =>
        new(DeckWriteStatus.TransientFailure, ErrorMessage: message, IsRetryable: true);

    public static DeckWriteResult Offline(string? message = null) =>
        new(DeckWriteStatus.Offline, ErrorMessage: message ?? "You appear to be offline. Local decks remain intact.", IsRetryable: true);
}

public sealed record DeckDeleteResult(
    DeckWriteStatus Status,
    bool Deleted = false,
    long? CurrentRevision = null,
    string? ErrorMessage = null,
    bool IsRetryable = false)
{
    public bool Succeeded => Status == DeckWriteStatus.Succeeded && Deleted;
}

public enum ConflictResolutionChoice
{
    KeepServer,
    OverwriteServerWithLocal,
    SaveLocalAsCopy
}

public enum MigrationAction
{
    UploadNew,
    SkipIdentical,
    KeepBothAsCopy,
    UpdateCloud,
    KeepCloud
}

public sealed record MigrationDeckDecision(
    Guid LocalDeckId,
    MigrationAction Action,
    string? CopyName = null,
    int? ItemIndex = null,
    Guid? TargetCloudDeckId = null,
    long? ExpectedCloudRevision = null);

public sealed record MigrationPlanItem(
    Deck LocalDeck,
    StoredDeckEnvelope? MatchingCloudById,
    StoredDeckEnvelope? MatchingCloudByName,
    MigrationAction RecommendedAction,
    string Reason,
    int ItemIndex = 0);

public sealed record MigrationPreview(
    string OwnerId,
    IReadOnlyList<MigrationPlanItem> Items,
    int NewCount,
    int IdenticalCount,
    int IdConflictCount,
    int NameCollisionCount,
    IReadOnlyList<StoredDeckEnvelope>? CloudDecks = null);

public sealed record MigrationResult(
    bool Succeeded,
    bool RecoveryExportCompleted,
    bool LocalDataPreserved,
    int UploadedCount,
    int UpdatedCount,
    int CopiedCount,
    int SkippedCount,
    IReadOnlyList<string> Errors);

public sealed record UserAccountExport(
    int SchemaVersion,
    DateTimeOffset ExportedUtc,
    string OwnerId,
    IReadOnlyList<StoredDeckEnvelope> Decks);

public sealed record AccountDeletionResult(
    bool Succeeded,
    int DeletedDeckCount,
    bool LocalGuestDataPreserved,
    string? ErrorMessage = null);

public enum StorageSyncState
{
    GuestLocalOnly,
    SignedInSynced,
    SignedInOfflineFallback,
    ConflictPending,
    ErrorPreservingLocal
}
