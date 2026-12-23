using System.Text.Json;
using ObtainiumPC.Models;
using ObtainiumPC.Services.Settings;
using ObtainiumPC.Services.Versioning;
using ObtainiumPC.Sources;
using ObtainiumPC.Sources.GitHub;

namespace ObtainiumPC.Services.Updates;

public sealed class MinUpdateAgeException : Exception
{
    public MinUpdateAgeException(DateTimeOffset releaseDate, int minAgeDays)
        : base($"Latest release is younger than the minimum update age ({minAgeDays} days)") { }
}

/// <summary>
/// Ports the add/update pipeline from lib/providers/source_provider.dart (getApp)
/// and the update pass from apps_provider_updates.dart: source resolution,
/// version extraction with global fallback, release-date-as-version, asset
/// filtering with global fallback and arch filter, min-age handling, and
/// install-status reconciliation.
/// </summary>
public sealed class AppUpdateService
{
    private readonly AppSettings _settings;

    public AppUpdateService(AppSettings settings)
    {
        _settings = settings;
    }


    private static string? ExtractVersionWithGlobalDefault(
        IReadOnlyDictionary<string, JsonElement> additionalSettings,
        AppSettings settings,
        string stringToCheck,
        bool allowGlobalDefault = true)
    {
        var regEx = additionalSettings.TryGetValue("versionExtractionRegEx", out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
        var matchGroup = additionalSettings.TryGetValue("matchGroupToUse", out var m) && m.ValueKind == JsonValueKind.String
            ? m.GetString() : null;
        if (!string.IsNullOrEmpty(regEx) || !allowGlobalDefault)
            return VersionService.ExtractVersion(regEx, matchGroup, stringToCheck);
        try
        {
            return VersionService.ExtractVersion(settings.GlobalVersionExtractionRegEx, settings.GlobalMatchGroupToUse, stringToCheck);
        }
        catch (NoVersionException)
        {
            return null;
        }
    }

    private static bool SettingBool(IReadOnlyDictionary<string, JsonElement> s, string key, bool fallback = false) =>
        s.TryGetValue(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.ValueKind == JsonValueKind.True : fallback;

    private static string? SettingString(IReadOnlyDictionary<string, JsonElement> s, string key) =>
        s.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// Windows-only scope: a stored record that is Android by evidence is "legacy unsupported".
    /// Evidence is either (a) its source is an Android app store, or (b) its stored asset lists
    /// (apkUrls + otherAssetUrls from the last successful check) contain only Android packages
    /// plus checksums/signatures/source archives. No stored assets, or any desktop artifact,
    /// means unknown, which is NOT treated as Android. The record itself is never modified.
    public bool IsLegacyUnsupported(TrackedApp app)
    {
        try
        {
            if (SourceCatalog.IsAndroidOnlyApp(app.Url, app.OverrideSource, _settings)) return true;
        }
        catch { /* unresolvable source: unknown */ }
        return AssetFilterService.StoredAssetsAreAndroidOnly(app);
    }

    /// <summary>
    /// Fetches the latest release for url and returns a new or updated TrackedApp.
    /// currentApp is null when adding.
    /// </summary>
    public async Task<TrackedApp> CheckAppAsync(
        string url,
        IReadOnlyDictionary<string, JsonElement> additionalSettings,
        TrackedApp? currentApp = null,
        bool trackOnlyOverride = false,
        string? overrideSource = null,
        CancellationToken ct = default)
    {
        var settings = new Dictionary<string, JsonElement>(additionalSettings);
        if (trackOnlyOverride) settings["trackOnly"] = JsonSerializer.SerializeToElement(true);
        var trackOnly = SettingBool(settings, "trackOnly");

        if (currentApp != null && IsLegacyUnsupported(currentApp)) throw new AndroidSourceNotSupportedException();
        var source = SourceCatalog.Resolve(url, _settings, currentApp?.OverrideSource ?? overrideSource);
        // Windows-only product: new apps from Android stores are refused (existing records are untouched).
        if (currentApp == null && SourceCatalog.IsAndroidOnly(source)) throw new AndroidSourceNotSupportedException();
        var standardUrl = source.SourceSpecificStandardizeUrl(url);
        AssetDetails details;
        try { details = await source.GetLatestAssetDetailsAsync(standardUrl, settings, ct); }
        catch (NoAppAssetException ex) when (currentApp == null && AssetFilterService.IsAndroidOnlyArtifactSet(ex.ReleaseAssets))
        {
            throw new AndroidSourceNotSupportedException();
        }
        // Windows-only: a shared source (GitHub, GitLab, ...) whose release carries only Android
        // packages is an Android app. Projects without installers, or with an APK next to desktop
        // artifacts, are kept.
        if (currentApp == null
            && AssetFilterService.IsAndroidOnlyArtifactSet(details.AllAssetUrls.Concat(details.AssetUrls)))
            throw new AndroidSourceNotSupportedException();

        // Adding an app honors the minimum update age too.
        if (currentApp == null && !trackOnly)
        {
            var minAgeDays = SettingString(settings, "minimumUpdateAgeDays") is { } raw && int.TryParse(raw, out var p)
                ? p : _settings.MinimumUpdateAgeDays;
            if (details.ReleaseDate is { } rd && minAgeDays > 0 && DateTimeOffset.Now - rd < TimeSpan.FromDays(minAgeDays))
                throw new MinUpdateAgeException(rd, minAgeDays);
        }

        var version = details.Version;
        if (!source.SuppressStandardVersionExtraction)
        {
            var extracted = ExtractVersionWithGlobalDefault(settings, _settings, version);
            if (extracted != null) version = extracted;
        }

        if (SettingBool(settings, "releaseDateAsVersion") && details.ReleaseDate is { } releaseDateForVersion)
            version = TrackedApp.ToMicroseconds(releaseDateForVersion).ToString();

        var assetUrls = details.AssetUrls;
        var filterRegex = SettingString(settings, "apkFilterRegEx") ?? _settings.GlobalAssetFilterRegEx;
        assetUrls = AssetFilterService.FilterAssets(
            assetUrls, filterRegex, SettingBool(settings, "invertAPKFilter") ? true : (bool?)null);
        // Portable (zip-only) releases often ship one zip per OS/CPU: keep the Windows build for
        // this CPU as the default pick. Applied after the user's own filter, so that always wins.
        if (assetUrls.Count > 1 && AssetFilterService.IsPortableArchiveRelease(assetUrls.Select(a => a.Key)))
            assetUrls = AssetFilterService.PreferWindowsArchives(assetUrls, CurrentArches());
        if (assetUrls.Count == 0 && !trackOnly) throw new NoAppAssetException();

        if (SettingBool(settings, "autoApkFilterByArch", fallback: true))
        {
            assetUrls = AssetFilterService.FilterAssetsByArch(assetUrls, CurrentArches());
            if (assetUrls.Count == 0 && !trackOnly) throw new NoAppAssetException();
        }

        var app = currentApp ?? new TrackedApp();
        app.Url = standardUrl;
        if (overrideSource != null && currentApp == null) app.OverrideSource = overrideSource;
        app.Author = details.Names.Author;
        if (string.IsNullOrWhiteSpace(app.Name)) app.Name = details.Names.Name;
        if (string.IsNullOrEmpty(app.Id)) app.Id = GenerateTempId(standardUrl);

        // Reconcile with the OS-detected installed version (upstream:
        // PackageManager; Windows: registry Uninstall entries). The matcher is
        // conservative: only exact or uniquely-strong name matches (publisher
        // disambiguated) are used; ambiguous results leave the stored version
        // untouched so a wrong match never drives an action.
        if (!trackOnly && !source.VersionDetectionDisallowed
            && SettingBool(settings, "versionDetection", fallback: true))
        {
            var detected = Detection.InstalledAppsService.FindMatchFor(app);
            var realInstalled = detected is { Confidence: >= Detection.InstalledAppsService.MatchConfidence.Strong }
                && detected.Info.DisplayVersion is { Length: > 0 } dv ? dv : null;
            // lib/providers/apps_provider_lifecycle.dart reconcileInstallStatus:
            // adopt the real version when nothing is tracked, then collapse
            // cosmetic differences (leading "v", packaging qualifiers) and
            // adopt latestVersion when the real version is the same release.
            // Without this, "8.9.8.1" vs tag "v8.9.8.1" shows a false update.
            if (detected != null)
            {
                // A Strong+ registry match confirms the install at OS level:
                // record provenance + the exact matched identity for the
                // external-uninstall reconcile (ExternalUninstallService).
                app.InstalledVersionSource = "os";
                app.OsMatchedName = detected.Info.DisplayName;
            }
            if (realInstalled != null && app.InstalledVersion == null)
                app.InstalledVersion = realInstalled;
            var corrected = Versioning.VersionService.ReconcileTrackedVersion(
                app.InstalledVersion, realInstalled, version,
                versionDetectionIsStandard: true,
                naiveStandardVersionDetection: SettingBool(settings, "naiveStandardVersionDetection")
                    || source.NaiveStandardVersionDetection);
            if (corrected != null) app.InstalledVersion = corrected;
        }

        // lib/providers/apps_provider_updates.dart: an update whose release is younger than the
        // minimum update age stays suppressed (release fields keep the current values) so a source
        // that cannot look back to an older release still honors the supply-chain delay.
        var perAppMinAge = SettingString(settings, "minimumUpdateAgeDays") is { } rawAge && int.TryParse(rawAge, out var pAge)
            ? pAge : _settings.MinimumUpdateAgeDays;
        var suppressYoung = currentApp != null
            && AssetFilterService.ShouldSuppressYoungRelease(currentApp.LatestVersion, version, details.ReleaseDate, perAppMinAge);
        if (!suppressYoung)
        {
            app.LatestVersion = version;
            if (currentApp != null)
                app.PreferredAssetIndex = TrackedApp.RemapPreferredIndex(currentApp.AssetUrls, currentApp.PreferredAssetIndex, assetUrls);
            app.AssetUrls = assetUrls;
            // A variant the user picked by hand wins over the positional remap: the same file in the
            // new release is preselected even when the asset list order changed.
            if (!string.IsNullOrEmpty(app.PreferredAssetPattern) && assetUrls.Count > 0)
            {
                var names = assetUrls.Select(a => a.Key).ToList();
                var byPattern = AssetScoringService.BestIndex(names,
                    new AssetPreferences(AssetScoringService.CurrentArch(), LearnedPattern: app.PreferredAssetPattern));
                if (byPattern >= 0 && AssetScoringService.Matches(app.PreferredAssetPattern!, names[byPattern]))
                    app.PreferredAssetIndex = byPattern;
            }
            app.OtherAssetUrls = details.AllAssetUrls;
            app.ReleaseDateUs = details.ReleaseDate is { } rd2 ? TrackedApp.ToMicroseconds(rd2) : null;
            app.ChangeLog = details.ChangeLog;
            app.ReleaseUrl = source.ChangeLogPageFromStandardUrl(standardUrl) ?? standardUrl + "/releases";
        }
        app.IsArchived = details.IsArchived;
        app.NewerReleasesFilteredOut = details.NewerReleasesFilteredOut;
        app.LastUpdateCheckUs = TrackedApp.ToMicroseconds(DateTimeOffset.Now);
        app.ConsecutiveFailedChecks = 0;
        app.LastCheckError = null;
        if (currentApp == null) app.AdditionalSettingsJson = JsonSerializer.Serialize(settings);
        if (!suppressYoung && (app.LatestVersionChangedAtUs == null || currentApp?.LatestVersion != version))
            app.LatestVersionChangedAtUs = TrackedApp.ToMicroseconds(DateTimeOffset.Now);
        return app;
    }

    /// Windows CPU architectures in priority order (device arch first).
    public static IReadOnlyList<string> CurrentArches()
    {
        return System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.X64 => new[] { "x64", "arm64", "x86" },
            System.Runtime.InteropServices.Architecture.Arm64 => new[] { "arm64", "x64", "x86" },
            _ => new[] { "x86", "x64", "arm64" },
        };
    }

    /// Temp ID placeholder for not-yet-installed apps (sha256 prefix), as upstream.
    public static string GenerateTempId(string standardUrl)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(standardUrl));
        return Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 12);
    }

    /// Ports applyMinAgeSuppression from utils/min_update_age.dart.
    public static void ApplyMinAgeSuppression(TrackedApp currentApp, TrackedApp fetchedApp)
    {
        fetchedApp.LatestVersion = currentApp.LatestVersion;
        fetchedApp.ReleaseDateUs = currentApp.ReleaseDateUs;
        fetchedApp.ChangeLog = currentApp.ChangeLog;
        fetchedApp.ReleaseUrl = currentApp.ReleaseUrl;
        fetchedApp.AssetUrls = currentApp.AssetUrls;
    }

    public bool IsAppUpdateable(TrackedApp app) =>
        !IsLegacyUnsupported(app) &&
        SelfUpdate.IsUpdateable(app, _settings.HideDowngrades);
}
