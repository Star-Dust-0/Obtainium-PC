namespace ObtainiumPC.Services.Download;

/// <summary>One installer still sitting in an app's download folder.</summary>
public sealed record RetainedInstaller(string Path, string FileName, DateTimeOffset WrittenAt, long Bytes);

/// <summary>
/// Retention for downloaded installers. Keeping the previous release's installer costs disk space
/// but makes a one-click rollback possible when an update breaks something; keeping everything
/// forever fills the disk. The user chooses how many to keep.
/// </summary>
public static class DownloadCacheService
{
    /// Files that belong to a download attempt, not to a retained release.
    private static bool IsAttemptArtifact(string fileName) =>
        fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".part.meta", StringComparison.OrdinalIgnoreCase);

    /// The files to delete so that only the newest <paramref name="keepLastVersions"/> installers
    /// remain. Newest first by write time; a negative count means "keep everything".
    public static IReadOnlyList<string> SelectForDeletion(IReadOnlyList<RetainedInstaller> files, int keepLastVersions)
    {
        if (keepLastVersions < 0 || files.Count == 0) return Array.Empty<string>();
        var ordered = files.OrderByDescending(f => f.WrittenAt).ToList();
        return ordered.Skip(Math.Max(0, keepLastVersions)).Select(f => f.Path).ToList();
    }

    /// The retained installer to offer as a rollback: the newest one that is not the file the app
    /// would download now (null when there is nothing older to go back to).
    public static RetainedInstaller? PreviousInstaller(IReadOnlyList<RetainedInstaller> files, string? currentFileName)
    {
        foreach (var file in files.OrderByDescending(f => f.WrittenAt))
            if (!string.Equals(file.FileName, currentFileName, StringComparison.OrdinalIgnoreCase))
                return file;
        return null;
    }

    /// Installers in an app's folder, newest first. Missing folder or unreadable entries are skipped.
    public static IReadOnlyList<RetainedInstaller> ListInstallers(string folder)
    {
        var results = new List<RetainedInstaller>();
        try
        {
            if (!Directory.Exists(folder)) return results;
            foreach (var path in Directory.EnumerateFiles(folder))
            {
                var name = Path.GetFileName(path);
                if (IsAttemptArtifact(name)) continue;
                try
                {
                    var info = new FileInfo(path);
                    results.Add(new RetainedInstaller(path, name, info.LastWriteTimeUtc, info.Length));
                }
                catch (IOException) { /* vanished between enumerate and stat */ }
            }
        }
        catch (IOException) { /* folder unreadable: nothing to prune */ }
        catch (UnauthorizedAccessException) { }
        return results.OrderByDescending(r => r.WrittenAt).ToList();
    }

    /// Applies the retention policy to one app's folder. Returns the deleted paths (for logging).
    public static IReadOnlyList<string> Prune(string folder, int keepLastVersions)
    {
        var deleted = new List<string>();
        foreach (var path in SelectForDeletion(ListInstallers(folder), keepLastVersions))
        {
            try { File.Delete(path); deleted.Add(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return deleted;
    }
}
