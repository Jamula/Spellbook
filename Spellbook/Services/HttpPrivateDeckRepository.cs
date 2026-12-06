using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Spellbook.Models;

namespace Spellbook.Services;

/// <summary>
/// Live HTTP implementation of <see cref="IPrivateDeckRepository"/> targeting Spellbook's
/// Cloudflare Pages Functions routes (<c>/api/decks</c>, <c>/api/decks/{id}</c>,
/// <c>/api/account/export</c>, and <c>/api/account/data</c>) with verified Bearer tokens,
/// <c>If-Match</c> revision CAS, <c>Idempotency-Key</c>, and explicit deletion confirmation.
/// </summary>
public sealed class HttpPrivateDeckRepository : IPrivateDeckRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient httpClient;
    private readonly Func<string, string?> getAuthorizedToken;

    public HttpPrivateDeckRepository(HttpClient httpClient, AccountSessionBoundary sessionBoundary)
    {
        this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentNullException.ThrowIfNull(sessionBoundary);
        getAuthorizedToken = expectedOwnerId =>
        {
            var session = sessionBoundary.GetSession();
            if (session.Status != AccountSessionStatus.Authenticated ||
                session.Identity is null ||
                !string.Equals(session.Identity.AccountKey, expectedOwnerId, StringComparison.Ordinal))
                return null;

            return sessionBoundary.GetAccessToken();
        };
    }

    public static string FormatRevisionEtag(long revision) => $"\"rev-{revision}\"";

    public async Task<DeckPageResult> ListAsync(
        VerifiedOwnerContext? owner,
        DeckPageRequest? page = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = RequireToken(owner, out var verified);
        var request = page ?? new DeckPageRequest();
        if (request.Offset < 0)
            throw new ArgumentOutOfRangeException(nameof(page), "Page offset cannot be negative.");
        if (request.Limit is < 1 or > PrivateStorageLimits.MaxPageSize)
            throw new ArgumentOutOfRangeException(nameof(page), $"Page limit must be between 1 and {PrivateStorageLimits.MaxPageSize}.");
        if (request.Offset != 0)
            throw new ArgumentException("Offset pagination is not supported by the live storage API; use AfterDeckId cursor.", nameof(page));

        var path = request.AfterDeckId.HasValue
            ? $"/api/decks?limit={request.Limit}&after={request.AfterDeckId.Value:D}"
            : $"/api/decks?limit={request.Limit}";

        using var message = CreateRequest(HttpMethod.Get, path, token);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        EnsureReadableSuccess(response.StatusCode, body);
        var dto = DeserializeRequired<ListResponseDto>(body, "Invalid deck list response.");
        if (dto.Items is null)
            throw new InvalidDataException("Deck list response is missing items.");

        var normalized = dto.Items
            .Select(item => NormalizeOwnedEnvelope(item, verified))
            .ToList();
        return new DeckPageResult(normalized, dto.TotalCount, 0, dto.Limit > 0 ? dto.Limit : request.Limit, dto.HasMore);
    }

    public async Task<StoredDeckEnvelope?> GetAsync(
        VerifiedOwnerContext? owner,
        Guid deckId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = RequireToken(owner, out var verified);
        if (deckId == Guid.Empty)
            return null;

        using var message = CreateRequest(HttpMethod.Get, $"/api/decks/{deckId:D}", token);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureReadableSuccess(response.StatusCode, body);
        var envelope = DeserializeRequired<StoredDeckEnvelope>(body, "Invalid deck response.");
        return NormalizeOwnedEnvelope(envelope, verified);
    }

    public async Task<DeckWriteResult> CreateAsync(
        VerifiedOwnerContext? owner,
        Deck deck,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = TryGetToken(owner);
        if (token is null)
            return DeckWriteResult.Unauthorized();

        var deckError = DeckValidation.ValidateDeck(deck);
        if (deckError is not null)
            return DeckWriteResult.Invalid(deckError);

        var keyError = DeckValidation.ValidateIdempotencyKey(idempotencyKey);
        if (keyError is not null)
            return DeckWriteResult.Invalid(keyError);

        using var message = CreateRequest(HttpMethod.Post, "/api/decks", token);
        if (idempotencyKey is not null)
            message.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        message.Content = SerializeDeckPayload(deck);

        try
        {
            using var response = await httpClient.SendAsync(message, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return MapWriteResponse(response, body, owner!, deck, deckId: null, expectedRevision: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return DeckWriteResult.Offline();
        }
    }

    public async Task<DeckWriteResult> UpdateAsync(
        VerifiedOwnerContext? owner,
        Guid deckId,
        long expectedRevision,
        Deck deck,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = TryGetToken(owner);
        if (token is null)
            return DeckWriteResult.Unauthorized();
        if (deckId == Guid.Empty)
            return DeckWriteResult.NotFound();
        if (expectedRevision < 1)
            return DeckWriteResult.Invalid("Expected revision must be at least 1.");

        var deckError = DeckValidation.ValidateDeck(deck);
        if (deckError is not null)
            return DeckWriteResult.Invalid(deckError);

        var keyError = DeckValidation.ValidateIdempotencyKey(idempotencyKey);
        if (keyError is not null)
            return DeckWriteResult.Invalid(keyError);

        using var message = CreateRequest(HttpMethod.Put, $"/api/decks/{deckId:D}", token);
        message.Headers.TryAddWithoutValidation("If-Match", FormatRevisionEtag(expectedRevision));
        if (idempotencyKey is not null)
            message.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        message.Content = SerializeDeckPayload(deck);

        try
        {
            using var response = await httpClient.SendAsync(message, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return MapWriteResponse(response, body, owner!, deck, deckId, expectedRevision);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return DeckWriteResult.Offline();
        }
    }

    public async Task<DeckDeleteResult> DeleteAsync(
        VerifiedOwnerContext? owner,
        Guid deckId,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = TryGetToken(owner);
        if (token is null)
            return new DeckDeleteResult(DeckWriteStatus.Unauthorized, ErrorMessage: "Authentication is required.");
        if (deckId == Guid.Empty)
            return new DeckDeleteResult(DeckWriteStatus.NotFound, ErrorMessage: "Deck not found.");
        if (expectedRevision < 1)
            return new DeckDeleteResult(DeckWriteStatus.InvalidInput, ErrorMessage: "Expected revision must be at least 1.");

        using var message = CreateRequest(HttpMethod.Delete, $"/api/decks/{deckId:D}", token);
        message.Headers.TryAddWithoutValidation("If-Match", FormatRevisionEtag(expectedRevision));

        try
        {
            using var response = await httpClient.SendAsync(message, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var error = TryReadErrorMessage(body);
            return response.StatusCode switch
            {
                HttpStatusCode.OK => new DeckDeleteResult(DeckWriteStatus.Succeeded, Deleted: true),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    new DeckDeleteResult(DeckWriteStatus.Unauthorized, ErrorMessage: error ?? "Authentication is required."),
                HttpStatusCode.NotFound =>
                    new DeckDeleteResult(DeckWriteStatus.NotFound, ErrorMessage: error ?? "Deck not found."),
                HttpStatusCode.Conflict => MapDeleteConflict(body, error),
                HttpStatusCode.BadRequest or HttpStatusCode.PreconditionRequired =>
                    new DeckDeleteResult(DeckWriteStatus.InvalidInput, ErrorMessage: error ?? "Delete request was rejected."),
                HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError =>
                    new DeckDeleteResult(DeckWriteStatus.TransientFailure, ErrorMessage: error ?? "Private deck storage is temporarily unavailable.", IsRetryable: true),
                _ => new DeckDeleteResult(DeckWriteStatus.InvalidInput, ErrorMessage: error ?? $"Unexpected storage response ({(int)response.StatusCode}).")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return new DeckDeleteResult(
                DeckWriteStatus.Offline,
                ErrorMessage: "You appear to be offline. Local decks remain intact.",
                IsRetryable: true);
        }
    }

    public async Task<UserAccountExport> ExportAllAsync(
        VerifiedOwnerContext? owner,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = RequireToken(owner, out var verified);

        using var message = CreateRequest(HttpMethod.Get, "/api/account/export", token);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        EnsureReadableSuccess(response.StatusCode, body);
        var dto = DeserializeRequired<ExportResponseDto>(body, "Invalid account export response.");
        if (dto.Decks is null ||
            dto.SchemaVersion != PrivateStorageLimits.CurrentSchemaVersion ||
            !string.Equals(dto.OwnerId, verified.OwnerId, StringComparison.Ordinal))
            throw new InvalidDataException("Account export owner or schema is invalid.");

        var normalized = dto.Decks.Select(d => NormalizeOwnedEnvelope(d, verified)).ToList();
        return new UserAccountExport(dto.SchemaVersion, dto.ExportedUtc, verified.OwnerId, normalized);
    }

    public async Task<AccountDeletionResult> DeleteAllForOwnerAsync(
        VerifiedOwnerContext? owner,
        bool confirmed,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = TryGetToken(owner);
        if (token is null)
            return new AccountDeletionResult(false, 0, LocalGuestDataPreserved: true, "Authentication is required.");
        if (!confirmed)
            return new AccountDeletionResult(false, 0, LocalGuestDataPreserved: true, "Explicit confirmation is required before deleting account data.");

        using var message = CreateRequest(HttpMethod.Delete, "/api/account/data", token);
        message.Headers.TryAddWithoutValidation("X-Confirm-Delete", "true");

        try
        {
            using var response = await httpClient.SendAsync(message, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                var dto = TryDeserialize<DeleteAccountResponseDto>(body);
                if (dto is { Deleted: true })
                    return new AccountDeletionResult(true, dto.DeletedDeckCount, LocalGuestDataPreserved: true);

                return new AccountDeletionResult(false, 0, LocalGuestDataPreserved: true, "Unexpected account deletion response.");
            }

            var error = TryReadErrorMessage(body);
            return new AccountDeletionResult(
                false,
                0,
                LocalGuestDataPreserved: true,
                error ?? "Account data could not be deleted.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return new AccountDeletionResult(
                false,
                0,
                LocalGuestDataPreserved: true,
                "Could not reach private deck storage to delete account data. Local decks remain intact.");
        }
    }

    private DeckWriteResult MapWriteResponse(
        HttpResponseMessage response,
        string body,
        VerifiedOwnerContext owner,
        Deck localAttempt,
        Guid? deckId,
        long? expectedRevision)
    {
        var error = TryReadErrorMessage(body);
        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
        {
            try
            {
                var envelope = DeserializeRequired<StoredDeckEnvelope>(body, "Invalid stored deck response.");
                var normalized = NormalizeOwnedEnvelope(envelope, owner);
                var isReplay = response.Headers.TryGetValues("X-Idempotent-Replay", out var values) &&
                    values.Any(v => string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
                return DeckWriteResult.Ok(normalized, idempotentReplay: isReplay);
            }
            catch (InvalidDataException ex)
            {
                return DeckWriteResult.Invalid(ex.Message);
            }
        }

        if (response.StatusCode == HttpStatusCode.Conflict && deckId.HasValue && expectedRevision.HasValue)
        {
            var conflictDto = TryDeserialize<ConflictResponseDto>(body);
            if (conflictDto?.ServerVersion is not null)
            {
                try
                {
                    var serverVersion = NormalizeOwnedEnvelope(conflictDto.ServerVersion, owner);
                    var currentRevision = conflictDto.CurrentRevision > 0 ? conflictDto.CurrentRevision : serverVersion.Revision;
                    return DeckWriteResult.Conflict(
                        new DeckConflictDetails(
                            deckId.Value,
                            expectedRevision.Value,
                            currentRevision,
                            serverVersion,
                            DeckValidation.CloneDeck(localAttempt)),
                        error);
                }
                catch (InvalidDataException)
                {
                }
            }

            return DeckWriteResult.Invalid(error ?? "The deck was updated on another device, but server details were unreadable.");
        }

        return response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                DeckWriteResult.Unauthorized(error ?? "Authentication is required."),
            HttpStatusCode.NotFound or HttpStatusCode.Gone =>
                DeckWriteResult.NotFound(error ?? "Deck not found."),
            HttpStatusCode.Conflict or HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge
                or HttpStatusCode.UnsupportedMediaType or HttpStatusCode.PreconditionRequired =>
                DeckWriteResult.Invalid(error ?? "Deck request was rejected."),
            HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError =>
                DeckWriteResult.TransientError(error ?? "Private deck storage is temporarily unavailable."),
            _ => DeckWriteResult.Invalid(error ?? $"Unexpected storage response ({(int)response.StatusCode}).")
        };
    }

    private static DeckDeleteResult MapDeleteConflict(string body, string? error)
    {
        var dto = TryDeserialize<ConflictResponseDto>(body);
        long? currentRevision = dto is { CurrentRevision: > 0 } ? dto.CurrentRevision : null;
        return new DeckDeleteResult(
            DeckWriteStatus.Conflict,
            Deleted: false,
            CurrentRevision: currentRevision,
            ErrorMessage: error ?? "The deck was updated on another device.");
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath, string bearerToken)
    {
        var baseAddress = httpClient.BaseAddress
            ?? throw new InvalidOperationException("HttpClient BaseAddress must be configured.");
        var request = new HttpRequestMessage(method, new Uri(baseAddress, relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private static StringContent SerializeDeckPayload(Deck deck)
    {
        var payload = new
        {
            SchemaVersion = PrivateStorageLimits.CurrentSchemaVersion,
            deck.Name,
            deck.Format,
            deck.Cards
        };
        return new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
    }

    private string? TryGetToken(VerifiedOwnerContext? owner)
    {
        if (owner is null)
            return null;

        var token = getAuthorizedToken(owner.OwnerId);
        return string.IsNullOrWhiteSpace(token) ? null : token;
    }

    private string RequireToken(VerifiedOwnerContext? owner, out VerifiedOwnerContext verified)
    {
        var token = TryGetToken(owner);
        if (owner is null || token is null)
            throw new UnauthorizedAccessException("An authenticated user session is required.");

        verified = owner;
        return token;
    }

    private static void EnsureReadableSuccess(HttpStatusCode statusCode, string body)
    {
        if (statusCode == HttpStatusCode.OK)
            return;

        var error = TryReadErrorMessage(body);
        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new UnauthorizedAccessException(error ?? "Authentication is required.");
        if (statusCode == HttpStatusCode.TooManyRequests || (int)statusCode >= 500)
            throw new HttpRequestException(error ?? "Private deck storage is temporarily unavailable.", null, statusCode);

        throw new InvalidDataException(error ?? $"Unexpected storage response ({(int)statusCode}).");
    }

    private static StoredDeckEnvelope NormalizeOwnedEnvelope(StoredDeckEnvelope? envelope, VerifiedOwnerContext owner)
    {
        var normalized = DeckValidation.NormalizeEnvelope(envelope);
        if (!string.Equals(normalized.OwnerId, owner.OwnerId, StringComparison.Ordinal))
            throw new InvalidDataException("Stored deck does not belong to the active account.");

        return normalized;
    }

    private static T DeserializeRequired<T>(string json, string errorMessage)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions)
                ?? throw new InvalidDataException(errorMessage);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(errorMessage, ex);
        }
    }

    private static T? TryDeserialize<T>(string json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryReadErrorMessage(string body) =>
        TryDeserialize<ErrorResponseDto>(body)?.Error is { Length: > 0 } error ? error : null;

    private sealed class ListResponseDto
    {
        public List<StoredDeckEnvelope>? Items { get; set; }
        public int TotalCount { get; set; }
        public int Limit { get; set; }
        public bool HasMore { get; set; }
    }

    private sealed class ConflictResponseDto
    {
        public string? Error { get; set; }
        public long CurrentRevision { get; set; }
        public StoredDeckEnvelope? ServerVersion { get; set; }
    }

    private sealed class ErrorResponseDto
    {
        public string? Error { get; set; }
    }

    private sealed class ExportResponseDto
    {
        public int SchemaVersion { get; set; }
        public DateTimeOffset ExportedUtc { get; set; }
        public string? OwnerId { get; set; }
        public List<StoredDeckEnvelope>? Decks { get; set; }
    }

    private sealed class DeleteAccountResponseDto
    {
        public bool Deleted { get; set; }
        public int DeletedDeckCount { get; set; }
    }
}
