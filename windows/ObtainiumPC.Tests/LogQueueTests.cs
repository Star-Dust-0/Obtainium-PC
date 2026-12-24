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

    /// The queue drops its oldest lines when it is full (DropOldest). Counting queued lines meant
    /// Flush kept waiting for lines that were already gone, so every later Flush paid the full
    /// timeout; the writer now publishes a sequence number that survives the drops.
    [Fact]
    public void Flush_after_an_overflowing_burst_returns_immediately()
    {
        for (var i = 0; i < 12000; i++) AppLogger.Info("overflow " + i);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        AppLogger.Flush(2000);
        clock.Stop();
        Assert.True(clock.ElapsedMilliseconds < 800, $"the first Flush took {clock.ElapsedMilliseconds} ms");
        clock.Restart();
        AppLogger.Flush(2000);
        Assert.True(clock.ElapsedMilliseconds < 200, $"the second Flush took {clock.ElapsedMilliseconds} ms");
    }

    /// A batch is one write, not one write per line: a burst must not produce a file open per entry.
    [Fact]
    public void A_burst_lands_in_the_file_in_order()
    {
        for (var i = 0; i < 500; i++) AppLogger.Info("ordered " + i);
        AppLogger.Flush();
        var written = AppLogger.GetLogs().Where(e => e.Message.StartsWith("ordered ")).Select(e => e.Message).ToList();
        Assert.Equal(500, written.Count);
        Assert.Equal("ordered 0", written[0]);
        Assert.Equal("ordered 499", written[^1]);
    }
}
