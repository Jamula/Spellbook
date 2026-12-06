namespace Spellbook.Services;

public enum DeckProviderKind
{
    Moxfield,
    Archidekt,
    Scryfall
}

public enum ExternalDeckImportErrorKind
{
    InvalidInput,
    ProviderUnavailable,
    RedirectBlocked,
    NotFoundOrPrivate,
    RateLimited,
    Timeout,
    ResponseTooLarge,
    MalformedPayload,
    NetworkError
}

public sealed record DeckProviderDescriptor(
    DeckProviderKind Kind,
    string Id,
    string DisplayName,
    IReadOnlyList<string> AllowedHosts,
    bool IsDirectImportAvailable,
    string AvailabilitySummary,
    string FallbackGuidance);

public sealed record DeckProviderReference(
    DeckProviderKind Provider,
    string DeckId,
    string CanonicalUrl);

public sealed record ExternalDeckEntry(
    string Name,
    int Quantity,
    string? Section = null,
    IReadOnlyList<string>? Categories = null,
    bool HasPrintingDetails = false);

public sealed record ExternalDeckPayload(
    string Name,
    IReadOnlyList<ExternalDeckEntry> Cards,
    string? Format = null);

public sealed record DeckProviderHttpResponse(
    int StatusCode,
    string? Body,
    Uri? RedirectLocation = null,
    TimeSpan? RetryAfter = null,
    bool Truncated = false);

public sealed record ExternalDeckImportResult(
    DeckListImport? Import,
    ExternalDeckImportErrorKind? ErrorKind,
    string? ErrorMessage,
    TimeSpan? RetryAfter = null)
{
    public bool Succeeded => Import is not null;
}

public interface IDeckProviderTransport
{
    Task<DeckProviderHttpResponse> GetAsync(
        Uri endpoint,
        int maxBytes,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}

public interface IDeckProviderAdapter
{
    DeckProviderKind Provider { get; }
    bool IsEnabled { get; }
    IReadOnlyList<string> AllowedApiHosts { get; }
    Uri BuildEndpoint(DeckProviderReference reference);
    ExternalDeckPayload ParseResponse(string responseBody, DeckProviderReference reference);
}
