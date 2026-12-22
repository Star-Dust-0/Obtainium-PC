using System.Diagnostics;

namespace ObtainiumPC.Services.Download;

public sealed record LockingProcess(int ProcessId, string ProcessName, string Path);

/// <summary>
/// Phase 4.5: before a portable app's folder is overwritten or removed, find the running
/// processes whose executable lives inside it. Moving files under a running program makes the
/// update roll back halfway, so the user is asked to close them first.
/// </summary>
public static class PortableLockCheck
{
    /// <summary>Which of the given running executables live inside <paramref name="folder"/>.</summary>
    public static IReadOnlyList<LockingProcess> BlockingProcesses(
        string folder,
        IEnumerable<(int ProcessId, string ProcessName, string? Path)> processes)
    {
        var result = new List<LockingProcess>();
        if (string.IsNullOrWhiteSpace(folder)) return result;
        string root;
        try { root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar; }
        catch { return result; }
        foreach (var process in processes)
        {
            if (string.IsNullOrWhiteSpace(process.Path)) continue;
            string full;
            try { full = Path.GetFullPath(process.Path!); } catch { continue; }
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                result.Add(new LockingProcess(process.ProcessId, process.ProcessName, full));
        }
        return result;
    }

    /// <summary>A snapshot of the machine's processes; empty where process paths are not readable.</summary>
    public static IReadOnlyList<(int ProcessId, string ProcessName, string? Path)> Snapshot()
    {
        var list = new List<(int, string, string?)>();
        if (!OperatingSystem.IsWindows()) return list;
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch { return list; }
        foreach (var process in processes)
        {
            try
            {
                string? path = null;
                try { path = process.MainModule?.FileName; }
                catch { /* another user's process, or it exited: no path */ }
                list.Add((process.Id, process.ProcessName, path));
            }
            finally { process.Dispose(); }
        }
        return list;
    }

    public static IReadOnlyList<LockingProcess> BlockingProcesses(string folder)
        => BlockingProcesses(folder, Snapshot());
}
