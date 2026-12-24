using System.Diagnostics;
using ObtainiumPC.Models;
using ObtainiumPC.Sources;

namespace ObtainiumPC.Services.Download;

public sealed record DownloadResult(string Path, bool Installable, DownloadService.ChecksumStatus Checksum, AppSourceBase? Source, bool Extractable = false, string? SignatureWarning = null);

/// <summary>
/// The download pipeline for one tracked app and one chosen asset, independent of any page:
/// fetch (with progress, cancel and the release checksum), then launch the installer and
/// check the installed version on its own. Pages and the one-click Retry share it.
/// </summary>
public static class DownloadCoordinator
{
    /// True only when the URL's real host is GitHub (never a lookalike such as github.com.evil.com
    /// or a URL that merely contains the text in its query), so the PAT is not sent elsewhere.
    public static bool IsGitHubHost(string url) => DownloadService.IsGitHubHost(url);

    /// Test seam for the UI smoke runs only: when OBTAINIUM_PC_PHASE_HOLD_MS is set (capped at 10 s), each
    /// post-transfer phase is held that long so its status can be observed. Unset in normal use.
    private static readonly int PhaseHoldMs = int.TryParse(Environment.GetEnvironmentVariable("OBTAINIUM_PC_PHASE_HOLD_MS"), out var ms) ? Math.Clamp(ms, 0, 10000) : 0;
    private static Task HoldPhaseForTest() => PhaseHoldMs > 0 ? Task.Delay(PhaseHoldMs) : Task.CompletedTask;

    public static async Task<DownloadResult> FetchAsync(TrackedApp app, KeyValuePair<string, string> asset,
        DownloadEntry entry, IProgress<(long Received, long? Total)>? ui = null)
    {
        entry.Tag = app; entry.Asset = asset;
        var url = asset.Value;
        SourceCatalog.TryResolve(app.Url, App.Settings, out var source);
        if (source != null) url = await source.AssetUrlPrefetchModifierAsync(url, app.Url, app.AdditionalSettings).ConfigureAwait(false);
        // The GitHub PAT is only attached to GitHub asset requests.
        var pat = IsGitHubHost(url) ? App.Settings.GitHubPersonalAccessToken : null;
        var headers = source?.GetDownloadRequestHeaders(url, app.Url, app.AdditionalSettings);
        var checksum = DownloadService.ChecksumStatus.NoChecksumPublished;
        // The release SHA-256 is checked on the .part file, before it can replace an earlier good download.
        Func<string, Task> checksumCheck = async part =>
        {
            entry.SetPhase("Checking the file...");
            await HoldPhaseForTest().ConfigureAwait(false);
            checksum = await DownloadService.VerifyAgainstReleaseChecksumAsync(part, asset.Key, app.AssetUrls.Concat(app.OtherAssetUrls)).ConfigureAwait(false);
        };
        // Reports arrive on the download thread; the registry throttles to a few per second, and the
        // page callback is only invoked for those (a Progress<> would post every chunk to the UI thread).
        var progress = new DirectProgress<(long Received, long? Total)>(p =>
        {
            if (DownloadRegistry.Report(entry, p.Received, p.Total)) ui?.Report(p);
        });
        var path = await new DownloadService().DownloadAsync(url, asset.Key, progress, pat, headers, verifyBeforePromote: checksumCheck, subFolder: app.Id, ct: entry.Token).ConfigureAwait(false);
        // Authenticode: an installer signed by a different publisher than the release the user
        // already has is worth a warning before it runs.
        var signature = Security.AuthenticodeService.Verify(path);
        var signatureWarning = Security.AuthenticodeService.ChangeWarning(
            app.LastVerifiedSignerThumbprint, app.LastVerifiedPublisher, signature);
        Logging.AppLogger.Info($"Signature for {asset.Key} of {app.FinalName}: {Security.AuthenticodeService.Describe(signature)}"
            + (signatureWarning != null ? " (SIGNER CHANGED)" : ""));
        if (signatureWarning != null) Logging.AppLogger.Warn($"Signer change for {app.FinalName}: {signatureWarning}");
        // The recorded signer only moves forward on a verified signature that did not change.
        if (signature.State == Security.SignatureState.Verified && signatureWarning == null && signature.HasSigner)
        {
            app.LastVerifiedSignerThumbprint = signature.Thumbprint;
            app.LastVerifiedPublisher = signature.Publisher;
        }
        var finalSize = new FileInfo(path).Length;
        entry.ReportFinal(finalSize, finalSize);
        entry.SetPhase("Saving...");
        await HoldPhaseForTest().ConfigureAwait(false);
        Logging.AppLogger.Info($"Download {asset.Key} for {app.FinalName}: SHA-256 {(checksum == DownloadService.ChecksumStatus.Verified ? "verified against the release checksum" : "NOT verified (" + checksum + ")")}");
        app.RecordAssetSize(new FileInfo(path).Length, asset.Value);
        var saveClock = System.Diagnostics.Stopwatch.StartNew();
        await App.SaveAppsAsync().ConfigureAwait(false);
        Logging.AppLogger.Info($"Download of {asset.Key}: apps saved in {saveClock.ElapsedMilliseconds} ms");
        if (BatchDownloadPlanner.ShouldLaunchInstaller(source?.SupportsInstall, asset.Key)) { entry.SetPhase("Opening the installer..."); await HoldPhaseForTest().ConfigureAwait(false); }
        return new DownloadResult(path, BatchDownloadPlanner.ShouldLaunchInstaller(source?.SupportsInstall, asset.Key), checksum, source,
            SignatureWarning: signatureWarning,
            Extractable: BatchDownloadPlanner.ShouldExtractArchive(source?.SupportsInstall, asset.Key)
                && AssetFilterService.HasNoInstallerAsset(app.AssetUrls.Concat(app.OtherAssetUrls).Select(a => a.Key))
                // Reading the archive header is file I/O: keep it off the UI thread.
                && await Task.Run(() => ZipExtractionService.Classify(path)).ConfigureAwait(false) == ZipExtractionService.ArchiveKind.PortableApp);
    }

    /// Portable apps (.zip): extracts to "C:\Obtainium\<zip name>\" and records the release as installed.
    /// There is no installer to watch, so the app is marked installed directly (source "manual", like Mark as updated).
    public static async Task<ExtractionResult> ExtractAsync(TrackedApp app, DownloadEntry entry, string zipPath)
    {
        EnsurePortableAppClosed(app);
        entry.SetPhase("Extracting...");
        var result = await ZipExtractionService.ExtractAsync(zipPath, ct: entry.Token, ownerId: app.Id, folderName: app.FinalName).ConfigureAwait(false);
        app.ExtractedPath = result.Folder;
        if (!string.IsNullOrEmpty(app.LatestVersion)) app.InstalledVersion = app.LatestVersion;
        app.InstalledVersionSource = "manual";
        app.OsMatchedName = null;
        await App.SaveAppsAsync().ConfigureAwait(false);
        Updates.BackgroundUpdateService.Instance.NotifyAppsChanged();
        Logging.AppLogger.Info($"Extracted {Path.GetFileName(zipPath)} for {app.FinalName} to {result.Folder} ({result.FileCount} files)");
        ApplyPortableIntegration(app, result.Folder);
        return result;
    }

    /// Launches the installer and, for every app but ourselves (our own installer closes this app),
    /// starts the independent installed-version check that finishes the job's state.
    public static void LaunchInstaller(TrackedApp app, DownloadEntry entry, string path, bool watch = true)
    {
        var launchClock = System.Diagnostics.Stopwatch.StartNew();
        var plan = PlanSilentInstall(app, path);
        var proc = DownloadService.OpenInstaller(path, plan);
        Logging.AppLogger.Info($"Installer {Path.GetFileName(path)} opened {(plan == null ? "interactively" : $"silently ({plan.Kind})")} for {app.FinalName} in {launchClock.ElapsedMilliseconds} ms (process {(proc == null ? "none" : proc.Id.ToString())})");
        if (watch && !Updates.SelfUpdate.IsSelf(app)) _ = WatchInstallAsync(app, entry, proc);
        else proc?.Dispose(); // nothing watches this handle: dispose it here or it leaks
    }

    /// The silent plan for this install, or null when the user has not opted in (interactive is the default).
    internal static SilentInstallPlan? PlanSilentInstall(TrackedApp app, string path)
    {
        try
        {
            var allowed = SilentInstallPolicy.IsAllowed(App.Settings.AllowSilentInstalls, app.GetSettingString(SilentInstallPolicy.PerAppSettingKey));
            if (!allowed) return null;
            var plan = SilentInstallPolicy.Plan(true, InstallerKindDetector.DetectFile(path), path, app.GetSettingString(SilentInstallPolicy.PerAppArgumentsKey));
            if (plan != null) Logging.AppLogger.Info($"Silent install for {app.FinalName}: {plan.Kind} via {plan.FileName} {plan.Arguments}".TrimEnd());
            return plan;
        }
        catch (Exception ex)
        {
            Logging.AppLogger.Warn("Silent install planning failed; opening the installer interactively", ex);
            return null;
        }
    }

    private static readonly SemaphoreSlim InstallerGate = new(1, 1);

    /// Bulk installs: one installer at a time. Parallel downloads finish together, and several
    /// installers at once collide (MSI error 1618, stacked UAC prompts). Waits until the previous
    /// installer exits (at most 30 minutes), then opens this one.
    public static async Task LaunchInstallerQueuedAsync(TrackedApp app, DownloadEntry entry, string path)
    {
        await InstallerGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var proc = DownloadService.OpenInstaller(path, PlanSilentInstall(app, path));
            // The queue waits on the process below, so it (not the watcher) disposes the handle.
            if (!Updates.SelfUpdate.IsSelf(app)) _ = WatchInstallAsync(app, entry, proc, disposeProcess: false);
            try
            {
                if (proc != null)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
                    try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); } catch { /* timed out or already gone: next one may start */ }
                }
            }
            finally { try { proc?.Dispose(); } catch { } }
        }
        finally { InstallerGate.Release(); }
    }

    internal static async Task WatchInstallAsync(TrackedApp app, DownloadEntry entry, Process? proc, bool quick = false, bool disposeProcess = true)
    {
        var expected = app.LatestVersion; var previous = app.InstalledVersion;
        var deadline = DateTimeOffset.Now.AddMinutes(quick ? 0.4 : 15);
        var lastResult = InstallCheckResult.NotDetected; string? lastDetected = null;
        DateTimeOffset? endedAt = null; int? exit = null;
        try
        {
            while (DateTimeOffset.Now < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                if (endedAt == null && proc != null)
                {
                    try { if (proc.HasExited) { endedAt = DateTimeOffset.Now; exit = proc.ExitCode; } } catch { endedAt = DateTimeOffset.Now; }
                }
                string? detected = null; string? matchedKey = null;
                try
                {
                    Detection.InstalledAppsService.InvalidateCache();
                    var match = Detection.InstalledAppsService.FindMatchFor(app);
                    if (match is { Confidence: >= Detection.InstalledAppsService.MatchConfidence.Strong }) { detected = match.Info.DisplayVersion; matchedKey = match.Info.KeyName; }
                }
                catch { /* registry read failed: treated as not detected */ }
                lastDetected = detected;
                lastResult = InstallCheck.Evaluate(detected, expected, previous);
                Logging.AppLogger.Info($"Install check for {app.FinalName}: detected='{detected}' expected='{expected}' previous='{previous}' -> {lastResult}");
                if (lastResult == InstallCheckResult.Confirmed)
                {
                    app.InstalledVersionSource = "os";
                    if (!string.IsNullOrEmpty(matchedKey)) app.SetSetting(Detection.InstalledAppsService.InstalledKeySetting, matchedKey);
                    // Confirmed means the detected version equals the release modulo cosmetics ("1.0.1" vs "v1.0.1"). Store the
                    // release's own string so installed == latest exactly (the update button compares strings); writing the raw
                    // detected value here could overwrite a reconciled "v1.0.1" with "1.0.1" and re-enable Update (ui-smoke 40614475940).
                    app.InstalledVersion = !string.IsNullOrEmpty(expected) ? expected : detected;
                    await App.SaveAppsAsync().ConfigureAwait(false);
                    Updates.BackgroundUpdateService.Instance.NotifyAppsChanged();
                    entry.SetState(DownloadState.Installed, "version " + detected + " confirmed");
                    PruneOldInstallers(app);
                    return;
                }
                // Installers that hand over to a child process exit early: allow a grace period after the exit.
                if (endedAt != null && DateTimeOffset.Now - endedAt > TimeSpan.FromSeconds(30)) break;
                // No process handle to watch: give up after 5 minutes instead of 15.
                if (proc == null && !quick && DateTimeOffset.Now > deadline.AddMinutes(-10)) break;
            }
        }
        catch (Exception ex) { Logging.AppLogger.Warn("install check failed", ex); }
        finally { if (disposeProcess) { try { proc?.Dispose(); } catch { } } }
        entry.SetState(DownloadState.InstallUnconfirmed, InstallCheck.UnconfirmedMessage(lastResult, lastDetected, exit, endedAt != null));
    }

    /// Retention: after a confirmed install, drop installers beyond the user's keep count.
    private static void PruneOldInstallers(TrackedApp app)
    {
        try
        {
            var folder = Path.Combine(DownloadService.DownloadDir, DownloadService.Sanitize(app.Id));
            var deleted = DownloadCacheService.Prune(folder, App.Settings.KeepLastVersionsCount);
            if (deleted.Count > 0)
                Logging.AppLogger.Info($"Retention: removed {deleted.Count} older installer(s) for {app.FinalName}");
        }
        catch (Exception ex) { Logging.AppLogger.Warn("Installer retention failed", ex); }
    }

    /// A portable app cannot be updated or removed while its own program is running: the files are locked
    /// and a half-moved folder rolls the update back. The user is told to close it first.
    private static void EnsurePortableAppClosed(TrackedApp app)
    {
        try
        {
            if (string.IsNullOrEmpty(app.ExtractedPath) || !Directory.Exists(app.ExtractedPath)) return;
            var running = PortableLockCheck.BlockingProcesses(app.ExtractedPath);
            if (running.Count == 0) return;
            var names = string.Join(", ", running.Select(p => p.ProcessName).Distinct(StringComparer.OrdinalIgnoreCase));
            throw new IOException($"{names} is running from {app.ExtractedPath}. Close it, then try again.");
        }
        catch (IOException) { throw; }
        catch (Exception ex) { Logging.AppLogger.Warn("Could not check for running portable processes", ex); }
    }

    /// Applies the user's optional Windows integration after a portable app was extracted.
    private static void ApplyPortableIntegration(TrackedApp app, string folder)
    {
        try
        {
            var exe = PortableIntegrationService.PrimaryExecutable(folder, app.FinalName);
            if (app.GetSettingBool(PortableIntegrationService.StartMenuShortcutKey) && exe != null)
                PortableIntegrationService.CreateStartMenuShortcut(app.FinalName, exe);
            if (app.GetSettingBool(PortableIntegrationService.ShimsKey) && exe != null)
            {
                var shims = PortableIntegrationService.ShimsFolder(PortableIntegrationService.RootFor(folder));
                var written = PortableIntegrationService.CreateShims(shims, Path.GetDirectoryName(exe) ?? folder,
                    PortableIntegrationService.CliExecutables(folder, exe));
                if (written.Count > 0) PortableIntegrationService.AddToUserPath(shims);
            }
        }
        catch (Exception ex) { Logging.AppLogger.Warn("Portable integration failed", ex); }
    }

    /// Removes a portable app: its Start Menu shortcut, its shims, then the extracted folder.
    /// Refused while the app is running. Returns true when the app is gone.
    public static async Task<bool> UninstallPortableAsync(TrackedApp app)
    {
        var folder = app.ExtractedPath;
        if (string.IsNullOrEmpty(folder)) return false;
        var running = PortableLockCheck.BlockingProcesses(folder);
        if (running.Count > 0)
        {
            Logging.AppLogger.Warn($"Uninstall of {app.FinalName} refused: {string.Join(", ", running.Select(p => p.ProcessName))} is running");
            return false;
        }
        PortableIntegrationService.RemoveIntegration(app.FinalName, folder);
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
        catch (Exception ex)
        {
            Logging.AppLogger.Warn("Could not delete the portable app folder", ex);
            return false;
        }
        app.ExtractedPath = null;
        app.InstalledVersion = null;
        app.InstalledVersionSource = null;
        app.OsMatchedName = null;
        await App.SaveAppsAsync().ConfigureAwait(false);
        Updates.BackgroundUpdateService.Instance.NotifyAppsChanged();
        Logging.AppLogger.Info($"Portable app {app.FinalName} removed from {folder}");
        return true;
    }

    /// One-click rollback: opens the retained older installer for the app, if the cache still holds it.
    public static bool Rollback(TrackedApp app)
    {
        var candidate = RollbackCandidate(app);
        if (candidate == null) return false;
        var entry = DownloadRegistry.TryBegin(app.Id, Path.GetFileName(candidate.Path), app.FinalName);
        if (entry == null) return false;
        try
        {
            LaunchInstaller(app, entry, candidate.Path);
            Logging.AppLogger.Info($"Rollback installer for {app.FinalName} opened from {candidate.Path}");
            return true;
        }
        catch (Exception ex)
        {
            Logging.AppLogger.Warn("Rollback installer could not be opened", ex);
            entry.SetState(DownloadState.Failed, "could not open the retained installer");
            return false;
        }
    }

    /// The retained installer a rollback would use, if any (older than the file this release needs).
    public static RetainedInstaller? RollbackCandidate(TrackedApp app)
    {
        try
        {
            var folder = Path.Combine(DownloadService.DownloadDir, DownloadService.Sanitize(app.Id));
            var current = app.AssetUrls.Count > 0 && app.PreferredAssetIndex >= 0 && app.PreferredAssetIndex < app.AssetUrls.Count
                ? DownloadService.Sanitize(app.AssetUrls[app.PreferredAssetIndex].Key)
                : null;
            return DownloadCacheService.PreviousInstaller(DownloadCacheService.ListInstallers(folder), current);
        }
        catch (Exception ex)
        {
            Logging.AppLogger.Warn("Rollback candidate lookup failed", ex);
            return null;
        }
    }

    /// "Check again" on an unconfirmed job: a short fresh look at the installed version.
    public static void CheckAgain(DownloadEntry entry)
    {
        if (entry.Tag is not TrackedApp app) return;
        entry.SetState(DownloadState.InstallerOpened, null);
        _ = WatchInstallAsync(app, entry, null, quick: true);
    }

    /// One-click Retry of a failed or cancelled job: starts over from zero for the same app and file.
    public static async Task RetryAsync(DownloadEntry old)
    {
        if (old.Tag is not TrackedApp app || old.Asset is not { } asset) return;
        var entry = DownloadRegistry.TryBegin(app.Id, asset.Key, app.FinalName);
        if (entry == null) return;
        var outcome = DownloadState.Failed; string? message = null;
        try
        {
            var r = await FetchAsync(app, asset, entry).ConfigureAwait(false);
            if (r.Installable) { outcome = DownloadState.InstallerOpened; LaunchInstaller(app, entry, r.Path); }
            else if (r.Extractable)
            {
                var ex = await ExtractAsync(app, entry, r.Path).ConfigureAwait(false);
                outcome = DownloadState.Installed; message = "extracted to " + ex.Folder;
            }
            else outcome = DownloadState.Saved;
        }
        catch (OperationCanceledException) when (entry.CancelRequested) { outcome = DownloadState.Cancelled; message = "Cancelled - partial file removed"; }
        catch (Exception ex) { outcome = DownloadState.Failed; message = Localization.SourceErrorText.Describe(ex, Localization.Loc.T); Logging.AppLogger.Warn("retry failed", ex); }
        finally { DownloadRegistry.End(entry, outcome, message); }
    }
}
