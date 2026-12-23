using ObtainiumPC.Services.Detection;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 4.3: packaged apps (MSIX/AppX) join the registry listing, so a package release's version
/// is detected instead of showing "not installed".
public class MsixDetectionTests
{
    [Fact]
    public void Framework_and_resource_packages_are_not_user_apps()
    {
        Assert.False(MsixPackages.IsUserFacing(isFramework: true, isResource: false, "Windows App Runtime"));
        Assert.False(MsixPackages.IsUserFacing(isFramework: false, isResource: true, "Resources"));
        Assert.False(MsixPackages.IsUserFacing(isFramework: false, isResource: false, "  "));
        Assert.True(MsixPackages.IsUserFacing(isFramework: false, isResource: false, "Acme Tool"));
    }

    [Fact]
    public void A_package_becomes_a_matchable_record_with_its_own_key_space()
    {
        var info = MsixPackages.ToInstalledApp(new MsixPackage(
            "Acme.Tool_8wekyb3d8bbwe", "Acme Tool", "Acme Ltd", "2.1.0.0", @"C:\Program Files\WindowsApps\Acme.Tool"));
        Assert.Equal("Acme Tool", info.DisplayName);
        Assert.Equal("2.1.0.0", info.DisplayVersion);
        Assert.Equal("Acme Ltd", info.Publisher);
        Assert.Equal("msix:Acme.Tool_8wekyb3d8bbwe", info.KeyName);
        Assert.StartsWith(@"C:\Program Files\WindowsApps", info.InstallLocation);
    }

    [Fact]
    public void The_version_is_the_four_part_package_version()
        => Assert.Equal("10.2.3.4", MsixPackages.FormatVersion(10, 2, 3, 4));

    [Fact]
    public void The_package_listing_is_added_to_the_registry_listing()
    {
        // The service opens the registry keys in its static constructor: Windows only (covered by CI).
        if (!OperatingSystem.IsWindows()) return;
        var previousReader = InstalledAppsService.ReaderOverride;
        var previousMsix = InstalledAppsService.MsixReaderOverride;
        try
        {
            InstalledAppsService.ReaderOverride = () => new[]
            {
                new InstalledAppInfo("Classic Tool", "1.0", @"C:\Program Files\Classic", "Classic Ltd", "ClassicTool"),
            };
            InstalledAppsService.MsixReaderOverride = () => new[]
            {
                MsixPackages.ToInstalledApp(new MsixPackage("Acme.Tool_8wekyb3d8bbwe", "Acme Tool", "Acme Ltd", "2.1.0.0", null)),
            };
            InstalledAppsService.InvalidateCache();
            var all = InstalledAppsService.ListInstalledApps();
            Assert.Contains(all, a => a.DisplayName == "Classic Tool");
            Assert.Contains(all, a => a.DisplayName == "Acme Tool");
        }
        finally
        {
            InstalledAppsService.ReaderOverride = previousReader;
            InstalledAppsService.MsixReaderOverride = previousMsix;
            InstalledAppsService.InvalidateCache();
        }
    }
}
