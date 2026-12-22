using System.Text.Json;
using System.Text.Json.Serialization;
using ObtainiumPC.Services.Settings;
using ObtainiumPC.Sources.GitHub;

namespace ObtainiumPC.Services.Store;

/// <summary>
/// Persists the GitHub source's bounded ETag cache, so a restart does not re-download release lists
/// it already holds (the anonymous GitHub API allows 60 requests an hour). The file is written
/// atomically and lazily: a burst of checks coalesces into one write.
/// </summary>
public static class EtagStore
{
    /// Bodies larger than this are not persisted: the file is a cache, not a database.
    public const int MaxBodyBytes = 1024 * 1024;

    private sealed record Row(
        [property: JsonPropertyName("k")] string Key,
        [property: JsonPropertyName("e")] string ETag,
        [property: JsonPropertyName("b")] string Body);

    private sealed record FileShape([property: JsonPropertyName("entries")] List<Row> Entries);

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = false };
    private static readonly object Gate = new();
    // The path the cache was last loaded from: a different data directory (a test profile) loads again.
    private static string? _loadedFrom;
    // Off until the app turns it on: unit tests of the pure logic must never read or write the user's
    // real profile, and an agent-hosted test run must not inherit a previous run's cache.
    private static volatile bool _persistEnabled;
    private static System.Threading.Timer? _flush;

    public static string FilePath => Path.Combine(AppSettings.DataDir, "etags.json");

    /// Loads once per process. A missing or corrupt file leaves the cache empty (it is a cache).
    /// Turns persistence on (the app calls this once, after settings load).
    public static void EnablePersistence() => _persistEnabled = true;

    /// <param name="force">Read the file even when persistence is off (tests of the store itself).</param>
    public static void EnsureLoaded(EtagCache cache, bool force = false)
    {
        if (!_persistEnabled && !force) return;
        var path = FilePath;
        lock (Gate)
        {
            if (string.Equals(_loadedFrom, path, StringComparison.Ordinal)) return;
            _loadedFrom = path;
        }
        try
        {
            if (!File.Exists(path)) return;
            var shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path), Opts);
            if (shape?.Entries == null) return;
            cache.Load(shape.Entries
                .Where(r => !string.IsNullOrEmpty(r.Key) && (r.Body?.Length ?? 0) <= MaxBodyBytes)
                .Select(r => (r.Key, r.ETag ?? "", r.Body ?? "")));
        }
        catch (Exception ex) { Logging.AppLogger.Warn("ETag cache could not be read; starting empty", ex); }
    }

    /// Writes the cache now (atomic: sibling .tmp then replace).
    public static void SaveNow(EtagCache cache)
    {
        try
        {
            var rows = cache.Snapshot()
                .Where(e => (e.Body?.Length ?? 0) <= MaxBodyBytes)
                .Select(e => new Row(e.Key, e.ETag, e.Body))
                .ToList();
            var dir = AppSettings.DataDir;
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "etags.json");
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new FileShape(rows), Opts));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
        catch (Exception ex) { Logging.AppLogger.Warn("ETag cache could not be saved", ex); }
    }

    /// Coalesces saves: a check run touches many keys, one write follows.
    public static void ScheduleSave(EtagCache cache, int delayMs = 5000)
    {
        if (!_persistEnabled) return;
        lock (Gate)
        {
            _flush?.Dispose();
            _flush = new System.Threading.Timer(_ =>
            {
                lock (Gate) { _flush?.Dispose(); _flush = null; }
                SaveNow(cache);
            }, null, delayMs, System.Threading.Timeout.Infinite);
        }
    }
}
