using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ObtainiumPC.Services.Settings;

namespace ObtainiumPC.Services.Logging;

public enum AppLogLevel { Debug, Info, Warning, Error }

public sealed record LogEntry(DateTimeOffset Timestamp, AppLogLevel Level, string Message, string? Error)
{
    public override string ToString() =>
        $"[{Timestamp:yyyy-MM-dd HH:mm:ss}] {Level}: {Message}" + (Error != null ? $"\n{Error}" : "");
}

/// <summary>
/// Port of lib/core/logging/app_logger.dart over a JSONL file store with the
/// same 7-day retention. Logging must never break the app: every write is
/// individually guarded.
///
/// Writes go through a bounded channel drained by one background writer, so a
/// log call on the UI thread never blocks on disk I/O and never contends with
/// the readers below. The queue drops its oldest entries when it is full
/// (a failing loop cannot grow memory without bound), and <see cref="Flush"/>
/// waits for the queue to reach the file.
/// </summary>
public static class AppLogger
{
    private static readonly object Gate = new();
    private static string FilePath => Path.Combine(AppSettings.DataDir, "logs.jsonl");
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    /// One queued line with the directory that was current when it was logged: the writer must not
    /// read the (mutable) data directory later, or a line can land in another profile's file. Seq is
    /// a monotonic write counter: with DropOldest a full queue silently discards an older line, so
    /// counting queued items can never settle back to zero.
    private sealed record Queued(LogEntry Entry, string Dir, long Seq);

    private static readonly Channel<Queued> Queue = Channel.CreateBounded<Queued>(
        new BoundedChannelOptions(8192) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    /// Every Write takes the next sequence number; the drain loop publishes the last one it wrote.
    /// Flush waits for the writer to pass the number it saw, which stays correct when the queue
    /// dropped lines on overflow.
    private static long _enqueuedSeq;
    private static long _processedSeq;
    private static readonly Lazy<Task> Writer = new(() => Task.Run(DrainLoopAsync));

    public static void Debug(string message, Exception? error = null) => Write(AppLogLevel.Debug, message, error);
    public static void Info(string message, Exception? error = null) => Write(AppLogLevel.Info, message, error);
    public static void Warn(string message, Exception? error = null) => Write(AppLogLevel.Warning, message, error);
    public static void Error(string message, Exception? error = null) => Write(AppLogLevel.Error, message, error);

    private static void Write(AppLogLevel level, string message, Exception? error)
    {
        try
        {
            var entry = new LogEntry(DateTimeOffset.Now, level, message, error?.ToString());
            var seq = Interlocked.Increment(ref _enqueuedSeq);
            Queue.Writer.TryWrite(new Queued(entry, AppSettings.DataDir, seq));
            _ = Writer.Value; // start the writer on first use
        }
        catch { /* logging never throws */ }
    }

    private static async Task DrainLoopAsync()
    {
        var batch = new List<Queued>(256);
        var reader = Queue.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            batch.Clear();
            while (batch.Count < 256 && reader.TryRead(out var entry)) batch.Add(entry);
            if (batch.Count == 0) continue;
            try { AppendBatch(batch); }
            catch { /* logging never throws */ }
            finally
            {
                // Even a dropped line is covered: the last entry of the batch carries the highest
                // sequence number written so far, so Flush can never wait for a line that is gone.
                Volatile.Write(ref _processedSeq, batch[^1].Seq);
            }
        }
    }

    /// Waits (bounded) until everything queued has reached the file. Called at shutdown and by the
    /// readers, so a line logged a moment ago is never missing.
    public static void Flush(int timeoutMs = 2000)
    {
        try
        {
            _ = Writer.Value;
            var target = Volatile.Read(ref _enqueuedSeq);
            var deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
            while (Volatile.Read(ref _processedSeq) < target && Environment.TickCount64 < deadline) Thread.Sleep(5);
        }
        catch { /* ignore */ }
    }

    /// The log keeps growing for 7 days at most, but a noisy failure loop could fill the disk
    /// first. Past the cap the current file becomes logs.previous.jsonl (replacing the older one).
    internal static long MaxBytes { get; set; } = 10L * 1024 * 1024;

    // Bytes already in the current file, tracked here so the rotation check does not stat the file
    // for every line. Reset when the data directory changes (tests swap it per case).
    private static long _fileBytes = -1;
    private static string _sizedFor = "";

    private static void AppendBatch(List<Queued> batch)
    {
        lock (Gate)
        {
            var sb = new StringBuilder();
            // One open/write/close per batch (and per rotation or directory change), not one per
            // line: committing inside the loop turned a batch of 256 lines into 256 file writes.
            string? currentPath = null;
            foreach (var item in batch)
            {
                var dir = item.Dir;
                if (_fileBytes < 0 || !string.Equals(_sizedFor, dir, StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(dir);
                    _sizedFor = dir;
                    var f = new FileInfo(Path.Combine(dir, "logs.jsonl"));
                    _fileBytes = f.Exists ? f.Length : 0;
                }
                var path = Path.Combine(dir, "logs.jsonl");
                if (currentPath != null && !string.Equals(currentPath, path, StringComparison.Ordinal))
                    Commit(sb, currentPath); // the data directory changed mid-batch
                currentPath = path;
                var line = JsonSerializer.Serialize(item.Entry) + "\n";
                if (_fileBytes > 0 && _fileBytes + line.Length > MaxBytes)
                {
                    Commit(sb, path);
                    Rotate(path);
                    _fileBytes = 0;
                }
                sb.Append(line);
                _fileBytes += line.Length;
            }
            if (currentPath != null) Commit(sb, currentPath);
        }
    }

    private static void Commit(StringBuilder sb, string path)
    {
        if (sb.Length == 0) return;
        // The directory can be gone between batches (a test swaps it, the user clears the profile):
        // re-create it here rather than per line.
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.AppendAllText(path, sb.ToString());
        sb.Clear();
    }

    private static void Rotate(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            File.Move(path, Path.Combine(Path.GetDirectoryName(path)!, "logs.previous.jsonl"), overwrite: true);
        }
        catch { /* rotation is best effort */ }
    }

    public static IReadOnlyList<LogEntry> GetLogs(DateTimeOffset? after = null)
    {
        var results = new List<LogEntry>();
        try
        {
            Flush();
            lock (Gate)
            {
                if (!File.Exists(FilePath)) return results;
                foreach (var line in File.ReadLines(FilePath))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var entry = JsonSerializer.Deserialize<LogEntry>(line);
                        if (entry != null && (after == null || entry.Timestamp >= after)) results.Add(entry);
                    }
                    catch { /* skip malformed lines */ }
                }
            }
        }
        catch { /* unreadable store */ }
        return results;
    }

    public static void ClearLogs()
    {
        try
        {
            Flush();
            lock (Gate)
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
                _fileBytes = 0;
            }
        }
        catch { /* ignore */ }
    }

    /// Called at startup; drops entries older than the retention window.
    public static void PurgeOld()
    {
        try
        {
            Flush();
            var cutoff = DateTimeOffset.Now - Retention;
            List<LogEntry> kept;
            lock (Gate)
            {
                if (!File.Exists(FilePath)) return;
                kept = File.ReadLines(FilePath)
                    .Select(line => { try { return JsonSerializer.Deserialize<LogEntry>(line); } catch { return null; } })
                    .Where(e => e != null && e.Timestamp >= cutoff)
                    .Cast<LogEntry>()
                    .ToList();
                File.WriteAllLines(FilePath, kept.Select(e => JsonSerializer.Serialize(e)));
                _fileBytes = new FileInfo(FilePath).Length;
            }
        }
        catch { /* ignore */ }
    }
}
