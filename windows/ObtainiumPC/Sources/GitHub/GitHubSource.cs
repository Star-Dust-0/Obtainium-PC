using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ObtainiumPC.Services.Versioning;
using ObtainiumPC.Services.Http;

namespace ObtainiumPC.Sources.GitHub;

/// Per-source host configuration (the original source-config UI values).
public sealed record GitHubSourceConfig(
    string? PersonalAccessToken = null,
    string? GhReqPrefix = null,
    bool CheckRepoRename = true,
    bool UpdateHealthArchivedEnabled = true,
    int GlobalMinimumUpdateAgeDays = 0,
    string ApiHost = "https://api.github.com");

/// <summary>
/// Port of lib/app_sources/github.dart: release fetching, sorting, filtering,
/// pre-release handling, latest-tag verification, min-age deferral, repo rename
/// detection, and token auth with a no-auth retry.
/// </summary>
public sealed class GitHubSource : AppSourceBase
{
    private readonly GitHubSourceConfig _config;
    private readonly HttpClient _http;

    public GitHubSource(GitHubSourceConfig? config = null, HttpClient? http = null)
    {
        _config = config ?? new GitHubSourceConfig();
        _http = http ?? CreateDefaultClient();
    }

    private static HttpClient CreateDefaultClient() => ObtainiumHttp.CreateClient();

    public override bool ShowReleaseDateAsVersionToggle => true;
    public override bool AllowIncludeZips => true;
    public override bool AllowIncludeTarballs => true;

    /// Port of github.dart additionalSourceAppSpecificSettingFormItems (release options).
    public override IReadOnlyList<IReadOnlyList<Forms.OptionFormItem>> AdditionalSourceAppSpecificSettingFormItems { get; } =
        new IReadOnlyList<Forms.OptionFormItem>[]
        {
            new Forms.OptionFormItem[] { new() { Key = "", Label = "Release options", Kind = Forms.OptionFormItemKind.Header } },
            new Forms.OptionFormItem[] { new() { Key = "includePrereleases", Label = "Include prereleases", Kind = Forms.OptionFormItemKind.Switch } },
            new Forms.OptionFormItem[] { new() { Key = "fallbackToOlderReleases", Label = "Fallback to older releases", Kind = Forms.OptionFormItemKind.Switch, DefaultBool = true } },
            new Forms.OptionFormItem[] { new() { Key = "filterReleaseTitlesByRegEx", Label = "Filter release titles by regular expression", Kind = Forms.OptionFormItemKind.Text, ValidateRegex = true } },
            new Forms.OptionFormItem[] { new() { Key = "invertReleaseTitlesFilter", Label = "Invert regular expression (Filter release titles by regular expression)", Kind = Forms.OptionFormItemKind.Switch } },
            new Forms.OptionFormItem[] { new() { Key = "filterReleaseNotesByRegEx", Label = "Filter release notes by regular expression", Kind = Forms.OptionFormItemKind.Text, ValidateRegex = true } },
            new Forms.OptionFormItem[] { new() { Key = "invertReleaseNotesFilter", Label = "Invert regular expression (Filter release notes by regular expression)", Kind = Forms.OptionFormItemKind.Switch } },
            new Forms.OptionFormItem[] { new() { Key = "verifyLatestTag", Label = "Verify the 'latest' tag", Kind = Forms.OptionFormItemKind.Switch } },
            new Forms.OptionFormItem[] { new()
            {
                Key = "sortMethodChoice", Label = "Sort method", Kind = Forms.OptionFormItemKind.ChoiceList, DefaultString = "date",
                Options = new KeyValuePair<string, string>[]
                {
                    new("date", "Release date"),
                    new("smartname", "Name (smart)"),
                    new("none", "None"),
                    new("smartname-datefallback", "Name (smart) x Release date"),
                    new("name", "Name"),
                }
            } },
            new Forms.OptionFormItem[] { new() { Key = "useLatestAssetDateAsReleaseDate", Label = "Use latest asset upload as release date", Kind = Forms.OptionFormItemKind.Switch } },
            new Forms.OptionFormItem[] { new() { Key = "releaseTitleAsVersion", Label = "Use release title as version string", Kind = Forms.OptionFormItemKind.Switch } },
        };

    public override string Name => "GitHub";
    public override IReadOnlyList<string> Hosts => new[] { "github.com" };

    public override string? ChangeLogPageFromStandardUrl(string standardUrl) => standardUrl + "/releases";

    public override string SourceSpecificStandardizeUrl(string url, bool forSelection = false) =>
        StandardizeUrlWithRegex(url, subdomainPrefix: @"(www\.)?", pathPattern: @"/[^/]+/[^/]+");

    public AppNames GetAppNames(string standardUrl)
    {
        var temp = standardUrl.Substring(standardUrl.IndexOf("://", StringComparison.Ordinal) + 3);
        var pathStart = temp.IndexOf('/');
        if (pathStart < 0) throw new InvalidUrlException(Name);
        var names = temp.Substring(pathStart + 1).Split('/');
        if (names.Length == 0 || names[0].Length == 0) throw new InvalidUrlException(Name);
        return new AppNames(names[0], string.Join('/', names.Skip(1)));
    }

    // ------------------------------------------------------------------
    // Entry point
    // ------------------------------------------------------------------

    public override async Task<AssetDetails> GetLatestAssetDetailsAsync(
        string standardUrl,
        IReadOnlyDictionary<string, JsonElement> additionalSettings,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await FetchReleaseDetailsWithTagFallback(standardUrl, additionalSettings, cancellationToken);
        }
        catch (ObtainiumSourceException) { throw; }
    }

    internal async Task<AssetDetails> FetchReleaseDetailsWithTagFallback(
        string standardUrl,
        IReadOnlyDictionary<string, JsonElement> additionalSettings,
        CancellationToken cancellationToken)
    {
        try
        {
            return await FetchReleaseDetails(false, standardUrl, additionalSettings, cancellationToken);
        }
        catch (NoReleasesException) when (GetBool(additionalSettings, "trackOnly"))
        {
            return await FetchReleaseDetails(true, standardUrl, additionalSettings, cancellationToken);
        }
    }

    // ------------------------------------------------------------------
    // HTTP helpers
    // ------------------------------------------------------------------

    private string? GetTokenIfAny(IReadOnlyDictionary<string, JsonElement> additionalSettings)
    {
        var perApp = GetString(additionalSettings, "github-creds");
        return !string.IsNullOrEmpty(perApp) ? perApp : _config.PersonalAccessToken;
    }

    private HttpRequestMessage BuildRequest(string url, IReadOnlyDictionary<string, JsonElement> additionalSettings)
    {
        // Upstream ghReqPrefix: route GitHub API requests through the user's proxy as https://<prefix>/<url>.
        var prefix = _config.GhReqPrefix;
        if (!string.IsNullOrEmpty(prefix) && !url.StartsWith("https://" + prefix + "/", StringComparison.Ordinal))
            url = "https://" + prefix + "/" + url;
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        var token = GetBool(additionalSettings, "skipAuth") ? null : GetTokenIfAny(additionalSettings);
        if (!string.IsNullOrEmpty(token)) req.Headers.TryAddWithoutValidation("Authorization", "Token " + token);
        if (_etagCache.TryGet(EtagKey(url, token), out var cached))
            req.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);
        return req;
    }

    // Conditional requests: a 304 does not count against the GitHub rate limit and lets an
    // unchanged repository be re-checked without downloading the release list again.
    // The key includes the token so a private repository's body is never served to another identity.
    // Bounded: a tray app that checks hundreds of repositories for days would otherwise keep every
    // release list it ever downloaded.
    private static readonly EtagCache _etagCache = new();
    private static int _etagLoaded;

    internal static string EtagKey(string url, string? token) =>
        url + "|" + (string.IsNullOrEmpty(token) ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token))));

    internal static bool IsRateLimited(HttpStatusCode code, string? remaining) =>
        code == HttpStatusCode.TooManyRequests || (code == HttpStatusCode.Forbidden && remaining == "0");

    /// Reads the body of a response, serving 304 from the cache and storing new ETags.
    private async Task<string> ReadBodyCached(HttpResponseMessage res, string url, IReadOnlyDictionary<string, JsonElement> additionalSettings, CancellationToken ct)
    {
        var token = GetBool(additionalSettings, "skipAuth") ? null : GetTokenIfAny(additionalSettings);
        var key = EtagKey(url, token);
        // Loaded once per process, not per request: the cache is process-wide and the file is small.
        if (System.Threading.Interlocked.Exchange(ref _etagLoaded, 1) == 0)
            ObtainiumPC.Services.Store.EtagStore.EnsureLoaded(_etagCache);
        if (res.StatusCode == HttpStatusCode.NotModified && _etagCache.TryGet(key, out var hit)) return hit.Body;
        var body = await res.Content.ReadAsStringAsync(ct);
        if (res.IsSuccessStatusCode && res.Headers.ETag?.Tag is { } tag)
        {
            _etagCache.Set(key, tag, body);
            // Persisted so a restart keeps the conditional requests (and the rate limit) intact.
            ObtainiumPC.Services.Store.EtagStore.ScheduleSave(_etagCache);
        }
        return body;
    }

    private static Exception RateLimitError(HttpResponseMessage res, string url)
    {
        var reset = res.Headers.TryGetValues("X-RateLimit-Reset", out var v) && long.TryParse(v.FirstOrDefault(), out var epoch)
            ? DateTimeOffset.FromUnixTimeSeconds(epoch).ToLocalTime().ToString("t") : null;
        return new InvalidOperationException("GitHub rate limit reached" + (reset != null ? ", resets at " + reset : "") + ". Add a personal access token in Settings to raise the limit.");
    }

    /// Sends the request; on 401/403 with a token configured, retries once
    /// without the token (the token may be invalid for this repository, #3211).
    private async Task<HttpResponseMessage> SourceRequestWithAuthFallback(
        string url, IReadOnlyDictionary<string, JsonElement> additionalSettings, CancellationToken ct)
    {
        using var req = BuildRequest(url, additionalSettings);
        var res = await _http.SendAsync(req, ct);
        if ((res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            && GetTokenIfAny(additionalSettings) != null && !GetBool(additionalSettings, "skipAuth"))
        {
            // Dispose the rejected response before retrying: its connection and buffers would
            // otherwise stay open until GC.
            res.Dispose();
            var stripped = new Dictionary<string, JsonElement>(additionalSettings)
            {
                ["skipAuth"] = JsonSerializer.SerializeToElement(true),
            };
            using var retry = BuildRequest(url, stripped);
            res = await _http.SendAsync(retry, ct);
        }
        return res;
    }

    private string UndoGhProxyMod(string reqUrl)
    {
        var prefix = _config.GhReqPrefix;
        if (string.IsNullOrEmpty(prefix)) return reqUrl;
        var p = "https://" + prefix + "/";
        return reqUrl.StartsWith(p, StringComparison.Ordinal) ? reqUrl.Substring(p.Length) : reqUrl;
    }

    private string ConvertStandardUrlToApiUrl(string standardUrl) =>
        _config.ApiHost + "/repos" + new Uri(standardUrl).AbsolutePath;

    // lib/app_sources/github.dart search + searchCommon
    public override bool CanSearch => true;

    public override async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>?> SearchAsync(
        string query, IReadOnlyDictionary<string, JsonElement> querySettings, CancellationToken ct = default)
    {
        var url = _config.ApiHost + "/search/repositories?q=" + Uri.EscapeDataString(query) + "&per_page=100";
        using var res = await SourceRequestWithAuthFallback(url, new Dictionary<string, JsonElement>(), ct);
        res.EnsureSuccessStatusCode();
        var results = new Dictionary<string, IReadOnlyList<string>>();
        var items = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))?["items"]?.AsArray();
        if (items == null) return results;
        var minStarCount = GetQueryInt(querySettings, "minStarCount");
        foreach (var e in items)
        {
            var stars = e?["stargazers_count"]?.GetValue<int>() ?? e?["stars_count"]?.GetValue<int>() ?? 0;
            if (stars < minStarCount) continue;
            var htmlUrl = e?["html_url"]?.GetValue<string>();
            var fullName = e?["full_name"]?.GetValue<string>();
            if (htmlUrl == null || fullName == null) continue;
            var archived = e?["archived"]?.GetValue<bool>() == true;
            var desc = e?["description"]?.GetValue<string>() ?? "No description";
            results[htmlUrl] = new List<string> { fullName, (archived ? "[ARCHIVED] " : "") + desc };
        }
        return results;
    }

    // ------------------------------------------------------------------
    // Repo rename / archive state
    // ------------------------------------------------------------------

    private async Task<JsonNode?> CheckForRepositoryRename(
        string standardUrl, IReadOnlyDictionary<string, JsonElement> additionalSettings, CancellationToken ct)
    {
        if (!_config.CheckRepoRename) return null;
        var host = new Uri(standardUrl).Host.ToLowerInvariant();
        if (host != Hosts[0] && host != "www." + Hosts[0]) return null;
        var apiUrl = ConvertStandardUrlToApiUrl(standardUrl);
        // The shared no-redirect client is process-wide: never dispose it here.
        using var req = BuildRequest(apiUrl, additionalSettings);
        using var res = await ObtainiumHttp.SharedNoRedirectClient.SendAsync(req, ct);
        var code = (int)res.StatusCode;
        if (code >= 300 && code < 400)
        {
            var location = res.Headers.Location?.ToString();
            if (location != null)
            {
                using var redirected = BuildRequest(location, additionalSettings);
                using var res2 = await ObtainiumHttp.SharedNoRedirectClient.SendAsync(redirected, ct);
                string? newUrl = null;
                try { newUrl = (await DecodeRepoInfoAsync(res2, ct))?["html_url"]?.GetValue<string>(); }
                catch { /* keep null */ }
                if (newUrl != null) throw new RepositoryRenamedException(standardUrl, newUrl);
            }
            return null;
        }
        return await DecodeRepoInfoAsync(res, ct);
    }

    /// Reads the repository JSON without blocking a thread (the old ReadAsStringAsync().Result
    /// could deadlock the UI thread and held the response open until it finished).
    private static async Task<JsonNode?> DecodeRepoInfoAsync(HttpResponseMessage res, CancellationToken ct)
    {
        if ((int)res.StatusCode != 200) return null;
        try { return JsonNode.Parse(await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false)); }
        catch { return null; }
    }

    private async Task<JsonNode?> FetchRepoInfoQuietly(
        string standardUrl, IReadOnlyDictionary<string, JsonElement> additionalSettings, CancellationToken ct)
    {
        try
        {
            using var res = await SourceRequestWithAuthFallback(ConvertStandardUrlToApiUrl(standardUrl), additionalSettings, ct);
            if ((int)res.StatusCode != 200) return null;
            return JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------
    // Release date helpers
    // ------------------------------------------------------------------

    private static DateTimeOffset? GetPublishDateFromRelease(JsonNode? rel)
    {
        var pub = rel?["published_at"]?.GetValue<string>();
        if (pub != null && DateTimeOffset.TryParse(pub, out var dto)) return dto;
        var commitCreated = rel?["commit"]?["created"]?.GetValue<string>();
        if (commitCreated != null && DateTimeOffset.TryParse(commitCreated, out var dto2)) return dto2;
        return null;
    }

    private static DateTimeOffset? NewestAssetDateFromRelease(JsonNode? release)
    {
        var allAssets = release?["assets"] as JsonArray;
        var filteredAssets = release?["filteredAssets"] as JsonArray;
        var assets = filteredAssets is { Count: > 0 } ? filteredAssets : allAssets;
        if (assets == null) return null;
        DateTimeOffset? newest = null;
        foreach (var asset in assets)
        {
            var updated = asset?["updated_at"]?.GetValue<string>() ?? asset?["created_at"]?.GetValue<string>();
            if (updated != null && DateTimeOffset.TryParse(updated, out var dto))
                if (newest == null || dto > newest) newest = dto;
        }
        return newest;
    }

    private static DateTimeOffset? GetReleaseDateFromRelease(JsonNode? rel, bool useAssetDate) =>
        !useAssetDate ? GetPublishDateFromRelease(rel) : NewestAssetDateFromRelease(rel);

    // ------------------------------------------------------------------
    // Sorting
    // ------------------------------------------------------------------

    private static string? ReleaseName(JsonNode? rel) =>
        rel?["tag_name"]?.GetValue<string>() ?? rel?["name"]?.GetValue<string>();

    private void SortGitHubReleases(List<JsonNode?> releases, string sortMethod, bool useLatestAssetDateAsReleaseDate)
    {
        if (sortMethod == "none") return;
        var isDateOnly = sortMethod == "date";
        var dates = new Dictionary<JsonNode, DateTimeOffset?>();
        var formats = new Dictionary<JsonNode, HashSet<string>>();
        if (!isDateOnly)
        {
            foreach (var r in releases)
            {
                if (r == null) continue;
                var name = ReleaseName(r) ?? "";
                formats[r] = VersionService.FindStandardFormatsForVersion(name, strict: false);
            }
        }
        DateTimeOffset? DateOf(JsonNode r)
        {
            if (!dates.TryGetValue(r, out var d))
            {
                d = GetReleaseDateFromRelease(r, useLatestAssetDateAsReleaseDate);
                dates[r] = d;
            }
            return d;
        }
        releases.Sort((a, b) =>
        {
            if (a == null) return -1;
            if (b == null) return 1;
            if (isDateOnly)
                return (DateOf(a) ?? DateTimeOffset.MinValue).CompareTo(DateOf(b) ?? DateTimeOffset.MinValue);
            var nameA = ReleaseName(a) ?? "";
            var nameB = ReleaseName(b) ?? "";
            var stdFormats = new HashSet<string>(formats[a]);
            stdFormats.IntersectWith(formats[b]);
            if (sortMethod == "smartname-datefallback" && stdFormats.Count == 0)
                return (DateOf(a) ?? DateTimeOffset.MinValue).CompareTo(DateOf(b) ?? DateTimeOffset.MinValue);
            if (sortMethod != "name" && stdFormats.Count > 0)
            {
                var sortedFormats = stdFormats.OrderByDescending(x => x.Length).ToList();
                var reg = new Regex(sortedFormats[0]);
                var matchA = reg.Match(nameA);
                var matchB = reg.Match(nameB);
                if (!matchA.Success || !matchB.Success)
                    return StringCompare.CompareAlphaNumeric(nameA, nameB);
                return StringCompare.CompareAlphaNumeric(matchA.Value, matchB.Value);
            }
            return StringCompare.CompareAlphaNumeric(nameA, nameB);
        });
    }

    private static void PositionLatestRelease(List<JsonNode?> releases, JsonNode? latestRelease)
    {
        var latestName = ReleaseName(latestRelease);
        if (latestName == null || releases.Count == 0 || latestName == ReleaseName(releases[releases.Count - 1])) return;
        var ind = releases.FindIndex(e => ReleaseName(e) == latestName);
        if (ind >= 0)
        {
            var item = releases[ind];
            releases.RemoveAt(ind);
            releases.Add(item);
        }
    }

    // ------------------------------------------------------------------
    // Asset extraction
    // ------------------------------------------------------------------

    /// A release with no installer and no Android package but with a real .zip is a portable app:
    /// its zips are accepted even when the "Include ZIP files" option is off.
    private static bool IsPortableArchiveRelease(JsonNode release)
    {
        var assets = release["assets"] as JsonArray;
        if (assets == null) return false;
        var names = assets.Select(a => a?["name"]?.GetValue<string>() ?? "").ToList();
        return AssetFilterService.IsPortableArchiveRelease(names);
    }

    private List<JsonNode?> FindReleaseAssetUrls(
        JsonNode release, bool includeZips, bool includeTarballs)
    {
        var assets = release["assets"] as JsonArray;
        if (assets == null) return new List<JsonNode?>();
        foreach (var e in assets)
        {
            if (e == null) continue;
            var name = e["name"]?.GetValue<string>() ?? "";
            var url = !AssetFilterService.IsAppOrContainerFile(name, includeZips, includeTarballs)
                ? (e["browser_download_url"]?.GetValue<string>() ?? e["url"]?.GetValue<string>())
                : (e["url"]?.GetValue<string>() ?? e["browser_download_url"]?.GetValue<string>());
            if (url != null) url = UndoGhProxyMod(url);
            var pair = name.Length > 0 && url != null
                ? new JsonArray(name, url)
                : new JsonArray("", "");
            e["final_url"] = pair;
        }
        return assets.ToList();
    }

    private static KeyValuePair<string, string> PairFrom(JsonNode? node)
    {
        if (node is JsonArray arr && arr.Count >= 2)
            return new KeyValuePair<string, string>(arr[0]?.GetValue<string>() ?? "", arr[1]?.GetValue<string>() ?? "");
        return new KeyValuePair<string, string>("", "");
    }

    // ------------------------------------------------------------------
    // Target release selection
    // ------------------------------------------------------------------

    private JsonNode? SelectGitHubTargetRelease(
        List<JsonNode?> releases,
        bool fallbackToOlderReleases,
        bool includePrereleases,
        string? regexFilter,
        string? regexNotesFilter,
        bool includeZips,
        bool includeTarballs,
        bool useLatestAssetDateAsReleaseDate,
        int minAgeDays,
        IReadOnlyDictionary<string, JsonElement> additionalSettings)
    {
        var releaseSkipped = 0;
        var userFilteredOut = 0;
        var titleRegex = regexFilter != null ? ObtainiumPC.Services.Versioning.UserRegex.Create(regexFilter) : null;
        var notesRegex = regexNotesFilter != null ? ObtainiumPC.Services.Versioning.UserRegex.Create(regexNotesFilter) : null;
        var invertTitleFilter = GetBool(additionalSettings, "invertReleaseTitlesFilter");
        var invertNotesFilter = GetBool(additionalSettings, "invertReleaseNotesFilter");
        for (var i = 0; i < releases.Count; i++)
        {
            if (!fallbackToOlderReleases && i > releaseSkipped) break;
            var rel = releases[i];
            if (rel == null) continue;
            if (!includePrereleases && rel["prerelease"]?.GetValue<bool>() == true) { releaseSkipped++; continue; }
            if (rel["draft"]?.GetValue<bool>() == true) { releaseSkipped++; continue; }
            var nameToFilter = rel["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(nameToFilter)) nameToFilter = rel["tag_name"]?.GetValue<string>() ?? "";
            if (titleRegex != null && !PassesRegExFilter(titleRegex, nameToFilter.Trim(), invertTitleFilter))
            { userFilteredOut++; continue; }
            if (notesRegex != null && !PassesRegExFilter(notesRegex, (rel["body"]?.GetValue<string>() ?? "").Trim(), invertNotesFilter))
            { userFilteredOut++; continue; }
            if (IsReleaseTooYoung(GetReleaseDateFromRelease(rel, useLatestAssetDateAsReleaseDate), minAgeDays))
            { releaseSkipped++; continue; }

            // Assets are JSON objects; their [name, url] pair lives under
            // "final_url" (upstream: e['final_url'] as MapEntry).
            KeyValuePair<string, string> PairOf(JsonNode? asset) => PairFrom(asset?["final_url"]);
            var autoZips = !includeZips && IsPortableArchiveRelease(rel);
            var relIncludeZips = includeZips || autoZips;
            var allAssetsWithUrls = FindReleaseAssetUrls(rel, relIncludeZips, includeTarballs);
            var allAssetUrls = allAssetsWithUrls.Select(PairOf).ToList();
            var appAssetsWithUrls = allAssetsWithUrls.Where(e =>
            {
                var assetName = PairOf(e).Key;
                if (!AssetFilterService.IsAppOrContainerFile(assetName, relIncludeZips, includeTarballs)) return false;
                // Auto-accepted zips skip symbols/sources/docs archives.
                return !(autoZips && AssetFilterService.IsZipArchive(assetName) && AssetFilterService.IsAuxiliaryArchive(assetName));
            }).ToList();
            var filteredAssetPairs = AssetFilterService.FilterAssets(
                appAssetsWithUrls.Select(PairOf).ToList(),
                GetString(additionalSettings, "apkFilterRegEx"),
                GetBool(additionalSettings, "invertAPKFilter") ? true : (bool?)null);
            var filteredAssets = appAssetsWithUrls
                .Where(e => filteredAssetPairs.Any(e2 => e2.Key == PairOf(e).Key))
                .ToList();

            if (filteredAssetPairs.Count == 0 && !GetBool(additionalSettings, "trackOnly"))
            { userFilteredOut++; continue; }

            var targetRelease = rel;
            var filteredPairsJson = new JsonArray();
            foreach (var p in filteredAssetPairs) filteredPairsJson.Add(new JsonArray(p.Key, p.Value));
            targetRelease["apkUrls"] = filteredPairsJson;
            var filteredAssetsJson = new JsonArray();
            foreach (var a in filteredAssets) filteredAssetsJson.Add(a?.DeepClone());
            targetRelease["filteredAssets"] = filteredAssetsJson;
            targetRelease["version"] = GetBool(additionalSettings, "releaseTitleAsVersion")
                ? nameToFilter
                : (rel["tag_name"]?.GetValue<string>() ?? rel["name"]?.GetValue<string>());
            var version = targetRelease["version"]?.GetValue<string>();
            var tarballUrl = rel["tarball_url"]?.GetValue<string>();
            if (tarballUrl != null)
                allAssetUrls.Add(new KeyValuePair<string, string>((version ?? "source") + ".tar.gz", UndoGhProxyMod(tarballUrl)));
            var zipballUrl = rel["zipball_url"]?.GetValue<string>();
            if (zipballUrl != null)
                allAssetUrls.Add(new KeyValuePair<string, string>((version ?? "source") + ".zip", UndoGhProxyMod(zipballUrl)));
            var allPairsJson = new JsonArray();
            foreach (var p in allAssetUrls) allPairsJson.Add(new JsonArray(p.Key, p.Value));
            targetRelease["allAssetUrls"] = allPairsJson;
            targetRelease["newerReleasesFilteredOut"] = userFilteredOut;
            return targetRelease;
        }
        return null;
    }

    // ------------------------------------------------------------------
    // Main fetch
    // ------------------------------------------------------------------

    private async Task<AssetDetails> FetchReleaseDetails(
        bool useTagUrl,
        string standardUrl,
        IReadOnlyDictionary<string, JsonElement> additionalSettings,
        CancellationToken ct)
    {
        JsonNode? repoInfo = await CheckForRepositoryRename(standardUrl, additionalSettings, ct);
        if (repoInfo == null && _config.UpdateHealthArchivedEnabled)
            repoInfo = await FetchRepoInfoQuietly(standardUrl, additionalSettings, ct);
        bool? isArchived = repoInfo == null
            ? null
            : (repoInfo["archived"]?.GetValue<bool>() == true || repoInfo["disabled"]?.GetValue<bool>() == true);

        var includePrereleases = GetBool(additionalSettings, "includePrereleases");
        var fallbackToOlderReleases = GetBool(additionalSettings, "fallbackToOlderReleases");
        var regexFilter = GetString(additionalSettings, "filterReleaseTitlesByRegEx");
        if (string.IsNullOrEmpty(regexFilter)) regexFilter = null;
        var regexNotesFilter = GetString(additionalSettings, "filterReleaseNotesByRegEx");
        if (string.IsNullOrEmpty(regexNotesFilter)) regexNotesFilter = null;
        var verifyLatestTag = GetBool(additionalSettings, "verifyLatestTag");
        var useLatestAssetDateAsReleaseDate = GetBool(additionalSettings, "useLatestAssetDateAsReleaseDate");
        var sortMethod = GetString(additionalSettings, "sortMethodChoice") ?? "smartname-datefallback";
        var includeZips = GetBool(additionalSettings, "includeZips");
        var includeTarballs = GetBool(additionalSettings, "includeTarballs");
        var minAgeDays = GetInt(additionalSettings, "minimumUpdateAgeDays") ?? _config.GlobalMinimumUpdateAgeDays;

        var requestUrl = ConvertStandardUrlToApiUrl(standardUrl) + (useTagUrl ? "/tags" : "/releases") + "?per_page=100";

        JsonNode? latestRelease = null;
        if (verifyLatestTag && !useTagUrl)
        {
            var latestUrl = requestUrl.Replace("/releases?per_page=100", "/releases/latest");
            using var resL = await SourceRequestWithAuthFallback(latestUrl, additionalSettings, ct);
            if ((int)resL.StatusCode != 200) throw new ObtainiumHttpException((int)resL.StatusCode, latestUrl);
            latestRelease = JsonNode.Parse(await resL.Content.ReadAsStringAsync(ct));
        }

        using var res = await SourceRequestWithAuthFallback(requestUrl, additionalSettings, ct);
        if (IsRateLimited(res.StatusCode, res.Headers.TryGetValues("X-RateLimit-Remaining", out var rl) ? rl.FirstOrDefault() : null))
            throw RateLimitError(res, requestUrl);
        if ((int)res.StatusCode != 200 && res.StatusCode != HttpStatusCode.NotModified) throw new ObtainiumHttpException((int)res.StatusCode, requestUrl);

        var decoded = JsonNode.Parse(await ReadBodyCached(res, requestUrl, additionalSettings, ct));
        if (decoded is not JsonArray decodedArray) throw new NoReleasesException();
        var releases = decodedArray.ToList();

        if (latestRelease != null)
        {
            var latestTag = ReleaseName(latestRelease);
            if (releases.All(e => ReleaseName(e) != latestTag))
                releases.Insert(0, latestRelease);
        }

        if (sortMethod == "none")
        {
            releases.Reverse();
        }
        else
        {
            SortGitHubReleases(releases, sortMethod, useLatestAssetDateAsReleaseDate);
        }
        PositionLatestRelease(releases, latestRelease);
        releases.Reverse();

        JsonNode? targetRelease = null;
        foreach (var age in minAgeDays > 0 ? new[] { minAgeDays, 0 } : new[] { 0 })
        {
            targetRelease = SelectGitHubTargetRelease(
                releases, fallbackToOlderReleases, includePrereleases,
                regexFilter, regexNotesFilter, includeZips, includeTarballs,
                useLatestAssetDateAsReleaseDate, age, additionalSettings);
            if (targetRelease != null) break;
        }
        if (targetRelease == null)
        {
            // Releases exist but none carries an installable (Windows) asset: say so
            // instead of the misleading "No releases found". Applies only when no
            // release at all has an accepted asset, so user filters/prerelease/age
            // exclusions keep the original message. trackOnly never reaches here
            // (it keeps releases without assets).
            var published = releases.Where(r => r != null && r["draft"]?.GetValue<bool>() != true).ToList();
            if (published.Count > 0 && !published.Any(r =>
                {
                    var rz = includeZips || IsPortableArchiveRelease(r!);
                    return FindReleaseAssetUrls(r!, rz, includeTarballs).Any(a =>
                        AssetFilterService.IsAppOrContainerFile(PairFrom(a?["final_url"]).Key, rz, includeTarballs));
                }))
                throw NoAppAssetException.NoWindowsInstaller(
                    FindReleaseAssetUrls(published[0]!, includeZips, includeTarballs).Select(a => PairFrom(a?["final_url"])).ToList());
            throw new NoReleasesException();
        }

        var version = targetRelease["version"]?.GetValue<string>();
        var releaseDate = GetReleaseDateFromRelease(targetRelease, useLatestAssetDateAsReleaseDate);
        if (string.IsNullOrEmpty(version)) throw new NoVersionException();

        var assetUrls = (targetRelease["apkUrls"] as JsonArray ?? new JsonArray()).Select(PairFrom).ToList();
        var allAssetUrls = (targetRelease["allAssetUrls"] as JsonArray ?? new JsonArray()).Select(PairFrom).ToList();
        var changeLog = (targetRelease["body"]?.GetValue<string>() ?? "");
        var newerFiltered = targetRelease["newerReleasesFilteredOut"]?.GetValue<int>();

        return new AssetDetails(
            version,
            assetUrls,
            GetAppNames(standardUrl),
            releaseDate,
            changeLog.Length == 0 ? null : changeLog,
            allAssetUrls,
            isArchived,
            newerFiltered);
    }
}
