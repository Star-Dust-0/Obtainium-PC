using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using ObtainiumPC.Models;
using ObtainiumPC.Sources;
using ObtainiumPC.Services.Download;

namespace ObtainiumPC.Pages
{
    /// lib/pages/apps.dart _getGroupCollapsibleTile: header row for a
    /// category/source group; click toggles collapse (per-session state).
    public sealed class GroupHeaderRow
    {
        public GroupHeaderRow(string? key, string title, int count, bool expanded)
        {
            Key = key; Title = title; Count = count; Expanded = expanded;
        }

        public string? Key { get; }
        public string Title { get; }
        public int Count { get; }
        public bool Expanded { get; }
        // Upstream plural('apps', n) via easy_localization plural forms.
        public string CountText => Services.Localization.Loc.Plural("{} Apps", Count);
        public string ChevronGlyph => Expanded ? "\uE70D" : "\uE76C";
    }

    public sealed class AppsRowTemplateSelector : DataTemplateSelector
    {
        public DataTemplate? AppTemplate { get; set; }
        public DataTemplate? GroupTemplate { get; set; }
        protected override DataTemplate? SelectTemplateCore(object item) =>
            item is GroupHeaderRow ? GroupTemplate : AppTemplate;
    }

    public sealed class AppRow
    {
        public AppRow(TrackedApp app, bool hasUpdate, bool healthFlagged)
        {
            App = app;
            HasUpdate = hasUpdate;
            HealthFlagged = healthFlagged;
        }

        // lib/components/app_list_tile.dart AppTileMetrics: compact trims
        // vertical padding + icon, dense removes padding.
        public void ApplyDensity(string density)
        {
            RowPadding = density == "dense" ? new Thickness(12, 2, 12, 2)
                : density == "compact" ? new Thickness(12, 6, 12, 6)
                : new Thickness(12, 12, 12, 12);
            IconSize = density == "compact" ? 18 : 22;
        }

        public Thickness RowPadding { get; private set; } = new Thickness(12);
        public double IconSize { get; private set; } = 22;
        public double IconBox => IconSize + 10;
        public Microsoft.UI.Xaml.Media.ImageSource? IconSource => Services.AppIconService.Source(App);

        public TrackedApp App { get; }
        public bool HasUpdate { get; }
        public bool HealthFlagged { get; }

        public string Title => App.FinalName;

        public string Subtitle
        {
            get
            {
                // app_list_tile.dart installedVersionText: the arrow form
                // appears only when installed != latest; at parity the
                // installed version shows alone.
                var installed = App.InstalledVersion ?? Services.Localization.Loc.T("not installed");
                var latest = App.LatestVersion;
                var versionText = App.InstalledVersion != null && latest != null && !Services.Updates.SelfUpdate.VersionsMatch(App)
                    ? $"{installed} -> {latest}"
                    : installed;
                return $"{App.FinalAuthor}  -  {versionText}";
            }
        }

        public string CategoriesText =>
            App.Categories.Count > 0 ? string.Join("  -  ", App.Categories) : "";

        public Visibility CategoriesVisibility =>
            App.Categories.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        public string Status
        {
            get
            {
                if (App.Disabled) return "Tracking disabled";
                if (HealthFlagged) return "Update-health issue";
                // A failed check wins over a stale known latest, same as
                // AppsSummaryText.Classify: the true state is uncertain, so the
                // row must not promise "Update available" while the summary
                // counts it as failed. The stale latest stays visible in the
                // version subtitle as last-known state, not a fresh check.
                if (App.ConsecutiveFailedChecks > 0) return Services.Updates.CheckFailureText.Format(App.ConsecutiveFailedChecks, App.LastCheckError, Services.Localization.Loc.T);
                if (HasUpdate) return Services.Localization.Loc.T("Update available");
                return "";
            }
        }

        public Visibility StatusVisibility =>
            string.IsNullOrEmpty(Status) ? Visibility.Collapsed : Visibility.Visible;
    }

    public sealed partial class AppsPage : Page
    {
        public ObservableCollection<object> Rows { get; } = new();
        private readonly HashSet<string?> _collapsedGroups = new();
        private bool _collapseInitDone;

        public AppsPage()
        {
            this.InitializeComponent();
            PageCacheRegistry.Register(this);
            Loaded += (_, _) => Services.Localization.Localizer.Apply(this);
            // Safety net: the page can be unloaded without OnNavigatedFrom in the split view.
            Unloaded += (_, _) =>
            {
                Services.Updates.BackgroundUpdateService.Instance.AppsUpdated -= OnAppsUpdated;
                _searchDebounce?.Stop();
                DetachDetailPane();
            };
            SyncLayoutItems();
            // No DetailFrame.Navigated -> ReloadRows here: every click in the split view rebuilt the
            // whole list, losing the scroll position. A real change raises AppsUpdated instead.
        }

        private bool _navigatedAway;

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _navigatedAway = false;
            // Subscribe before the first await: a handler added after InitAsync could
            // outlive a page that was already navigated away from.
            Services.Updates.BackgroundUpdateService.Instance.AppsUpdated -= OnAppsUpdated;
            Services.Updates.BackgroundUpdateService.Instance.AppsUpdated += OnAppsUpdated;
            try
            {
                ReloadCategoryCombo();
                await App.InitAsync();
                if (_navigatedAway) return;
                // The pane was detached on the way out (its own frame never raises a navigation
                // event), so a cached return has to put its subscriptions back.
                if (DetailFrame.Content is AppDetailPage detail) detail.Reattach();
                ReloadRows();
            }
            catch (Exception ex) { Services.Logging.AppLogger.Error("Apps page load failed", ex); }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            _navigatedAway = true;
            Services.Updates.BackgroundUpdateService.Instance.AppsUpdated -= OnAppsUpdated;
            DetachDetailPane();
            base.OnNavigatedFrom(e);
        }

        /// Drops the pane's page entirely. Used by a language switch: the page was built from the
        /// previous language's literals and must be rebuilt rather than reused.
        internal void ClearDetailPane()
        {
            try
            {
                if (DetailFrame.Content is AppDetailPage detail) detail.Detach();
                DetailFrame.Content = null;
            }
            catch (Exception ex) { Services.Logging.AppLogger.Warn("Clearing the detail pane failed", ex); }
        }

        /// The split view's detail pane lives on its own frame: navigating the main frame away never
        /// raises AppDetailPage.OnNavigatedFrom, so its subscriptions to the static download registry
        /// and the background service would pin this page and its whole visual tree for the life of
        /// the process (once per visit to Settings/AddApp/Logs).
        private void DetachDetailPane()
        {
            try
            {
                if (DetailFrame.Content is AppDetailPage detail) detail.Detach();
                else DetailFrame.Content = null;
            }
            catch (Exception ex) { Services.Logging.AppLogger.Warn("Detaching the detail pane failed", ex); }
        }

        // AppsUpdated can be raised from a background update check; Rows is bound to the
        // ListView, so it must only change on the UI thread (a cross-thread change is a
        // native XAML crash, 0xc000027b, that never reaches the managed log).
        private void OnAppsUpdated(object? sender, EventArgs e)
        {
            void Safe()
            {
                if (_navigatedAway) return;
                try { ReloadRows(); }
                catch (Exception ex) { Services.Logging.AppLogger.Error("Apps list refresh failed", ex); }
            }
            if (DispatcherQueue.HasThreadAccess) Safe();
            else
            {
                // A burst of background updates (one per app) rebuilds the list once, not per event.
                if (System.Threading.Interlocked.Exchange(ref _reloadQueued, 1) == 1) return;
                DispatcherQueue.TryEnqueue(() => { System.Threading.Interlocked.Exchange(ref _reloadQueued, 0); Safe(); });
            }
        }
        private int _reloadQueued;

        // lib/components/app_list_tile.dart AppsFilter (the filter dialog model).
        private readonly Services.Store.AppsFilter _filter = new();

        private void ReloadRows()
        {
            var query = SearchBox.Text?.Trim() ?? "";
            var updatesOnly = UpdatesOnlyToggle?.IsChecked == true;
            var showHealth = App.Settings.ShowUpdateHealthIndicator;

            Rows.Clear();
            var filtered = new List<AppRow>();
            // lib/components/app_list_tile.dart AppListBuilder.sort via Settings
            // (sortColumn/sortOrder).
            // Snapshot: an update check can add or replace entries on another thread mid-render.
            var sorted = Services.Store.AppSort.Sort(App.SnapshotApps(),
                App.Settings.SortColumn, App.Settings.SortOrder);
            // lib/components/app_list_tile.dart AppListBuilder.reorder
            sorted = Services.Store.AppSort.Reorder(sorted,
                App.Settings.PinUpdates, App.Settings.BuryNonInstalled,
                App.Updater.IsAppUpdateable);
            var sourceNameCache = new Dictionary<string, string>();
            foreach (var app in sorted)
            {
                var hasUpdate = App.Updater.IsAppUpdateable(app);
                if (updatesOnly && !hasUpdate) continue;
                if (!_filter.IsDefault)
                {
                    if (!sourceNameCache.TryGetValue(app.Url, out var srcName))
                    {
                        // Host-name classification only: this runs per row on every keystroke, and
                        // resolving a source just to read its name built the whole source object.
                        srcName = SourceCatalog.TryGetSourceName(app.Url, null, out var resolvedName) && resolvedName != null
                            ? resolvedName : "";
                        sourceNameCache[app.Url] = srcName;
                    }
                    if (!_filter.Matches(app, hasUpdate, srcName)) continue;
                }
                if (CategoryCombo.SelectedIndex > 0
                    && CategoryCombo.SelectedItem is string cat
                    && !app.Categories.Contains(cat)) continue;
                if (query.Length > 0
                    && !app.FinalName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    && !app.FinalAuthor.Contains(query, StringComparison.OrdinalIgnoreCase)
                    && !app.Url.Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;
                var healthFlagged = showHealth && Services.Updates.UpdateHealthService.HasIssues(app, App.Settings);
                var row = new AppRow(app, hasUpdate, healthFlagged);
                row.ApplyDensity(App.Settings.ListDensity);
                filtered.Add(row);
            }

            // lib/pages/apps.dart _buildGroups + _getGroupCollapsibleTile:
            // category/source grouping with collapsible headers. An app with
            // several categories appears in each of its groups; the
            // uncategorized group sorts last; collapse state is per-session.
            var groupBy = App.Settings.GroupBy;
            if (groupBy == "none")
            {
                foreach (var row in filtered) Rows.Add(row);
            }
            else
            {
                var groups = new Dictionary<string?, List<AppRow>>();
                foreach (var row in filtered)
                {
                    if (groupBy == "category")
                    {
                        if (row.App.Categories.Count == 0)
                        {
                            if (!groups.TryGetValue(null, out var l)) groups[null] = l = new List<AppRow>();
                            l.Add(row);
                        }
                        else
                        {
                            foreach (var cat in row.App.Categories)
                            {
                                if (!groups.TryGetValue(cat, out var l)) groups[cat] = l = new List<AppRow>();
                                l.Add(row);
                            }
                        }
                    }
                    else
                    {
                        string? label = null;
                        if (SourceCatalog.TryGetSourceName(row.App.Url, row.App.OverrideSource, out var groupedName))
                            label = groupedName;
                        if (!groups.TryGetValue(label, out var l)) groups[label] = l = new List<AppRow>();
                        l.Add(row);
                    }
                }
                var keys = groups.Keys.ToList();
                keys.Sort((a, b) => a == null && b == null ? 0 : a == null ? 1 : b == null ? -1
                    : string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
                if (!_collapseInitDone)
                {
                    _collapseInitDone = true;
                    if (App.Settings.CollapseGroupsOnStartup)
                        foreach (var k in keys) _collapsedGroups.Add(k);
                }
                foreach (var key in keys)
                {
                    var expanded = !_collapsedGroups.Contains(key);
                    var title = key ?? Services.Localization.Loc.T(groupBy == "category" ? "No category" : "No source");
                    if (groupBy == "category" && key != null && key.Length > 0)
                        title = char.ToUpperInvariant(key[0]) + key.Substring(1);
                    Rows.Add(new GroupHeaderRow(key, title, groups[key].Count, expanded));
                    if (expanded)
                        foreach (var row in groups[key]) Rows.Add(row);
                }
            }
            EmptyState.Visibility = Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            var total = App.SnapshotApps().Count;
            // Classify every visible app: failed, never-checked, unknown-version,
            // track-only and disabled rows are named or keep the summary neutral;
            // only rows that are checked-current AND installed can create an
            // "all up to date" claim.
            var states = filtered.Select(r => Services.Updates.AppsSummaryText.Classify(r.App, r.HasUpdate)).ToList();
            var updates = states.Count(s => s == Services.Updates.AppsSummaryText.CheckState.UpdateAvailable);
            var failedChecks = states.Count(s => s == Services.Updates.AppsSummaryText.CheckState.FailedCheck);
            var notCheckedYet = states.Count(s => s == Services.Updates.AppsSummaryText.CheckState.NotCheckedYet);
            var unknownVersion = states.Count(s => s == Services.Updates.AppsSummaryText.CheckState.UnknownVersion);
            var claimUpToDate = filtered.Count > 0 && filtered.All(r =>
                Services.Updates.AppsSummaryText.IsClaimable(
                    Services.Updates.AppsSummaryText.Classify(r.App, r.HasUpdate),
                    r.App.InstalledVersion != null));
            SubtitleText.Visibility = total == 0 ? Visibility.Collapsed : Visibility.Visible;
            SubtitleText.Text = Services.Updates.AppsSummaryText.Format(total, updates, failedChecks, notCheckedYet, unknownVersion, claimUpToDate, Services.Localization.Loc.T);
        }

        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _searchDebounce;

        /// Typing rebuilt the list per keystroke (a source lookup and a full re-bind per character).
        private void SearchBox_TextChanged(object sender, AutoSuggestBoxTextChangedEventArgs e)
        {
            if (e.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            _searchDebounce ??= DispatcherQueue.CreateTimer();
            _searchDebounce.Interval = TimeSpan.FromMilliseconds(175);
            _searchDebounce.IsRepeating = false;
            _searchDebounce.Tick -= OnSearchDebounceTick;
            _searchDebounce.Tick += OnSearchDebounceTick;
            _searchDebounce.Stop();
            _searchDebounce.Start();
        }

        private void OnSearchDebounceTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            sender.Stop();
            if (_navigatedAway) return;
            try { ReloadRows(); }
            catch (Exception ex) { Services.Logging.AppLogger.Error("Search refresh failed", ex); }
        }

        private void FilterChanged(object sender, RoutedEventArgs e) => ReloadRows();

        private void CategoryCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => ReloadRows();

        // lib/pages/apps.dart showFilterDialog (app_list_tile.dart AppsFilter).
        private async void Filter_Click(object sender, RoutedEventArgs e)
        {
            var nameBox = new TextBox { Header = Services.Localization.Loc.T("App name"), Text = _filter.NameFilter };
            var authorBox = new TextBox { Header = Services.Localization.Loc.T("Author"), Text = _filter.AuthorFilter };
            var idBox = new TextBox { Header = Services.Localization.Loc.T("App ID"), Text = _filter.IdFilter };
            var uptodateBox = new CheckBox { Content = Services.Localization.Loc.T("Up to date apps"), IsChecked = _filter.IncludeUptodate };
            var nonInstalledBox = new CheckBox { Content = Services.Localization.Loc.T("Non-installed apps"), IsChecked = _filter.IncludeNonInstalled };
            var catPanel = new StackPanel { Spacing = 4 };
            var catBoxes = new List<CheckBox>();
            foreach (var c in App.SnapshotApps().SelectMany(a => a.Categories).Distinct().OrderBy(c => c))
            {
                var cb = new CheckBox { Content = c, IsChecked = _filter.CategoryFilter.Contains(c) };
                catBoxes.Add(cb);
                catPanel.Children.Add(cb);
            }
            var sourceCombo = new ComboBox { Header = Services.Localization.Loc.T("Source"), MinWidth = 220 };
            sourceCombo.Items.Add(new ComboBoxItem { Content = Services.Localization.Loc.T("All"), Tag = "" });
            foreach (var name in SourceCatalog.OverrideSourceNames.OrderBy(n => n))
                sourceCombo.Items.Add(new ComboBoxItem { Content = name, Tag = name });
            var sel = 0;
            for (var i = 0; i < sourceCombo.Items.Count; i++)
                if ((string)((ComboBoxItem)sourceCombo.Items[i]).Tag == _filter.SourceFilter) { sel = i; break; }
            sourceCombo.SelectedIndex = sel;
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(nameBox);
            panel.Children.Add(authorBox);
            panel.Children.Add(idBox);
            panel.Children.Add(uptodateBox);
            panel.Children.Add(nonInstalledBox);
            if (catPanel.Children.Count > 0)
            {
                panel.Children.Add(new TextBlock { Text = Services.Localization.Loc.T("Categories"), FontSize = 12, Foreground = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["TextFillColorSecondaryBrush"] });
                panel.Children.Add(catPanel);
            }
            panel.Children.Add(sourceCombo);
            var dialog = new ThemedContentDialog
            {
                Title = Services.Localization.Loc.T("Filter"),
                Content = new ScrollViewer { Content = panel, MaxHeight = 480 },
                PrimaryButtonText = Services.Localization.Loc.T("Apply"),
                SecondaryButtonText = Services.Localization.Loc.T("Clear"),
                CloseButtonText = Services.Localization.Loc.T("Cancel"),
                XamlRoot = this.XamlRoot,
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                _filter.NameFilter = nameBox.Text;
                _filter.AuthorFilter = authorBox.Text;
                _filter.IdFilter = idBox.Text;
                _filter.IncludeUptodate = uptodateBox.IsChecked == true;
                _filter.IncludeNonInstalled = nonInstalledBox.IsChecked == true;
                _filter.CategoryFilter = catBoxes.Where(cb => cb.IsChecked == true).Select(cb => (string)cb.Content).ToHashSet();
                _filter.SourceFilter = (string)((ComboBoxItem)sourceCombo.SelectedItem).Tag;
            }
            else if (result == ContentDialogResult.Secondary)
            {
                _filter.NameFilter = "";
                _filter.AuthorFilter = "";
                _filter.IdFilter = "";
                _filter.IncludeUptodate = true;
                _filter.IncludeNonInstalled = true;
                _filter.CategoryFilter = new System.Collections.Generic.HashSet<string>();
                _filter.SourceFilter = "";
            }
            else return;
            FilterButton.FontWeight = _filter.IsDefault ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.SemiBold;
            ReloadRows();
        }

        private void ReloadCategoryCombo()
        {
            var keep = CategoryCombo.SelectedItem as string;
            CategoryCombo.Items.Clear();
            CategoryCombo.Items.Add(Services.Localization.Loc.T("All"));
            foreach (var c in App.SnapshotApps().SelectMany(a => a.Categories).Distinct().OrderBy(c => c))
                CategoryCombo.Items.Add(c);
            CategoryCombo.SelectedItem = keep != null && CategoryCombo.Items.Contains(keep) ? keep : Services.Localization.Loc.T("All");
            if (CategoryCombo.SelectedItem == null) CategoryCombo.SelectedIndex = 0;
        }

        // lib/providers/apps_provider_install.dart downloadAppAssets: each app
        // gets the asset picker (confirmAppFileUrl evenIfSingleChoice), then a
        // sequential download; errors are collected per app.
        private async void BatchDownload_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedApps().Where(a => App.Updater.IsAppUpdateable(a)).ToList();
            if (sel.Count == 0) return;
            // lib/pages/apps.dart:283 skipBulkUpdateConfirmation (default
            // false): confirm the bulk set before obtaining anything.
            if (Services.Download.BatchDownloadPlanner.NeedsBulkConfirmation(sel.Count, App.Settings.SkipBulkUpdateConfirmation))
            {
                var confirm = new ThemedContentDialog
                {
                    Title = Services.Localization.Loc.T("Download") + " " + sel.Count + "?",
                    Content = new ScrollViewer
                    {
                        MaxHeight = 360,
                        Content = new TextBlock { Text = string.Join("\n", sel.Select(a => a.FinalName)), TextWrapping = TextWrapping.Wrap },
                    },
                    PrimaryButtonText = Services.Localization.Loc.T("Download"),
                    CloseButtonText = Services.Localization.Loc.T("Cancel"),
                    XamlRoot = this.XamlRoot,
                };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            }
            var results = new List<string>();
            var picks = new List<(ObtainiumPC.Models.TrackedApp App, KeyValuePair<string, string> Asset)>();
            foreach (var app in sel)
            {
                // showAppDowngradeError gate (see AppDetailPage.Update_Click).
                if (Services.Download.BatchDownloadPlanner.ShouldBlockDownload(
                    App.Settings.ShowAppDowngradeError, app.InstalledVersion, app.LatestVersion))
                {
                    results.Add(app.FinalName + ": update would downgrade " + app.InstalledVersion + " -> " + app.LatestVersion + "; blocked");
                    continue;
                }
                var assets = Services.Download.BatchDownloadPlanner.PickerAssets(app.AssetUrls, app.OtherAssetUrls);
                if (assets.Count == 0)
                {
                    results.Add(app.FinalName + ": no downloadable asset on the latest release");
                    continue;
                }
                var index = app.PreferredAssetIndex >= 0 && app.PreferredAssetIndex < assets.Count ? app.PreferredAssetIndex : 0;
                var filterRe = app.AdditionalSettings.TryGetValue("apkFilterRegEx", out var fr)
                    && fr.ValueKind == System.Text.Json.JsonValueKind.String ? fr.GetString() : null;
                if (!string.IsNullOrEmpty(filterRe))
                {
                    try
                    {
                        var rx = Services.Versioning.UserRegex.Create(filterRe);
                        var matchIdx = assets.FindIndex(a => rx.IsMatch(a.Key));
                        if (matchIdx >= 0) index = matchIdx;
                    }
                    catch { }
                }
                var picked = await PickAssetDialogAsync(app.FinalName, assets, index);
                if (picked < 0)
                {
                    results.Add(app.FinalName + ": skipped");
                    continue;
                }
                // Remember the variant (version-normalized) so the next release preselects it.
                app.PreferredAssetPattern = Sources.AssetScoringService.PatternFor(assets[picked].Key);
                picks.Add((app, assets[picked]));
            }
            // Upstream moves Obtainium itself to the end of the install line:
            // its own installer closes this app, so it is launched only after
            // every other app has been downloaded and handed to its installer.
            picks = Services.Updates.SelfUpdate.OrderSelfLast(picks, p => p.App);
            string? selfInstallPath = null;
            // One download pipeline per app; errors land in results per app.
            async Task DownloadOneAsync(ObtainiumPC.Models.TrackedApp app, KeyValuePair<string, string> asset, IProgress<(long Received, long? Total)> progress, bool queueInstaller = false)
            {
                var entry = Services.Download.DownloadRegistry.TryBegin(app.Id, asset.Key, app.FinalName);
                if (entry == null) { results.Add(string.Format(Services.Localization.Loc.T("{0}: already downloading, skipped"), app.FinalName)); return; }
                var outcome = Services.Download.DownloadState.Failed;
                string? outcomeMessage = null;
                try
                {
                var fetched = await Services.Download.DownloadCoordinator.FetchAsync(app, asset, entry, progress);
                var path = fetched.Path;
                results.Add(app.FinalName + ": downloaded " + asset.Key);
                // Same per-asset installability gate as the detail page: an
                // Android package never reaches the installer.
                if (fetched.Installable)
                {
                    outcome = Services.Download.DownloadState.InstallerOpened;
                    if (Services.Updates.SelfUpdate.IsSelf(app)) selfInstallPath = path;
                    else if (queueInstaller) await Services.Download.DownloadCoordinator.LaunchInstallerQueuedAsync(app, entry, path);
                    else Services.Download.DownloadCoordinator.LaunchInstaller(app, entry, path);
                }
                else if (fetched.Extractable)
                {
                    // Portable app (.zip): extracted to C:\Obtainium\<zip name>\ (no installer to launch).
                    var extractedTo = await Services.Download.DownloadCoordinator.ExtractAsync(app, entry, path);
                    outcome = Services.Download.DownloadState.Installed;
                    outcomeMessage = "extracted to " + extractedTo.Folder;
                    results.Add(app.FinalName + ": extracted to " + extractedTo.Folder);
                }
                else outcome = Services.Download.DownloadState.Saved;
                }
                catch (OperationCanceledException) when (entry.CancelRequested)
                {
                    outcome = Services.Download.DownloadState.Cancelled;
                    outcomeMessage = "Cancelled - partial file removed";
                    results.Add(app.FinalName + ": cancelled");
                }
                catch (Exception ex)
                {
                    outcome = Services.Download.DownloadState.Failed;
                    outcomeMessage = ex.Message;
                    throw;
                }
                finally { Services.Download.DownloadRegistry.End(entry, outcome, outcomeMessage); }
            }
            // lib/providers/apps_provider_install.dart:1205 parallelDownloads
            // (default true): bulk downloads run concurrently when allowed;
            // install launches still serialize on the UI thread as each
            // download completes (upstream uses a serial install chain).
            if (Services.Download.BatchDownloadPlanner.UseParallelDownloads(picks.Count, App.Settings.ParallelDownloads))
            {
                var panel = new StackPanel { Spacing = 6 };
                var bars = new Dictionary<string, ProgressBar>();
                foreach (var (app, _) in picks)
                {
                    panel.Children.Add(new TextBlock { Text = app.FinalName, FontSize = 12 });
                    var b = new ProgressBar { Minimum = 0, Maximum = 100, Width = 360 };
                    bars[app.Id] = b;
                    panel.Children.Add(b);
                }
                var dlg = new ThemedContentDialog { Title = Services.Localization.Loc.T("Downloads"), Content = panel, CloseButtonText = Services.Localization.Loc.T("Cancel downloads"), XamlRoot = this.XamlRoot };
                var batchDone = false;
                dlg.Closed += (_, _) => { if (!batchDone) foreach (var (a, _) in picks) Services.Download.DownloadRegistry.Get(a.Id)?.Cancel(); };
                var showAll = dlg.ShowAsync();
                // At most 4 downloads at once: a large bulk update must not open dozens of connections.
                var slots = new System.Threading.SemaphoreSlim(4);
                await Task.WhenAll(picks.Select(async p =>
                {
                    await slots.WaitAsync();
                    try {
                    var bar = bars[p.App.Id];
                    var progress = new Progress<(long Received, long? Total)>(pr =>
                    {
                        if (pr.Total is > 0) bar.Value = Math.Min(100, (double)pr.Received / pr.Total.Value * 100);
                    });
                    try { await DownloadOneAsync(p.App, p.Asset, progress, queueInstaller: true); }
                    catch (Exception ex) { results.Add(p.App.FinalName + ": failed - " + Services.Localization.SourceErrorText.Describe(ex, Services.Localization.Loc.T)); }
                    } finally { slots.Release(); }
                }));
                batchDone = true;
                dlg.Hide();
                try { await showAll; } catch { }
            }
            else
            {
                foreach (var (app, asset) in picks)
                {
                    var bar = new ProgressBar { Minimum = 0, Maximum = 100, Width = 320 };
                    var progDlg = new ThemedContentDialog { Title = "Downloading " + app.FinalName, Content = bar, CloseButtonText = Services.Localization.Loc.T("Cancel download"), XamlRoot = this.XamlRoot };
                    var oneDone = false;
                    var capturedApp = app;
                    progDlg.Closed += (_, _) => { if (!oneDone) Services.Download.DownloadRegistry.Get(capturedApp.Id)?.Cancel(); };
                    var showOp = progDlg.ShowAsync();
                    try
                    {
                        var progress = new Progress<(long Received, long? Total)>(pr =>
                        {
                            if (pr.Total is > 0) bar.Value = Math.Min(100, (double)pr.Received / pr.Total.Value * 100);
                        });
                        await DownloadOneAsync(app, asset, progress);
                    }
                    catch (Exception ex)
                    {
                        results.Add(app.FinalName + ": failed - " + Services.Localization.SourceErrorText.Describe(ex, Services.Localization.Loc.T));
                    }
                    finally
                    {
                        oneDone = true;
                        progDlg.Hide();
                        try { await showOp; } catch { }
                    }
                }
            }
            // Persist before handing over to our own installer (it closes this app).
            await App.SaveAppsAsync();
            if (selfInstallPath != null) { using var _ = DownloadService.OpenInstaller(selfInstallPath); }
            ReloadRows();
            ExitSelection();
            var summary = new ThemedContentDialog
            {
                Title = "Downloads",
                Content = new ScrollViewer
                {
                    MaxHeight = 360,
                    Content = new TextBlock { Text = string.Join("\n", results), TextWrapping = TextWrapping.Wrap },
                },
                CloseButtonText = "OK",
                XamlRoot = this.XamlRoot,
            };
            await summary.ShowAsync();
        }

        private async Task<int> PickAssetDialogAsync(string appName, List<KeyValuePair<string, string>> assets, int preselect)
        {
            var selected = -1;
            var panel = new StackPanel { Spacing = 4 };
            var radios = new List<RadioButton>();
            for (var i = 0; i < assets.Count; i++)
            {
                var radio = new RadioButton { Content = assets[i].Key, GroupName = "batchPick" };
                var captured = i;
                radio.Checked += (s2, e2) => selected = captured;
                radios.Add(radio);
                panel.Children.Add(radio);
            }
            radios[Math.Clamp(preselect, 0, radios.Count - 1)].IsChecked = true;
            var dialog = new ThemedContentDialog
            {
                Title = "Choose a file - " + appName,
                Content = new ScrollViewer { Content = panel, MaxHeight = 420 },
                PrimaryButtonText = "Download",
                CloseButtonText = "Cancel",
                XamlRoot = XamlRoot,
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary ? selected : -1;
        }

        // lib/pages/apps.dart shareExport: an Obtainium export of the selected
        // apps only (apps-only level; written to a file the user picks).
        private async void BatchExport_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedApps();
            if (sel.Count == 0) return;
            var picker = new Windows.Storage.Pickers.FileSavePicker
            {
                SuggestedFileName = "obtainium-export-selected",
                DefaultFileExtension = ".json",
            };
            picker.FileTypeChoices.Add("JSON", new List<string> { ".json" });
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            var json = Services.Store.AppStore.Export(sel, null, 0, Services.Updates.SelfUpdate.RunningVersion(), complete: App.Settings.ExportIncludeCredentials);
            await Windows.Storage.FileIO.WriteTextAsync(file, json);
        }

        // lib/pages/apps.dart shareConfigLinks: obtainium:// deep links wrapped
        // in the redirect URL, shared through the Windows share sheet.
        private void BatchCopyConfigs_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedApps();
            if (sel.Count == 0) return;
            var lines = sel.Select(a =>
            {
                var inner = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["id"] = a.Id,
                    ["url"] = a.Url,
                    ["author"] = a.Author,
                    ["name"] = a.Name,
                    ["preferredApkIndex"] = a.PreferredAssetIndex,
                    ["additionalSettings"] = a.AdditionalSettingsJson,
                    ["overrideSource"] = a.OverrideSource,
                });
                return "https://apps.obtainium.imranr.dev/redirect?r=obtainium://app/" + Uri.EscapeDataString(inner);
            });
            Services.ShareService.ShareText("Obtainium - Apps", string.Join("\n", lines));
        }

        // lib/pages/apps.dart categorize batch action (SelectionModal ->
        // checkboxes here; upstream color management not ported).
        private async void BatchCategorize_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedApps();
            if (sel.Count == 0) return;
            var all = App.SnapshotApps().SelectMany(a => a.Categories).Distinct().OrderBy(c => c).ToList();
            var preChecked = sel.SelectMany(a => a.Categories).ToHashSet();
            var panel = new StackPanel { Spacing = 6 };
            var boxes = new List<CheckBox>();
            foreach (var c in all)
            {
                var box = new CheckBox { Content = c, IsChecked = preChecked.Contains(c) };
                boxes.Add(box);
                panel.Children.Add(box);
            }
            var newBox = new TextBox { PlaceholderText = "New category", Margin = new Thickness(0, 8, 0, 0) };
            panel.Children.Add(newBox);
            var dlg = new ThemedContentDialog
            {
                Title = sel.Count == 1 ? "Categorize 1 app" : $"Categorize {sel.Count} apps",
                Content = new ScrollViewer { MaxHeight = 360, Content = panel },
                PrimaryButtonText = "Apply",
                CloseButtonText = "Cancel",
                XamlRoot = this.XamlRoot,
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
            var chosen = boxes.Where(b => b.IsChecked == true).Select(b => (string)b.Content).ToList();
            var newCat = (newBox.Text ?? "").Trim();
            if (newCat.Length > 0 && !chosen.Contains(newCat)) chosen.Add(newCat);
            // lib/components/category_editor.dart: new categories join the
            // registry with a random light color.
            foreach (var c in chosen)
            {
                if (!App.Settings.CategoryColors.ContainsKey(c))
                    App.Settings.CategoryColors[c] = (int)(0xFF000000
                        | (uint)(150 + Random.Shared.Next(105)) << 16
                        | (uint)(150 + Random.Shared.Next(105)) << 8
                        | (uint)(150 + Random.Shared.Next(105)));
            }
            App.Settings.Save();
            foreach (var a in sel) a.Categories = chosen.ToList();
            await App.SaveAppsAsync();
            ReloadCategoryCombo();
            ReloadRows();
        }

        // lib/pages/apps.dart selection mode + bottom-sheet batch actions.
        private void SelectToggle_Changed(object sender, RoutedEventArgs e)
        {
            var selecting = SelectToggle.IsChecked == true;
            // WinUI 3: SelectedItems.Clear() once SelectionMode is already
            // None throws COMException 0x8000FFFF (smoke run 40201607255
            // crash evidence). Clear while the list is still Multiple.
            if (!selecting && AppsList.SelectionMode != ListViewSelectionMode.None) AppsList.SelectedItems.Clear();
            AppsList.SelectionMode = selecting ? ListViewSelectionMode.Multiple : ListViewSelectionMode.None;
            AppsList.IsItemClickEnabled = !selecting;
            BatchBar.Visibility = selecting ? Visibility.Visible : Visibility.Collapsed;
        }

        private List<TrackedApp> SelectedApps() =>
            AppsList.SelectedItems.OfType<AppRow>().Select(r => r.App).ToList();

        private void ExitSelection()
        {
            // Setting IsChecked raises Unchecked synchronously. Do not run the handler twice:
            // the second pass would clear SelectedItems after SelectionMode became None (COM 8000FFFF).
            if (SelectToggle.IsChecked == true) SelectToggle.IsChecked = false;
            else SelectToggle_Changed(this, new RoutedEventArgs());
        }

        // lib/pages/apps.dart pinSelectedApps: unpin only when every selected
        // app is already pinned.
        private async void BatchPin_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedApps();
            if (sel.Count == 0) return;
            var target = !sel.All(a => a.Pinned);
            foreach (var a in sel) a.Pinned = target;
            await App.SaveAppsAsync();
            ReloadRows();
        }

        private async void BatchDisable_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedApps();
            if (sel.Count == 0) return;
            var target = !sel.All(a => a.Disabled);
            foreach (var a in sel) a.Disabled = target;
            await App.SaveAppsAsync();
            ReloadRows();
        }

        // lib/pages/apps.dart showMassMarkDialog: confirm first, and only mark
        // apps that are installed AND lack standard version detection
        // (isVersionDetectionPossible == false).
        private async void BatchMark_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedApps();
            if (sel.Count == 0) return;
            var confirm = new ThemedContentDialog
            {
                Title = sel.Count == 1 ? "Mark 1 selected app as updated?" : $"Mark {sel.Count} selected apps as updated?",
                Content = "This only works for apps without standard version detection (track-only, release-date-as-version, or sources that disallow version detection).",
                PrimaryButtonText = "Mark updated",
                CloseButtonText = "Cancel",
                XamlRoot = this.XamlRoot,
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            var marked = 0;
            foreach (var a in sel)
            {
                if (a.InstalledVersion == null) continue;
                var trackOnly = a.AdditionalSettings.TryGetValue("trackOnly", out var to)
                    && to.ValueKind == System.Text.Json.JsonValueKind.True;
                var rdAsVersion = a.AdditionalSettings.TryGetValue("releaseDateAsVersion", out var rd)
                    && rd.ValueKind == System.Text.Json.JsonValueKind.True;
                SourceCatalog.TryResolve(a.Url, App.Settings, out var src);
                var disallowed = src?.VersionDetectionDisallowed == true;
                var htmlNoDetection = src?.Name == "HTML"
                    && !(a.AdditionalSettings.TryGetValue("versionExtractionRegEx", out var ve)
                        && ve.ValueKind == System.Text.Json.JsonValueKind.String
                        && !string.IsNullOrEmpty(ve.GetString()));
                if (trackOnly || rdAsVersion || disallowed || htmlNoDetection)
                {
                    a.InstalledVersion = a.LatestVersion;
                    marked++;
                }
            }
            await App.SaveAppsAsync();
            ReloadRows();
            ExitSelection();
        }

        // lib/pages/apps.dart shareAppURLs through the Windows share sheet.
        private void BatchCopyUrls_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedApps();
            if (sel.Count == 0) return;
            Services.ShareService.ShareText("Obtainium - Apps", string.Join("\n", sel.Select(a => a.Url)));
        }

        private async void BatchRemove_Click(object sender, RoutedEventArgs e)
        {
            var sel = SelectedApps();
            if (sel.Count == 0) return;
            var dialog = new ThemedContentDialog
            {
                // lib/providers/apps_provider_lifecycle.dart:516
                // plural('removeAppQuestion', apps.length).
                Title = Services.Localization.Loc.Plural("Remove apps?", sel.Count),
                Content = "The apps themselves are not uninstalled; Obtainium-PC just stops tracking them.",
                PrimaryButtonText = "Remove",
                CloseButtonText = "Cancel",
                XamlRoot = this.XamlRoot,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            foreach (var a in sel) App.RemoveApp(a);
            await App.SaveAppsAsync();
            ReloadRows();
            ExitSelection();
        }

        // Optional split view (Settings > "Show a side pane"): list + detail side by side.
        // Default is the single-pane flow: stacked list, clicking an app opens its page.
        // Layout never changes inside SizeChanged except through hysteresis, and the
        // detail frame is only navigated when the mode actually flips.
        private const double WideEnterWidth = 860;
        private const double WideLeaveWidth = 800;
        private bool _wide;

        private void SyncLayoutItems()
        {
            LayoutSingleItem.IsChecked = !App.Settings.ShowSidePane;
            LayoutSplitItem.IsChecked = App.Settings.ShowSidePane;
        }

        private void SetSidePane(bool on)
        {
            if (App.Settings.ShowSidePane != on)
            {
                App.Settings.ShowSidePane = on;
                App.Settings.Save();
            }
            SyncLayoutItems();
            ApplySplit(SplitRoot.ActualWidth);
        }

        private void LayoutSingle_Click(object sender, RoutedEventArgs e) => SetSidePane(false);
        private void LayoutSplit_Click(object sender, RoutedEventArgs e) => SetSidePane(true);

        public void RefreshSidePaneMode() => ApplySplit(SplitRoot.ActualWidth);

        private void SplitRoot_SizeChanged(object sender, SizeChangedEventArgs e) => ApplySplit(e.NewSize.Width);

        private void ApplySplit(double width)
        {
            var enabled = App.Settings.ShowSidePane;
            var wide = enabled && (_wide ? width >= WideLeaveWidth : width >= WideEnterWidth);
            if (wide == _wide) return;
            _wide = wide;
            if (wide)
            {
                MasterColumn.MinWidth = 380;
                MasterColumn.MaxWidth = 520;
                MasterColumn.Width = new GridLength(4, GridUnitType.Star);
                DetailColumn.Width = new GridLength(6, GridUnitType.Star);
                DetailFrame.Visibility = Visibility.Visible;
                if (DetailFrame.Content == null) DetailFrame.Navigate(typeof(EmptyDetailPage));
            }
            else
            {
                MasterColumn.MinWidth = 0;
                MasterColumn.MaxWidth = double.PositiveInfinity;
                MasterColumn.Width = new GridLength(1, GridUnitType.Star);
                DetailColumn.Width = new GridLength(0);
                DetailFrame.Visibility = Visibility.Collapsed;
            }
        }

        private void AppsList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is AppRow row)
            {
                if (_wide) DetailFrame.Navigate(typeof(AppDetailPage), row.App.Id);
                else Frame.Navigate(typeof(AppDetailPage), row.App.Id);
            }
            else if (e.ClickedItem is GroupHeaderRow header)
            {
                // lib/pages/apps.dart toggleGroupCollapse.
                if (!_collapsedGroups.Remove(header.Key)) _collapsedGroups.Add(header.Key);
                ReloadRows();
            }
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            RefreshButton.IsEnabled = false;
            BusyRing.IsActive = true;
            try
            {
                // Manual refresh checks every non-disabled app, including ones
                // exempt from background updates.
                await Services.Updates.BackgroundUpdateService.Instance.CheckAllAsync(manual: true);
            }
            finally
            {
                BusyRing.IsActive = false;
                RefreshButton.IsEnabled = true;
                ReloadRows();
            }
        }
    }
}
