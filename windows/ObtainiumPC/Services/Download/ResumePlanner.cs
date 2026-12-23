using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ObtainiumPC.Services.Download;

/// <summary>
/// Sidecar metadata for a partial download (&lt;file&gt;.part.meta). It records what the bytes on
/// disk belong to, so a retry can continue with a Range request instead of starting a 500 MB
/// installer from zero - and can prove the server's file has not changed since.
/// </summary>
public sealed record PartMeta(
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("etag")] string? ETag = null,
    [property: JsonPropertyName("lastModified")] string? LastModified = null,
    [property: JsonPropertyName("expectedLength")] long? ExpectedLength = null)
{
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = false };

    public string ToJson() => JsonSerializer.Serialize(this, Opts);

    /// Null for missing or malformed content: a corrupt sidecar means "start again", never a crash.
    public static PartMeta? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var meta = JsonSerializer.Deserialize<PartMeta>(json, Opts);
            return string.IsNullOrEmpty(meta?.Url) ? null : meta;
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>What to do with the bytes already on disk.</summary>
public enum ResumeAction
{
    /// Drop the partial file and start from zero.
    StartFresh,
    /// Keep the partial file and append the rest.
    Append,
}

/// <summary>
/// Pure decisions for HTTP Range resume (RFC 7233): when a partial file may be continued, which
/// headers to send, and what the server's answer means. No I/O here, so every branch is unit-tested.
/// </summary>
public static class ResumePlanner
{
    /// True when the partial file belongs to this URL and is not already complete.
    public static bool CanResume(PartMeta? meta, string url, long partBytes)
    {
        if (meta == null || partBytes <= 0) return false;
        if (!string.Equals(meta.Url, url, StringComparison.Ordinal)) return false;
        // A sidecar that says the file should be smaller than what is on disk cannot be trusted, and a
        // partial file that already holds every expected byte has nothing left to continue.
        if (meta.ExpectedLength is > 0 && partBytes >= meta.ExpectedLength.Value) return false;
        return true;
    }

    /// The validator to send as If-Range: the ETag when there is one, else Last-Modified.
    /// Both absent means the resume cannot be proven safe, and the caller starts fresh.
    public static string? IfRange(PartMeta? meta)
    {
        if (meta == null) return null;
        if (!string.IsNullOrEmpty(meta.ETag)) return meta.ETag;
        return string.IsNullOrEmpty(meta.LastModified) ? null : meta.LastModified;
    }

    public static string RangeHeader(long partBytes) => "bytes=" + partBytes + "-";

    /// 206 means the server continued where we asked. Anything else (200 = it ignored the Range and
    /// sent the whole file, 416 = our offset is past the end) is handled by starting over.
    public static ResumeAction Decide(HttpStatusCode code) =>
        code == HttpStatusCode.PartialContent ? ResumeAction.Append : ResumeAction.StartFresh;

    /// True when a 206 response is actually continuing at the offset we asked for.
    public static bool ContentRangeStartsAt(string? contentRange, long partBytes)
    {
        // "bytes 1234-5678/9999"
        if (string.IsNullOrWhiteSpace(contentRange)) return false;
        var s = contentRange.Trim();
        if (!s.StartsWith("bytes ", StringComparison.OrdinalIgnoreCase)) return false;
        var dash = s.IndexOf('-');
        if (dash < 0) return false;
        var start = s.Substring("bytes ".Length, dash - "bytes ".Length).Trim();
        return long.TryParse(start, out var value) && value == partBytes;
    }
}
