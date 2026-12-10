using System.Text.RegularExpressions;

namespace Spellbook.Services;

public sealed record OcrTitleCandidate(
    string Name,
    double? Confidence,
    bool? IsLikelyTitleRow = null,
    double? TextHeight = null);

/// <summary>
/// OCR title cleanup for photographed card faces. Never changes the raw OCR text:
/// users can edit and confirm every suggested name.
/// </summary>
public static partial class CardTitleExtractor
{
    public static string FromOcr(string? text)
        => CandidatesFromOcr(text).Select(candidate => candidate.Name).FirstOrDefault() ?? "";

    public static IReadOnlyList<OcrTitleCandidate> CandidatesFromOcr(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(line => ColumnNoiseSplit().Split(ManaSuffix().Replace(line, "").Trim()))
            .Select(segment => Candidate(segment))
            .Where(candidate => candidate is not null)
            .Cast<OcrTitleCandidate>()
            .DistinctBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static OcrTitleCandidate? Candidate(
        string? text,
        double? confidence = null,
        bool? isLikelyTitleRow = null,
        double? textHeight = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var title = text.Trim().Trim('\r');
        title = LeadingOcrNoise().Replace(title, "");
        title = CleanManaSuffix(title);
        title = TrailingOcrNoise().Replace(title, "");
        title = string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (title.Length is < 2 or > 200 || !LooksLikeCardTitle(title)) return null;
        return new(
            title,
            NormalizeConfidence(confidence),
            isLikelyTitleRow,
            textHeight is double height && double.IsFinite(height) && height > 0 ? height : null);
    }

    private static bool LooksLikeCardTitle(string title)
    {
        if (LikelyCreditOrLegalLine().IsMatch(title)) return false;
        var letterCount = title.Count(char.IsLetter);
        if (letterCount < 2 || title.Any(char.IsControl)) return false;
        var words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is < 1 or > 8) return false;
        if (NonTitleCharacter().IsMatch(title)) return false;
        if (LikelyTypeOrRulesLine().IsMatch(title)) return false;
        if (words.Any(word => word.Length is > 0 and <= 3 && word.All(char.IsDigit))) return false;

        var significantWords = words.Where(word => word.Any(char.IsLetter)).ToArray();
        if (significantWords.Length == 1)
        {
            var word = significantWords[0].Trim('\'', '’');
            return word.Length >= 3 &&
                word.Split('-', StringSplitOptions.RemoveEmptyEntries).All(IsTitleComponent);
        }

        var lastWord = new string(significantWords[^1].Where(char.IsLetter).ToArray());
        if (IsConnector(lastWord)) return false;

        var titleWords = significantWords.Count(IsTitleWord);
        return titleWords >= significantWords.Length - 1;
    }

    private static bool IsTitleComponent(string component)
    {
        var letters = component.Where(char.IsLetter).ToArray();
        if (letters.Length == 0) return false;
        return letters.All(char.IsLower) ||
            letters.All(char.IsUpper) ||
            char.IsUpper(letters[0]) && letters.Skip(1).All(char.IsLower);
    }

    private static bool IsTitleWord(string word)
    {
        var letters = word.Where(char.IsLetter).ToArray();
        if (letters.Length == 0) return false;
        if (letters.Length <= 2)
        {
            var shortWord = new string(letters);
            return letters.All(char.IsUpper) ||
                char.IsUpper(letters[0]) && letters.Skip(1).All(char.IsLower) ||
                shortWord.Equals("of", StringComparison.OrdinalIgnoreCase) ||
                shortWord.Equals("in", StringComparison.OrdinalIgnoreCase) ||
                shortWord.Equals("to", StringComparison.OrdinalIgnoreCase) ||
                shortWord.Equals("at", StringComparison.OrdinalIgnoreCase) ||
                shortWord.Equals("by", StringComparison.OrdinalIgnoreCase) ||
                shortWord.Equals("on", StringComparison.OrdinalIgnoreCase) ||
                shortWord.Equals("an", StringComparison.OrdinalIgnoreCase) ||
                shortWord.Equals("a", StringComparison.OrdinalIgnoreCase);
        }
        if (IsConnector(new string(letters))) return true;
        if (letters.All(char.IsUpper)) return true;
        return char.IsUpper(letters[0]) &&
            letters.Skip(1).All(ch => char.IsLower(ch) || !char.IsLetter(ch));
    }

    private static bool IsConnector(string word) =>
        word.Equals("a", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("an", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("and", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("at", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("by", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("for", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("from", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("in", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("of", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("on", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("or", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("the", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("to", StringComparison.OrdinalIgnoreCase) ||
        word.Equals("with", StringComparison.OrdinalIgnoreCase);

    private static string CleanManaSuffix(string title)
    {
        var cleaned = ManaSuffix().Replace(title, "").Trim();
        var genericCost = GenericManaSuffix().Match(cleaned);
        var withoutGenericCost = genericCost.Success ? cleaned[..genericCost.Index].TrimEnd() : "";
        var titleWords = withoutGenericCost.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (genericCost.Success &&
            (titleWords.Length >= 2 ||
                titleWords.Length == 1 && titleWords[0].Length >= 4 && !IsNumericRuleTerm(titleWords[0])))
        {
            cleaned = withoutGenericCost;
        }
        return cleaned;
    }

    private static bool IsNumericRuleTerm(string term) =>
        term.Equals("amass", StringComparison.OrdinalIgnoreCase) ||
        term.Equals("annihilator", StringComparison.OrdinalIgnoreCase) ||
        term.Equals("connive", StringComparison.OrdinalIgnoreCase) ||
        term.Equals("crew", StringComparison.OrdinalIgnoreCase) ||
        term.Equals("dredge", StringComparison.OrdinalIgnoreCase) ||
        term.Equals("equip", StringComparison.OrdinalIgnoreCase) ||
        term.Equals("explore", StringComparison.OrdinalIgnoreCase) ||
        term.Equals("fabricate", StringComparison.OrdinalIgnoreCase) ||
        term.Equals("fateseal", StringComparison.OrdinalIgnoreCase) ||
        term.Equals("mill", StringComparison.OrdinalIgnoreCase) ||
        term.Equals("proliferate", StringComparison.OrdinalIgnoreCase) ||
        term.Equals("scry", StringComparison.OrdinalIgnoreCase) ||
        term.Equals("surveil", StringComparison.OrdinalIgnoreCase) ||
        term.Equals("toxic", StringComparison.OrdinalIgnoreCase) ||
        term.Equals("ward", StringComparison.OrdinalIgnoreCase);

    private static double? NormalizeConfidence(double? confidence)
        => confidence is double value && double.IsFinite(value) ? Math.Clamp(value, 0, 100) : null;

    [GeneratedRegex(
        @"^(?:(?:Illus|Illustration)\.?(?:\s+|:|[—-])|(?:Artist|Art)\s*(?::|by\b|[—-])|[©™®])|(?:^|\s)(?:Wizards of the Coast|All rights reserved|Not for sale)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex LikelyCreditOrLegalLine();

    [GeneratedRegex(@"(?:\s+(?:[|<>~^]|[(){}\[\]])\s*|\s{2,})+")]
    private static partial Regex ColumnNoiseSplit();

    [GeneratedRegex(@"^(?:[\s|<>~^(){}\[\]]+|[ilI1][\s|<>~^(){}\[\]]+)+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingOcrNoise();

    [GeneratedRegex(@"[\s|<>~^(){}\[\]]+$")]
    private static partial Regex TrailingOcrNoise();

    [GeneratedRegex(@"[\\_^~`]")]
    private static partial Regex NonTitleCharacter();

    [GeneratedRegex(
        @"^(?:(?:(?:Legendary|Basic|Snow|Tribal|Kindred|Artifact|Enchant)\s+)*(?:Creature|Artifact|Enchantment|Instant|Sorcery|Land|Planeswalker|Battle)(?:\s+(?:Creature|Artifact|Enchantment|Instant|Sorcery|Land|Planeswalker|Battle))*(?:\s*[—-]\s*.+)?|(?:Flying|First strike|Lifelink|Vigilance|Reach|Haste|Trample|Protection)\b[,:]\s*.+|Whenever\b.+,\s*.+|When (?:you|a|an|the)\b.+|At the beginning of\b.+|You may\b.+|Target (?:artifact|creature|enchantment|land|opponent|permanent|player)\b.+|This creature\b.+|Exile target\b.+|Return target\b.+|Sacrifice (?:a|an|the)\b.+|Put (?:a|an|the|target)\b.+|Draw (?:a|an|one|two)\b.+|Choose one\b.+|Until end of turn\b.+)$",
        RegexOptions.IgnoreCase)]
    private static partial Regex LikelyTypeOrRulesLine();

    [GeneratedRegex(@"(?:\s+(?:\{(?:[0-9]{1,2}|[WUBRGCXS]|[WUBRG]/[WUBRG])\}\s*)+|\s+[0-9]{1,2}\s*[WUBRGC]{1,8}|\s+[WUBRGC]{2,8}|\s+[0-9]{1,2}(?:\s+[WUBRGC]){1,8})\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ManaSuffix();

    [GeneratedRegex(@"\s+[0-9]{1,2}\s*$")]
    private static partial Regex GenericManaSuffix();
}
