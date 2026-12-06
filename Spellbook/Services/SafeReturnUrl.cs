namespace Spellbook.Services;

public static class SafeReturnUrl
{
    public const int MaxLength = 2048;

    private static readonly string[] DisallowedAuthPrefixes =
    [
        "/authentication",
        "/auth/callback"
    ];

    public static bool IsSafe(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
            return false;

        var candidate = returnUrl.Trim();
        if (candidate.Length > MaxLength || candidate[0] != '/')
            return false;

        if (candidate.Length > 1 && candidate[1] is '/' or '\\')
            return false;

        foreach (var ch in candidate)
        {
            if (ch < 0x20 || ch == 0x7F || ch == '\\')
                return false;
        }

        if (!Uri.TryCreate(new Uri("https://spellbook.invalid"), candidate, out var resolved) ||
            !string.Equals(resolved.Host, "spellbook.invalid", StringComparison.OrdinalIgnoreCase))
            return false;

        var path = resolved.AbsolutePath;
        foreach (var prefix in DisallowedAuthPrefixes)
        {
            if (path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    public static string Normalize(string? returnUrl, string fallback = "/")
    {
        if (IsSafe(returnUrl))
            return returnUrl!.Trim();

        return IsSafe(fallback) ? fallback.Trim() : "/";
    }
}
