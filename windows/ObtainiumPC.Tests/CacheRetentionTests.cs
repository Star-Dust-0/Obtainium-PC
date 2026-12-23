using ObtainiumPC.Services.Download;
using ObtainiumPC.Services.Settings;
using ObtainiumPC.Services.Store;
using ObtainiumPC.Sources.GitHub;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 4.7 / 4.8: installer retention with a rollback candidate, and the persisted ETag cache.
[Collection("settings-dir")]
public class CacheRetentionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "obpc-cache-" + Guid.NewGuid().ToString("N"));

    public CacheRetentionTests()
    {
        Directory.CreateDirectory(_dir);
        AppSettings.DirOverride = _dir;
    }

    public void Dispose()
    {
        AppSettings.DirOverride = null;
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static RetainedInstaller Installer(string name, int daysAgo, long bytes = 10)
        => new(Path.Combine("folder", name), name, DateTimeOffset.UtcNow.AddDays(-daysAgo), bytes);

    [Fact]
    public void Retention_keeps_the_newest_and_deletes_the_rest()
    {
        var files = new[] { Installer("tool-1.0.exe", 3), Installer("tool-2.0.exe", 1), Installer("tool-3.0.exe", 0) };
        var deleted = DownloadCacheService.SelectForDeletion(files, 2);
        Assert.Equal(new[] { files[0].Path }, deleted);
        Assert.Empty(DownloadCacheService.SelectForDeletion(files, 3));
        Assert.Empty(DownloadCacheService.SelectForDeletion(files, -1)); // keep everything
    }

    [Fact]
    public void The_rollback_candidate_is_the_newest_installer_that_is_not_the_current_release()
    {
        var files = new[] { Installer("tool-2.0.exe", 1), Installer("tool-1.0.exe", 5) };
        Assert.Equal("tool-1.0.exe", DownloadCacheService.PreviousInstaller(files, "tool-2.0.exe")!.FileName);
        // Asking about the older file still offers the newer retained one: any other build is a rollback.
        Assert.Equal("tool-2.0.exe", DownloadCacheService.PreviousInstaller(files, "tool-1.0.exe")!.FileName);
    }

    [Fact]
    public void Nothing_to_roll_back_to_when_only_the_current_release_is_retained()
        => Assert.Null(DownloadCacheService.PreviousInstaller(new[] { Installer("tool-2.0.exe", 0) }, "tool-2.0.exe"));

    [Fact]
    public void Partial_downloads_are_not_treated_as_retained_installers()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "tool.exe"), "x");
        File.WriteAllText(Path.Combine(_dir, "tool.exe.part"), "x");
        File.WriteAllText(Path.Combine(_dir, "tool.exe.part.meta"), "{}");
        var listed = DownloadCacheService.ListInstallers(_dir);
        Assert.Single(listed);
        Assert.Equal("tool.exe", listed[0].FileName);
    }

    [Fact]
    public void Pruning_a_folder_removes_the_older_files_and_keeps_the_newest()
    {
        File.WriteAllText(Path.Combine(_dir, "old.exe"), "x");
        File.SetLastWriteTimeUtc(Path.Combine(_dir, "old.exe"), DateTime.UtcNow.AddDays(-4));
        File.WriteAllText(Path.Combine(_dir, "new.exe"), "x");
        var deleted = DownloadCacheService.Prune(_dir, 1);
        Assert.Single(deleted);
        Assert.True(File.Exists(Path.Combine(_dir, "new.exe")));
        Assert.False(File.Exists(Path.Combine(_dir, "old.exe")));
    }

    [Fact]
    public void The_etag_cache_survives_a_restart()
    {
        var cache = new EtagCache(4);
        cache.Set("https://api.github.com/repos/a/b/releases", "\"v1\"", "[{\"tag_name\":\"v1\"}]");
        EtagStore.SaveNow(cache);
        Assert.True(File.Exists(EtagStore.FilePath));

        var reloaded = new EtagCache(4);
        // A fresh process would load from disk; the static "loaded once" flag is per process, so
        // this test reads the file directly through a second store call.
        EtagStore.EnsureLoaded(reloaded, force: true);
        Assert.True(reloaded.TryGet("https://api.github.com/repos/a/b/releases", out var etag, out var body));
        Assert.Equal("\"v1\"", etag);
        Assert.Contains("v1", body);
    }

    [Fact]
    public void A_corrupt_etag_file_reads_as_an_empty_cache()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(EtagStore.FilePath, "{not json");
        var cache = new EtagCache(4);
        var ex = Record.Exception(() => EtagStore.EnsureLoaded(cache, force: true));
        Assert.Null(ex);
        Assert.Equal(0, cache.Count);
    }
}
