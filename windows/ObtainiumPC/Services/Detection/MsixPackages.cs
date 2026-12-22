namespace ObtainiumPC.Services.Detection;

/// <summary>One packaged (MSIX/AppX) application as the detector sees it.</summary>
public sealed record MsixPackage(
    string FamilyName,
    string DisplayName,
    string? Publisher,
    string? Version,
    string? InstallLocation);

/// <summary>
/// Pure rules for turning MSIX/AppX packages into installed-app records. The WinRT lookup lives in
/// <c>MsixPackageReader</c> (wired by the app); everything decided here is unit-tested.
/// </summary>
public static class MsixPackages
{
    /// Framework packages (the runtime itself) and resource packages are not user apps.
    public static bool IsUserFacing(bool isFramework, bool isResource, string? displayName) =>
        !isFramework && !isResource && !string.IsNullOrWhiteSpace(displayName);

    /// "1.2.3.4" from the four package-version parts.
    public static string FormatVersion(ushort major, ushort minor, ushort build, ushort revision) =>
        major + "." + minor + "." + build + "." + revision;

    /// The record the matcher uses. The key is prefixed so it can never collide with a registry
    /// uninstall key name, and it is what a manual "link to installed program" would record.
    public static InstalledAppInfo ToInstalledApp(MsixPackage package) =>
        new(package.DisplayName, package.Version, package.InstallLocation, package.Publisher,
            "msix:" + package.FamilyName);
}
