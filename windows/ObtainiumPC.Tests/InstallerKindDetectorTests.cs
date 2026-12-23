using System.Text;
using ObtainiumPC.Services.Download;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 4.4: silent installs are opt-in, and only installers whose quiet switches we know
/// get a plan. These pin detection and the gating so the launch code only acts on the answer.
public class InstallerKindDetectorTests
{
    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes("MZ.............." + text + "......");
    private static byte[] Utf16(string text) => Encoding.Unicode.GetBytes("MZ" + text);

    [Theory]
    [InlineData("tool-1.2.3-x64.msi", InstallerKind.Msi)]
    [InlineData("TOOL.MSI", InstallerKind.Msi)]
    [InlineData("tool.msix", InstallerKind.Msix)]
    [InlineData("tool.msixbundle", InstallerKind.Msix)]
    [InlineData("tool.appx", InstallerKind.Msix)]
    [InlineData("tool.exe", InstallerKind.Unknown)]
    [InlineData("tool.zip", InstallerKind.Unknown)]
    public void The_file_name_identifies_packages(string name, InstallerKind expected)
        => Assert.Equal(expected, InstallerKindDetector.Detect(name, null));

    [Fact]
    public void An_inno_setup_stub_is_recognised_from_ascii_and_utf16_markers()
    {
        Assert.Equal(InstallerKind.Inno, InstallerKindDetector.Detect("setup.exe", Ascii("Inno Setup Setup Data")));
        Assert.Equal(InstallerKind.Inno, InstallerKindDetector.Detect("setup.exe", Utf16("Inno Setup")));
    }

    [Fact]
    public void An_nsis_stub_is_recognised()
    {
        Assert.Equal(InstallerKind.Nsis, InstallerKindDetector.Detect("setup.exe", Ascii("Nullsoft Install System")));
        Assert.Equal(InstallerKind.Nsis, InstallerKindDetector.Detect("setup.exe", Ascii("NSIS Error")));
    }

    [Fact]
    public void An_unmarked_exe_stays_unknown_and_keeps_the_interactive_path()
    {
        Assert.Equal(InstallerKind.Unknown, InstallerKindDetector.Detect("setup.exe", Ascii("just a plain program")));
        Assert.Equal(InstallerKind.Unknown, InstallerKindDetector.Detect("setup.exe", Array.Empty<byte>()));
        Assert.Equal(InstallerKind.Unknown, InstallerKindDetector.Detect("setup.exe", null));
    }

    [Fact]
    public void Nothing_is_planned_without_the_opt_in()
    {
        Assert.Null(SilentInstallPolicy.Plan(false, InstallerKind.Inno, @"C:\dl\setup.exe", null));
        Assert.Null(SilentInstallPolicy.Plan(false, InstallerKind.Msi, @"C:\dl\tool.msi", null));
        Assert.Null(SilentInstallPolicy.Plan(false, InstallerKind.Msix, @"C:\dl\tool.msix", null));
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(true, "", true)]
    [InlineData(true, "off", false)]
    [InlineData(false, "on", true)]
    [InlineData(false, "OFF ", false)]
    [InlineData(false, null, false)]
    public void The_per_app_override_beats_the_global_switch(bool global, string? perApp, bool expected)
        => Assert.Equal(expected, SilentInstallPolicy.IsAllowed(global, perApp));

    [Fact]
    public void Each_framework_gets_its_own_quiet_switches()
    {
        var inno = SilentInstallPolicy.Plan(true, InstallerKind.Inno, @"C:\dl\setup.exe", null);
        Assert.NotNull(inno);
        Assert.Equal(@"C:\dl\setup.exe", inno!.FileName);
        Assert.Equal("/VERYSILENT /NORESTART /SUPPRESSMSGBOXES", inno.Arguments);
        Assert.False(inno.UsePackageManager);

        var nsis = SilentInstallPolicy.Plan(true, InstallerKind.Nsis, @"C:\dl\setup.exe", null);
        Assert.Equal("/S", nsis!.Arguments);

        var msi = SilentInstallPolicy.Plan(true, InstallerKind.Msi, @"C:\dl\tool.msi", null);
        Assert.Equal("msiexec.exe", msi!.FileName);
        Assert.Equal(@"/i ""C:\dl\tool.msi"" /qn /norestart", msi.Arguments);

        var msix = SilentInstallPolicy.Plan(true, InstallerKind.Msix, @"C:\dl\tool.msix", null);
        Assert.True(msix!.UsePackageManager);
    }

    [Fact]
    public void Custom_arguments_replace_the_defaults()
    {
        var plan = SilentInstallPolicy.Plan(true, InstallerKind.Inno, @"C:\dl\setup.exe", " /SILENT /LOG ");
        Assert.Equal("/SILENT /LOG", plan!.Arguments);
    }

    [Fact]
    public void An_unknown_framework_is_never_planned_even_when_allowed()
        => Assert.Null(SilentInstallPolicy.Plan(true, InstallerKind.Unknown, @"C:\dl\setup.exe", "/S"));

    [Fact]
    public void DetectFile_reads_the_stub_and_falls_back_to_the_name()
    {
        var dir = Path.Combine(Path.GetTempPath(), "obtainium-detector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var innoPath = Path.Combine(dir, "setup.exe");
            File.WriteAllBytes(innoPath, Ascii("Inno Setup"));
            Assert.Equal(InstallerKind.Inno, InstallerKindDetector.DetectFile(innoPath));

            var msiPath = Path.Combine(dir, "tool.msi");
            File.WriteAllText(msiPath, "not really an msi");
            Assert.Equal(InstallerKind.Msi, InstallerKindDetector.DetectFile(msiPath));

            Assert.Equal(InstallerKind.Unknown, InstallerKindDetector.DetectFile(Path.Combine(dir, "missing.exe")));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
