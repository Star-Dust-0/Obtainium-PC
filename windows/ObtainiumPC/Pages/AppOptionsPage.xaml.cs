using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using ObtainiumPC.Models;
using ObtainiumPC.Services.Download;
using ObtainiumPC.Sources;
using ObtainiumPC.Sources.Forms;

namespace ObtainiumPC.Pages
{
    /// <summary>
    /// Per-app "Additional options" page. Renders the source's combined form spec
    /// (ported from lib/app_sources/app_source.dart + update_health.dart) and
    /// persists each change into the app's additionalSettings immediately, as the
    /// original dialog does.
    /// </summary>
    public sealed partial class AppOptionsPage : Page
    {
        private TrackedApp? _app;
        private bool _building;
        private bool _dirty;
        private readonly List<Func<Task>> _flushers = new();
        // Per-field debounce timers: a running DispatcherQueueTimer keeps firing after the page is gone.
        private readonly List<Microsoft.UI.Dispatching.DispatcherQueueTimer> _timers = new();

        public AppOptionsPage()
        {
            this.InitializeComponent();
            Loaded += (_, _) => Services.Localization.Localizer.Apply(this);
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            await App.InitAsync();
            var id = e.Parameter as string;
            _app = App.SnapshotApps().FirstOrDefault(a => a.Id == id);
            if (_app == null) { Frame.GoBack(); return; }
            TitleText.Text = _app.FinalName + " options";
            BuildForm();
        }

        protected override async void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            foreach (var timer in _timers) { try { timer.Stop(); } catch { } }
            _timers.Clear();
            var app = _app;
            try
            {
                foreach (var f in _flushers.ToList()) await f();
                // Filters, pre-release and version options change what the last check found: check again now
                // instead of showing the old result until the next scheduled check.
                if (_dirty && app != null)
                {
                    _dirty = false;
                    await App.Updater.CheckAppAsync(app.Url, app.AdditionalSettings, app);
                    await App.SaveAppsAsync();
                    Services.Updates.BackgroundUpdateService.Instance.NotifyAppsChanged();
                }
            }
            catch (Exception ex) { Services.Logging.AppLogger.Warn("Re-check after option change failed: " + ex.Message); }
        }

        private void BuildForm()
        {
            if (_app == null) return;
            _building = true;
            FormPanel.Children.Clear();
            _flushers.Clear();

            if (!SourceCatalog.TryResolve(_app.Url, App.Settings, out var source, _app.OverrideSource) || source == null)
            {
                FormPanel.Children.Add(new TextBlock
                {
                    Text = "This app's source is not supported yet, so its options cannot be shown.",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Pages.ThemeLookup.Brush("TextFillColorSecondaryBrush"),
                });
                _building = false;
                return;
            }

            var rows = AppOptionFormSpec.Build(source);
            var stored = _app.AdditionalSettings;

            foreach (var row in rows)
            foreach (var item in row)
            {
                switch (item.Kind)
                {
                    case OptionFormItemKind.Header:
                        FormPanel.Children.Add(new TextBlock
                        {
                            Text = item.Label,
                            Style = Pages.ThemeLookup.Style("SubtitleTextBlockStyle"),
                            Margin = new Thickness(0, 20, 0, 6),
                        });
                        break;

                    case OptionFormItemKind.Switch:
                    {
                        var initial = stored.TryGetValue(item.Key, out var sv) && sv.ValueKind is JsonValueKind.True or JsonValueKind.False
                            ? sv.GetBoolean() : item.DefaultBool;
                        if (item.SpecialCodec == "intermediateLinkAutoArch")
                            initial = GetIntermediateLinkFieldBool(stored, "autoLinkFilterByArch");
                        if (item.Disabled) initial = false; // disabled items are forced off, as upstream does
                        var toggle = new ToggleSwitch
                        {
                            Header = item.Label,
                            IsOn = initial,
                            IsEnabled = !item.Disabled,
                            Margin = new Thickness(0, 4, 0, 4),
                        };
                        var key = item.Key;
                        toggle.Toggled += async (_, _) =>
                        {
                            if (_building || _app == null) return;
                            if (item.SpecialCodec == "intermediateLinkAutoArch")
                                SetIntermediateLinkField(_app, "autoLinkFilterByArch", toggle.IsOn);
                            else
                                _app.SetSetting(key, toggle.IsOn);
                            _dirty = true;
                            await App.SaveAppsAsync();
                        };
                        FormPanel.Children.Add(toggle);
                        break;
                    }

                    case OptionFormItemKind.Text:
                    {
                        string initial;
                        if (item.SpecialCodec == "requestHeader")
                            initial = string.Join("\n", DecodeHeaderLines(stored));
                        else if (item.SpecialCodec == "intermediateLink")
                            initial = GetIntermediateLinkField(stored, "customLinkFilterRegex") ?? "";
                        else
                            initial = stored.TryGetValue(item.Key, out var sv) && sv.ValueKind == JsonValueKind.String
                                ? sv.GetString() ?? "" : item.DefaultString ?? "";
                        var box = new TextBox
                        {
                            Header = item.Label,
                            Text = initial,
                            PlaceholderText = item.Hint ?? "",
                            TextWrapping = TextWrapping.Wrap,
                            AcceptsReturn = item.SpecialCodec == "requestHeader",
                            MinHeight = item.SpecialCodec == "requestHeader" ? 90 : 0,
                        };
                        var error = new TextBlock
                        {
                            Foreground = Pages.ThemeLookup.Brush("SystemFillColorCriticalBrush"),
                            FontSize = 12,
                            Visibility = Visibility.Collapsed,
                            Margin = new Thickness(0, 2, 0, 6),
                        };
                        var key = item.Key;
                        var validateRegex = item.ValidateRegex;
                        var pending = false;
                        async Task Commit()
                        {
                            if (_building || _app == null || !pending) return;
                            pending = false;
                            var value = box.Text.Trim();
                            if (validateRegex && value.Length > 0)
                            {
                                try { _ = Services.Versioning.UserRegex.Create(value); error.Visibility = Visibility.Collapsed; }
                                catch (ArgumentException)
                                {
                                    error.Text = "Invalid regular expression; not saved.";
                                    error.Visibility = Visibility.Visible;
                                    return;
                                }
                            }
                            error.Visibility = Visibility.Collapsed;
                            if (item.SpecialCodec == "requestHeader")
                                SaveHeaderLines(_app, box.Text);
                            else if (item.SpecialCodec == "intermediateLink")
                                SetIntermediateLinkField(_app, "customLinkFilterRegex", value.Length == 0 ? null : value);
                            else
                                _app.SetSetting(key, value.Length == 0 ? null : value);
                            _dirty = true;
                            await App.SaveAppsAsync();
                        }
                        // Saved when the box loses focus, shortly after typing stops, and when the page is left,
                        // so closing the window right after typing does not lose the edit.
                        var timer = DispatcherQueue.CreateTimer();
                        _timers.Add(timer);
                        timer.Interval = TimeSpan.FromMilliseconds(700);
                        timer.IsRepeating = false;
                        timer.Tick += async (_, _) => await Commit();
                        box.TextChanged += (_, _) => { if (_building) return; pending = true; timer.Stop(); timer.Start(); };
                        box.LostFocus += async (_, _) => { timer.Stop(); await Commit(); };
                        _flushers.Add(Commit);
                        FormPanel.Children.Add(box);
                        FormPanel.Children.Add(error);
                        break;
                    }

                    case OptionFormItemKind.ChoiceList:
                    {
                        var current = stored.TryGetValue(item.Key, out var sv) && sv.ValueKind == JsonValueKind.String
                            ? sv.GetString() : null;
                        current ??= item.DefaultString ?? "";
                        var combo = new ComboBox { Header = item.Label, MinWidth = 260, Margin = new Thickness(0, 4, 0, 8) };
                        var values = new List<string>();
                        var selectedIndex = 0;
                        for (var i = 0; i < item.Options.Count; i++)
                        {
                            var opt = item.Options[i];
                            values.Add(opt.Key);
                            combo.Items.Add(new ComboBoxItem { Content = opt.Value, Tag = opt.Key });
                            if (opt.Key == current) selectedIndex = i;
                        }
                        combo.SelectedIndex = selectedIndex;
                        var key = item.Key;
                        combo.SelectionChanged += async (_, _) =>
                        {
                            if (_building || _app == null || combo.SelectedIndex < 0) return;
                            _app.SetSetting(key, values[combo.SelectedIndex]);
                            _dirty = true;
                            await App.SaveAppsAsync();
                        };
                        FormPanel.Children.Add(combo);
                        break;
                    }
                }
            }

            AddSilentInstallSection();
            _building = false;
        }

        /// <summary>Per-app silent install override; the global switch lives in Settings.</summary>
        private void AddSilentInstallSection()
        {
            if (_app == null) return;
            FormPanel.Children.Add(new TextBlock
            {
                Text = "Installing",
                Style = Pages.ThemeLookup.Style("SubtitleTextBlockStyle"),
                Margin = new Thickness(0, 20, 0, 6),
            });
            var current = (_app.GetSettingString(SilentInstallPolicy.PerAppSettingKey) ?? string.Empty).Trim().ToLowerInvariant();
            var combo = new ComboBox { Header = "Install updates silently", MinWidth = 260, Margin = new Thickness(0, 4, 0, 8) };
            combo.Items.Add(new ComboBoxItem { Content = "Use the setting from Settings", Tag = "" });
            combo.Items.Add(new ComboBoxItem { Content = "Always silent for this app", Tag = "on" });
            combo.Items.Add(new ComboBoxItem { Content = "Always ask me (interactive)", Tag = "off" });
            combo.SelectedIndex = current switch { "on" => 1, "off" => 2, _ => 0 };
            combo.SelectionChanged += async (_, _) =>
            {
                if (_building || _app == null || combo.SelectedItem is not ComboBoxItem item) return;
                var tag = item.Tag as string ?? string.Empty;
                _app.SetSetting(SilentInstallPolicy.PerAppSettingKey, tag.Length == 0 ? null : tag);
                await App.SaveAppsAsync();
            };
            FormPanel.Children.Add(combo);

            var args = new TextBox
            {
                Header = "Custom silent arguments (optional)",
                Text = _app.GetSettingString(SilentInstallPolicy.PerAppArgumentsKey) ?? string.Empty,
                PlaceholderText = "e.g. /VERYSILENT /NORESTART",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 8),
            };
            var pending = false;
            async Task Commit()
            {
                if (_building || _app == null || !pending) return;
                pending = false;
                var value = args.Text.Trim();
                _app.SetSetting(SilentInstallPolicy.PerAppArgumentsKey, value.Length == 0 ? null : value);
                await App.SaveAppsAsync();
            }
            var timer = DispatcherQueue.CreateTimer();
            _timers.Add(timer);
            timer.Interval = TimeSpan.FromMilliseconds(700);
            timer.IsRepeating = false;
            timer.Tick += async (_, _) => await Commit();
            args.TextChanged += (_, _) => { if (_building) return; pending = true; timer.Stop(); timer.Start(); };
            args.LostFocus += async (_, _) => { timer.Stop(); await Commit(); };
            _flushers.Add(Commit);
            FormPanel.Children.Add(args);
            FormPanel.Children.Add(new TextBlock
            {
                Text = "Only used when this app installs silently. Leave empty to use the installer's own quiet switches.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = Pages.ThemeLookup.Brush("TextFillColorSecondaryBrush"),
            });

            // Portable apps: optional Windows integration applied after each extraction.
            var shortcut = new ToggleSwitch
            {
                Header = "Add a Start Menu shortcut after a portable update",
                IsOn = _app.GetSettingBool(PortableIntegrationService.StartMenuShortcutKey),
                Margin = new Thickness(0, 12, 0, 4),
            };
            shortcut.Toggled += async (_, _) =>
            {
                if (_building || _app == null) return;
                _app.SetSetting(PortableIntegrationService.StartMenuShortcutKey, shortcut.IsOn);
                await App.SaveAppsAsync();
            };
            FormPanel.Children.Add(shortcut);

            var shims = new ToggleSwitch
            {
                Header = "Expose this app's command-line tools in PATH",
                IsOn = _app.GetSettingBool(PortableIntegrationService.ShimsKey),
                Margin = new Thickness(0, 4, 0, 4),
            };
            shims.Toggled += async (_, _) =>
            {
                if (_building || _app == null) return;
                _app.SetSetting(PortableIntegrationService.ShimsKey, shims.IsOn);
                await App.SaveAppsAsync();
            };
            FormPanel.Children.Add(shims);
            FormPanel.Children.Add(new TextBlock
            {
                Text = "Both apply to portable apps after their next update. The shims live in one folder that is added to your user PATH once.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = Pages.ThemeLookup.Brush("TextFillColorSecondaryBrush"),
            });
        }

        // ---- Structured-setting codecs (intermediateLink, requestHeader) ----

        private static List<string> DecodeHeaderLines(Dictionary<string, JsonElement> stored)
        {
            var lines = new List<string>();
            if (stored.TryGetValue("requestHeader", out var rh) && rh.ValueKind == JsonValueKind.Array)
                foreach (var e in rh.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.Object
                        && e.TryGetProperty("requestHeader", out var hv) && hv.ValueKind == JsonValueKind.String)
                        lines.Add(hv.GetString() ?? "");
            return lines;
        }

        private static void SaveHeaderLines(TrackedApp app, string text)
        {
            var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Contains(':')).ToList();
            if (lines.Count == 0) { app.SetSetting("requestHeader", null); return; }
            app.SetSetting("requestHeader",
                lines.Select(l => new Dictionary<string, string> { ["requestHeader"] = l }).ToList());
        }

        private static Dictionary<string, JsonElement>? GetIntermediateLinkEntry(Dictionary<string, JsonElement> stored)
        {
            if (stored.TryGetValue("intermediateLink", out var il) && il.ValueKind == JsonValueKind.Array)
                foreach (var e in il.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.Object)
                        return e.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            return null;
        }

        private static string? GetIntermediateLinkField(Dictionary<string, JsonElement> stored, string field)
        {
            var entry = GetIntermediateLinkEntry(stored);
            return entry != null && entry.TryGetValue(field, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;
        }

        private static bool GetIntermediateLinkFieldBool(Dictionary<string, JsonElement> stored, string field)
        {
            var entry = GetIntermediateLinkEntry(stored);
            return entry != null && entry.TryGetValue(field, out var v) && v.ValueKind == JsonValueKind.True;
        }

        private static void SetIntermediateLinkField(TrackedApp app, string field, object? value)
        {
            var entry = GetIntermediateLinkEntry(app.AdditionalSettings) ?? new Dictionary<string, JsonElement>();
            if (value == null) entry.Remove(field);
            else entry[field] = JsonSerializer.SerializeToElement(value);
            // Only the first entry is edited here; further entries of an imported app are kept as they are.
            var all = new List<JsonElement>();
            var replaced = false;
            if (app.AdditionalSettings.TryGetValue("intermediateLink", out var il) && il.ValueKind == JsonValueKind.Array)
                foreach (var e in il.EnumerateArray())
                {
                    if (!replaced && e.ValueKind == JsonValueKind.Object) { all.Add(JsonSerializer.SerializeToElement(entry)); replaced = true; }
                    else all.Add(e.Clone());
                }
            if (!replaced) all.Insert(0, JsonSerializer.SerializeToElement(entry));
            app.SetSetting("intermediateLink", all);
        }
    }
}
