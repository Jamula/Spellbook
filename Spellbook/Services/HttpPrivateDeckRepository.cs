using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Spellbook.Models;

namespace Spellbook.Services;

/// <summary>
/// Live HTTP implementation of <see cref="IPrivateDeckRepository"/> targeting Spellbook's
/// Cloudflare Pages Functions routes (<c>/api/decks</c>, <c>/api/decks/{id}</c>,
/// <c>/api/account/export</c>, and <c>/api/account/data</c>) with verified Bearer tokens,
/// <c>If-Match</c> revision CAS, <c>Idempotency-Key</c>, and explicit deletion confirmation.
/// </summary>
public sealed class HttpPrivateDeckRepository : IPrivateDeckRepository, IStreamingPrivateDeckExporter
{
    private const int ExportReadChunkBytes = 16 * 1024;
    private const int MaxExportElementBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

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
        var decks = new List<StoredDeckEnvelope>();
        var summary = await StreamExportAsync(
            owner,
            (envelope, _) =>
            {
                decks.Add(envelope);
                return ValueTask.CompletedTask;
            },
            cancellationToken);
        return new UserAccountExport(summary.SchemaVersion, summary.ExportedUtc, summary.OwnerId, decks);
    }

    public async Task<AccountExportSummary> StreamExportAsync(
        VerifiedOwnerContext? owner,
        Func<StoredDeckEnvelope, CancellationToken, ValueTask> onDeck,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onDeck);
        cancellationToken.ThrowIfCancellationRequested();
        var token = RequireToken(owner, out var verified);

        using var message = CreateRequest(HttpMethod.Get, "/api/account/export", token);
        using var response = await httpClient.SendAsync(
            message,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (response.StatusCode != HttpStatusCode.OK)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            EnsureReadableSuccess(response.StatusCode, errorBody);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await ReadExportStreamAsync(stream, verified, onDeck, cancellationToken);
    }

    private static async Task<AccountExportSummary> ReadExportStreamAsync(
        Stream stream,
        VerifiedOwnerContext verified,
        Func<StoredDeckEnvelope, CancellationToken, ValueTask> onDeck,
        CancellationToken cancellationToken)
    {
        var reader = new StreamingExportReader(stream);
        try
        {
            if (!await reader.ReadTokenAsync(cancellationToken) || reader.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException("Invalid account export response.");

            int? schemaVersion = null;
            DateTimeOffset exportedUtc = default;
            string? ownerId = null;
            var sawDecks = false;
            var deckCount = 0;

            while (await reader.ReadTokenAsync(cancellationToken) && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                    throw new InvalidDataException("Invalid account export response.");

                var propertyName = reader.GetString();
                if (string.Equals(propertyName, "schemaVersion", StringComparison.OrdinalIgnoreCase))
                {
                    if (!await reader.ReadTokenAsync(cancellationToken) || !reader.TryGetInt32(out var parsedSchema))
                        throw new InvalidDataException("Account export owner or schema is invalid.");
                    schemaVersion = parsedSchema;
                }
                else if (string.Equals(propertyName, "exportedUtc", StringComparison.OrdinalIgnoreCase))
                {
                    if (!await reader.ReadTokenAsync(cancellationToken) || !reader.TryGetDateTimeOffset(out exportedUtc))
                        throw new InvalidDataException("Invalid account export response.");
                }
                else if (string.Equals(propertyName, "ownerId", StringComparison.OrdinalIgnoreCase))
                {
                    if (!await reader.ReadTokenAsync(cancellationToken) || reader.TokenType != JsonTokenType.String)
                        throw new InvalidDataException("Account export owner or schema is invalid.");
                    ownerId = reader.GetString();
                }
                else if (string.Equals(propertyName, "decks", StringComparison.OrdinalIgnoreCase))
                {
                    if (schemaVersion != PrivateStorageLimits.CurrentSchemaVersion ||
                        !string.Equals(ownerId, verified.OwnerId, StringComparison.Ordinal))
                        throw new InvalidDataException("Account export owner or schema is invalid.");

                    if (!await reader.ReadTokenAsync(cancellationToken) || reader.TokenType != JsonTokenType.StartArray)
                        throw new InvalidDataException("Account export owner or schema is invalid.");

                    sawDecks = true;
                    while (true)
                    {
                        var element = await reader.ReadArrayElementAsync(cancellationToken);
                        if (element is null)
                            break;

                        var envelope = DeserializeRequired<StoredDeckEnvelope>(element, "Invalid account export response.");
                        var normalized = NormalizeOwnedEnvelope(envelope, verified);
                        deckCount++;
                        await onDeck(normalized, cancellationToken);
                    }
                }
                else
                {
                    await reader.SkipValueAsync(cancellationToken);
                }
            }

            if (reader.TokenType != JsonTokenType.EndObject ||
                !sawDecks ||
                schemaVersion != PrivateStorageLimits.CurrentSchemaVersion ||
                !string.Equals(ownerId, verified.OwnerId, StringComparison.Ordinal))
                throw new InvalidDataException("Account export owner or schema is invalid.");

            await reader.EnsureEndOfStreamAsync(cancellationToken);
            return new AccountExportSummary(schemaVersion.Value, exportedUtc, verified.OwnerId, deckCount);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Invalid account export response.", ex);
        }
    }

    private sealed class StreamingExportReader(Stream stream)
    {
        private byte[] buffer = new byte[ExportReadChunkBytes];
        private int validBytes;
        private bool isFinalBlock;
        private JsonReaderState state;
        private byte[]? lastTokenBytes;

        public JsonTokenType TokenType { get; private set; }

        public string? GetString()
        {
            var r = new Utf8JsonReader(lastTokenBytes, isFinalBlock: true, state: default);
            return r.Read() ? r.GetString() : null;
        }

        public bool TryGetInt32(out int value)
        {
            var r = new Utf8JsonReader(lastTokenBytes, isFinalBlock: true, state: default);
            if (r.Read() && r.TokenType == JsonTokenType.Number && r.TryGetInt32(out value))
                return true;
            value = 0;
            return false;
        }

        public bool TryGetDateTimeOffset(out DateTimeOffset value)
        {
            var r = new Utf8JsonReader(lastTokenBytes, isFinalBlock: true, state: default);
            if (r.Read() && r.TokenType == JsonTokenType.String && r.TryGetDateTimeOffset(out value))
                return true;
            value = default;
            return false;
        }

        public async ValueTask<bool> ReadTokenAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                if (TryReadSingleToken(out var hasToken))
                    return hasToken;

                await FillMoreAsync(cancellationToken);
            }
        }

        public async ValueTask<byte[]?> ReadArrayElementAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                if (TryReadArrayElement(out var element, out var ended))
                    return ended ? null : element;

                await FillMoreAsync(cancellationToken);
            }
        }

        public async ValueTask SkipValueAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                if (TrySkipSingleValue())
                    return;

                await FillMoreAsync(cancellationToken);
            }
        }

        public async ValueTask EnsureEndOfStreamAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                for (var i = 0; i < validBytes; i++)
                {
                    if (buffer[i] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                        throw new InvalidDataException("Invalid account export response.");
                }

                validBytes = 0;
                if (isFinalBlock)
                    return;

                await FillMoreAsync(cancellationToken);
            }
        }

        private bool TryReadSingleToken(out bool hasToken)
        {
            var r = new Utf8JsonReader(buffer.AsSpan(0, validBytes), isFinalBlock, state);
            if (!r.Read())
            {
                hasToken = false;
                return isFinalBlock;
            }

            TokenType = r.TokenType;
            var start = (int)r.TokenStartIndex;
            var consumed = (int)r.BytesConsumed;
            lastTokenBytes = TokenType is JsonTokenType.PropertyName or JsonTokenType.String or JsonTokenType.Number
                ? buffer.AsSpan(start, consumed - start).ToArray()
                : null;
            Consume(consumed, r.CurrentState);
            hasToken = true;
            return true;
        }

        private bool TryReadArrayElement(out byte[]? element, out bool ended)
        {
            var r = new Utf8JsonReader(buffer.AsSpan(0, validBytes), isFinalBlock, state);
            if (!r.Read())
            {
                if (isFinalBlock)
                    throw new InvalidDataException("Invalid account export response.");
                element = null;
                ended = false;
                return false;
            }

            if (r.TokenType == JsonTokenType.EndArray)
            {
                Consume((int)r.BytesConsumed, r.CurrentState);
                element = null;
                ended = true;
                return true;
            }

            if (r.TokenType != JsonTokenType.StartObject)
                throw new InvalidDataException("Invalid account export response.");

            var start = (int)r.TokenStartIndex;
            if (!r.TrySkip())
            {
                if (isFinalBlock)
                    throw new InvalidDataException("Invalid account export response.");
                element = null;
                ended = false;
                return false;
            }

            var consumed = (int)r.BytesConsumed;
            element = buffer.AsSpan(start, consumed - start).ToArray();
            Consume(consumed, r.CurrentState);
            ended = false;
            return true;
        }

        private bool TrySkipSingleValue()
        {
            var r = new Utf8JsonReader(buffer.AsSpan(0, validBytes), isFinalBlock, state);
            if (!r.Read() || !r.TrySkip())
            {
                if (isFinalBlock)
                    throw new InvalidDataException("Invalid account export response.");
                return false;
            }

            Consume((int)r.BytesConsumed, r.CurrentState);
            return true;
        }

        private void Consume(int bytesConsumed, JsonReaderState nextState)
        {
            var remaining = validBytes - bytesConsumed;
            if (remaining > 0)
                Buffer.BlockCopy(buffer, bytesConsumed, buffer, 0, remaining);
            validBytes = remaining;
            state = nextState;
        }

        private async ValueTask FillMoreAsync(CancellationToken cancellationToken)
        {
            if (validBytes == buffer.Length)
            {
                if (buffer.Length >= MaxExportElementBytes)
                    throw new InvalidDataException("An exported deck exceeds the maximum allowed size.");
                Array.Resize(ref buffer, Math.Min(buffer.Length * 2, MaxExportElementBytes));
            }

            var read = await stream.ReadAsync(buffer.AsMemory(validBytes, buffer.Length - validBytes), cancellationToken);
            if (read == 0)
                isFinalBlock = true;
            else
                validBytes += read;
        }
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
            var unreadableConflict = DeckWriteResult.Invalid(
                error ?? "The deck was updated on another device, but server details were unreadable.");
            var conflictDto = TryDeserialize<ConflictResponseDto>(body);
            if (conflictDto?.ServerVersion is null)
                return unreadableConflict;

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
                return unreadableConflict;
            }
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

    private static T DeserializeRequired<T>(byte[] utf8Json, string errorMessage)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(utf8Json, JsonOptions)
                ?? throw new InvalidDataException(errorMessage);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(errorMessage, ex);
        }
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

    private sealed class DeleteAccountResponseDto
    {
        public bool Deleted { get; set; }
        public int DeletedDeckCount { get; set; }
    }
}
