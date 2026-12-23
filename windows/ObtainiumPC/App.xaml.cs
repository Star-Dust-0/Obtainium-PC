using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using ObtainiumPC.Models;
using ObtainiumPC.Services.Settings;
using ObtainiumPC.Services.Store;
using ObtainiumPC.Services.Updates;

namespace ObtainiumPC
{
    public partial class App : Application
    {
        private Window? _window;

        public static Window? MainWindowInstance { get; private set; }

        public static AppSettings Settings { get; private set; } = new AppSettings();

        static App()
        {
            // Services.Http.ObtainiumHttp reads the pinning flag through this
            // provider so the pure-logic test project compiles without App.
            Services.Http.ObtainiumHttp.PinningEnabled = () => Settings.EnableCertificatePinning;
        }
        public static AppStore Store { get; private set; } = new AppStore();
        public static AppUpdateService Updater { get; private set; } = new AppUpdateService(Settings);
        private static readonly Services.Store.TrackedAppList AppList = new();
        public static List<TrackedApp> TrackedApps { get => AppList.Items; private set => AppList.Items = value; }
        public static bool Initialized { get; private set; }

        /// An obtainium:// link delivered before the shell finished init.
        public static string? PendingDeepLink { get; set; }

        public App()
        {
            this.InitializeComponent();
            // Land crashes in logs.jsonl so CI smoke artifacts carry the
            // exception; the store is write-guarded, this cannot recurse.
            this.UnhandledException += (sender, e) =>
                Services.Logging.AppLogger.Error("unhandled exception", e.Exception);
        }

        protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            // Single instance (upstream Android is inherently single-instance):
            // a second launch - including an obtainium:// shell open - hands
            // its activation to the running instance and exits, so two
            // processes never race the apps/settings stores.
            var keyInstance = Microsoft.Windows.AppLifecycle.AppInstance.FindOrRegisterForKey("ObtainiumPC");
            if (!keyInstance.IsCurrent)
            {
                var activation = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
                await keyInstance.RedirectActivationToAsync(activation);
                System.Diagnostics.Process.GetCurrentProcess().Kill();
                return;
            }
            Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().Activated += (_, a) =>
            {
                (MainWindowInstance as MainWindow)?.RestoreFromSecondLaunch();
                if (a.Kind == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.Launch
                    && a.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch)
                    EnqueueDeepLink(launch.Arguments);
            };
            EnqueueDeepLink(args.Arguments);
            _window = new MainWindow();
            MainWindowInstance = _window;
            Services.Notifications.Notifier.Initialize(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
            _window.Activate();
            // Started by the sign-in entry ("--minimized"): go to the tray instead of the screen.
            if (Services.Settings.StartupRegistration.StartedMinimized(Environment.GetCommandLineArgs())
                && _window is MainWindow startedWindow)
                startedWindow.StartHiddenToTray();
        }

        /// Routes an obtainium:// link from a command line to the shell once
        /// init has finished; stashes it as pending otherwise.
        public static void EnqueueDeepLink(string? commandLine)
        {
            if (!Services.DeepLinkService.TryExtractLink(commandLine, out var link)) return;
            if (MainWindowInstance is MainWindow mw && Initialized)
                mw.DispatcherQueue.TryEnqueue(() => _ = mw.HandleDeepLinkAsync(link));
            else
                PendingDeepLink = link;
        }

        private static Task? _initTask;

        /// Concurrent callers (every page, the background check, a deep link) share one initialization.
        /// The old guard let two runs overlap: both loaded the store and both subscribed Loc.Changed.
        public static Task InitAsync() => _initTask ??= InitCoreAsync();

        private static async Task InitCoreAsync()
        {
            if (Initialized) return;
            Settings = AppSettings.Load();
            Services.Localization.Loc.Language = Settings.Language;
            Services.Localization.Loc.Changed += () =>
            {
                Settings.Language = Services.Localization.Loc.Language;
                Settings.Save();
                if (MainWindowInstance is MainWindow mw)
                    mw.DispatcherQueue.TryEnqueue(() => mw.ApplyLocalization());
            };
            // The GitHub ETag cache persists only in the real app (never in unit-test processes).
            Services.Store.EtagStore.EnablePersistence();
            // Phase 5 soak hook: only with OBTAINIUM_DIAG=1, writes diag.txt after a forced GC.
            Services.Diagnostics.MemoryProbe.StartIfRequested();
            // Packaged apps (MSIX/AppX) are read through WinRT by the app; the service itself stays pure.
            Services.Detection.InstalledAppsService.MsixReaderOverride ??= Services.Detection.MsixPackageReader.List;
            Store = new AppStore();
            Updater = new AppUpdateService(Settings);
            Services.Logging.AppLogger.PurgeOld();
            TrackedApps = await Store.LoadAsync();
            HandleFirstRun();
            if (Services.Updates.SelfUpdate.MigrateOwnRecord(TrackedApps)) _ = SaveAppsAsync();
            ReconcileExternalUninstalls();
            Initialized = true;
        }

        /// Visible description of unreadable stored data (null when everything loaded).
        /// Shown once at startup; the unreadable originals are kept and saves to them are blocked.
        public static string? StorageProblem()
        {
            var parts = new List<string>();
            if (Store != null && Store.LastLoadFailed)
                parts.Add(Services.Localization.Loc.T("The apps list could not be read.") + (Store.LastLoadBackupPath != null ? "\n" + Services.Localization.Loc.T("A copy was kept at:") + " " + Store.LastLoadBackupPath : ""));
            if (AppSettings.LoadFailed)
                parts.Add(Services.Localization.Loc.T("The settings file could not be read.") + (AppSettings.LoadBackupPath != null ? "\n" + Services.Localization.Loc.T("A copy was kept at:") + " " + AppSettings.LoadBackupPath : ""));
            if (parts.Count == 0) return null;
            return string.Join("\n\n", parts) + "\n\n" + Services.Localization.Loc.T("The original files were kept untouched and changes will not be saved this session. Fix or restore the file, then restart the app.");
        }

        // lib/main.dart first-run handling: register Obtainium-PC itself so it
        // updates through its own pipeline (see SelfUpdate).
        private static void HandleFirstRun()
        {
            try
            {
                if (Settings.FirstRunHandled) return;
                string? osName = null;
                try
                {
                    osName = Services.Detection.InstalledAppsService.ListInstalledApps()
                        .FirstOrDefault(i => string.Equals(i.DisplayName, Services.Updates.SelfUpdate.OwnName,
                            StringComparison.OrdinalIgnoreCase))?.DisplayName;
                }
                catch { }
                var added = Services.Updates.SelfUpdate.EnsureTracked(
                    TrackedApps, Services.Updates.SelfUpdate.RunningVersion(), osName);
                Settings.FirstRunHandled = true;
                Settings.Save();
                if (added != null) _ = SaveAppsAsync();
            }
            catch (Exception ex)
            {
                Services.Logging.AppLogger.Warn("first-run self registration failed", ex);
            }
        }

        // lib/providers/apps_provider_lifecycle.dart reconcileInstallStatus at
        // app load: a tracked app whose OS-confirmed install verifiably
        // disappeared from the registry gets its recorded installedVersion
        // cleared (it renders as not-installed again). Conservative Windows
        // rules live in ExternalUninstallService; a partial/failed probe or
        // any ambiguity preserves the recorded state. The destructive
        // upstream half (removeOnExternalUninstall deleting the tracking
        // record) is intentionally NOT implemented.
        private static void ReconcileExternalUninstalls()
        {
            try
            {
                var probe = Services.Detection.InstalledAppsService.ProbeInstalledApps();
                if (!probe.AllHivesRead) return; // incomplete probe proves nothing
                bool DetectionAllowed(Models.TrackedApp app)
                {
                    if (app.GetSettingBool("trackOnly")) return false;
                    if (!app.GetSettingBool("versionDetection", true)) return false;
                    try
                    {
                        if (Sources.SourceCatalog.TryResolve(app.Url, Settings, out var src)
                            && src is { VersionDetectionDisallowed: true }) return false;
                    }
                    catch { return false; }
                    return true;
                }
                var names = probe.Apps.Select(a => a.DisplayName).ToList();
                // Re-adoption before clearing: a renamed/updated install keeps
                // the app installed under a new DisplayName; only a Strong+
                // match counts (same tiers as detection).
                // Unambiguous identity only: an exact display name can still
                // collide across publishers, so when the tracked author is
                // known the entry's publisher must match it (conflicting or
                // missing publisher evidence retains the prior identity);
                // with an unknown author only a unique Exact match qualifies.
                // FindMatch itself returns null whenever multiple candidates
                // stay tied after publisher disambiguation.
                string? FindCurrentMatch(Models.TrackedApp app)
                {
                    var m = Services.Detection.InstalledAppsService.FindMatchFor(app, probe.Apps);
                    if (m == null) return null;
                    if (!string.IsNullOrWhiteSpace(app.Author))
                    {
                        if (m.Info.Publisher == null) return null;
                        if (!Services.Detection.InstalledAppsService.NormalizeName(m.Info.Publisher)
                                .Contains(Services.Detection.InstalledAppsService.NormalizeName(app.Author)))
                            return null;
                        return m.Info.DisplayName;
                    }
                    return m.Confidence == Services.Detection.InstalledAppsService.MatchConfidence.Exact
                        ? m.Info.DisplayName : null;
                }
                var results = Services.Detection.ExternalUninstallService
                    .Reconcile(TrackedApps, names, DetectionAllowed, FindCurrentMatch);
                if (results.Count == 0) return;
                foreach (var r in results)
                {
                    var app = TrackedApps.First(a => a.Id == r.Id);
                    if (r.Action == Services.Detection.ExternalUninstallService.ReconcileAction.Readopt)
                    {
                        Services.Logging.AppLogger.Info(
                            $"Install identity changed for {app.FinalName} ({app.Id}): re-adopted '{r.NewMatchedName}'");
                        app.OsMatchedName = r.NewMatchedName;
                    }
                    else
                    {
                        // SuspectedGone: registry absence is not proof of
                        // uninstall. The recorded install state is preserved;
                        // only the suspicion is logged.
                        Services.Logging.AppLogger.Warn(
                            $"Recorded install for {app.FinalName} ({app.Id}) not found in the registry; recorded state preserved (absence is not proof of uninstall)");
                    }
                }
                _ = SaveAppsAsync();
            }
            catch (Exception ex)
            {
                // A reconcile failure must never touch recorded state.
                Services.Logging.AppLogger.Error("External-uninstall reconcile failed", ex);
            }
        }

        // Structural changes and every off-thread read go through TrackedAppList (lock never held across awaits).
        public static List<TrackedApp> SnapshotApps() => AppList.Snapshot();
        public static TrackedApp? TryAddApp(TrackedApp app) => AppList.TryAdd(app);
        public static bool UpsertApp(TrackedApp app) => AppList.Upsert(app);
        public static bool RemoveApp(TrackedApp app) => AppList.Remove(app);

        public static async Task SaveAppsAsync()
        {
            await Store.SaveAsync(SnapshotApps());
            ScheduleAutoExport();
        }

        // lib/providers/apps_provider.dart scheduleAutoExport: a 2s debounce
        // coalesces bursts of saves into one apps-only export file.
        private static System.Threading.Timer? _autoExportTimer;
        private static readonly object AutoExportGate = new();

        public static void ScheduleAutoExport()
        {
            if (!Settings.AutoExportOnChanges || string.IsNullOrEmpty(Settings.AutoExportPath)) return;
            lock (AutoExportGate)
            {
                _autoExportTimer?.Dispose();
                _autoExportTimer = new System.Threading.Timer(_ =>
            {
                try
                {
                    // Upstream auto-export uses the persisted exportSettings
                    // level (apps_provider_import_export.dart generateExportJSON);
                    // AppStore.Export strips credentials below level 2.
                    // Credentials are stripped unless the user turned on "Include credentials in exports".
                    var level = Settings.ExportIncludeCredentials ? 2 : 1;
                    System.Collections.Generic.Dictionary<string, object?>? settings = null;
                    {
                        var el = System.Text.Json.JsonSerializer.SerializeToElement(Settings);
                        settings = el.EnumerateObject().Where(p => p.Name != nameof(Services.Settings.AppSettings.ExportIncludeCredentials)).ToDictionary(p => p.Name, p => (object?)p.Value);
                    }
                    var json = Services.Store.AppStore.Export(SnapshotApps(), settings, level, Services.Updates.SelfUpdate.RunningVersion(), complete: level >= 2);
                    Services.Store.AppStore.WriteFileAtomic(Settings.AutoExportPath!, json);
                }
                catch (Exception ex)
                {
                    Services.Logging.AppLogger.Warn("Auto-export failed", ex);
                }
            }, null, 2000, System.Threading.Timeout.Infinite);
            }
        }
    }
}
