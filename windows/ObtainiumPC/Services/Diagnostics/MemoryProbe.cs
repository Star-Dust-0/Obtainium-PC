using System.Diagnostics;

namespace ObtainiumPC.Services.Diagnostics;

/// <summary>
/// A test hook for the Phase 5 soak: with OBTAINIUM_DIAG=1 the app watches for a "gc-request" file in
/// its data folder, forces a full GC, and appends the managed heap, handle count and working set to
/// diag.txt. A process cannot force a GC inside another process, so the measurement has to happen here
/// to tell collected garbage apart from memory the app actually keeps.
/// Off unless the variable is set; it never runs in a normal session.
/// </summary>
internal static class MemoryProbe
{
    private static readonly object Gate = new();
    private static Timer? _timer;
    private static string? _dir;

    public static void StartIfRequested()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("OBTAINIUM_DIAG"), "1", StringComparison.Ordinal)) return;
        lock (Gate)
        {
            if (_timer != null) return;
            _dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ObtainiumPC");
            Directory.CreateDirectory(_dir);
            _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            Logging.AppLogger.Info("memory probe active: diag.txt in " + _dir);
        }
    }

    private static void Tick()
    {
        var dir = _dir;
        if (dir == null) return;
        try
        {
            var request = Path.Combine(dir, "gc-request");
            if (!File.Exists(request)) return;
            File.Delete(request);
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            using var process = Process.GetCurrentProcess();
            var managed = GC.GetTotalMemory(forceFullCollection: false) / (1024 * 1024);
            var backStack = (App.MainWindowInstance as MainWindow)?.NavigationBackStackDepth ?? -1;
            var line = "managed=" + managed + "MB handles=" + process.HandleCount
                + " ws=" + (process.WorkingSet64 / (1024 * 1024)) + "MB"
                + " threads=" + process.Threads.Count
                + " backstack=" + backStack
                + " at=" + DateTimeOffset.Now.ToString("HH:mm:ss");
            File.AppendAllText(Path.Combine(dir, "diag.txt"), line + Environment.NewLine);
            Logging.AppLogger.Info("DIAG " + line);
        }
        catch (Exception ex)
        {
            Logging.AppLogger.Warn("memory probe failed", ex);
        }
    }
}
