using ObtainiumPC.Services.Logging;
using ObtainiumPC.Services.Settings;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 2.5: logging goes through a bounded channel drained by one background writer. Nothing is
/// lost, Flush waits for the file, and a UI-thread caller never writes to disk itself.
[Collection("settings-dir")]
public class LogQueueTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "obpc-logq-" + Guid.NewGuid().ToString("N"));

    public LogQueueTests()
    {
        Directory.CreateDirectory(_dir);
        AppSettings.DirOverride = _dir;
    }

    public void Dispose()
    {
        AppLogger.Flush();
        AppSettings.DirOverride = null;
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Entries_logged_from_many_threads_all_reach_the_file()
    {
        Parallel.For(0, 200, i => AppLogger.Info("parallel " + i));
        AppLogger.Flush();
        var logs = AppLogger.GetLogs();
        Assert.Equal(200, logs.Count(e => e.Message.StartsWith("parallel ")));
    }

    [Fact]
    public void Flush_makes_a_just_written_entry_readable()
    {
        AppLogger.Info("flush marker");
        AppLogger.Flush();
        Assert.Contains(AppLogger.GetLogs(), e => e.Message == "flush marker");
    }

    [Fact]
    public void An_error_entry_keeps_its_exception_text()
    {
        AppLogger.Error("boom", new InvalidOperationException("inner detail"));
        AppLogger.Flush();
        var entry = AppLogger.GetLogs().Last(e => e.Message == "boom");
        Assert.Equal(AppLogLevel.Error, entry.Level);
        Assert.Contains("inner detail", entry.Error);
    }
}
