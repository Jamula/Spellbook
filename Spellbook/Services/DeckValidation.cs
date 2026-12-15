using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Spellbook.Models;

namespace Spellbook.Services;

public static class DeckValidation
{
    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string FormatCanonicalUtcTimestamp(DateTimeOffset timestamp)
    {
        var utc = timestamp.ToUniversalTime();
        return utc.Ticks % TimeSpan.TicksPerMillisecond == 0
            ? utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)
            : utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture).TrimEnd('0') + "Z";
    }

    public static int GetPersistedPayloadByteCount(Deck deck)
    {
        var persisted = new
        {
            deck.Id,
            deck.Name,
            deck.Format,
            UpdatedUtc = FormatCanonicalUtcTimestamp(deck.UpdatedUtc),
            Cards = deck.Cards.Select(c => new
            {
                c.Name,
                c.Quantity,
                c.Section,
                c.Details
            })
        };
        return Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(persisted, PayloadOptions));
    }

    public static string? ValidateDeck(Deck? deck)
    {
        if (deck is null)
            return "Deck is required.";
        var error = ValidateLocalDeck(deck);
        if (error is not null)
            return error;

        var byteCount = GetPersistedPayloadByteCount(deck);
        if (byteCount > PrivateStorageLimits.MaxDeckPayloadBytes)
            return $"Deck payload exceeds the {PrivateStorageLimits.MaxDeckPayloadBytes} byte limit.";

        return null;
    }

    public static string? ValidateLocalDeck(Deck deck)
    {
        if (string.IsNullOrWhiteSpace(deck.Name) || deck.Name.Length > 160)
            return "Each deck needs a name of at most 160 characters.";
        if (string.IsNullOrWhiteSpace(deck.Format) || deck.Format.Length > 80)
            return "Each deck needs a valid format.";
        if (deck.Cards is null || deck.Cards.Count > PrivateStorageLimits.MaxCardsPerDeck)
            return "A deck cannot contain more than 1,000 distinct card entries.";

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in deck.Cards)
        {
            if (card is null || string.IsNullOrWhiteSpace(card.Name) || card.Name.Length > 200)
                return "Every card entry must have a valid name.";
            if (card.Quantity is < 1 or > 250)
                return "Card quantity must be between 1 and 250.";
            if (string.IsNullOrWhiteSpace(card.Section) || card.Section.Length > 80)
                return "Every card entry needs a valid section.";

            if (card.Details is { } details)
            {
                var colors = details.Colors?.Trim().ToUpperInvariant();
                if (details.ManaValue is double mana && (!double.IsFinite(mana) || mana < 0 || mana > 1000) ||
                    details.TypeLine?.Length > 500 || details.Colors?.Length > 5 || details.ManaCost?.Length > 100 ||
                    (details.ImageUrl is not null && !IsScryfallImageUrl(details.ImageUrl)) ||
                    (!string.IsNullOrEmpty(colors) && (colors.Any(c => !"WUBRGC".Contains(c)) || (colors.Contains('C') && colors.Length != 1))))
                    return "Card details contain an invalid mana value, type line, color code, mana cost, or image URL.";
            }

            if (!seen.Add(card.Section.Trim() + "\u001f" + card.Name.Trim()))
                return "Duplicate card entries were found in a deck.";
        }

        return null;
    }

    public static string? ValidateIdempotencyKey(string? key)
    {
        if (key is null)
            return null;
        if (string.IsNullOrWhiteSpace(key))
            return "Idempotency key cannot be blank.";
        if (key.Length > PrivateStorageLimits.MaxIdempotencyKeyLength)
            return $"Idempotency key cannot exceed {PrivateStorageLimits.MaxIdempotencyKeyLength} characters.";

        foreach (var ch in key)
        {
            if (ch < 0x21 || ch > 0x7E)
                return "Idempotency key must contain only visible ASCII characters.";
        }

        return null;
    }

    public static StoredDeckEnvelope NormalizeEnvelope(StoredDeckEnvelope? envelope)
    {
        if (envelope is null)
            throw new InvalidDataException("Stored deck envelope is required.");
        if (envelope.SchemaVersion < 1 || envelope.SchemaVersion > PrivateStorageLimits.CurrentSchemaVersion)
            throw new InvalidDataException($"Unsupported deck storage schema version {envelope.SchemaVersion}.");
        if (envelope.DeckId == Guid.Empty)
            throw new InvalidDataException("Stored deck ID must not be empty.");
        if (envelope.Revision < 1)
            throw new InvalidDataException("Stored deck revision must be at least 1.");

        var owner = VerifiedOwnerContext.Create(envelope.OwnerId);
        var validationError = ValidateDeck(envelope.Deck);
        if (validationError is not null)
            throw new InvalidDataException(validationError);

        var clonedDeck = CloneDeck(envelope.Deck);
        clonedDeck.Id = envelope.DeckId;

        return new StoredDeckEnvelope
        {
            SchemaVersion = PrivateStorageLimits.CurrentSchemaVersion,
            DeckId = envelope.DeckId,
            OwnerId = owner.OwnerId,
            Revision = envelope.Revision,
            CreatedUtc = envelope.CreatedUtc,
            UpdatedUtc = envelope.UpdatedUtc,
            Deck = clonedDeck,
            ClientRequestId = envelope.ClientRequestId
        };
    }

    public static Deck CloneDeck(Deck deck)
    {
        return new Deck
        {
            Id = deck.Id,
            Name = deck.Name,
            Format = deck.Format,
            UpdatedUtc = deck.UpdatedUtc,
            Cards = deck.Cards.Select(c => new DeckCard
            {
                Name = c.Name,
                Quantity = c.Quantity,
                Section = c.Section,
                Details = c.Details is null ? null : new CardDetails
                {
                    ManaValue = c.Details.ManaValue,
                    TypeLine = c.Details.TypeLine,
                    ManaCost = c.Details.ManaCost,
                    ImageUrl = c.Details.ImageUrl,
                    Colors = c.Details.Colors,
                    RolesReviewed = c.Details.RolesReviewed,
                    Draw = c.Details.Draw,
                    Ramp = c.Details.Ramp,
                    Removal = c.Details.Removal
                }
            }).ToList()
        };
    }

    public static StoredDeckEnvelope CloneEnvelope(StoredDeckEnvelope envelope)
    {
        return new StoredDeckEnvelope
        {
            SchemaVersion = envelope.SchemaVersion,
            DeckId = envelope.DeckId,
            OwnerId = envelope.OwnerId,
            Revision = envelope.Revision,
            CreatedUtc = envelope.CreatedUtc,
            UpdatedUtc = envelope.UpdatedUtc,
            Deck = CloneDeck(envelope.Deck),
            ClientRequestId = envelope.ClientRequestId
        };
    }

    public static bool AreDecksContentEqual(Deck left, Deck right)
    {
        if (!string.Equals(left.Name.Trim(), right.Name.Trim(), StringComparison.Ordinal) ||
            !string.Equals(left.Format.Trim(), right.Format.Trim(), StringComparison.Ordinal) ||
            left.Cards.Count != right.Cards.Count)
            return false;

        var leftSorted = SortCards(left.Cards);
        var rightSorted = SortCards(right.Cards);

        for (var i = 0; i < leftSorted.Count; i++)
        {
            var a = leftSorted[i];
            var b = rightSorted[i];
            if (!string.Equals(a.Section.Trim(), b.Section.Trim(), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(a.Name.Trim(), b.Name.Trim(), StringComparison.OrdinalIgnoreCase) ||
                a.Quantity != b.Quantity ||
                !AreCardDetailsEqual(a.Details, b.Details))
                return false;
        }

        return true;
    }

    private static List<DeckCard> SortCards(List<DeckCard> cards) =>
        cards
            .OrderBy(c => c.Section.Trim(), StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool AreCardDetailsEqual(CardDetails? a, CardDetails? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return a.ManaValue == b.ManaValue &&
               string.Equals(a.TypeLine, b.TypeLine, StringComparison.Ordinal) &&
               string.Equals(a.ManaCost, b.ManaCost, StringComparison.Ordinal) &&
               string.Equals(a.ImageUrl, b.ImageUrl, StringComparison.Ordinal) &&
               string.Equals(a.Colors, b.Colors, StringComparison.OrdinalIgnoreCase) &&
               a.RolesReviewed == b.RolesReviewed &&
               a.Draw == b.Draw &&
               a.Ramp == b.Ramp &&
               a.Removal == b.Removal;
    }

    private static bool IsScryfallImageUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Equals("cards.scryfall.io", StringComparison.OrdinalIgnoreCase);
}
