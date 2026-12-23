using System.Text;
using System.Text.RegularExpressions;

namespace ObtainiumPC.Sources;

/// <summary>
/// What the machine and the user prefer when a release ships several files.
/// </summary>
/// <param name="Arch">The running machine's architecture: "x64", "x86" or "arm64".</param>
/// <param name="PreferInstaller">Installer (.exe/.msi/.msix) over a portable archive.</param>
/// <param name="PreferMsi">MSI over a plain .exe when both are installers.</param>
/// <param name="LearnedPattern">The version-normalized name the user picked last time (see <see cref="PatternFor"/>).</param>
public sealed record AssetPreferences(
    string Arch,
    bool PreferInstaller = true,
    bool PreferMsi = false,
    string? LearnedPattern = null);

/// <summary>
/// Deterministic scoring for the assets of one release, so the default pick is the file a Windows
/// user actually wants (right architecture, installer over portable, the same variant they chose
/// before) instead of whatever the release happened to list first. Pure string logic: every rule is
/// unit-tested and the highest score wins, ties keeping the release's own order.
/// </summary>
public static class AssetScoringService
{
    private static readonly Regex VersionToken = new(
        // A numeric version, plus a real prerelease suffix ("-beta.1", "-rc2") - never a bare word
        // such as "-win" or "-x64", which belong to the variant and must survive in the pattern.
        @"(?<![A-Za-z0-9])[vV]?\d+(?:[._]\d+)*(?:[-+](?:beta|alpha|rc|pre|preview|dev|build)[.-]?[A-Za-z0-9.]*)?(?![A-Za-z0-9])",
        RegexOptions.Compiled);

    private static readonly string[] InstallerExtensions =
        { ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle", ".appinstaller" };

    private static readonly string[] ArchiveExtensions = { ".zip", ".7z", ".tar.gz", ".tgz", ".tar.xz", ".tar.bz2" };

    /// The running machine's architecture in the naming convention used by releases.
    public static string CurrentArch() => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
    {
        System.Runtime.InteropServices.Architecture.X64 => "x64",
        System.Runtime.InteropServices.Architecture.X86 => "x86",
        System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
        var other => other.ToString().ToLowerInvariant(),
    };

    public static bool IsInstaller(string fileName) =>
        InstallerExtensions.Any(e => fileName.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    public static bool IsArchive(string fileName) =>
        ArchiveExtensions.Any(e => fileName.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// Tokens that name an architecture in a release file name.
    private static IEnumerable<string> ArchTokens(string name)
    {
        var lower = name.ToLowerInvariant();
        bool Has(params string[] tokens) => tokens.Any(t => lower.Contains(t, StringComparison.Ordinal));
        if (Has("arm64", "aarch64")) yield return "arm64";
        if (Has("x86_64", "x64", "amd64", "win64", "64bit", "64-bit")) yield return "x64";
        if (Has("ia32", "i386", "i686", "x86", "win32", "32bit", "32-bit")) yield return "x86";
    }

    private static readonly Regex SymbolNoise = new(
        @"(^|[^a-z])(symbols?|pdbs?|debug|mapping|unins|uninstall|webinstaller|setup-symbols)([^a-z]|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// Score one asset. Higher is better; the reasons are kept for logging and tests.
    public static (int Score, IReadOnlyList<string> Reasons) Score(string fileName, AssetPreferences prefs)
    {
        var reasons = new List<string>();
        var score = 0;
        var lower = fileName.ToLowerInvariant();

        if (IsInstaller(fileName))
        {
            score += prefs.PreferInstaller ? 40 : 10;
            reasons.Add(prefs.PreferInstaller ? "installer (preferred)" : "installer");
            if (lower.EndsWith(".msi", StringComparison.Ordinal)) score += prefs.PreferMsi ? 6 : 0;
            else if (lower.EndsWith(".exe", StringComparison.Ordinal)) score += prefs.PreferMsi ? 0 : 5;
        }
        else if (IsArchive(fileName))
        {
            score += prefs.PreferInstaller ? 10 : 40;
            reasons.Add(prefs.PreferInstaller ? "archive" : "archive (preferred)");
        }

        var arches = ArchTokens(fileName).ToList();
        if (arches.Count == 0)
        {
            reasons.Add("no architecture marker");
        }
        else if (arches.Contains(prefs.Arch))
        {
            score += 30;
            reasons.Add("matches " + prefs.Arch);
        }
        else
        {
            score -= 40;
            reasons.Add("other architecture (" + string.Join("/", arches) + ")");
        }

        // Builds for an older Windows cannot be the right choice on a current machine.
        if (lower.Contains("win7") || lower.Contains("win8")) { score -= 40; reasons.Add("legacy Windows build"); }
        if (SymbolNoise.IsMatch(fileName)) { score -= 100; reasons.Add("symbol/debug/uninstall helper"); }
        if (lower.Contains("setup") || lower.Contains("installer")) { score += 3; reasons.Add("named as the installer"); }

        if (!string.IsNullOrEmpty(prefs.LearnedPattern) && Matches(prefs.LearnedPattern!, fileName))
        {
            score += 100;
            reasons.Add("matches the variant picked before");
        }
        return (score, reasons);
    }

    /// Index of the best asset, or -1 for an empty list. Ties keep the release's own order.
    public static int BestIndex(IReadOnlyList<string> assetNames, AssetPreferences prefs)
    {
        var best = -1;
        var bestScore = int.MinValue;
        for (var i = 0; i < assetNames.Count; i++)
        {
            var (score, _) = Score(assetNames[i], prefs);
            if (score > bestScore) { bestScore = score; best = i; }
        }
        return best;
    }

    /// The version-normalized shape of a file name, so next release's "tool-1.3.0-win-x64.exe"
    /// still matches this release's "tool-1.2.3-win-x64.exe". Architecture markers ("x64", "win7")
    /// are left alone: only real version tokens become "*".
    public static string PatternFor(string fileName)
    {
        var pattern = VersionToken.Replace(fileName, "*");
        // Collapse a run of two or more stars that neighbouring tokens produced ("app-*-*-x64.exe"),
        // leaving a single star's own separators alone ("tool-*-win-x64.exe").
        pattern = Regex.Replace(pattern, @"\*(?:[-_.]*\*)+", "*");
        return pattern;
    }

    /// Glob match of a learned pattern against a file name (case-insensitive, "*" = any run).
    public static bool Matches(string pattern, string fileName)
    {
        if (string.IsNullOrEmpty(pattern)) return false;
        var sb = new StringBuilder("^");
        foreach (var ch in pattern)
        {
            if (ch == '*') sb.Append(".*");
            else sb.Append(Regex.Escape(ch.ToString()));
        }
        sb.Append('$');
        try { return Regex.IsMatch(fileName, sb.ToString(), RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)); }
        catch (RegexMatchTimeoutException) { return false; }
    }
}
