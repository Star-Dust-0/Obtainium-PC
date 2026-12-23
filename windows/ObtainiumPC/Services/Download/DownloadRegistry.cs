namespace ObtainiumPC.Services.Download;

public enum DownloadState
{
    Downloading,
    /// File saved; not a Windows installer, so nothing was launched.
    Saved,
    /// Installer was launched; waiting for it to finish and for the installed version to be checked.
    InstallerOpened,
    /// The installed version was read independently and equals the downloaded release.
    Installed,
    /// The installer ended or the wait ran out, but the installed version could not be confirmed.
    InstallUnconfirmed,
    Cancelled,
    Failed,
}

/// <summary>One download job of a tracked app, live or finished.</summary>
public sealed class DownloadEntry
{
    private long _received;
    private long? _total;
    private readonly CancellationTokenSource _cts = new();
    private long _lastRaiseTicks;

    public DownloadEntry(string appId, string fileName, string? appName = null)
    {
        AppId = appId; FileName = fileName; AppName = appName ?? appId;
        // Captured once: reading Token from a disposed source throws, and a late callback (queued
        // progress, an install check finishing after the job ended) still asks for it.
        Token = _cts.Token;
    }

    public string AppId { get; }
    public string AppName { get; }
    public string FileName { get; }
    public DownloadState State { get; private set; } = DownloadState.Downloading;
    /// Short English outcome text for failed/cancelled/saved states.
    public string? Message { get; private set; }
    /// Caller context for a one-click retry (the tracked app and the chosen asset).
    public object? Tag { get; set; }
    public KeyValuePair<string, string>? Asset { get; set; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    public DateTimeOffset? FinishedAt { get; private set; }
    public CancellationToken Token { get; }
    public bool CancelRequested => _cts.IsCancellationRequested;
    public (long Received, long? Total) Snapshot { get { lock (this) return (_received, _total); } }
    /// What the job is doing after the last byte arrived and before it ends ("Checking the file..."); null while bytes are still coming.
    public string? Phase { get; private set; }

    /// Raised on the thread that reports progress; subscribers marshal to the UI thread themselves.
    public event Action? Changed;
    public event Action? Ended;

    /// Asks the running transfer to stop. The transfer deletes only its own .part file.
    public void Cancel()
    {
        if (State != DownloadState.Downloading) return;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        Changed?.Invoke();
    }

    internal bool Report(long received, long? total)
    {
        // A report queued earlier can be delivered after the final one: never move backwards.
        lock (this) { if (received < _received) return false; _received = received; _total = total; }
        // Progress arrives per 80 KB read; the UI needs a few updates per second.
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastRaiseTicks) < 150) return false;
        Interlocked.Exchange(ref _lastRaiseTicks, now);
        Changed?.Invoke();
        return true;
    }

    /// The last progress report of a transfer. Unlike Report it always raises Changed: the 150 ms throttle
    /// can swallow the final chunks, which would leave a strip showing a stale "5.8 MB of 6.0 MB".
    internal void ReportFinal(long received, long? total)
    {
        lock (this) { _received = received; _total = total; }
        Interlocked.Exchange(ref _lastRaiseTicks, Environment.TickCount64);
        Changed?.Invoke();
    }

    /// Names the step the job is in after the transfer (checking, saving, opening the installer).
    public void SetPhase(string? phase)
    {
        Phase = phase;
        Changed?.Invoke();
    }

    /// Later state change of a finished job (install verification). Raises Changed only.
    public void SetState(DownloadState state, string? message)
    {
        State = state; Message = message; Phase = null;
        Changed?.Invoke();
    }

    internal void Finish(DownloadState state, string? message)
    {
        // A later install check may already have settled the job; the end of the transfer must not undo it.
        if (State is not (DownloadState.Installed or DownloadState.InstallUnconfirmed)) { State = state; Message = message; }
        Phase = null;
        FinishedAt = DateTimeOffset.Now;
        Changed?.Invoke();
        Ended?.Invoke();
        // The job is over: dispose the source so its registrations are not rooted for the process life.
        try { _cts.Dispose(); } catch { }
    }
}

/// <summary>
/// App-wide record of downloads. A page opened again while a download runs reads it
/// instead of offering a second download of the same app (two writers on the same
/// .part file), the global strip and Downloads list read it, and a finished job stays
/// listed (with an honest state) until the user clears it.
/// </summary>
public static class DownloadRegistry
{
    public const int HistoryLimit = 20;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, DownloadEntry> Active = new();
    private static readonly List<DownloadEntry> History = new();

    /// Raised when any job starts, changes or ends (not marshalled to a UI thread).
    public static event Action? ListChanged;

    /// Registers a download for the app, or returns null when one is already running.
    public static DownloadEntry? TryBegin(string appId, string fileName, string? appName = null)
    {
        DownloadEntry entry;
        lock (Gate)
        {
            if (Active.ContainsKey(appId)) return null;
            entry = new DownloadEntry(appId, fileName, appName);
            Active[appId] = entry;
            // A new job for the app replaces its earlier finished row.
            History.RemoveAll(h => h.AppId == appId);
        }
        entry.Changed += RaiseListChanged;
        ListChanged?.Invoke();
        return entry;
    }

    private static void RaiseListChanged() => ListChanged?.Invoke();

    public static DownloadEntry? Get(string appId)
    {
        lock (Gate) return Active.TryGetValue(appId, out var e) ? e : null;
    }

    /// Returns true when the report passed the per-entry throttle (the caller may then update the UI).
    public static bool Report(DownloadEntry? entry, long received, long? total) => entry?.Report(received, total) ?? false;

    /// Ends the job with a final state; it moves to the finished list.
    public static void End(DownloadEntry? entry, DownloadState state = DownloadState.Saved, string? message = null)
    {
        if (entry == null) return;
        lock (Gate)
        {
            if (Active.TryGetValue(entry.AppId, out var cur) && ReferenceEquals(cur, entry))
            {
                Active.Remove(entry.AppId);
                History.Insert(0, entry);
                if (History.Count > HistoryLimit) History.RemoveRange(HistoryLimit, History.Count - HistoryLimit);
            }
        }
        // Finish raises Changed, which every entry from TryBegin forwards to ListChanged: a second
        // raise here rebuilt the strip and the flyout twice for each finished download.
        entry.Finish(state, message);
    }

    public static IReadOnlyList<DownloadEntry> ActiveEntries()
    {
        lock (Gate) return Active.Values.OrderBy(e => e.StartedAt).ToList();
    }

    public static IReadOnlyList<DownloadEntry> FinishedEntries()
    {
        lock (Gate) return History.ToList();
    }

    public static int ActiveCount { get { lock (Gate) return Active.Count; } }

    public static void ClearFinished()
    {
        lock (Gate) History.Clear();
        ListChanged?.Invoke();
    }

    /// Cancels every running job (each deletes only its own partial file).
    public static void CancelAll()
    {
        foreach (var e in ActiveEntries()) e.Cancel();
    }

    /// Combined progress of the running jobs; Fraction is null while any total is unknown.
    public static (long Received, long? Total, double? Fraction) Aggregate()
    {
        long received = 0, total = 0; var known = true;
        foreach (var e in ActiveEntries())
        {
            var (r, t) = e.Snapshot;
            received += r;
            if (t is > 0) total += t.Value; else known = false;
        }
        return (received, known && total > 0 ? total : null, known && total > 0 ? Math.Min(1.0, (double)received / total) : null);
    }
}
