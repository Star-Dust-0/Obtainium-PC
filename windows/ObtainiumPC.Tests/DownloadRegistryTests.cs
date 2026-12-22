using ObtainiumPC.Services.Download;
using Xunit;

namespace ObtainiumPC.Tests;

[Collection("DownloadRegistry")]
public class DownloadRegistryTests
{
    [Fact]
    public void A_second_start_for_the_same_app_is_refused_until_the_first_ends()
    {
        var a = DownloadRegistry.TryBegin("app-1", "x.exe");
        Assert.NotNull(a);
        Assert.Null(DownloadRegistry.TryBegin("app-1", "x.exe"));
        Assert.Same(a, DownloadRegistry.Get("app-1"));
        DownloadRegistry.End(a);
        Assert.Null(DownloadRegistry.Get("app-1"));
        var b = DownloadRegistry.TryBegin("app-1", "x.exe");
        Assert.NotNull(b);
        DownloadRegistry.End(b);
    }

    [Fact]
    public void Different_apps_download_independently()
    {
        var a = DownloadRegistry.TryBegin("app-a", "a.exe");
        var b = DownloadRegistry.TryBegin("app-b", "b.exe");
        Assert.NotNull(a); Assert.NotNull(b);
        DownloadRegistry.End(a); DownloadRegistry.End(b);
    }

    [Fact]
    public void Progress_is_readable_by_a_page_that_opens_later_and_end_is_raised()
    {
        var e = DownloadRegistry.TryBegin("app-p", "p.exe")!;
        var changed = 0; var ended = 0;
        e.Changed += () => changed++;
        e.Ended += () => ended++;
        DownloadRegistry.Report(e, 10, 100);
        Assert.Equal((10L, (long?)100L), DownloadRegistry.Get("app-p")!.Snapshot);
        DownloadRegistry.End(e);
        Assert.True(changed >= 1); Assert.Equal(1, ended);
    }

    [Fact]
    public void Ending_a_job_disposes_its_token_source_but_the_token_stays_usable()
    {
        var e = DownloadRegistry.TryBegin("app-d", "d.exe")!;
        var token = e.Token;
        DownloadRegistry.End(e);
        // Late callbacks (a queued progress tick, an install check finishing afterwards) still read
        // the token; reading it from a disposed source would throw ObjectDisposedException.
        Assert.False(token.IsCancellationRequested);
        Assert.False(e.CancelRequested);
        e.Cancel(); // must not throw
    }

    [Fact]
    public void Ending_a_job_raises_the_list_change_once()
    {
        var e = DownloadRegistry.TryBegin("app-once", "o.exe")!;
        var raises = 0;
        Action handler = () => Interlocked.Increment(ref raises);
        DownloadRegistry.ListChanged += handler;
        try { DownloadRegistry.End(e); }
        finally { DownloadRegistry.ListChanged -= handler; }
        Assert.Equal(1, raises);
    }

    [Fact]
    public void Ending_a_stale_entry_does_not_remove_a_newer_one()
    {
        var first = DownloadRegistry.TryBegin("app-s", "s.exe")!;
        DownloadRegistry.End(first);
        var second = DownloadRegistry.TryBegin("app-s", "s.exe")!;
        DownloadRegistry.End(first);
        Assert.Same(second, DownloadRegistry.Get("app-s"));
        DownloadRegistry.End(second);
    }
}

[Collection("DownloadRegistry")]
public class DownloadCenterTests
{
    [Fact]
    public void Cancel_sets_the_token_of_that_job_only()
    {
        var a = DownloadRegistry.TryBegin("dc-a", "a.exe", "A")!;
        var b = DownloadRegistry.TryBegin("dc-b", "b.exe", "B")!;
        a.Cancel();
        Assert.True(a.Token.IsCancellationRequested);
        Assert.False(b.Token.IsCancellationRequested);
        DownloadRegistry.End(a, DownloadState.Cancelled, "Cancelled"); DownloadRegistry.End(b);
    }

    [Fact]
    public void Ended_job_moves_to_the_finished_list_with_its_state_and_a_new_job_replaces_it()
    {
        var a = DownloadRegistry.TryBegin("dc-c", "c.exe", "C")!;
        DownloadRegistry.End(a, DownloadState.Failed, "connection lost");
        Assert.Contains(DownloadRegistry.FinishedEntries(), e => e.AppId == "dc-c" && e.State == DownloadState.Failed && e.Message == "connection lost");
        Assert.Null(DownloadRegistry.Get("dc-c"));
        var again = DownloadRegistry.TryBegin("dc-c", "c.exe", "C")!;
        Assert.DoesNotContain(DownloadRegistry.FinishedEntries(), e => e.AppId == "dc-c");
        DownloadRegistry.End(again);
        DownloadRegistry.ClearFinished();
        Assert.DoesNotContain(DownloadRegistry.FinishedEntries(), e => e.AppId == "dc-c");
    }

    [Fact]
    public void Cancelling_a_finished_job_does_nothing()
    {
        var a = DownloadRegistry.TryBegin("dc-d", "d.exe")!;
        DownloadRegistry.End(a, DownloadState.Saved);
        a.Cancel();
        Assert.False(a.Token.IsCancellationRequested);
        Assert.Equal(DownloadState.Saved, a.State);
        DownloadRegistry.ClearFinished();
    }

    [Fact]
    public void Aggregate_progress_is_unknown_when_any_total_is_unknown()
    {
        var a = DownloadRegistry.TryBegin("dc-e", "e.exe")!;
        var b = DownloadRegistry.TryBegin("dc-f", "f.exe")!;
        a.Report(50, 100); b.Report(10, null);
        var agg = DownloadRegistry.Aggregate();
        Assert.Null(agg.Fraction); Assert.Equal(60, agg.Received);
        b.Report(25, 100);
        Assert.Equal(0.375, DownloadRegistry.Aggregate().Fraction);
        DownloadRegistry.End(a); DownloadRegistry.End(b); DownloadRegistry.ClearFinished();
    }

    [Fact]
    public void History_is_capped()
    {
        for (var i = 0; i < DownloadRegistry.HistoryLimit + 5; i++)
        {
            var e = DownloadRegistry.TryBegin("dc-h" + i, "h.exe")!;
            DownloadRegistry.End(e, DownloadState.Saved);
        }
        Assert.True(DownloadRegistry.FinishedEntries().Count <= DownloadRegistry.HistoryLimit);
        DownloadRegistry.ClearFinished();
    }
}

[Collection("DownloadRegistry")]
public class DownloadTextsTests
{
    [Fact]
    public void Progress_with_and_without_a_known_total()
    {
        Assert.Equal("14.8 MB of 60.1 MB", DownloadTexts.Progress((long)(14.8 * 1048576), (long)(60.1 * 1048576)));
        Assert.Equal("14.8 MB so far", DownloadTexts.Progress((long)(14.8 * 1048576), null));
        Assert.Equal("14.8 MB so far", DownloadTexts.Progress((long)(14.8 * 1048576), 0));
    }

    [Fact]
    public void Finished_states_never_say_installed()
    {
        foreach (var st in new[] { DownloadState.Saved, DownloadState.InstallerOpened, DownloadState.Cancelled, DownloadState.Failed })
        {
            var e = DownloadRegistry.TryBegin("tx-" + st, "x.exe", "X")!;
            DownloadRegistry.End(e, st, "boom");
            Assert.DoesNotContain("installed successfully", DownloadTexts.Status(e), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(@"^Installed", DownloadTexts.Status(e));
        }
        DownloadRegistry.ClearFinished();
    }

    [Fact]
    public void Strip_prefers_active_jobs_and_summarises_several()
    {
        var a = DownloadRegistry.TryBegin("tx-a", "a.exe", "Alpha")!;
        var b = DownloadRegistry.TryBegin("tx-b", "b.exe", "Beta")!;
        a.Report(10 * 1048576, 100 * 1048576);
        var (t1, _) = DownloadTexts.Strip(new[] { a }, new DownloadEntry[0], 0, null);
        Assert.Equal("Downloading Alpha", t1);
        var (t2, d2) = DownloadTexts.Strip(new[] { a, b }, new DownloadEntry[0], 20 * 1048576, null);
        Assert.Equal("Downloading 2 apps", t2); Assert.Equal("20.0 MB so far", d2);
        DownloadRegistry.End(a); DownloadRegistry.End(b); DownloadRegistry.ClearFinished();
    }

    [Fact]
    public void Failed_without_message_and_cancelled_texts()
    {
        var a = DownloadRegistry.TryBegin("tx-c", "c.exe")!;
        DownloadRegistry.End(a, DownloadState.Failed);
        Assert.Equal("Failed", DownloadTexts.Status(a));
        var b = DownloadRegistry.TryBegin("tx-d", "d.exe")!;
        DownloadRegistry.End(b, DownloadState.Cancelled);
        Assert.Equal("Cancelled - partial file removed", DownloadTexts.Status(b));
        DownloadRegistry.ClearFinished();
    }

    [Fact]
    public void The_final_report_always_raises_even_inside_the_throttle_window()
    {
        var e = DownloadRegistry.TryBegin("app-final", "f.exe")!;
        var changed = 0;
        e.Changed += () => changed++;
        DownloadRegistry.Report(e, 5_800_000, 6_297_561);   // raises (first)
        var afterFirst = changed;
        DownloadRegistry.Report(e, 6_000_000, 6_297_561);   // inside 150 ms: swallowed, strip would stay on 5.8 MB
        Assert.Equal(afterFirst, changed);
        e.ReportFinal(6_297_561, 6_297_561);
        Assert.Equal(afterFirst + 1, changed);
        Assert.Equal((6_297_561L, (long?)6_297_561L), e.Snapshot);
        DownloadRegistry.End(e);
    }

    [Fact]
    public void A_late_progress_report_cannot_move_the_count_backwards()
    {
        var e = DownloadRegistry.TryBegin("app-late", "l.exe")!;
        e.ReportFinal(1000, 1000);
        DownloadRegistry.Report(e, 400, 1000);
        Assert.Equal((1000L, (long?)1000L), e.Snapshot);
        DownloadRegistry.End(e);
    }

    [Fact]
    public void A_phase_replaces_the_progress_text_until_the_job_ends()
    {
        var e = DownloadRegistry.TryBegin("app-phase", "p.exe")!;
        e.ReportFinal(10, 10);
        Assert.Contains("MB of", DownloadTexts.Status(e));  // plain progress text before any phase
        e.SetPhase("Checking the file...");
        Assert.Equal("Checking the file...", DownloadTexts.Status(e));
        e.SetPhase("Opening the installer...");
        Assert.Equal("Opening the installer...", DownloadTexts.Status(e));
        e.SetState(DownloadState.InstallerOpened, null);
        Assert.Null(e.Phase);
        Assert.StartsWith("Installer opened", DownloadTexts.Status(e));
        DownloadRegistry.End(e);
    }
}
