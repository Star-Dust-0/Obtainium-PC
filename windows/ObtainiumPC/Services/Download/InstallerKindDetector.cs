using System.Text;

namespace ObtainiumPC.Services.Download;

/// <summary>Installer frameworks whose unattended switches we know.</summary>
public enum InstallerKind { Unknown, Msi, Msix, Inno, Nsis }

/// <summary>What a silent install would run: an executable with arguments, or the package manager for MSIX.</summary>
public sealed record SilentInstallPlan(InstallerKind Kind, string FileName, string Arguments, bool UsePackageManager = false);

/// <summary>
/// Recognises the installer framework from the file name (MSI/MSIX) and from markers in the
/// installer stub (Inno Setup, NSIS). Nothing here runs anything; the plan is only built when
/// the user has opted into silent installs.
/// </summary>
public static class InstallerKindDetector
{
    public const string InnoArguments = "/VERYSILENT /NORESTART /SUPPRESSMSGBOXES";
    public const string NsisArguments = "/S";

    private static readonly string[] PackageExtensions = { ".msix", ".msixbundle", ".appx", ".appxbundle" };

    public static InstallerKind FromFileName(string? fileName)
    {
        var ext = System.IO.Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        if (ext == ".msi") return InstallerKind.Msi;
        if (System.Array.IndexOf(PackageExtensions, ext) >= 0) return InstallerKind.Msix;
        return InstallerKind.Unknown;
    }

    /// <summary>Framework markers sit in the installer stub, so the first chunk of the file is enough.</summary>
    public static InstallerKind Detect(string? fileName, byte[]? header)
    {
        var byName = FromFileName(fileName);
        if (byName != InstallerKind.Unknown) return byName;
        if (header == null || header.Length == 0) return InstallerKind.Unknown;
        if (ContainsMarker(header, "Inno Setup")) return InstallerKind.Inno;
        if (ContainsMarker(header, "Nullsoft") || ContainsMarker(header, "NSIS")) return InstallerKind.Nsis;
        return InstallerKind.Unknown;
    }

    /// <summary>Reads at most <paramref name="headerBytes"/> of the file and detects from that.</summary>
    public static InstallerKind DetectFile(string path, int headerBytes = 512 * 1024)
    {
        try
        {
            var byName = FromFileName(path);
            if (byName != InstallerKind.Unknown) return byName;
            if (!System.IO.File.Exists(path)) return InstallerKind.Unknown;
            using var stream = System.IO.File.OpenRead(path);
            var size = (int)System.Math.Min(System.Math.Max(0, headerBytes), stream.Length);
            if (size == 0) return InstallerKind.Unknown;
            var buffer = new byte[size];
            var read = stream.Read(buffer, 0, size);
            return Detect(path, read == size ? buffer : buffer[..read]);
        }
        catch
        {
            // A file we cannot read is treated as an unknown installer: the interactive path stays in charge.
            return InstallerKind.Unknown;
        }
    }

    private static bool ContainsMarker(byte[] haystack, string marker)
        => IndexOf(haystack, Encoding.ASCII.GetBytes(marker)) >= 0
        || IndexOf(haystack, Encoding.Unicode.GetBytes(marker)) >= 0;

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length) return -1;
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var j = 0;
            while (j < needle.Length && haystack[i + j] == needle[j]) j++;
            if (j == needle.Length) return i;
        }
        return -1;
    }
}

/// <summary>
/// Silent installs are opt-in: a global setting, a per-app override ("on"/"off"), and optional
/// custom arguments. With nothing opted in the app keeps opening installers interactively.
/// </summary>
public static class SilentInstallPolicy
{
    public const string PerAppSettingKey = "silentInstall";     // "on" | "off" | empty: use the global setting
    public const string PerAppArgumentsKey = "silentInstallArgs";

    public static bool IsAllowed(bool globalEnabled, string? perApp)
        => (perApp ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "off" => false,
            "on" => true,
            _ => globalEnabled,
        };

    public static SilentInstallPlan? Plan(bool allowed, InstallerKind kind, string path, string? customArguments)
    {
        if (!allowed) return null;
        switch (kind)
        {
            case InstallerKind.Msix:
                return new SilentInstallPlan(kind, string.Empty, string.Empty, UsePackageManager: true);
            case InstallerKind.Msi:
                return new SilentInstallPlan(kind, "msiexec.exe", $"/i \"{path}\" /qn /norestart");
            case InstallerKind.Inno:
            case InstallerKind.Nsis:
            {
                var arguments = string.IsNullOrWhiteSpace(customArguments)
                    ? (kind == InstallerKind.Inno ? InstallerKindDetector.InnoArguments : InstallerKindDetector.NsisArguments)
                    : customArguments!.Trim();
                return new SilentInstallPlan(kind, path, arguments);
            }
            default:
                return null;
        }
    }
}
