namespace Spellbook.Services;

public sealed record VideoOcrSegment(
    string Text,
    double? Confidence = null,
    bool? IsLikelyTitleRow = null,
    double? TextHeight = null);

public sealed record VideoOcrFrame(
    double Time,
    string Text,
    int? StackCountEstimate,
    int SampleIndex = -1,
    double? OcrConfidence = null,
    IReadOnlyList<VideoOcrSegment>? Segments = null);

public sealed class VideoCardCandidate
{
    public string Name { get; set; } = "";
    public int Quantity { get; set; } = 1;
    public double LastSeen { get; set; }
    public int LastSampleIndex { get; set; } = -1;
    public bool HasStackEstimate { get; set; }
    public double? OcrConfidence { get; set; }
    public bool? IsLikelyTitleRow { get; set; }
    public double? OcrTextHeight { get; set; }
    public int Sightings { get; set; } = 1;
    public bool UsedStructuredOcr { get; set; }
    public bool IsUncertainName { get; set; }
    public bool IsNameVerified { get; set; }
    public string EstimateLabel => HasStackEstimate
        ? $"Estimated from visible edges: {Quantity} · low confidence, correct before adding"
        : "Stack estimate unavailable · enter quantity manually";
    public string ReviewLabel => IsUncertainName
        ? "Uncertain OCR match · verify and edit card name before adding"
        : IsNameVerified
            ? "Spelling corrected with Scryfall · review before adding"
        : "";
}

public static class VideoCardCandidateBuilder
{
    private const double UncertainOcrThreshold = 70.0;

    public static bool IsSupportedVideoFile(string? contentType, string? fileName)
    {
        var type = contentType?.Trim() ?? "";
        if (type.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) return true;
        var name = fileName?.Trim() ?? "";
        return name.EndsWith(".mov", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".m4v", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".webm", StringComparison.OrdinalIgnoreCase);
    }

    public static List<VideoCardCandidate> Build(IEnumerable<VideoOcrFrame> frames)
    {
        var results = new List<VideoCardCandidate>();
        foreach (var frame in frames.OrderBy(f => f.Time))
        {
            var sightings = ExtractSightings(frame).ToList();
            var usedStructuredOcr = frame.Segments is { Count: > 0 };
            var stackEstimate = sightings.Count == 1 ? frame.StackCountEstimate : null;
            var priorCandidates = results.ToArray();
            var consumed = new HashSet<VideoCardCandidate>();
            var matched = new bool[sightings.Count];

            for (var i = 0; i < sightings.Count; i++)
            {
                var prior = FindNearbyExactMatch(priorCandidates, sightings[i], frame, consumed);
                if (prior is not null)
                {
                    MergeSighting(prior, sightings[i], frame, usedStructuredOcr, stackEstimate);
                    consumed.Add(prior);
                    matched[i] = true;
                }
            }

            for (var i = 0; i < sightings.Count; i++)
            {
                if (matched[i]) continue;
                var prior = FindNearbyFuzzyMatch(priorCandidates, sightings[i], frame, consumed);
                if (prior is null) continue;
                MergeSighting(prior, sightings[i], frame, usedStructuredOcr, stackEstimate);
                consumed.Add(prior);
                matched[i] = true;
            }

            for (var i = 0; i < sightings.Count; i++)
            {
                if (matched[i]) continue;
                var sighting = sightings[i];
                var candidate = new VideoCardCandidate
                {
                    Name = sighting.Name,
                    LastSeen = frame.Time,
                    LastSampleIndex = frame.SampleIndex,
                    UsedStructuredOcr = usedStructuredOcr
                };
                ApplyEstimate(candidate, stackEstimate);
                ApplyConfidence(candidate, sighting, frame.OcrConfidence);
                results.Add(candidate);
            }
        }
        return results.Where(ShouldKeepCandidate).ToList();
    }

    private static IEnumerable<OcrTitleCandidate> ExtractSightings(VideoOcrFrame frame)
    {
        var structured = frame.Segments?
            .Select(segment => CardTitleExtractor.Candidate(
                segment.Text,
                segment.Confidence,
                segment.IsLikelyTitleRow,
                segment.TextHeight))
            .Where(candidate => candidate is not null)
            .Cast<OcrTitleCandidate>()
            .ToList();
        var sightings = structured is { Count: > 0 }
            ? structured
            : CardTitleExtractor.CandidatesFromOcr(frame.Text);
        return sightings.Where(candidate => candidate.Name.Length <= 80);
    }

    private static VideoCardCandidate? FindNearbyExactMatch(
        IReadOnlyList<VideoCardCandidate> candidates,
        OcrTitleCandidate sighting,
        VideoOcrFrame frame,
        ISet<VideoCardCandidate> consumed)
    {
        for (var i = candidates.Count - 1; i >= 0; i--)
        {
            var candidate = candidates[i];
            if (!consumed.Contains(candidate) &&
                IsNearby(candidate, frame) &&
                string.Equals(candidate.Name, sighting.Name, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }
        return null;
    }

    private static VideoCardCandidate? FindNearbyFuzzyMatch(
        IReadOnlyList<VideoCardCandidate> candidates,
        OcrTitleCandidate sighting,
        VideoOcrFrame frame,
        ISet<VideoCardCandidate> consumed)
    {
        var sightingUncertain = sighting.Confidence < UncertainOcrThreshold ||
            HasUncertainTitleNoise(sighting.Name);
        for (var i = candidates.Count - 1; i >= 0; i--)
        {
            var candidate = candidates[i];
            var sameFrame = Math.Abs(frame.Time - candidate.LastSeen) < 0.001 ||
                frame.SampleIndex >= 0 && frame.SampleIndex == candidate.LastSampleIndex;
            if (!consumed.Contains(candidate) &&
                !sameFrame && IsNearby(candidate, frame) &&
                (candidate.IsUncertainName || sightingUncertain) &&
                AreNearOcrMatches(candidate.Name, sighting.Name))
            {
                return candidate;
            }
        }
        return null;
    }

    private static void MergeSighting(
        VideoCardCandidate candidate,
        OcrTitleCandidate sighting,
        VideoOcrFrame frame,
        bool usedStructuredOcr,
        int? stackEstimate)
    {
        candidate.Name = BetterName(candidate, sighting);
        candidate.LastSeen = frame.Time;
        candidate.LastSampleIndex = frame.SampleIndex;
        candidate.Sightings++;
        candidate.UsedStructuredOcr |= usedStructuredOcr;
        ApplyEstimate(candidate, stackEstimate);
        ApplyConfidence(candidate, sighting, frame.OcrConfidence);
    }

    private static bool IsNearby(VideoCardCandidate candidate, VideoOcrFrame frame) =>
        frame.Time - candidate.LastSeen <= 2.25 ||
        frame.SampleIndex >= 0 && candidate.LastSampleIndex >= 0 &&
        frame.SampleIndex - candidate.LastSampleIndex <= 1;

    private static string BetterName(VideoCardCandidate existing, OcrTitleCandidate sighting)
    {
        var existingNoise = HasUncertainTitleNoise(existing.Name);
        var sightingNoise = HasUncertainTitleNoise(sighting.Name);
        if (existingNoise != sightingNoise) return sightingNoise ? existing.Name : sighting.Name;
        return sighting.Confidence > existing.OcrConfidence ? sighting.Name : existing.Name;
    }

    private static bool AreNearOcrMatches(string left, string right)
    {
        var leftKey = NormalizeForComparison(left);
        var rightKey = NormalizeForComparison(right);
        if (leftKey.Length < 6 || rightKey.Length < 6 ||
            leftKey.Count(char.IsWhiteSpace) != rightKey.Count(char.IsWhiteSpace))
        {
            return false;
        }
        var distance = EditDistance(leftKey, rightKey, 3);
        return distance <= (Math.Max(leftKey.Length, rightKey.Length) >= 15 ? 3 : 2);
    }

    private static string NormalizeForComparison(string value) =>
        new(value.Where(ch => char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch))
            .Select(char.ToLowerInvariant)
            .ToArray());

    private static int EditDistance(string left, string right, int maximum)
    {
        if (Math.Abs(left.Length - right.Length) > maximum) return maximum + 1;
        var previous = Enumerable.Range(0, right.Length + 1).ToArray();
        for (var i = 1; i <= left.Length; i++)
        {
            var current = new int[right.Length + 1];
            current[0] = i;
            var rowMinimum = current[0];
            for (var j = 1; j <= right.Length; j++)
            {
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + (left[i - 1] == right[j - 1] ? 0 : 1));
                rowMinimum = Math.Min(rowMinimum, current[j]);
            }
            if (rowMinimum > maximum) return maximum + 1;
            previous = current;
        }
        return previous[^1];
    }

    private static bool ShouldKeepCandidate(VideoCardCandidate candidate)
    {
        if (!candidate.UsedStructuredOcr) return true;
        if (candidate.IsNameVerified) return true;
        if (candidate.IsLikelyTitleRow == false) return false;
        var wordCount = candidate.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (candidate.Sightings >= 2) return true;
        if (wordCount == 1)
            return candidate.Name.Length >= 3 && candidate.OcrConfidence >= 90 &&
                (!candidate.IsUncertainName || IsAmbiguousAbilityName(candidate.Name));
        if (IsAmbiguousAbilityName(candidate.Name))
            return candidate.OcrConfidence >= 90;
        return !candidate.IsUncertainName && candidate.OcrConfidence >= 75;
    }

    public static string DescribeScanCompletion(int candidateCount, bool hasUncertainCandidates, bool cancelled, int scannedFrames, int uniformFrames)
    {
        if (cancelled)
        {
            return candidateCount > 0
                ? "Scan cancelled; review the cards found so far."
                : "Scan cancelled before any cards were found. Scrub the video to a clear frame and tap Capture selected video frame.";
        }
        if (candidateCount > 0)
        {
            return hasUncertainCandidates
                ? $"Scan complete. Review {candidateCount} candidate(s). Uncertain OCR matches are flagged for verification."
                : $"Scan complete. Review {candidateCount} candidate(s).";
        }
        if (scannedFrames <= 0)
        {
            return "No video frames could be decoded from this clip. Tap Play once on the preview, try an H.264 MP4 clip, or capture a still photo.";
        }
        if (uniformFrames >= scannedFrames)
        {
            return $"Scanned {scannedFrames} frame(s), but the frames appeared blank or lacked visible card text. On iPhone, tap Play once on the video preview before scanning, or scrub to a sharp frame and tap Capture selected video frame.";
        }
        return $"Scanned {scannedFrames} frame(s), but no readable card titles were found. Scrub to a sharp, well-lit frame and tap Capture selected video frame, or enter the card name manually.";
    }

    public static string DescribeScanFailure(string? errorMessage)
    {
        var text = errorMessage ?? "";
        if (text.Contains("VIDEO_CODEC_UNSUPPORTED", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("HEVC", StringComparison.OrdinalIgnoreCase))
        {
            return "This video format or codec could not be decoded in this browser (for example, an iPhone HEVC/HDR .MOV clip). Try Safari on iOS/macOS, convert the clip to H.264 MP4, or capture a still photo instead.";
        }
        if (text.Contains("VIDEO_NO_VISUAL_TRACK", StringComparison.OrdinalIgnoreCase))
        {
            return "No decodable video image track was found in this clip. It may be audio-only or use an unsupported codec (such as HEVC .MOV); try an H.264 MP4 clip or a still photo.";
        }
        if (text.Contains("VIDEO_TIMEOUT", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("timed out", StringComparison.OrdinalIgnoreCase))
        {
            return "Timed out waiting for video frames to load on this device. Tap Play once on the preview, try a shorter H.264 clip, or capture a single frame manually.";
        }
        if (text.Contains("OCR", StringComparison.OrdinalIgnoreCase))
        {
            return "Local video scanning failed. You can still capture a frame manually. On-device OCR could not load or run.";
        }
        return "Local video scanning failed. You can still capture a frame manually.";
    }

    public static string DescribeCaptureFailure(string? errorMessage)
    {
        var text = errorMessage ?? "";
        if (text.Contains("VIDEO_CODEC_UNSUPPORTED", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("VIDEO_NO_VISUAL_TRACK", StringComparison.OrdinalIgnoreCase))
        {
            return "Could not capture this frame because this browser cannot decode the video track (for example, an iPhone HEVC/HDR .MOV clip). Try Safari on iOS/macOS, convert to H.264 MP4, or choose a still photo.";
        }
        return "Could not capture this frame. Pause the video and wait for the image to load.";
    }

    private static void ApplyEstimate(VideoCardCandidate candidate, int? estimate)
    {
        if (estimate is >= 2 and <= 20)
        {
            candidate.Quantity = estimate.Value;
            candidate.HasStackEstimate = true;
        }
    }

    private static void ApplyConfidence(
        VideoCardCandidate candidate,
        OcrTitleCandidate sighting,
        double? frameConfidence)
    {
        var confidence = sighting.Confidence ?? frameConfidence;
        if (confidence is double value && double.IsFinite(value))
        {
            candidate.OcrConfidence = candidate.OcrConfidence is double existing
                ? Math.Max(existing, value)
                : value;
        }
        if (sighting.IsLikelyTitleRow == true || candidate.IsLikelyTitleRow is null)
            candidate.IsLikelyTitleRow = sighting.IsLikelyTitleRow;
        if (sighting.TextHeight is double height && double.IsFinite(height) && height > 0)
            candidate.OcrTextHeight = candidate.OcrTextHeight is double existing
                ? Math.Max(existing, height)
                : height;
        candidate.IsUncertainName = (candidate.OcrConfidence is double current && current < UncertainOcrThreshold) ||
            HasUncertainTitleNoise(candidate.Name) ||
            IsAmbiguousAbilityName(candidate.Name) ||
            candidate.IsLikelyTitleRow == false;
    }

    private static bool HasUncertainTitleNoise(string name)
    {
        var hasLetter = false;
        var firstLetter = name.FirstOrDefault(char.IsLetter);
        if (firstLetter != default && char.IsLower(firstLetter)) return true;
        foreach (var ch in name)
        {
            if (char.IsLetter(ch)) hasLetter = true;
            else if (ch is '|' or '~' or '_' or '^' or '\\') return true;
        }
        return !hasLetter;
    }

    private static bool IsAmbiguousAbilityName(string name) =>
        name.Trim().ToLowerInvariant() switch
        {
            "affinity" or "amplify" or "cascade" or "changeling" or "convoke" or "cycling" or
            "deathtouch" or "defender" or "delve" or "double strike" or "echo" or "equip" or
            "first strike" or "flash" or "flying" or "forecast" or "haste" or "hexproof" or
            "indestructible" or "landwalk" or "level up" or "lifelink" or "menace" or
            "modular" or "protection" or "reach" or "recover" or "regenerate" or "shadow" or
            "shroud" or "soulshift" or "suspend" or "totem armor" or "trample" or
            "vigilance" or "ward" => true,
            _ => false
        };
}
