using System.Diagnostics;
using System.Net;
using System.Net.Http;
using ObtainiumPC.Services.Http;

namespace ObtainiumPC.Services.Download;

/// <summary>
/// Downloads release assets and hands them to the user for installation.
/// Installer launching is always interactive (the OS shows its own prompt);
/// silent/unattended install modes are a separate, explicitly gated feature.
/// </summary>
/// <summary>
/// Progress sink that runs the handler on the reporting (background) thread. <see cref="Progress{T}"/>
/// captures the creating thread's SynchronizationContext and posts every report to it, so a download
/// delivered 80 KB chunks to the UI thread; the registry's own 150 ms throttle then filtered them there.
/// </summary>
internal sealed class DirectProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;
    public DirectProgress(Action<T> handler) => _handler = handler;
    public void Report(T value) => _handler(value);
}

public sealed class DownloadService
{
    // Process-wide clients (see ObtainiumHttp): the User-Agent is set once on the shared client.
    private static readonly HttpClient Http = ObtainiumHttp.CreateClient();
    private static readonly HttpClient NoRedirectHttp = ObtainiumHttp.CreateClient(allowAutoRedirect: false);

    public static string DownloadDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "ObtainiumPC");

    private readonly int _retries;
    private readonly TimeSpan _retryDelay;

    /// lib/providers/apps_provider.dart downloadFileWithRetry: 3 retries, 5 s apart (defaults).
    public DownloadService(int retries = 3, TimeSpan? retryDelay = null)
    {
        _retries = Math.Max(0, retries);
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(5);
    }

    /// Transient failures are retried: transport errors, timeouts, and HTTP 429 or 5xx. A user
    /// cancellation, other HTTP statuses, a wrong payload (web page, metadata, hash mismatch) are not.
    internal static bool IsRetryable(Exception e, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;
        return e switch
        {
            HttpRequestException h => h.StatusCode is null || (int)h.StatusCode == 429 || (int)h.StatusCode >= 500,
            TaskCanceledException => true, // HttpClient timeout (the caller did not cancel)
            IOException => true,
            _ => false,
        };
    }

    /// Downloads url into the ObtainiumPC downloads folder, reporting progress, retrying transient failures.
    /// Returns the full path of the downloaded file.
    public async Task<string> DownloadAsync(
        string url,
        string fileName,
        IProgress<(long Received, long? Total)>? progress = null,
        string? personalAccessToken = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        Func<string, Task>? verifyBeforePromote = null,
        CancellationToken ct = default,
        string? subFolder = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await DownloadOnceAsync(url, fileName, progress, personalAccessToken, extraHeaders, verifyBeforePromote, ct, subFolder).ConfigureAwait(false);
            }
            catch (Exception e) when (attempt < _retries && IsRetryable(e, ct))
            {
                await Task.Delay(_retryDelay, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<string> DownloadOnceAsync(
        string url,
        string fileName,
        IProgress<(long Received, long? Total)>? progress = null,
        string? personalAccessToken = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null,
        Func<string, Task>? verifyBeforePromote = null,
        CancellationToken ct = default,
        string? subFolder = null)
    {
        // A per-app subfolder keeps two apps that publish the same file name (setup.exe) from
        // sharing one .part file during parallel downloads.
        var dir = string.IsNullOrEmpty(subFolder) ? DownloadDir : Path.Combine(DownloadDir, Sanitize(subFolder));
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, Sanitize(fileName));
        var part = target + ".part";
        var metaPath = part + ".meta";
        // Resume: an earlier attempt's .part plus its sidecar can be continued with a Range request,
        // as long as the sidecar proves it belongs to this URL and carries a validator.
        var existingBytes = File.Exists(part) ? new FileInfo(part).Length : 0;
        var priorMeta = ReadMeta(metaPath);
        var wantResume = ResumePlanner.CanResume(priorMeta, url, existingBytes) && ResumePlanner.IfRange(priorMeta) != null;
        using var res = await SendFollowingRedirectsAsync(HttpMethod.Get, url, personalAccessToken, extraHeaders, ct,
            rangeFrom: wantResume ? existingBytes : null,
            ifRange: wantResume ? ResumePlanner.IfRange(priorMeta) : null).ConfigureAwait(false);
        if (wantResume && res.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // The offset is past the server's file: this partial file is not usable.
            TryDelete(part); TryDelete(metaPath);
            throw new IOException("The partial download does not match the server's file; starting over.");
        }
        res.EnsureSuccessStatusCode();
        var contentRange = res.Content.Headers.ContentRange;
        var append = wantResume
            && ResumePlanner.Decide(res.StatusCode) == ResumeAction.Append
            && ResumePlanner.ContentRangeStartsAt(contentRange?.ToString(), existingBytes);
        if (wantResume && !append)
            Logging.AppLogger.Info($"Server did not continue the partial download of {fileName}; restarting from zero");
        long received = append ? existingBytes : 0;
        var total = append
            ? (contentRange?.Length ?? (res.Content.Headers.ContentLength is { } remaining ? existingBytes + remaining : null))
            : res.Content.Headers.ContentLength;
        WriteMeta(metaPath, new PartMeta(url, res.Headers.ETag?.Tag, res.Content.Headers.LastModified?.ToString("R"), total));
        // Release-asset API metadata (JSON) is never an installer.
        if (mediaType0(res) is { } mt0 && mt0.Contains("json", StringComparison.OrdinalIgnoreCase)
            && !fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The server returned asset metadata instead of the file.");
        // A web page (proxy/ISP block page, login or error page) is never an installer.
        var mediaType = res.Content.Headers.ContentType?.MediaType;
        if (mediaType != null && mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)
            && !fileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) && !fileName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The server returned a web page instead of the file.");
        // Stream into <name>.part and move into place only after the checks pass: a
        // dropped connection, cancel or bad payload never leaves a partial file under the
        // installer's real name, and never destroys an earlier good download of it.
        try
        {
            await using (var input = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (append) progress?.Report((received, total)); // show the offset we resumed from
                var buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    progress?.Report((received, total));
                }
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            // Hashing, PE checks and the final move are CPU/disk work: never on the UI thread.
            await Task.Run(() => VerifyDownloaded(part, fileName, received, total), ct).ConfigureAwait(false);
            // e.g. the release SHA-256 check: runs on the .part file, so a wrong-hash
            // download is discarded before it can replace an earlier good installer.
            var phaseClock = System.Diagnostics.Stopwatch.StartNew();
            if (verifyBeforePromote != null) await verifyBeforePromote(part).ConfigureAwait(false);
            var checkedMs = phaseClock.ElapsedMilliseconds;
            phaseClock.Restart();
            await Task.Run(() => File.Move(part, target, overwrite: true), ct).ConfigureAwait(false);
            TryDelete(metaPath);
            Logging.AppLogger.Info($"Download {fileName}: checked in {checkedMs} ms, moved into place in {phaseClock.ElapsedMilliseconds} ms");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // An explicit cancel means "start over next time": nothing to resume.
            TryDelete(part); TryDelete(metaPath);
            throw;
        }
        catch (InvalidDataException)
        {
            // Terminal: the payload is wrong (metadata page, truncated file, checksum mismatch).
            TryDelete(part); TryDelete(metaPath);
            throw;
        }
        catch
        {
            // A transient failure keeps .part + .meta so the retry continues with a Range request.
            throw;
        }
        return target;
    }

    private static string? mediaType0(HttpResponseMessage res) => res.Content.Headers.ContentType?.MediaType;

    private static PartMeta? ReadMeta(string path)
    {
        try { return File.Exists(path) ? PartMeta.Parse(File.ReadAllText(path)) : null; }
        catch { return null; }
    }

    private static void WriteMeta(string path, PartMeta meta)
    {
        // The sidecar is an optimisation: failing to write it must never fail the download.
        try { File.WriteAllText(path, meta.ToJson()); } catch { }
    }

    /// GitHub release-asset API URLs (api.github.com/.../releases/assets/ID) answer with
    /// JSON metadata unless the request asks for the binary, with or without a token.
    /// <summary>Best-effort size of a download without fetching the body: HEAD, then a headers-only GET.
    /// Null when unknown (never 0, never throws).</summary>
    public static async Task<long?> ProbeSizeAsync(string url, string? personalAccessToken = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null, CancellationToken ct = default)
    {
        foreach (var method in new[] { HttpMethod.Head, HttpMethod.Get })
        {
            try
            {
                using var res = await SendFollowingRedirectsAsync(method, url, personalAccessToken, extraHeaders, ct).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode) continue;
                var len = res.Content.Headers.ContentLength;
                if (len is > 0) return len;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
            catch { }
        }
        return null;
    }

    /// Sends the request and follows redirects by hand, so credentials never travel to a host the
    /// user did not configure: the GitHub token is attached only while the current URL is a GitHub
    /// host, source-supplied headers only while the host is still the original one, and an
    /// https to http downgrade is refused.
    internal static async Task<HttpResponseMessage> SendFollowingRedirectsAsync(
        HttpMethod method, string url, string? personalAccessToken,
        IReadOnlyDictionary<string, string>? extraHeaders, CancellationToken ct,
        long? rangeFrom = null, string? ifRange = null)
    {
        var originalHost = new Uri(url).Host;
        var current = url;
        for (var hop = 0; hop < 10; hop++)
        {
            var currentUri = new Uri(current);
            var token = IsGitHubHost(current) ? personalAccessToken : null;
            var headers = string.Equals(currentUri.Host, originalHost, StringComparison.OrdinalIgnoreCase) ? extraHeaders : null;
            using var req = BuildRequest(current, token, headers);
            req.Method = method;
            // Range survives every hop: release assets redirect to a CDN host that must continue the
            // same transfer, and If-Range stops it from mixing two different files.
            if (rangeFrom is > 0) req.Headers.TryAddWithoutValidation("Range", ResumePlanner.RangeHeader(rangeFrom.Value));
            if (!string.IsNullOrEmpty(ifRange)) req.Headers.TryAddWithoutValidation("If-Range", ifRange);
            var res = await NoRedirectHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var code = (int)res.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && res.Headers.Location is { } loc)
            {
                var next = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                res.Dispose();
                if (currentUri.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)
                    throw new HttpRequestException("Refused a redirect from https to http.");
                current = next.AbsoluteUri;
                continue;
            }
            return res;
        }
        throw new HttpRequestException("Too many redirects.");
    }

    internal static HttpRequestMessage BuildRequest(string url, string? personalAccessToken, IReadOnlyDictionary<string, string>? extraHeaders)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(personalAccessToken))
            req.Headers.TryAddWithoutValidation("Authorization", "Token " + personalAccessToken);
        if (!string.IsNullOrEmpty(personalAccessToken) || IsGitHubAssetApiUrl(url))
            req.Headers.TryAddWithoutValidation("Accept", "application/octet-stream");
        if (extraHeaders != null)
            foreach (var (key, value) in extraHeaders)
            {
                req.Headers.Remove(key);
                req.Headers.TryAddWithoutValidation(key, value);
            }
        return req;
    }

    internal static bool IsGitHubAssetApiUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u)
        && u.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
        && u.AbsolutePath.Contains("/releases/assets/", StringComparison.Ordinal);

    /// When the release lists a SHA256SUMS-style asset, the download must match it;
    /// a mismatch deletes the file and throws. No checksum asset = nothing to check.
    public enum ChecksumStatus { Verified, NoChecksumPublished, ChecksumUnavailable, NotListed }

    public static Task<ChecksumStatus> VerifyAgainstReleaseChecksumAsync(
        string path, string fileName, IEnumerable<KeyValuePair<string, string>> releaseAssets, CancellationToken ct = default)
        => VerifyAgainstReleaseChecksumAsync(path, fileName, releaseAssets, FetchChecksumTextAsync, ct);

    /// Fetches checksum text through BuildRequest so GitHub asset-API URLs return the
    /// file itself (octet-stream) rather than JSON metadata.
    private static async Task<string?> FetchChecksumTextAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = BuildRequest(url, null, null);
            using var res = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            return await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch { return null; }
    }

    public static async Task<ChecksumStatus> VerifyAgainstReleaseChecksumAsync(
        string path, string fileName, IEnumerable<KeyValuePair<string, string>> releaseAssets,
        Func<string, CancellationToken, Task<string?>> fetchText, CancellationToken ct = default)
    {
        var sums = releaseAssets.Where(a =>
            System.Text.RegularExpressions.Regex.IsMatch(a.Key, @"(sha-?256|checksums?)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)).ToList();
        if (sums.Count == 0) return ChecksumStatus.NoChecksumPublished;
        var anyFetched = false;
        // Prefer the checksum file named after this asset, then any other.
        var ordered = sums.OrderByDescending(a => a.Key.StartsWith(fileName, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var sum in ordered)
        {
            var text = await fetchText(sum.Value, ct).ConfigureAwait(false);
            if (text == null) continue; // unavailable: cannot verify with this file
            anyFetched = true;
            if (ExpectedSha256(text, fileName, sum.Key) == null) continue; // does not list this file
            var mismatch = await Task.Run(() => ChecksumMismatch(path, fileName, text, sum.Key), ct).ConfigureAwait(false);
            if (mismatch)
            {
                TryDelete(path);
                throw new InvalidDataException("The downloaded file does not match the published SHA-256 checksum.");
            }
            return ChecksumStatus.Verified; // listed and matching
        }
        return anyFetched ? ChecksumStatus.NotListed : ChecksumStatus.ChecksumUnavailable;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }

    /// Refuses to hand on a file that is empty, shorter than the server announced,
    /// or an .exe/.msi that is not a structurally valid Windows image. A truncated
    /// PE is what Windows reports as "Unsupported 16-Bit Application".
    public static void VerifyDownloaded(string path, string fileName, long received, long? expectedLength)
    {
        if (received == 0)
            throw new InvalidDataException("The download was empty.");
        if (expectedLength is > 0 && received != expectedLength)
            throw new InvalidDataException($"The download was incomplete ({received} of {expectedLength} bytes).");
        var lower = fileName.ToLowerInvariant();
        if (lower.EndsWith(".exe"))
        {
            if (!IsValidPe(path))
                throw new InvalidDataException("The downloaded file is not a valid Windows executable.");
        }
        else if (lower.EndsWith(".msi"))
        {
            using var f = File.OpenRead(path);
            var sig = new byte[8];
            if (f.Read(sig, 0, 8) < 8 || sig[0] != 0xD0 || sig[1] != 0xCF || sig[2] != 0x11 || sig[3] != 0xE0)
                throw new InvalidDataException("The downloaded file is not a valid Windows Installer package.");
        }
    }

    public static bool IsValidPe(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            if (f.Length < 0x40) return false;
            var head = new byte[0x40];
            f.ReadExactly(head, 0, 0x40);
            if (head[0] != 'M' || head[1] != 'Z') return false;
            var peOffset = BitConverter.ToInt32(head, 0x3c);
            if (peOffset < 0x40 || peOffset + 24L > f.Length) return false;
            f.Position = peOffset;
            var pe = new byte[4];
            f.ReadExactly(pe, 0, 4);
            return pe[0] == 'P' && pe[1] == 'E' && pe[2] == 0 && pe[3] == 0;
        }
        catch { return false; }
    }

    /// Finds the expected SHA-256 for fileName in checksum-file text
    /// ("<hex>  name" / "<hex> *name" lines, or a bare hash file).
    /// A bare single-hash file is accepted only when the checksum asset is named after this file
    /// (sumAssetName given): in a multi-asset release it would otherwise be matched to the wrong file.
    public static string? ExpectedSha256(string checksumText, string fileName, string? sumAssetName = null)
    {
        var lines = checksumText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            var m = System.Text.RegularExpressions.Regex.Match(line, @"^([0-9a-fA-F]{64})\s+\*?(.+)$");
            if (m.Success && Path.GetFileName(m.Groups[2].Value.Trim()).Equals(fileName, StringComparison.OrdinalIgnoreCase))
                return m.Groups[1].Value.ToLowerInvariant();
        }
        if (lines.Length == 1 && System.Text.RegularExpressions.Regex.IsMatch(lines[0], @"^[0-9a-fA-F]{64}$")
            && (sumAssetName == null || sumAssetName.Contains(fileName, StringComparison.OrdinalIgnoreCase)))
            return lines[0].ToLowerInvariant();
        return null;
    }

    public static string Sha256Of(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f)).ToLowerInvariant();
    }

    /// True when a checksum file lists this asset and the hash differs.
    public static bool ChecksumMismatch(string path, string fileName, string checksumText, string? sumAssetName = null)
    {
        var expected = ExpectedSha256(checksumText, fileName, sumAssetName);
        return expected != null && !expected.Equals(Sha256Of(path), StringComparison.Ordinal);
    }

    /// True only when the URL's real host is GitHub (never a lookalike or a URL that merely contains the text).
    public static bool IsGitHubHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        if (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp) return false;
        var h = u.Host.ToLowerInvariant();
        return h == "github.com" || h.EndsWith(".github.com")
            || h == "githubusercontent.com" || h.EndsWith(".githubusercontent.com");
    }

    internal static string Sanitize(string fileName)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            fileName = fileName.Replace(c, '_');
        // "." and ".." would point at the folder itself or its parent; a trailing dot or space is
        // dropped by Windows; device names (CON, NUL, COM1...) cannot be files.
        fileName = fileName.TrimEnd('.', ' ');
        if (fileName.Length == 0) return "download.bin";
        var stem = fileName.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])))
            fileName = "_" + fileName;
        return fileName;
    }

    /// Opens the downloaded installer for the user. .msi goes through msiexec;
    /// everything else launches directly. A silent plan is only supplied when the user opted in
    /// for this app; without one the installer is opened interactively. Never auto-elevated.
    public static Process? OpenInstaller(string path, SilentInstallPlan? plan = null)
    {
        if (plan is { UsePackageManager: true })
        {
            // MSIX has no command line: the package manager installs it without the App Installer window.
            _ = MsixInstaller.InstallAsync(path);
            return null;
        }
        if (plan != null)
            return Process.Start(new ProcessStartInfo(plan.FileName, plan.Arguments) { UseShellExecute = true });
        if (path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
            return Process.Start(new ProcessStartInfo("msiexec.exe", $"/i \"{path}\"") { UseShellExecute = true });
        return Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    /// Reveals the file in Explorer.
    public static void ShowInFolder(string path)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }
}
