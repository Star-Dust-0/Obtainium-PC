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
    public void Progress_reports_are_throttled_and_the_result_says_whether_the_ui_may_update()
    {
        var entry = DownloadRegistry.TryBegin("app-throttle", "t.exe")!;
        try
        {
            Assert.True(DownloadRegistry.Report(entry, 10, 100));
            Assert.False(DownloadRegistry.Report(entry, 20, 100)); // inside the 150 ms window
            Assert.Equal((20L, (long?)100L), entry.Snapshot);       // the value still advances
            Assert.False(DownloadRegistry.Report(entry, 5, 100));   // never moves backwards
        }
        finally { DownloadRegistry.End(entry); }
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
