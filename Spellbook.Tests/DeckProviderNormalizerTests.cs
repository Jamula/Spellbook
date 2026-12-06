using Microsoft.VisualStudio.TestTools.UnitTesting;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class DeckProviderNormalizerTests
{
    [TestMethod]
    [DataRow("casual 60-card", "Casual 60-card")]
    [DataRow("  TWO-HEADED GIANT ", "Two-Headed Giant")]
    [DataRow("standard", "Standard")]
    [DataRow("MODERN", "Modern")]
    [DataRow("commander", "Commander")]
    [DataRow("other", "Other")]
    public void NormalizeCanonicalizesSupportedFormatsWithoutWarning(string inputFormat, string expectedFormat)
    {
        var imported = DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Test Deck", [new ExternalDeckEntry("Plains", 1, "Main")], inputFormat));

        TestChecks.AreEqual(expectedFormat, imported.Deck.Format);
        TestChecks.Empty(imported.Warnings);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void NormalizeDefaultsMissingOrWhitespaceFormatToCasual60Card(string? inputFormat)
    {
        var imported = DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Test Deck", [new ExternalDeckEntry("Plains", 1)], inputFormat));

        TestChecks.AreEqual("Casual 60-card", imported.Deck.Format);
        TestChecks.Empty(imported.Warnings);
    }

    [TestMethod]
    public void NormalizeMapsUnsupportedFormatToOtherWithPreSaveWarning()
    {
        var imported = DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Pioneer Spirits", [new ExternalDeckEntry("Mausoleum Wanderer", 4)], "  Pioneer  "));

        TestChecks.AreEqual("Other", imported.Deck.Format);
        var warning = TestChecks.Single(imported.Warnings);
        TestChecks.Contains("Pioneer", warning);
        TestChecks.Contains("Other", warning);
        TestChecks.Contains("mapped", warning);
    }

    [TestMethod]
    public void NormalizeWarnsExplicitlyForUnrecognizedSectionWithoutNonBoardCategoryNoise()
    {
        var imported = DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload(
                "Companion Deck",
                [
                    new ExternalDeckEntry("Lurrus of the Dream-Den", 1, "Companion"),
                    new ExternalDeckEntry("Jegantha, the Wellspring", 1, "companion")
                ],
                "Modern"));

        TestChecks.All(imported.Deck.Cards, c => TestChecks.AreEqual("Main", c.Section));
        var warning = TestChecks.Single(imported.Warnings);
        TestChecks.Contains("Companion", warning);
        TestChecks.Contains("Main", warning);
        TestChecks.DoesNotContain("Non-board categories", warning);
    }

    [TestMethod]
    public void NormalizeReportsResolvedFallbackZoneWhenUnrecognizedSectionHasBoardOrNonBoardCategories()
    {
        var withBoardCategory = DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload(
                "Companion Sideboard",
                [new ExternalDeckEntry("Lutri, the Spellchaser", 1, "Companion", ["Sideboard"])],
                "Commander"));

        TestChecks.AreEqual("Sideboard", TestChecks.Single(withBoardCategory.Deck.Cards).Section);
        var boardWarning = TestChecks.Single(withBoardCategory.Warnings);
        TestChecks.Contains("Companion", boardWarning);
        TestChecks.Contains("Sideboard", boardWarning);

        var withNonBoardCategory = DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload(
                "Companion Tagged",
                [new ExternalDeckEntry("Lutri, the Spellchaser", 1, "Companion", ["Ramp"])],
                "Commander"));

        TestChecks.AreEqual("Main", TestChecks.Single(withNonBoardCategory.Deck.Cards).Section);
        TestChecks.AreEqual(2, withNonBoardCategory.Warnings.Count);
        TestChecks.Contains(withNonBoardCategory.Warnings, w => w.Contains("Companion") && w.Contains("Main"));
        TestChecks.Contains(withNonBoardCategory.Warnings, w => w.Contains("Non-board categories"));
    }

    [TestMethod]
    public void NormalizeRejectsInvalidUnrecognizedSectionsNamesAndCardNames()
    {
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Deck", [new ExternalDeckEntry("Opt", 1, new string('s', 81))])));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Deck", [new ExternalDeckEntry("Opt", 1, "Companion\nFake")])));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload(null!, [new ExternalDeckEntry("Opt", 1)])));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload(new string('d', 161), [new ExternalDeckEntry("Opt", 1)])));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Deck", [new ExternalDeckEntry(null!, 1)])));
        TestChecks.Throws<InvalidDataException>(() => DeckProviderNormalizer.Normalize(
            new ExternalDeckPayload("Deck", [new ExternalDeckEntry(new string('c', 201), 1)])));
    }

    [TestMethod]
    public void ParseJsonPayloadHandlesBooleanAndNonBooleanPrintingFlagsAndNullFormat()
    {
        var payload = DeckProviderNormalizer.ParseJsonPayload("""
            {
              "name": "Flags Deck",
              "format": null,
              "cards": [
                { "name": "Opt", "quantity": 1, "hasPrintingDetails": false },
                { "name": "Plains", "quantity": 2, "hasPrintingDetails": "yes" }
              ]
            }
            """);

        TestChecks.IsNull(payload.Format);
        TestChecks.AreEqual(2, payload.Cards.Count);
        TestChecks.All(payload.Cards, c => TestChecks.IsFalse(c.HasPrintingDetails));
    }
}
