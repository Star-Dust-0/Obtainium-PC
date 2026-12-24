using System;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ObtainiumPC.Pages;

namespace ObtainiumPC
{
    public sealed partial class MainWindow : Window
    {
        private bool _backgroundStarted;

        public MainWindow()
        {
            this.InitializeComponent();
            Title = "Obtainium-PC";
            try { AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico")); } catch { /* icon is cosmetic */ }
            // Mica Alt is the default material (user requirement, same as the
            // sibling apps); MicaBackdrop falls back to a solid theme color
            // where Mica is unsupported.
            SystemBackdrop = new MicaBackdrop { Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt };
            ExtendsContentIntoTitleBar = true;
            AppWindow.TitleBar.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Collapsed;
            SetTitleBar(AppTitleBar);
            AppWindow.Changed += (_, _) => UpdateMaximizeGlyph();
            // Below ~700px the Apps header controls can no longer all fit even
            // with the search box flexing; clamp instead of clipping them.
            SetMinimumTrackSize();
            Activated += MainWindow_Activated;
            InitDownloadCenter();
            _uiStallWatch = new Services.Logging.UiStallWatch(DispatcherQueue);
            _uiStallWatch.Start();
        }

        private Services.Logging.UiStallWatch? _uiStallWatch;

        private void MinimizeCaption_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
        {
            if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p) p.Minimize();
        }

        private void MaximizeCaption_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
        {
            if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p)
            {
                if (p.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized) p.Restore(); else p.Maximize();
                UpdateMaximizeGlyph();
            }
        }

        private void CloseCaption_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => RequestClose();

        private void UpdateMaximizeGlyph()
        {
            if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p)
                MaximizeCaptionGlyph.Glyph = p.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized ? "\uE923" : "\uE922";
        }

        // OverlappedPresenter has no min-size API in this SDK; clamp via
        // WM_GETMINMAXINFO instead (DPI-scaled physical pixels). SetWindowSubclass, not
        // SetWindowLongPtrW(GWLP_WNDPROC): the latter does not exist in 32-bit user32
        // (EntryPointNotFoundException on win-x86) and cannot be removed safely.
        private delegate IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr data);
        private SubclassProc? _subclassProc;
        private IntPtr _hwnd;
        private bool _subclassed;
        private const int WM_GETMINMAXINFO = 0x0024;
        private static readonly UIntPtr MinSizeSubclassId = (UIntPtr)0x0B1;

        private struct POINT { public int x; public int y; }
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        private void SetMinimumTrackSize()
        {
            if (_subclassed) return;
            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            _subclassProc = MinSizeWndProc;
            _subclassed = SetWindowSubclass(_hwnd, _subclassProc, MinSizeSubclassId, UIntPtr.Zero);
            if (!_subclassed)
                Services.Logging.AppLogger.Warn("Minimum window size could not be applied (SetWindowSubclass failed)");
        }

        private IntPtr MinSizeWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr data)
        {
            if (msg == WM_GETMINMAXINFO)
            {
                var scale = GetDpiForWindow(hWnd) / 96.0;
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                mmi.ptMinTrackSize = new POINT { x = (int)(700 * scale), y = (int)(480 * scale) };
                Marshal.StructureToPtr(mmi, lParam, false);
            }
            return DefSubclassProc(hWnd, msg, wParam, lParam);
        }

        /// Removes the subclass: a stale proc pointer would be called after its delegate is gone.
        private void RemoveMinSizeSubclass()
        {
            if (!_subclassed || _subclassProc == null) return;
            try { RemoveWindowSubclass(_hwnd, _subclassProc, MinSizeSubclassId); } catch { }
            _subclassed = false;
            _subclassProc = null;
        }

        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);
        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);
        [DllImport("comctl32.dll")]
        private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hWnd);

        private async void MainWindow_Activated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
        {
            if (_backgroundStarted) return;
            _backgroundStarted = true;
            await App.InitAsync();
            // The saved language is only known after InitAsync; re-apply now.
            ApplyLocalization();
            // The store has been read by now (XamlRoot is valid: the window is activating).
            ShowStorageProblemIfAny();
            // Apply the saved theme: SettingsPage only sets RequestedTheme when
            // the user changes the combo, so without this a saved "dark" came
            // back light after every restart.
            if (Content is FrameworkElement root)
                root.RequestedTheme = App.Settings.Theme switch
                {
                    "light" => ElementTheme.Light,
                    "dark" => ElementTheme.Dark,
                    _ => ElementTheme.Default,
                };
            Services.Updates.BackgroundUpdateService.Instance.Start();
            ApplyTraySetting();
            // obtainium:// protocol registration follows the setting (HKCU,
            // no admin, reversible from Settings).
            Services.DeepLinkService.ApplyRegistrationSetting();
            if (App.PendingDeepLink is { } link)
            {
                App.PendingDeepLink = null;
                _ = HandleDeepLinkAsync(link);
            }
        }

        public async System.Threading.Tasks.Task HandleDeepLinkAsync(string link)
        {
            await Services.DeepLinkService.InterpretAsync(link, this);
        }

        public void NavigateToApps()
        {
            NavView.SelectedItem = NavView.MenuItems[0];
            if (ContentFrame.CurrentSourcePageType != typeof(AppsPage))
                ContentFrame.Navigate(typeof(AppsPage));
        }

        // home.dart goToExistingApp.
        public void NavigateToApp(string appId)
        {
            NavigateToApps();
            ContentFrame.Navigate(typeof(AppDetailPage), appId);
        }

        // home.dart goToAddApp(initialUrl: data).
        public void NavigateToAddApp(string prefillUrl)
        {
            NavView.SelectedItem = NavView.MenuItems[1];
            ContentFrame.Navigate(typeof(AddAppPage), prefillUrl);
        }

        // Re-applies translations and flow direction after a language switch;
        // pages are recreated from their XAML literals by re-navigation.
        public void ApplyLocalization()
        {
            try
            {
            // Translate the persistent item objects first: the tree walk only
            // reaches realized visuals; nav item containers can be unrealized
            // or mid re-template after the flow-direction flip, so the walk
            // alone can miss them and leave stale labels after a language
            // switch (ui-smoke scenario 17 evidence).
            Services.Localization.Localizer.ApplyToItems(NavView.MenuItems);
            Services.Localization.Localizer.ApplyToItems(NavView.FooterMenuItems);
            Services.Localization.Localizer.Apply(NavView);
            Services.Localization.Localizer.Apply(TitleBarRoot);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MinimizeCaption, Services.Localization.Loc.T("Minimize"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MaximizeCaption, Services.Localization.Loc.T("Maximize or restore"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CloseCaption, Services.Localization.Loc.T("Close"));
            var current = NavView.SelectedItem as Microsoft.UI.Xaml.Controls.NavigationViewItem;
            var pageType = current?.Tag switch
            {
                "apps" => typeof(AppsPage),
                "addapp" => typeof(AddAppPage),
                "updatehealth" => typeof(UpdateHealthPage),
                "importexport" => typeof(ImportExportPage),
                "logs" => typeof(LogsPage),
                "settings" => typeof(SettingsPage),
                _ => null
            };
            if (pageType != null)
            {
                // The four top-level pages are cached (NavigationCacheMode="Required") so switching
                // tabs does not rebuild a native tree. A cached page keeps the previous language's
                // literals, so the switch has to reach all of them: drop the cache for this
                // re-navigation (a "Required" page survives CacheSize = 0, so the pages themselves
                // are taken out of the cache) and translate whatever is still cached in place.
                var cacheSize = ContentFrame.CacheSize;
                var cachedPages = Pages.PageCacheRegistry.DisableCaching();
                // The split view's detail pane lives on its own frame and was built from the old
                // language's literals: clear it so the pane is rebuilt, not reused.
                if (ContentFrame.Content is Pages.AppsPage appsPage) appsPage.ClearDetailPane();
                try
                {
                    ContentFrame.CacheSize = 0;
                    ContentFrame.Navigate(pageType);
                }
                finally
                {
                    ContentFrame.CacheSize = cacheSize;
                    Pages.PageCacheRegistry.RestoreCaching(cachedPages);
                }
                Pages.PageCacheRegistry.ApplyLocalizationToAll();
            }
            }
            catch (System.Exception ex)
            {
                Services.Logging.AppLogger.Error("ApplyLocalization failed", ex);
                throw;
            }
        }

        private void NavView_Loaded(object sender, RoutedEventArgs e)
        {
            NavView.SelectedItem = NavView.MenuItems[0];
        }

        /// Shown once the store has actually been read (after InitAsync). The old check ran in
        /// NavView_Loaded, which can fire before the load finished and then reported nothing.
        private void ShowStorageProblemIfAny()
        {
            if (App.StorageProblem() is not { } problem) return;
            _ = DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    await new ThemedContentDialog
                    {
                        Title = Services.Localization.Loc.T("Stored data could not be read"),
                        Content = new Microsoft.UI.Xaml.Controls.TextBlock { Text = problem, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap },
                        CloseButtonText = Services.Localization.Loc.T("OK"),
                        XamlRoot = RootGrid.XamlRoot,
                    }.ShowAsync();
                }
                catch (Exception ex) { Services.Logging.AppLogger.Warn("Storage-problem dialog failed", ex); }
            });
        }

        private static Type? TagToPage(string tag) => tag switch
        {
            "apps" => typeof(AppsPage),
            "addapp" => typeof(AddAppPage),
            "updatehealth" => typeof(UpdateHealthPage),
            "importexport" => typeof(ImportExportPage),
            "logs" => typeof(LogsPage),
            "settings" => typeof(SettingsPage),
            _ => null
        };

        private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
            {
                Type? pageType = TagToPage(tag);
                if (pageType != null && ContentFrame.CurrentSourcePageType != pageType)
                {
                    ContentFrame.Navigate(pageType);
                }
            }
        }

        // SelectionChanged only fires when the selection CHANGES. Tapping the
        // already-selected nav item from a pushed page (app detail, options)
        // must still return to that section's root, matching upstream where
        // the tab always leads back to its list (the upstream detail also
        // shows a leading BackButton, lib/pages/app.dart:469-471). Without
        // this the user is stranded on the detail page: the current item is
        // already selected, so no SelectionChanged ever fires.
        private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
        {
            if (args.InvokedItemContainer is NavigationViewItem item && item.Tag is string tag)
            {
                Type? pageType = TagToPage(tag);
                if (pageType != null && ContentFrame.CurrentSourcePageType != pageType)
                {
                    ContentFrame.Navigate(pageType);
                }
            }
        }
    }
}
