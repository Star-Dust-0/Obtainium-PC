using System.Runtime.InteropServices;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace ObtainiumPC.Services.Detection;

/// <summary>
/// Reads the MSIX/AppX packages installed for the current user. Windows-only; every failure is
/// swallowed (a machine with no package support must not break the registry-based listing).
/// </summary>
internal static class MsixPackageReader
{
    public static IReadOnlyList<InstalledAppInfo> List()
    {
        var results = new List<InstalledAppInfo>();
        if (!OperatingSystem.IsWindows()) return results;
        try
        {
            var manager = new PackageManager();
            foreach (var package in manager.FindPackagesForUser(string.Empty))
            {
                try
                {
                    var isFramework = package.IsFramework;
                    var isResource = package.IsResourcePackage;
                    var displayName = package.DisplayName;
                    if (!MsixPackages.IsUserFacing(isFramework, isResource, displayName)) continue;
                    var id = package.Id;
                    var version = id.Version;
                    results.Add(MsixPackages.ToInstalledApp(new MsixPackage(
                        FamilyName: id.FamilyName ?? "",
                        DisplayName: displayName,
                        Publisher: package.PublisherDisplayName,
                        Version: MsixPackages.FormatVersion(version.Major, version.Minor, version.Build, version.Revision),
                        InstallLocation: SafeInstallLocation(package))));
                }
                catch (Exception e) when (e is COMException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // One unreadable package must not stop the listing.
                }
            }
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or InvalidOperationException or TypeLoadException)
        {
            Services.Logging.AppLogger.Warn("MSIX package enumeration unavailable", e);
        }
        return results;
    }

    private static string? SafeInstallLocation(Package package)
    {
        try { return package.InstalledLocation?.Path; } catch { return null; }
    }
}
