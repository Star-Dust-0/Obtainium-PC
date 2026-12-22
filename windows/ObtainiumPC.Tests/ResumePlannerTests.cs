using System.Net;
using ObtainiumPC.Services.Download;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 4.1: the pure decisions behind HTTP Range resume. Each branch of RFC 7233 handling is
/// pinned here, so the streaming code only has to act on the answer.
public class ResumePlannerTests
{
    private const string Url = "https://github.com/acme/tool/releases/download/v1/tool.exe";

    [Fact]
    public void A_partial_file_is_resumed_only_for_the_same_url_with_bytes_on_disk()
    {
        var meta = new PartMeta(Url, "\"abc\"", null, 1000);
        Assert.True(ResumePlanner.CanResume(meta, Url, 400));
        Assert.False(ResumePlanner.CanResume(meta, Url, 0));                     // nothing to continue
        Assert.False(ResumePlanner.CanResume(meta, Url + "x", 400));             // another file
        Assert.False(ResumePlanner.CanResume(null, Url, 400));                   // no sidecar
        Assert.False(ResumePlanner.CanResume(meta, Url, 1001));                  // more bytes than expected
        Assert.False(ResumePlanner.CanResume(meta, Url, 1000));                  // already complete
    }

    [Fact]
    public void IfRange_prefers_the_ETag_then_the_last_modified_date()
    {
        Assert.Equal("\"abc\"", ResumePlanner.IfRange(new PartMeta(Url, "\"abc\"", "Mon, 01 Dec 2026 10:00:00 GMT")));
        Assert.Equal("Mon, 01 Dec 2026 10:00:00 GMT", ResumePlanner.IfRange(new PartMeta(Url, null, "Mon, 01 Dec 2026 10:00:00 GMT")));
        Assert.Null(ResumePlanner.IfRange(new PartMeta(Url)));                   // no validator: cannot resume safely
        Assert.Null(ResumePlanner.IfRange(null));
    }

    [Theory]
    [InlineData(HttpStatusCode.PartialContent, ResumeAction.Append)]
    [InlineData(HttpStatusCode.OK, ResumeAction.StartFresh)]                    // server ignored Range
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable, ResumeAction.StartFresh)]
    public void The_response_code_decides_whether_to_append(HttpStatusCode code, ResumeAction expected)
        => Assert.Equal(expected, ResumePlanner.Decide(code));

    [Theory]
    [InlineData("bytes 400-999/1000", 400L, true)]
    [InlineData("bytes 0-999/1000", 400L, false)]                               // continued from zero
    [InlineData("bytes 400-999/1000", 0L, false)]
    [InlineData("bytes */1000", 400L, false)]
    [InlineData(null, 400L, false)]
    public void A_206_must_continue_at_the_offset_we_asked_for(string? contentRange, long partBytes, bool expected)
        => Assert.Equal(expected, ResumePlanner.ContentRangeStartsAt(contentRange, partBytes));

    [Fact]
    public void The_range_header_starts_at_the_existing_length()
        => Assert.Equal("bytes=400-", ResumePlanner.RangeHeader(400));

    [Fact]
    public void The_sidecar_round_trips_and_malformed_content_reads_as_missing()
    {
        var meta = new PartMeta(Url, "\"abc\"", "Mon, 01 Dec 2026 10:00:00 GMT", 1234);
        var parsed = PartMeta.Parse(meta.ToJson());
        Assert.Equal(meta, parsed);
        Assert.Null(PartMeta.Parse("{not json"));
        Assert.Null(PartMeta.Parse(""));
        Assert.Null(PartMeta.Parse("{\"etag\":\"x\"}"));                          // no url: not usable
    }
}
