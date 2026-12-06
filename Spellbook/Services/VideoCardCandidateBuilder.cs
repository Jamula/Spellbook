namespace Spellbook.Services;

public sealed record VideoOcrFrame(
    double Time,
    string Text,
    int? StackCountEstimate,
    int SampleIndex = -1,
    double? OcrConfidence = null);

public sealed class VideoCardCandidate
{
    public string Name { get; set; } = "";
    public int Quantity { get; set; } = 1;
    public double LastSeen { get; set; }
    public int LastSampleIndex { get; set; } = -1;
    public bool HasStackEstimate { get; set; }
    public double? OcrConfidence { get; set; }
    public bool IsUncertainName { get; set; }
    public string EstimateLabel => HasStackEstimate
        ? $"Estimated from visible edges: {Quantity} · low confidence, correct before adding"
        : "Stack estimate unavailable · enter quantity manually";
    public string ReviewLabel => IsUncertainName
        ? "Uncertain OCR match · verify and edit card name before adding"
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
        var lastByName = new Dictionary<string, VideoCardCandidate>(StringComparer.OrdinalIgnoreCase);
        foreach (var frame in frames.OrderBy(f => f.Time))
        {
            var name = CardTitleExtractor.FromOcr(frame.Text).Trim();
            if (name.Length is < 2 or > 200) continue;
            var key = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (lastByName.TryGetValue(key, out var prior) &&
                (frame.Time - prior.LastSeen <= 2.25 || frame.SampleIndex >= 0 && prior.LastSampleIndex >= 0 && frame.SampleIndex - prior.LastSampleIndex <= 1))
            {
                prior.LastSeen = frame.Time;
                prior.LastSampleIndex = frame.SampleIndex;
                ApplyEstimate(prior, frame.StackCountEstimate);
                ApplyConfidence(prior, frame.OcrConfidence);
                continue;
            }
            var candidate = new VideoCardCandidate { Name = key, LastSeen = frame.Time, LastSampleIndex = frame.SampleIndex };
            ApplyEstimate(candidate, frame.StackCountEstimate);
            ApplyConfidence(candidate, frame.OcrConfidence);
            results.Add(candidate);
            lastByName[key] = candidate;
        }
        return results;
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
        if (estimate is >= 2 and <= 250)
        {
            candidate.Quantity = estimate.Value;
            candidate.HasStackEstimate = true;
        }
    }

    private static void ApplyConfidence(VideoCardCandidate candidate, double? confidence)
    {
        if (confidence is double value && double.IsFinite(value))
        {
            candidate.OcrConfidence = candidate.OcrConfidence is double existing
                ? Math.Max(existing, value)
                : value;
        }
        candidate.IsUncertainName = (candidate.OcrConfidence is double current && current < UncertainOcrThreshold) ||
            HasUncertainTitleNoise(candidate.Name);
    }

    private static bool HasUncertainTitleNoise(string name)
    {
        var hasLetter = false;
        foreach (var ch in name)
        {
            if (char.IsLetter(ch)) hasLetter = true;
            else if (ch is '|' or '~' or '_' or '^' or '\\') return true;
        }
        return !hasLetter;
    }
}
