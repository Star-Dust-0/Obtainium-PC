using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using ObtainiumPC.Models;

namespace ObtainiumPC.Services;

/// Remote app icon: the repository owner's avatar for GitHub-hosted apps.
/// Other sources fall back to the placeholder glyph (the avatar is a stand-in,
/// not the app's own icon). Failures leave the placeholder in place.
public static class AppIconService
{
    public static Uri? UriFor(string? appUrl)
    {
        if (string.IsNullOrWhiteSpace(appUrl)) return null;
        if (!Uri.TryCreate(appUrl, UriKind.Absolute, out var u)) return null;
        if (!u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && !u.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 1) return null;
        return new Uri("https://github.com/" + Uri.EscapeDataString(parts[0]) + ".png?size=192");
    }

    private static IReadOnlyList<ObtainiumPC.Services.Detection.InstalledAppInfo>? _installed;
    private static DateTime _installedAt;
    private static readonly object InstalledGate = new();

    /// Cached for two minutes. Called from the background icon resolver now, so the cache is
    /// guarded: two rows asking at once must not run the registry scan twice.
    private static IReadOnlyList<ObtainiumPC.Services.Detection.InstalledAppInfo> Installed()
    {
        lock (InstalledGate)
        {
            if (_installed == null || DateTime.UtcNow - _installedAt > TimeSpan.FromMinutes(2))
            {
                _installed = ObtainiumPC.Services.Detection.InstalledAppsService.ListInstalledApps();
                _installedAt = DateTime.UtcNow;
            }
            return _installed;
        }
    }

    /// Path of the installed program's own icon (registry DisplayIcon, else the exe in the
    /// install folder), only for Exact/Strong identity matches of an installed app.
    public static string? InstalledIconPath(TrackedApp app)
    {
        if (app.InstalledVersion == null) return null;
        var m = ObtainiumPC.Services.Detection.InstalledAppsService.FindMatchFor(app, Installed());
        if (m == null || m.Confidence < ObtainiumPC.Services.Detection.InstalledAppsService.MatchConfidence.Strong) return null;
        var icon = m.Info.DisplayIcon?.Trim().Trim('"');
        if (!string.IsNullOrEmpty(icon))
        {
            var comma = icon.LastIndexOf(',');
            if (comma > 1 && int.TryParse(icon[(comma + 1)..], out _)) icon = icon[..comma].Trim('"');
            if (File.Exists(icon)) return icon;
        }
        return null;
    }

    /// The installed app's own icon when available (loaded from the exe via the shell),
    /// otherwise the GitHub owner avatar as a stand-in, otherwise nothing (placeholder glyph).
    // Bounded cache: a virtualizing list asks for the same row's icon over and over, and each miss
    // decoded a bitmap (and, for an installed app, read the exe's resources again).
    private const int CacheCap = 200;
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.Ordinal);

    /// Drops the cached icon for an app (after an update, install or relink).
    public static void Invalidate(string appId)
    {
        lock (Cache)
            foreach (var key in Cache.Keys.Where(k => k.StartsWith(appId + "|", StringComparison.Ordinal)).ToList())
                Cache.Remove(key);
    }

    public static ImageSource? Source(TrackedApp app)
    {
        var key = app.Id + "|" + (app.InstalledVersion ?? "") + "|" + (app.ExtractedPath ?? "") + "|" + app.Url;
        lock (Cache) { if (Cache.TryGetValue(key, out var hit)) return hit; }
        var built = Build(app);
        lock (Cache)
        {
            if (Cache.Count >= CacheCap) Cache.Clear();
            Cache[key] = built;
        }
        return built;
    }

    private static ImageSource? Build(TrackedApp app)
    {
        // Nothing that touches the disk runs here: the list asks for an icon per row, and the
        // install-path probe plus the exe's PE resources were synchronous work on the UI thread.
        // The bitmap is returned empty and filled in by ResolveAsync.
        var bmp = new BitmapImage { DecodePixelWidth = 64 };
        _ = ResolveAsync(bmp, app, Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
        return bmp;
    }

    /// Resolves the icon off the UI thread, then sets it back on the UI thread (BitmapImage is
    /// thread-affine). No local icon means the owner avatar, exactly as before.
    private static async Task ResolveAsync(BitmapImage bmp, TrackedApp app, Microsoft.UI.Dispatching.DispatcherQueue? dispatcher)
    {
        void OnUi(Action action)
        {
            if (dispatcher == null || dispatcher.HasThreadAccess) { action(); return; }
            dispatcher.TryEnqueue(() => action());
        }
        string? path = null;
        try { path = await Task.Run(() => InstalledIconPath(app)).ConfigureAwait(false); }
        catch { /* fall back to the avatar */ }
        if (path != null) { OnUi(() => _ = LoadFromFileAsync(bmp, path)); return; }
        var uri = UriFor(app.Url);
        if (uri != null) OnUi(() => bmp.UriSource = uri);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _logged = new();

    private static async Task LoadFromFileAsync(BitmapImage bmp, string path)
    {
        // The shell thumbnail stream can report E_PENDING (0x8000000A) when several rows/panes
        // request the same exe at once (seen after a language switch). Copy the thumbnail into an
        // in-memory stream first, then decode from that; retry a few times before giving up.
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            try
            {
                // Preferred: the exe's own icon resources, decoded directly (the shell thumbnail can
                // return a generic document icon for the same file depending on cache timing).
                // LoadLibraryExW and the PE resource walk are disk work: never on the UI thread.
                var ico = await Task.Run(() => ExeIconResource.TryBuildIco(path));
                if (ico != null)
                {
                    using var icoMem = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                    using (var w = new Windows.Storage.Streams.DataWriter(icoMem))
                    {
                        w.WriteBytes(ico);
                        await w.StoreAsync();
                        w.DetachStream();
                    }
                    icoMem.Seek(0);
                    await bmp.SetSourceAsync(icoMem);
                    if (_logged.TryAdd(path + "|res", 0))
                        Logging.AppLogger.Info($"icon diag: {path} source=exe-resource ({ico.Length} bytes)");
                    return;
                }
                var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
                using var thumb = await file.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.SingleItem, 96);
                if (thumb == null) return;
                if (_logged.TryAdd(path, 0))
                    Logging.AppLogger.Info($"icon diag: {path} type={thumb.Type} size={thumb.OriginalWidth}x{thumb.OriginalHeight} culture={System.Globalization.CultureInfo.CurrentUICulture.Name}");
                using var mem = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await Windows.Storage.Streams.RandomAccessStream.CopyAsync(thumb, mem);
                mem.Seek(0);
                await bmp.SetSourceAsync(mem);
                return;
            }
            catch (Exception e)
            {
                if (attempt == 4) { Logging.AppLogger.Warn("icon load failed: " + path, e); return; }
                await Task.Delay(150 * attempt);
            }
        }
    }
}
