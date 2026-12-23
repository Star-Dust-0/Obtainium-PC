using ObtainiumPC.Models;
using ObtainiumPC.Services.Detection;
using ObtainiumPC.Services.Download;
using ObtainiumPC.Services.Store;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 2: the download pipeline reports from the background thread and throttles there, the store
/// takes the plain path when there is nothing to encrypt, and registry paths never throw.
[Collection("DownloadRegistry")]
public class Phase2Tests
{
    [Fact]
    public void Direct_progress_runs_the_handler_on_the_calling_thread()
    {
        var thread = Environment.CurrentManagedThreadId;
        int? seen = null;
        IProgress<int> progress = new DirectProgress<int>(v => seen = Environment.CurrentManagedThreadId);
        progress.Report(1);
        // Progress<T> would post to the captured context; this one must not.
        Assert.Equal(thread, seen);
    }

    [Fact]
    public void A_burst_of_progress_reports_raises_one_change_and_the_state_still_advances()
    {
        var entry = DownloadRegistry.TryBegin("app-throttle", "t.exe")!;
        var raises = 0;
        Action handler = () => Interlocked.Increment(ref raises);
        entry.Changed += handler;
        try
        {
            for (var i = 1; i <= 50; i++) DownloadRegistry.Report(entry, i * 1000, 100_000);
            // 50 reports inside one 150 ms window reach the UI once (the value itself keeps moving).
            Assert.InRange(raises, 1, 2);
            Assert.Equal((50_000L, (long?)100_000L), entry.Snapshot);
            Assert.False(DownloadRegistry.Report(entry, 10, 100_000)); // never moves backwards
        }
        finally { entry.Changed -= handler; DownloadRegistry.End(entry); }
    }

    [Fact]
    public void Store_serialization_takes_the_plain_path_when_nothing_is_secret()
    {
        var apps = new List<TrackedApp>
        {
            new() { Id = "a", Url = "https://github.com/acme/tool", Name = "tool", Author = "acme" },
        };
        var json = AppStore.SerializeForDisk(apps);
        Assert.Contains("https://github.com/acme/tool", json);
        Assert.DoesNotContain("additionalSettings\":\"{\\\"-creds", json);
    }

    [Fact]
    public void Store_serialization_still_encrypts_a_credential_setting()
    {
        // DPAPI is Windows-only; the same case is covered on the Windows CI runner.
        if (!OperatingSystem.IsWindows()) return;
        var app = new TrackedApp { Id = "b", Url = "https://github.com/acme/private", Name = "private", Author = "acme" };
        app.AdditionalSettings = new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["github-creds"] = System.Text.Json.JsonSerializer.SerializeToElement("ghp_clear_token"),
        };
        var json = AppStore.SerializeForDisk(new List<TrackedApp> { app });
        Assert.DoesNotContain("ghp_clear_token", json); // never written in clear
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    public void Safe_file_name_handles_missing_values(string? path, string expected)
        => Assert.Equal(expected, InstalledAppsService.SafeFileName(path));

    [Fact]
    public void Safe_file_name_returns_the_file_part_of_a_real_path()
    {
        var path = Path.Combine("Program Files", "Tool", "tool.exe");
        Assert.Equal("tool.exe", InstalledAppsService.SafeFileName(path));
        Assert.Equal("tool", InstalledAppsService.SafeFileNameWithoutExtension(path));
    }

    [Fact]
    public void Safe_file_name_never_throws_on_a_malformed_registry_value()
    {
        // Registry values can hold characters Path rejects; one bad entry must not abort the scan.
        var ex = Record.Exception(() => InstalledAppsService.SafeFileName("C:\\a\\b<c>.exe"));
        Assert.Null(ex);
        Assert.Null(Record.Exception(() => InstalledAppsService.SafeFileNameWithoutExtension("C:\\a\\b<c>.exe")));
    }
}
