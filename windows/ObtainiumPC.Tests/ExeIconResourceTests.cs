using ObtainiumPC.Services;
using Xunit;

namespace ObtainiumPC.Tests;

/// The icon extracted from an exe must start with its largest frame: the image decoder shows the first frame, and a
/// small first frame is stretched into the 32-48 DIP slot (soft, pixelated app-list icons).
public class ExeIconResourceTests
{
    [Fact]
    public void Extracted_ico_keeps_a_single_frame()
    {
        if (!OperatingSystem.IsWindows()) return;
        var sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var candidates = new[] { Path.Combine(win, "explorer.exe"), Path.Combine(sys, "mmc.exe"), Path.Combine(sys, "cmd.exe"), Path.Combine(sys, "msinfo32.exe"), Path.Combine(sys, "taskmgr.exe") };
        var checkedAny = false;
        foreach (var exe in candidates.Where(File.Exists))
        {
            var ico = ExeIconResource.TryBuildIco(exe);
            if (ico == null) continue;
            int count = BitConverter.ToUInt16(ico, 4);
            var widths = Enumerable.Range(0, count).Select(i => ico[6 + i * 16] == 0 ? 256 : (int)ico[6 + i * 16]).ToList();
            Assert.Single(widths); // one frame is handed to the decoder
            checkedAny = true;
        }
        Assert.True(checkedAny, "no system exe with an icon resource was found to check");
    }

    /// Phase 5 checklist: a string-named RT_GROUP_ICON ("MAINICON" in Delphi/Qt/Electron/Go apps) used to
    /// crash the reader, because the resource name pointer was kept past the callback and read freed memory.
    /// The name is now resolved inside the callback, so every candidate must either yield a valid .ico or
    /// return null - never take the process down.
    [Fact]
    public void Reading_icon_resources_never_crashes_on_any_candidate()
    {
        if (!OperatingSystem.IsWindows()) return;
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new List<string>
        {
            Path.Combine(win, "explorer.exe"),
            Path.Combine(sys, "notepad.exe"),
            Path.Combine(sys, "mmc.exe"),
            Path.Combine(sys, "WindowsPowerShell", "v1.0", "powershell.exe"),
            Path.Combine(programFiles, "dotnet", "dotnet.exe"),
        };
        foreach (var exe in candidates.Where(File.Exists))
        {
            var ico = ExeIconResource.TryBuildIco(exe); // must not throw, whatever the resource naming
            if (ico == null) continue;
            Assert.Equal(0, BitConverter.ToUInt16(ico, 0));            // reserved
            Assert.Equal(1, BitConverter.ToUInt16(ico, 2));            // type: icon
            var count = BitConverter.ToUInt16(ico, 4);
            Assert.InRange(count, (ushort)1, (ushort)64);
            Assert.True(ico.Length > 6 + 16 * count);                  // the frame data follows the directory
        }
    }
}
