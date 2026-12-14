using System.Text;

namespace NzbWebDAV.Services.Plex;

/// <summary>
/// Checks whether a Plex session title names the file NzbDAVex served. Used
/// only when Plex's media path could not be resolved to an NzbDAVex item: a
/// time-only overlap by itself also matches library scans, imports, and reads
/// that happen while Plex plays local media.
/// </summary>
internal static class PlexTitleMatch
{
    /// <summary>
    /// True when the leading part of <paramref name="plexDetail"/> (the show or
    /// movie title before " · ") appears as whole words in one of the candidate
    /// names, ignoring punctuation, case, and a trailing "(year)".
    /// </summary>
    public static bool Matches(string? plexDetail, params string?[] candidateNames)
    {
        var title = NormalizedTitle(plexDetail);
        if (title is null) return false;

        var needle = $" {title} ";
        return candidateNames
            .Select(Normalize)
            .Where(name => name.Length > 0)
            .Any(name => $" {name} ".Contains(needle, StringComparison.Ordinal));
    }

    private static string? NormalizedTitle(string? plexDetail)
    {
        if (string.IsNullOrWhiteSpace(plexDetail)) return null;
        var title = plexDetail.Split(" · ", 2)[0];
        var year = title.LastIndexOf(" (", StringComparison.Ordinal);
        if (year > 0 && title.EndsWith(')')) title = title[..year];
        var normalized = Normalize(title);
        return normalized.Length == 0 ? null : normalized;
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var c in value)
        {
            // "Clarkson's" must match "Clarksons" in release names.
            if (c is '\'' or '\u2019') continue;
            if (char.IsLetterOrDigit(c))
            {
                if (pendingSpace && builder.Length > 0) builder.Append(' ');
                builder.Append(char.ToLowerInvariant(c));
                pendingSpace = false;
            }
            else
            {
                pendingSpace = true;
            }
        }
        return builder.ToString();
    }
}
