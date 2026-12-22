using ObtainiumPC.Services.Download;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 4.5: the decisions behind portable integration (which exe, which shims, which processes
/// block an update) are pure; the Windows-only writers sit behind seams and are not exercised here.
public class PortableIntegrationTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "obtainium-portable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Theory]
    [InlineData("Tool/Pro", "Tool_Pro")] // "/" is invalid on every platform, so this case means the same on Linux
    [InlineData("  spaced  ", "spaced")]
    [InlineData("dots...", "dots")]
    [InlineData("", "app")]
    [InlineData("   ", "app")]
    public void A_display_name_becomes_a_file_name_windows_accepts(string display, string expected)
        => Assert.Equal(expected, PortableIntegrationService.SafeName(display));

    [Fact]
    public void The_shortcut_is_a_lnk_in_the_obtainium_start_menu_folder()
    {
        var path = PortableIntegrationService.ShortcutPath("My Tool");
        Assert.EndsWith("My Tool.lnk", path);
        Assert.Contains(Path.Combine("Programs", "Obtainium-PC"), path);
    }

    [Fact]
    public void The_primary_executable_is_the_only_one_or_the_app_named_one()
    {
        var dir = TempDir();
        try
        {
            var single = Path.Combine(dir, "tool.exe");
            File.WriteAllText(single, "");
            Assert.Equal(single, PortableIntegrationService.PrimaryExecutable(dir, "Whatever"));

            File.WriteAllText(Path.Combine(dir, "helper.exe"), "");
            Assert.Equal(single, PortableIntegrationService.PrimaryExecutable(dir, "Tool"));

            // No name match and both at the same depth: the tie is broken by name, so the choice is stable.
            Assert.Equal(Path.Combine(dir, "helper.exe"), PortableIntegrationService.PrimaryExecutable(dir, "Unrelated"));

            // A launcher at the top of the folder beats a program buried in a subfolder.
            var nested = Directory.CreateDirectory(Path.Combine(dir, "bin")).FullName;
            File.WriteAllText(Path.Combine(nested, "aaa.exe"), "");
            Assert.Equal(Path.Combine(dir, "helper.exe"), PortableIntegrationService.PrimaryExecutable(dir, "Unrelated"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Cli_tools_are_every_executable_but_the_primary_one()
    {
        var dir = TempDir();
        try
        {
            var primary = Path.Combine(dir, "tool.exe");
            File.WriteAllText(primary, "");
            File.WriteAllText(Path.Combine(dir, "toolctl.exe"), "");
            var tools = PortableIntegrationService.CliExecutables(dir, primary);
            Assert.Single(tools);
            Assert.EndsWith("toolctl.exe", tools[0]);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Processes_running_from_the_folder_block_it_and_siblings_do_not()
    {
        var folder = Path.Combine(Path.GetTempPath(), "Obtainium", "tool");
        var processes = new List<(int, string, string?)>
        {
            (10, "tool", Path.Combine(folder, "tool.exe")),
            (11, "helper", Path.Combine(folder, "bin", "helper.exe")),
            (12, "other", Path.Combine(Path.GetTempPath(), "Obtainium", "tool-extra", "tool.exe")),
            (13, "system", null),
            (14, "shell", Path.Combine(Path.GetTempPath(), "elsewhere", "tool.exe")),
        };
        var blocking = PortableLockCheck.BlockingProcesses(folder, processes);
        Assert.Equal(new[] { 10, 11 }, blocking.Select(p => p.ProcessId).OrderBy(id => id));
    }

    [Fact]
    public void Nothing_blocks_when_the_folder_is_unknown_or_empty()
    {
        Assert.Empty(PortableLockCheck.BlockingProcesses("", new List<(int, string, string?)> { (1, "a", @"C:\a\a.exe") }));
        Assert.Empty(PortableLockCheck.BlockingProcesses(Path.GetTempPath(), new List<(int, string, string?)>()));
    }

    [Fact]
    public void Windows_only_writers_are_no_ops_elsewhere()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = TempDir();
        try
        {
            Assert.False(PortableIntegrationService.CreateStartMenuShortcut("Tool", Path.Combine(dir, "tool.exe")));
            Assert.Empty(PortableIntegrationService.CreateShims(Path.Combine(dir, "shims"), dir, new[] { Path.Combine(dir, "toolctl.exe") }));
            Assert.False(PortableIntegrationService.AddToUserPath(Path.Combine(dir, "shims")));
            Assert.Empty(PortableLockCheck.Snapshot());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Removing_integration_never_throws_for_an_unknown_app()
    {
        var dir = TempDir();
        try { PortableIntegrationService.RemoveIntegration("Nothing Here", dir); }
        finally { Directory.Delete(dir, true); }
    }
}
