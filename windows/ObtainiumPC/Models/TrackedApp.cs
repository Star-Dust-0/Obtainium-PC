using System.Text.Json;
using System.Text.Json.Serialization;

namespace ObtainiumPC.Models;

/// <summary>
/// A tracked application. Mirrors Obtainium's lib/models/app.dart field-for-field
/// and serializes with the exact same JSON keys so an Obtainium export file can be
/// imported losslessly. Android-specific fields are preserved verbatim, not dropped.
/// Timestamps are microseconds since Unix epoch, as in the original schema.
/// </summary>
public sealed class TrackedApp
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("author")] public string Author { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("installedVersion")] public string? InstalledVersion { get; set; }
    // External-uninstall reconcile provenance (lib/providers/
    // apps_provider_lifecycle.dart reconcileInstallStatus): how the recorded
    // install was established - "os" (registry-detected; the exact matched
    // DisplayName is kept in OsMatchedName) or "manual" (mark-installed /
    // mark-updated bookkeeping). null on legacy records; only "os" records
    // are eligible for external-uninstall clearing, and only when the exact
    // recorded identity verifiably disappears with a fully successful probe.
    [JsonPropertyName("installedVersionSource")] public string? InstalledVersionSource { get; set; }
    [JsonPropertyName("osMatchedName")] public string? OsMatchedName { get; set; }
    // Portable (zip) apps: the folder the last release was extracted to (null for installer apps).
    [JsonPropertyName("extractedPath")] public string? ExtractedPath { get; set; }
    [JsonPropertyName("latestVersion")] public string? LatestVersion { get; set; }

    // The original schema stores asset lists and settings as JSON-encoded strings
    // inside the JSON document. Kept that way for byte-level import compatibility.
    [JsonPropertyName("apkUrls")] public string AssetUrlsJson { get; set; } = "[]";
    [JsonPropertyName("otherAssetUrls")] public string OtherAssetUrlsJson { get; set; } = "[]";
    [JsonPropertyName("preferredApkIndex")] public int PreferredAssetIndex { get; set; }

    /// The variant the user picked last time, version-normalized ("tool-*-win-x64.exe"), so the next
    /// release preselects the same file instead of asking again. Null = never picked by hand.
    [JsonPropertyName("preferredAssetPattern")] public string? PreferredAssetPattern { get; set; }

    /// Authenticode signer of the release that was downloaded and accepted, so the next release can
    /// be compared against it (a changed publisher is surfaced as a supply-chain warning).
    [JsonPropertyName("lastVerifiedSignerThumbprint")] public string? LastVerifiedSignerThumbprint { get; set; }
    [JsonPropertyName("lastVerifiedPublisher")] public string? LastVerifiedPublisher { get; set; }
    [JsonPropertyName("additionalSettings")] public string AdditionalSettingsJson { get; set; } = "{}";

    [JsonPropertyName("lastUpdateCheck")] public long? LastUpdateCheckUs { get; set; }
    [JsonPropertyName("pinned")] public bool Pinned { get; set; }
    [JsonPropertyName("categories")] public System.Collections.Generic.List<string> Categories { get; set; } = new();
    [JsonPropertyName("disabled")] public bool Disabled { get; set; }
    [JsonPropertyName("releaseDate")] public long? ReleaseDateUs { get; set; }
    [JsonPropertyName("changeLog")] public string? ChangeLog { get; set; }
    [JsonPropertyName("releaseUrl")] public string? ReleaseUrl { get; set; }
    [JsonPropertyName("overrideSource")] public string? OverrideSource { get; set; }
    [JsonPropertyName("allowIdChange")] public bool AllowIdChange { get; set; }
    [JsonPropertyName("pendingRepoRenameUrl")] public string? PendingRepoRenameUrl { get; set; }
    [JsonPropertyName("apkSizeBytes")] public long? AssetSizeBytes { get; set; }
    // Identity (latest version + asset URL) the saved size belongs to. Records saved before this
    // field existed have none, so their size is never presented as the size of a given release.
    [JsonPropertyName("assetSizeFor")] public string? AssetSizeFor { get; set; }
    /// Ports buildPlaceholderApp (lib/providers/source_provider.dart): the entry added when the
    /// first check fails and "add apps without checking" is on. The ID is the bare 12-character
    /// lowercase SHA-256 prefix of URL + serialized settings, so it is stable per URL and settings.
    public static TrackedApp BuildPlaceholder(string url, string sourceName, Dictionary<string, JsonElement> settings, string? overrideSource = null)
    {
        var app = new TrackedApp
        {
            Id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(url + JsonSerializer.Serialize(settings))))[..12].ToLowerInvariant(),
            Url = url,
            Author = sourceName,
            Name = url,
            LatestVersion = "unknown",
            OverrideSource = overrideSource,
            AdditionalSettings = settings,
        };
        app.AssetUrls = new List<KeyValuePair<string, string>> { new("placeholder", "placeholder") };
        return app;
    }

    /// The user's file choice follows the file, not its position: after an update the list can be
    /// reordered or change length. Exact name first, then the same name with version digits ignored,
    /// else the first file.
    public static int RemapPreferredIndex(IReadOnlyList<KeyValuePair<string, string>> oldAssets, int oldIndex, IReadOnlyList<KeyValuePair<string, string>> newAssets)
    {
        if (newAssets.Count == 0) return 0;
        if (oldIndex < 0 || oldIndex >= oldAssets.Count) return 0;
        var name = oldAssets[oldIndex].Key;
        for (int i = 0; i < newAssets.Count; i++) if (newAssets[i].Key == name) return i;
        static string Shape(string n) => System.Text.RegularExpressions.Regex.Replace(n, @"[vV]?\d+([.\-_]\d+)*", "#");
        var shape = Shape(name);
        for (int i = 0; i < newAssets.Count; i++) if (Shape(newAssets[i].Key) == shape) return i;
        return 0;
    }

    public static string SizeIdentity(string? version, string? assetUrl) => (version ?? "") + "|" + (assetUrl ?? "");
    public void RecordAssetSize(long bytes, string? assetUrl) { AssetSizeBytes = bytes; AssetSizeFor = SizeIdentity(LatestVersion, assetUrl); }
    /// <summary>Saved size only when it was recorded for exactly this release and file; otherwise null (unknown).</summary>
    public long? KnownSizeFor(string? assetUrl) =>
        AssetSizeBytes is > 0 && AssetSizeFor != null && AssetSizeFor == SizeIdentity(LatestVersion, assetUrl) ? AssetSizeBytes : null;
    /// The file a plain download would fetch (the preferred asset, index clamped into range); null when there are no assets.
    public string? PreferredAssetUrl() => AssetUrls.Count == 0 ? null
        : AssetUrls[Math.Clamp(PreferredAssetIndex, 0, AssetUrls.Count - 1)].Value;
    /// Size shown on the detail page: known only for exactly the preferred file of the current release.
    public long? KnownPreferredSize() => PreferredAssetUrl() is { } u ? KnownSizeFor(u) : null;
    [JsonPropertyName("latestVersionChangedAt")] public long? LatestVersionChangedAtUs { get; set; }
    [JsonPropertyName("consecutiveFailedChecks")] public int ConsecutiveFailedChecks { get; set; }
    [JsonPropertyName("lastCheckError")] public string? LastCheckError { get; set; }
    [JsonPropertyName("isArchived")] public bool? IsArchived { get; set; }
    [JsonPropertyName("newerReleasesFilteredOut")] public int? NewerReleasesFilteredOut { get; set; }
    [JsonPropertyName("updateHealthEnabled")] public bool UpdateHealthEnabled { get; set; } = true;
    [JsonPropertyName("updateHealthDismissedVersion")] public string? UpdateHealthDismissedVersion { get; set; }

    // ---- Typed accessors over the JSON-encoded fields ----

    [JsonIgnore]
    public List<KeyValuePair<string, string>> AssetUrls
    {
        get => DecodePairs(AssetUrlsJson);
        set => AssetUrlsJson = EncodePairs(value);
    }

    [JsonIgnore]
    public List<KeyValuePair<string, string>> OtherAssetUrls
    {
        get => DecodePairs(OtherAssetUrlsJson);
        set => OtherAssetUrlsJson = EncodePairs(value);
    }

    /// Credentials stored encrypted for another Windows user: kept raw so a save never drops them.
    [JsonIgnore]
    public Dictionary<string, string> LockedSecrets { get; } = new();

    private string? _parsedFrom;
    private Dictionary<string, JsonElement>? _parsed;

    [JsonIgnore]
    public Dictionary<string, JsonElement> AdditionalSettings
    {
        get
        {
            // Parsed once per distinct JSON text; callers get their own copy so edits never leak back.
            var json = AdditionalSettingsJson;
            if (!ReferenceEquals(json, _parsedFrom) || _parsed == null)
            {
                try { _parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) ?? new(); }
                catch { _parsed = new(); }
                _parsedFrom = json;
            }
            return new Dictionary<string, JsonElement>(_parsed);
        }
        set => AdditionalSettingsJson = JsonSerializer.Serialize(value);
    }

    public string? GetSettingString(string key) =>
        AdditionalSettings.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public bool GetSettingBool(string key, bool fallback = false) =>
        AdditionalSettings.TryGetValue(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : fallback;

    public void SetSetting(string key, object? value)
    {
        var s = AdditionalSettings;
        if (value is null) s.Remove(key);
        else s[key] = JsonSerializer.SerializeToElement(value);
        AdditionalSettings = s;
    }

    [JsonIgnore]
    public string? OverrideName
    {
        get { var n = GetSettingString("appName"); return string.IsNullOrWhiteSpace(n) ? null : n; }
    }

    [JsonIgnore]
    public string? OverrideAuthor
    {
        get { var a = GetSettingString("appAuthor"); return string.IsNullOrWhiteSpace(a) ? null : a; }
    }

    [JsonIgnore] public string FinalName => OverrideName ?? Name;
    [JsonIgnore] public string FinalAuthor => OverrideAuthor ?? Author;

    [JsonIgnore]
    public bool HasPendingRepoRename => !string.IsNullOrEmpty(PendingRepoRenameUrl);

    [JsonIgnore]
    public DateTimeOffset? LastUpdateCheck =>
        LastUpdateCheckUs is long us ? DateTimeOffset.FromUnixTimeMilliseconds(us / 1000) : null;

    [JsonIgnore]
    public DateTimeOffset? ReleaseDate =>
        ReleaseDateUs is long us ? DateTimeOffset.FromUnixTimeMilliseconds(us / 1000) : null;

    public static long ToMicroseconds(DateTimeOffset dto) => dto.ToUnixTimeMilliseconds() * 1000;

    private static List<KeyValuePair<string, string>> DecodePairs(string json)
    {
        try
        {
            var raw = JsonSerializer.Deserialize<List<string[]>>(json) ?? new();
            return raw.Where(p => p.Length >= 2).Select(p => new KeyValuePair<string, string>(p[0], p[1])).ToList();
        }
        catch { return new(); }
    }

    private static string EncodePairs(List<KeyValuePair<string, string>> pairs) =>
        JsonSerializer.Serialize(pairs.Select(p => new[] { p.Key, p.Value }).ToList());
}
