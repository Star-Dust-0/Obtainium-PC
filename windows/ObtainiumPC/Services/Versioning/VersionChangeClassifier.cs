namespace ObtainiumPC.Services.Versioning;

/// <summary>How big an update is, from the user's point of view.</summary>
public enum VersionChange { Unknown, Patch, Minor, Major }

/// <summary>
/// Phase 4.9: labels an update as a major, minor or patch change by comparing the numeric
/// parts of the installed and latest versions. Anything that cannot be compared numerically
/// (dates, commit hashes, "nightly") is Unknown, and no claim is made.
/// </summary>
public static class VersionChangeClassifier
{
    public static VersionChange Classify(string? installed, string? latest)
    {
        var before = Parse(installed);
        var after = Parse(latest);
        if (before == null || after == null) return VersionChange.Unknown;
        if (after[0] != before[0]) return VersionChange.Major;
        if (after[1] != before[1]) return VersionChange.Minor;
        if (after[2] != before[2]) return VersionChange.Patch;
        // Same numeric version (a re-release, a build-only change): nothing to classify.
        return after[3] != before[3] ? VersionChange.Patch : VersionChange.Unknown;
    }

    public static string Describe(VersionChange change) => change switch
    {
        VersionChange.Major => "Major update",
        VersionChange.Minor => "Minor update",
        VersionChange.Patch => "Patch update",
        _ => "",
    };

    /// <summary>Up to four numeric parts, taken from the first dotted number group in the string.</summary>
    private static int[]? Parse(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        var text = version!.Trim();
        var start = -1;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsDigit(text[i])) { start = i; break; }
        }
        if (start < 0) return null;
        var end = start;
        while (end < text.Length && (char.IsDigit(text[end]) || text[end] == '.')) end++;
        var parts = text[start..end].Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var values = new int[4];
        for (var i = 0; i < 4; i++)
        {
            if (i >= parts.Length) break;
            if (!int.TryParse(parts[i], out var value)) return null;
            values[i] = value;
        }
        return values;
    }
}
