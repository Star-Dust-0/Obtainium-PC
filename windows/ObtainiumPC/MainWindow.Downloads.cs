using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ObtainiumPC.Services.Download;
using Loc = ObtainiumPC.Services.Localization.Loc;

namespace ObtainiumPC
{
    /// Global download strip, Downloads list flyout, taskbar progress and the
    /// close-while-downloading warning. All state comes from DownloadRegistry.
    public sealed partial class MainWindow
    {
        private Flyout? _downloadsFlyout;
        private bool _flyoutOpen;
        private bool _closeConfirmed;
        private bool _closeDialogOpen;

        private void InitDownloadCenter()
        {
            _downloadsFlyout = new Flyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.TopEdgeAlignedRight };
            _downloadsFlyout.Opening += (_, _) => { _flyoutOpen = true; RefreshDownloadsFlyout(); };
            _downloadsFlyout.Closed += (_, _) => _flyoutOpen = false;
            StripListButton.Flyout = _downloadsFlyout;
            DownloadRegistry.ListChanged += () => DispatcherQueue.TryEnqueue(RefreshDownloadStrip);
            AppWindow.Closing += AppWindow_Closing;
        }

        private IntPtr Hwnd => WinRT.Interop.WindowNative.GetWindowHandle(this);

        private void RefreshDownloadStrip()
        {
            var active = DownloadRegistry.ActiveEntries();
            var finished = DownloadRegistry.FinishedEntries();
            DownloadStrip.Visibility = active.Count + finished.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var agg = DownloadRegistry.Aggregate();
            var (title, detail) = DownloadTexts.Strip(active, finished, agg.Received, agg.Total);
            StripTitle.Text = Loc.T(title);
            StripDetail.Text = detail;
            StripBar.Visibility = active.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            StripCancel.Visibility = active.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            StripCancel.Content = active.Count > 1 ? Loc.T("Cancel all") : Loc.T("Cancel");
            if (agg.Fraction is { } f) { StripBar.IsIndeterminate = false; StripBar.Value = f * 100; }
            else StripBar.IsIndeterminate = active.Count > 0;
            TaskbarProgress.Set(Hwnd, active.Count > 0, agg.Fraction);
            if (_flyoutOpen) RefreshDownloadsFlyout();
        }

        private void StripCancel_Click(object sender, RoutedEventArgs e) => DownloadRegistry.CancelAll();

        // Brushes are created once: the old code allocated one per row on every progress tick.
        private static readonly SolidColorBrush DotRunning = new(Windows.UI.Color.FromArgb(255, 0, 95, 184));
        private static readonly SolidColorBrush DotWaiting = new(Windows.UI.Color.FromArgb(255, 157, 93, 0));
        private static readonly SolidColorBrush DotDone = new(Windows.UI.Color.FromArgb(255, 16, 124, 16));
        private static readonly SolidColorBrush DotFailed = new(Windows.UI.Color.FromArgb(255, 196, 43, 28));
        private static readonly SolidColorBrush DotNeutral = new(Windows.UI.Color.FromArgb(255, 96, 96, 96));

        private static SolidColorBrush DotBrush(DownloadState state) => state switch
        {
            DownloadState.Downloading => DotRunning,
            DownloadState.InstallerOpened or DownloadState.Saved or DownloadState.InstallUnconfirmed => DotWaiting,
            DownloadState.Installed => DotDone,
            DownloadState.Failed => DotFailed,
            _ => DotNeutral,
        };

        /// One reusable row of the Downloads flyout. Progress ticks update these controls in place;
        /// the visual tree is only touched when the set of jobs changes.
        private sealed class DownloadRowView
        {
            public DownloadEntry Entry = null!;
            public Grid Root = null!;
            public Microsoft.UI.Xaml.Shapes.Ellipse Dot = null!;
            public TextBlock Name = null!;
            public TextBlock Status = null!;
            public ProgressBar? Bar;
            public Button? Action;
            public string? ActionKind;
            public bool CancelEnabled = true;
            public DownloadState State = (DownloadState)(-1);
            public string? Phase;
        }

        private readonly Dictionary<string, DownloadRowView> _downloadRows = new(StringComparer.Ordinal);
        private StackPanel? _downloadsList;
        private HyperlinkButton? _downloadsClear;

        private static string RowKey(DownloadEntry e) => e.AppId + "@" + e.StartedAt.UtcTicks;

        private void EnsureDownloadsFlyoutContent()
        {
            if (_downloadsFlyout == null || _downloadsList != null) return;
            _downloadsList = new StackPanel { Spacing = 10, Width = 430 };
            _downloadsList.Children.Add(new TextBlock { Text = Loc.T("Downloads"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            _downloadsList.Children.Add(new StackPanel { Spacing = 10, Name = "rows" });
            _downloadsClear = new HyperlinkButton { Content = Loc.T("Clear finished") };
            _downloadsClear.Click += (_, _) => DownloadRegistry.ClearFinished();
            _downloadsList.Children.Add(_downloadsClear);
            _downloadsFlyout.Content = new ScrollViewer { MaxHeight = 420, Content = _downloadsList };
        }

        private static StackPanel RowsPanel(StackPanel list) =>
            (StackPanel)list.Children.OfType<StackPanel>().First(p => p.Name == "rows");

        private DownloadRowView CreateRow(DownloadEntry entry)
        {
            var root = new Grid { ColumnSpacing = 10 };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var dot = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 5, 0, 0) };
            root.Children.Add(dot);
            var text = new StackPanel();
            var name = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            var status = new TextBlock { FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
            text.Children.Add(name);
            text.Children.Add(status);
            Grid.SetColumn(text, 1);
            root.Children.Add(text);
            return new DownloadRowView { Entry = entry, Root = root, Dot = dot, Name = name, Status = status };
        }

        /// Replaces the old full rebuild (a new StackPanel, brushes and buttons every 150 ms, which
        /// dropped clicks on Cancel/Retry): rows are kept and only their values change.
        private void RefreshDownloadsFlyout()
        {
            if (_downloadsFlyout == null) return;
            EnsureDownloadsFlyoutContent();
            var list = _downloadsList!;
            var rows = RowsPanel(list);
            var entries = DownloadRegistry.ActiveEntries().Concat(DownloadRegistry.FinishedEntries()).ToList();
            var keys = entries.Select(RowKey).ToHashSet(StringComparer.Ordinal);
            var setChanged = rows.Children.Count != entries.Count
                || _downloadRows.Keys.Any(k => !keys.Contains(k))
                || entries.Any(e => !_downloadRows.ContainsKey(RowKey(e)));
            if (setChanged)
            {
                foreach (var stale in _downloadRows.Keys.Where(k => !keys.Contains(k)).ToList()) _downloadRows.Remove(stale);
                rows.Children.Clear();
                foreach (var entry in entries)
                {
                    if (!_downloadRows.TryGetValue(RowKey(entry), out var row))
                    {
                        row = CreateRow(entry);
                        _downloadRows[RowKey(entry)] = row;
                    }
                    rows.Children.Add(row.Root);
                }
            }
            foreach (var entry in entries)
            {
                if (!_downloadRows.TryGetValue(RowKey(entry), out var row)) continue;
                UpdateRow(row, entry);
            }
            if (_downloadsClear != null)
                _downloadsClear.Visibility = DownloadRegistry.FinishedEntries().Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateRow(DownloadRowView row, DownloadEntry entry)
        {
            row.Entry = entry;
            row.Name.Text = entry.AppName;
            row.Status.Text = DownloadTexts.Status(entry);
            row.Dot.Fill = DotBrush(entry.State);
            if (entry.State == DownloadState.Downloading)
            {
                if (row.Bar == null)
                {
                    row.Bar = new ProgressBar { Minimum = 0, Maximum = 100, Margin = new Thickness(0, 4, 0, 0) };
                    ((StackPanel)row.Name.Parent).Children.Add(row.Bar);
                }
                var (received, total) = entry.Snapshot;
                if (total is > 0)
                {
                    row.Bar.IsIndeterminate = false;
                    row.Bar.Value = Math.Min(100, (double)received / total.Value * 100);
                }
                else row.Bar.IsIndeterminate = true;
            }
            else if (row.Bar != null)
            {
                row.Bar.Visibility = Visibility.Collapsed;
            }

            var kind = entry.State switch
            {
                DownloadState.Downloading => "cancel",
                DownloadState.Failed or DownloadState.Cancelled => "retry",
                DownloadState.InstallUnconfirmed => "check",
                DownloadState.InstallerOpened or DownloadState.Installed => "open",
                _ => null,
            };
            if (row.ActionKind != kind || row.Action == null)
            {
                if (row.Action != null) row.Root.Children.Remove(row.Action);
                row.Action = null;
                row.ActionKind = kind;
                var captured = entry;
                Button? action = kind switch
                {
                    "cancel" => new Button { Content = Loc.T("Cancel") },
                    "retry" => new Button { Content = Loc.T("Retry"), IsEnabled = entry.Asset != null },
                    "check" => new Button { Content = Loc.T("Check again") },
                    "open" => new Button { Content = Loc.T("Open app") },
                    _ => null,
                };
                if (action != null)
                {
                    switch (kind)
                    {
                        case "cancel": action.Click += (_, _) => captured.Cancel(); break;
                        case "retry": action.Click += (_, _) => _ = DownloadCoordinator.RetryAsync(captured); break;
                        case "check": action.Click += (_, _) => DownloadCoordinator.CheckAgain(captured); break;
                        case "open": action.Click += (_, _) => { _downloadsFlyout?.Hide(); NavigateToApp(captured.AppId); }; break;
                    }
                    Grid.SetColumn(action, 2);
                    row.Root.Children.Add(action);
                    row.Action = action;
                }
            }
            if (row.Action is { } cancel && kind == "cancel")
            {
                var enabled = !entry.CancelRequested;
                if (cancel.IsEnabled != enabled) cancel.IsEnabled = enabled;
            }
        }

        private Services.Notifications.TrayIcon? _tray;

        /// Applies the tray setting (default on when absent from settings.json).
        public void ApplyTraySetting()
        {
            if (App.Settings.TrayIcon)
            {
                _tray ??= new Services.Notifications.TrayIcon(Hwnd,
                    () => DispatcherQueue.TryEnqueue(ShowFromTray),
                    () => DispatcherQueue.TryEnqueue(() => { ShowFromTray(); if (!_flyoutOpen) StripListButton.Flyout?.ShowAt(StripListButton); }),
                    () => DispatcherQueue.TryEnqueue(() => _ = Services.Updates.BackgroundUpdateService.Instance.CheckAllAsync(true)),
                    () => DispatcherQueue.TryEnqueue(() => _ = ExitAppAsync()));
                _tray.Show();
            }
            else
            {
                _tray?.Hide();
                if (!AppWindow.IsVisible) ShowFromTray();
            }
        }

        /// <summary>Diagnostics only (Phase 5 soak): how many entries the navigation frame keeps.</summary>
        internal int NavigationBackStackDepth
        {
            get { try { return ContentFrame.BackStack.Count; } catch { return -1; } }
        }

        private bool TrayActive => App.Settings.TrayIcon && _tray?.IsVisible == true && !Services.Notifications.TrayIcon.SessionEnding;

        /// A second launch (Start menu, shortcut) is redirected to this instance; bring the window back
        /// even when it is hidden in the tray.
        public void RestoreFromSecondLaunch() => DispatcherQueue.TryEnqueue(ShowFromTray);

        /// <summary>
        /// Started at sign-in with "--minimized": hide into the tray once the window is up. Without a
        /// tray icon the window stays visible, so the app can never start invisible.
        /// </summary>
        public void StartHiddenToTray() => DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (TrayActive) AppWindow.Hide();
                else ShowFromTray();
            }
            catch (Exception ex)
            {
                Services.Logging.AppLogger.Warn("Start minimized failed; showing the window", ex);
                ShowFromTray();
            }
        });

        private void ShowFromTray()
        {
            AppWindow.Show();
            Activate();
        }

        /// Window.Close() does not raise AppWindow.Closing, so the caption Close button asks here first.
        private void RequestClose()
        {
            // Window.Close() does not raise AppWindow.Closing, so Cleanup has to run here too: the
            // caption Close button used to skip it and leave the tray icon, the UI-stall timer and
            // the background check timer running in a dead process.
            if (_closeConfirmed) { Cleanup(); Close(); return; }
            if (TrayActive) { AppWindow.Hide(); return; }
            if (DownloadRegistry.ActiveCount == 0) { Cleanup(); Close(); return; }
            _ = ConfirmCloseAsync();
        }

        private void AppWindow_Closing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
        {
            if (_closeConfirmed) { Cleanup(); return; }
            if (TrayActive) { args.Cancel = true; AppWindow.Hide(); return; }   // Alt+F4 / taskbar close with the tray on: keep running
            if (DownloadRegistry.ActiveCount == 0) { Cleanup(); return; }
            args.Cancel = true;
            _ = ConfirmCloseAsync();
        }

        private void Cleanup()
        {
            try
            {
                _uiStallWatch?.Dispose();
                _uiStallWatch = null;
                Services.Updates.BackgroundUpdateService.Instance.Stop();
                RemoveMinSizeSubclass();
                _tray?.Dispose();
                Services.Notifications.Notifier.Shutdown();
                Services.Logging.AppLogger.Flush();
            }
            catch (Exception ex) { Services.Logging.AppLogger.Warn("Shutdown cleanup failed", ex); }
        }

        /// Explicit Exit (tray menu): always really exits, warning first when a download is running.
        private async System.Threading.Tasks.Task ExitAppAsync()
        {
            Services.Logging.AppLogger.Info("Tray Exit requested");
            ShowFromTray();
            if (DownloadRegistry.ActiveCount == 0) { _closeConfirmed = true; Cleanup(); Close(); return; }
            await ConfirmCloseAsync();
        }

        private async System.Threading.Tasks.Task ConfirmCloseAsync()
        {
            if (_closeDialogOpen) return;
            _closeDialogOpen = true;
            try
            {
                var dlg = new ThemedContentDialog
                {
                    Title = Loc.T("A download is running"),
                    Content = TrayActive
                        ? Loc.T("Exiting now cancels the running download and removes its partial file. Resuming is not supported, so it would start again from the beginning.")
                        : Loc.T("Closing now cancels the running download and removes its partial file. Resuming is not supported, so it would start again from the beginning."),
                    PrimaryButtonText = Loc.T(TrayActive ? "Cancel downloads and exit" : "Cancel downloads and close"),
                    CloseButtonText = Loc.T("Keep downloading"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = Content.XamlRoot,
                };
                if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
                DownloadRegistry.CancelAll();
                // Each job deletes its own .part as it unwinds; wait briefly so none is left behind.
                for (var i = 0; i < 40 && DownloadRegistry.ActiveCount > 0; i++) await System.Threading.Tasks.Task.Delay(100);
                if (DownloadRegistry.ActiveCount > 0)
                    Services.Logging.AppLogger.Warn("Closing while a cancelled download was still unwinding; its partial file may remain in the download folder.");
                _closeConfirmed = true;
                Cleanup();
                Close();
            }
            finally { _closeDialogOpen = false; }
        }
    }
}
