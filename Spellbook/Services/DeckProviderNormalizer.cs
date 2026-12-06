using System.Text.Json;
using Spellbook.Models;

namespace Spellbook.Services;

public static class DeckProviderNormalizer
{
    private static readonly Dictionary<string, string> Zones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["main"] = "Main",
        ["mainboard"] = "Main",
        ["main deck"] = "Main",
        ["deck"] = "Main",
        ["sideboard"] = "Sideboard",
        ["side board"] = "Sideboard",
        ["commander"] = "Commander",
        ["commanders"] = "Commander",
        ["command zone"] = "Commander",
        ["maybeboard"] = "Maybeboard",
        ["maybe"] = "Maybeboard",
        ["considering"] = "Maybeboard"
    };

    private static readonly Dictionary<string, string> Formats = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Casual 60-card"] = "Casual 60-card",
        ["Two-Headed Giant"] = "Two-Headed Giant",
        ["Standard"] = "Standard",
        ["Modern"] = "Modern",
        ["Commander"] = "Commander",
        ["Other"] = "Other"
    };

    public static DeckListImport Normalize(ExternalDeckPayload payload, string? deckNameOverride = null)
    {
        var chosenName = string.IsNullOrWhiteSpace(deckNameOverride) ? payload.Name : deckNameOverride;
        var trimmedName = chosenName?.Trim() ?? string.Empty;
        if (trimmedName.Length is < 1 or > 160 || trimmedName.Any(char.IsControl))
        {
            throw new InvalidDataException("Imported deck name must be 1–160 characters without control characters.");
        }

        var warnings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var providedFormat = string.IsNullOrWhiteSpace(payload.Format) ? null : payload.Format.Trim();
        if (providedFormat is { Length: > 80 } || providedFormat?.Any(char.IsControl) is true)
        {
            throw new InvalidDataException("Imported deck format must be 1–80 characters without control characters.");
        }

        string format;
        if (providedFormat is null)
        {
            format = "Casual 60-card";
        }
        else if (Formats.TryGetValue(providedFormat, out var canonicalFormat))
        {
            format = canonicalFormat;
        }
        else
        {
            format = "Other";
            warnings.Add($"Provider format '{providedFormat}' is not supported by Spellbook and was mapped to Other; review the format before saving.");
        }

        var deck = new Deck { Name = trimmedName, Format = format };

        foreach (var entry in payload.Cards)
        {
            var cardName = entry.Name?.Trim() ?? string.Empty;
            if (cardName.Length is < 1 or > 200 || cardName.Any(char.IsControl))
            {
                throw new InvalidDataException("Imported card names must be 1–200 characters without control characters.");
            }

            if (entry.Quantity is < 1 or > 250)
            {
                throw new InvalidDataException($"Card '{cardName}' has an invalid quantity; expected 1–250.");
            }

            var section = ResolveSection(entry, warnings);
            if (entry.HasPrintingDetails)
            {
                warnings.Add("Set/collector and foil details are omitted; Spellbook stores card names, quantities, and zones.");
            }

            var existing = deck.Cards.FirstOrDefault(
                c => c.Name.Equals(cardName, StringComparison.OrdinalIgnoreCase) && c.Section == section);
            if (existing is not null)
            {
                if (existing.Quantity + entry.Quantity > 250)
                {
                    throw new InvalidDataException($"Combined quantity for '{cardName}' in {section} exceeds 250.");
                }

                existing.Quantity += entry.Quantity;
                warnings.Add("Duplicate card entries in the same zone were combined; review card quantities before saving.");
            }
            else
            {
                deck.Cards.Add(new DeckCard { Name = cardName, Quantity = entry.Quantity, Section = section });
                if (deck.Cards.Count > 1000)
                {
                    throw new InvalidDataException("A deck can contain at most 1,000 distinct card entries.");
                }
            }
        }

        if (deck.Cards.Count == 0)
        {
            throw new InvalidDataException("The provider response contained no cards.");
        }

        return new DeckListImport(deck, warnings.ToList());
    }

    public static ExternalDeckPayload ParseJsonPayload(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException("Provider response was empty.");
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Provider response must be a JSON object.");
        }

        if (!TryGetRequiredString(root, "name", out var deckName))
        {
            throw new InvalidDataException("Provider response is missing a deck name.");
        }

        string? format = null;
        if (root.TryGetProperty("format", out var formatElement) && formatElement.ValueKind != JsonValueKind.Null)
        {
            if (formatElement.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException("Provider response contains an invalid format value.");
            }

            format = formatElement.GetString();
        }

        if (!root.TryGetProperty("cards", out var cardsElement) || cardsElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Provider response is missing a cards list.");
        }

        var entries = new List<ExternalDeckEntry>();
        foreach (var item in cardsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("Provider card entries must be JSON objects.");
            }

            if (!TryGetRequiredString(item, "name", out var cardName))
            {
                throw new InvalidDataException("A provider card entry is missing its name.");
            }

            if (!item.TryGetProperty("quantity", out var quantityElement)
                || quantityElement.ValueKind != JsonValueKind.Number
                || !quantityElement.TryGetInt32(out var quantity))
            {
                throw new InvalidDataException($"Card '{cardName}' is missing a valid integer quantity.");
            }

            string? section = null;
            if (item.TryGetProperty("section", out var sectionElement) && sectionElement.ValueKind != JsonValueKind.Null)
            {
                if (sectionElement.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidDataException($"Card '{cardName}' has an invalid section value.");
                }

                section = sectionElement.GetString();
            }

            List<string>? categories = null;
            if (item.TryGetProperty("categories", out var categoriesElement) && categoriesElement.ValueKind != JsonValueKind.Null)
            {
                if (categoriesElement.ValueKind != JsonValueKind.Array)
                {
                    throw new InvalidDataException($"Card '{cardName}' has an invalid categories list.");
                }

                categories = [];
                foreach (var category in categoriesElement.EnumerateArray())
                {
                    if (category.ValueKind != JsonValueKind.String)
                    {
                        throw new InvalidDataException($"Card '{cardName}' contains a non-text category.");
                    }

                    categories.Add(category.GetString() ?? string.Empty);
                }
            }

            var hasPrintingDetails = false;
            if (item.TryGetProperty("hasPrintingDetails", out var printingElement)
                && printingElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                hasPrintingDetails = printingElement.GetBoolean();
            }

            entries.Add(new ExternalDeckEntry(cardName, quantity, section, categories, hasPrintingDetails));
        }

        return new ExternalDeckPayload(deckName, entries, format);
    }

    private static string ResolveSection(ExternalDeckEntry entry, HashSet<string> warnings)
    {
        var recognized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sawUnsupported = false;
        string? unsupportedSection = null;

        void Inspect(string? label, bool isSection)
        {
            if (string.IsNullOrWhiteSpace(label))
            {
                return;
            }

            var trimmed = label.Trim();
            if (Zones.TryGetValue(trimmed, out var zone))
            {
                recognized.Add(zone);
            }
            else if (isSection)
            {
                if (trimmed.Length > 80 || trimmed.Any(char.IsControl))
                {
                    throw new InvalidDataException($"Card '{entry.Name.Trim()}' has an invalid section value.");
                }

                unsupportedSection = trimmed;
            }
            else
            {
                sawUnsupported = true;
            }
        }

        Inspect(entry.Section, true);
        if (entry.Categories is not null)
        {
            foreach (var category in entry.Categories)
            {
                Inspect(category, false);
            }
        }

        if (recognized.Count > 1)
        {
            throw new InvalidDataException($"Card '{entry.Name.Trim()}' has conflicting board categories.");
        }

        var resolvedSection = recognized.FirstOrDefault() ?? "Main";
        if (unsupportedSection is not null)
        {
            warnings.Add($"Unrecognized section '{unsupportedSection}' was imported as {resolvedSection}; review the affected cards before saving.");
        }

        if (sawUnsupported)
        {
            warnings.Add("Non-board categories and tags are omitted; review the imported cards and zones.");
        }

        return resolvedSection;
    }

    private static bool TryGetRequiredString(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(value);
    }
}
