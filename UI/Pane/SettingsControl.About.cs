using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Azom.Devices;
using Azom.Resources;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;
using Azom.Telemetry.Era;
using Azom.UI;
using SimHub.Plugins.OutputPlugins.Dash.GLCDTemplating;
using SimHub.Plugins.OutputPlugins.Dash.TemplatingCommon;
using SimHub.Plugins.OutputPlugins.EditorControls;
using SimHub.Plugins.OutputPlugins.GraphicalDash.Models;
using static Azom.UI.UiHelpers;
using SerialTrafficCapture = Azom.Diagnostics.SerialTrafficCapture;
using CaptureRedactor = Azom.Diagnostics.CaptureRedactor;

namespace Azom.UI
{
    public partial class SettingsControl : UserControl
    {

        // ── Diagnostics tab ─────────────────────────────────────────────
        // ===== About-tab link handlers =====

        private const string AboutGuidesUrl  = "https://azom.app/guides/";
        private const string AboutGitHubUrl  = "https://github.com/giantorth/AZOM";
        private const string AboutDiscordUrl = "https://discord.gg/J4enw43e62";
        private const string AboutSponsorUrl = "https://github.com/sponsors/giantorth";
        private const string AboutKofiUrl    = "https://ko-fi.com/giantorth";
        private const string PrivacyPolicyUrl = "https://azom.app/privacy/";

        private void AboutGuidesIndexButton_Click(object sender, System.Windows.RoutedEventArgs e) => UiHelpers.OpenExternalUrl(AboutGuidesUrl);
        private void AboutGitHubButton_Click(object sender, System.Windows.RoutedEventArgs e)  => UiHelpers.OpenExternalUrl(AboutGitHubUrl);
        private void AboutDiscordButton_Click(object sender, System.Windows.RoutedEventArgs e) => UiHelpers.OpenExternalUrl(AboutDiscordUrl);
        private void AboutSponsorButton_Click(object sender, System.Windows.RoutedEventArgs e) => UiHelpers.OpenExternalUrl(AboutSponsorUrl);
        private void AboutKofiButton_Click(object sender, System.Windows.RoutedEventArgs e)    => UiHelpers.OpenExternalUrl(AboutKofiUrl);
        private void BugReportPrivacyLink_Click(object sender, System.Windows.RoutedEventArgs e) => UiHelpers.OpenExternalUrl(PrivacyPolicyUrl);

        // Guide list published by the site at build time, in site order (grouped
        // by category). Fetched once per AppDomain; the built-in list below shows
        // until it arrives and stays if the fetch fails.
        private const string AboutGuidesJsonUrl = AboutGuidesUrl + "guides.json";
        private static volatile IReadOnlyList<(string Slug, string Title, string Url, string? Category, string? CategoryTitle)>? s_siteGuides;
        private static bool s_siteGuidesRequested;
        // Raised on a pool thread once s_siteGuides is set.
        private static event Action? s_siteGuidesUpdated;
        private bool _siteGuidesHooked;

        // Localized titles for the site's category slugs. Categories the site
        // adds later show with the site's English title.
        private static readonly (string Slug, Func<string> Title)[] AboutGuideCategories =
        {
            ("setup",               () => Strings.GuideCategory_Setup),
            ("wheelbase",           () => Strings.GuideCategory_Wheelbase),
            ("pedals",              () => Strings.GuideCategory_Pedals),
            ("shifters-and-stalks", () => Strings.GuideCategory_ShiftersStalks),
            ("leds",                () => Strings.GuideCategory_Leds),
            ("dashboard",           () => Strings.GuideCategory_Dashboard),
            ("controls",            () => Strings.GuideCategory_Controls),
            ("plugin",              () => Strings.GuideCategory_Plugin),
        };

        // Built-in fallback, and the localized titles for known slugs. Guides
        // the site adds later show with the site's English title.
        private static readonly (string Slug, Func<string> Title)[] AboutGuides =
        {
            ("getting-started",             () => Strings.Guide_GettingStarted),
            ("install-the-plugin",          () => Strings.Guide_InstallPlugin),
            ("linux-setup",                 () => Strings.Guide_LinuxSetup),
            ("add-your-device",             () => Strings.Guide_AddDevice),
            ("import-a-profile",            () => Strings.Guide_ImportProfile),
            ("configure-the-wheelbase",     () => Strings.Guide_ConfigureWheelbase),
            ("lfe-effects",                 () => Strings.Guide_LfeEffects),
            ("pedals-and-handbrake",        () => Strings.Guide_PedalsHandbrake),
            ("mbooster",                    () => Strings.Guide_MBooster),
            ("pedal-haptics",               () => Strings.Guide_PedalHaptics),
            ("ab9-shifter",                 () => Strings.Guide_Ab9Shifter),
            ("hgp-sgp-shifters",            () => Strings.Guide_HgpSgpShifters),
            ("stalks",                      () => Strings.Guide_Stalks),
            ("wheel-leds-and-knobs",        () => Strings.Guide_WheelLedsKnobs),
            ("atsr-led-profiles",           () => Strings.Guide_AtsrLeds),
            ("dashboard-and-channels",      () => Strings.Guide_DashboardChannels),
            ("wheel-files",                 () => Strings.Guide_WheelFiles),
            ("controls-and-actions",        () => Strings.Guide_ControlsActions),
            ("control-mapper",              () => Strings.Guide_ControlMapper),
            ("properties-and-actions",      () => Strings.Guide_PropertiesActions),
            ("sdk-and-iracing",             () => Strings.Guide_SdkIracing),
            ("options",                     () => Strings.Guide_PluginOptions),
            ("diagnostics-and-bug-reports", () => Strings.Guide_Diagnostics),
        };

        private void InitAboutGuides()
        {
            RenderAboutGuides();
            // Hook from Loaded only and re-hook on every Loaded (update-banner
            // pattern) so a control SimHub builds but never shows isn't pinned.
            Loaded += OnLoadedHookSiteGuides;
            Unloaded += OnUnloadedUnhookSiteGuides;
            if (s_siteGuidesRequested) return;
            s_siteGuidesRequested = true;
            _ = FetchSiteGuidesAsync();
        }

        private void OnLoadedHookSiteGuides(object sender, RoutedEventArgs e)
        {
            if (_siteGuidesHooked) return;
            s_siteGuidesUpdated += OnSiteGuidesUpdated;
            _siteGuidesHooked = true;
            // Subscribe before reading so a list landing in between isn't missed.
            RenderAboutGuides();
        }

        private void OnUnloadedUnhookSiteGuides(object sender, RoutedEventArgs e)
        {
            if (!_siteGuidesHooked) return;
            s_siteGuidesUpdated -= OnSiteGuidesUpdated;
            _siteGuidesHooked = false;
        }

        private void OnSiteGuidesUpdated()
            => _ = Dispatcher.BeginInvoke((Action)RenderAboutGuides);

        private static async System.Threading.Tasks.Task FetchSiteGuidesAsync()
        {
            try
            {
                string json = await UpdateCheck.UpdateCheckService.Http
                    .GetStringAsync(AboutGuidesJsonUrl + "?v=" + Uri.EscapeDataString(DiagnosticsTextBuilder.GetPluginVersion()))
                    .ConfigureAwait(false);
                var list = new List<(string Slug, string Title, string Url, string? Category, string? CategoryTitle)>();
                foreach (var item in Newtonsoft.Json.Linq.JArray.Parse(json))
                {
                    string? slug = (string?)item["slug"];
                    string? title = (string?)item["title"];
                    string? url = (string?)item["url"];
                    string? category = (string?)item["category"];
                    string? categoryTitle = (string?)item["categoryTitle"];
                    // Only open links on the guides site, whatever the file says.
                    if (string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(title)
                        || url == null || !url.StartsWith(AboutGuidesUrl, StringComparison.Ordinal))
                        continue;
                    list.Add((slug!, title!, url,
                        string.IsNullOrWhiteSpace(category) ? null : category,
                        string.IsNullOrWhiteSpace(categoryTitle) ? null : categoryTitle));
                }
                if (list.Count == 0) return;
                s_siteGuides = list;
                s_siteGuidesUpdated?.Invoke();
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[About] guide list fetch failed, using built-in list: {ex.Message}");
            }
        }

        private void RenderAboutGuides()
        {
            if (GuidesLeftColumn == null || GuidesRightColumn == null) return;
            var guides = new List<(string? Category, string? CategoryTitle, string Title, string Url)>();
            if (s_siteGuides != null)
            {
                foreach (var g in s_siteGuides)
                {
                    int k = Array.FindIndex(AboutGuides, a => a.Slug == g.Slug);
                    guides.Add((g.Category, g.CategoryTitle, k >= 0 ? AboutGuides[k].Title() : g.Title, g.Url));
                }
            }
            else
            {
                foreach (var g in AboutGuides)
                    guides.Add((null, null, g.Title(), AboutGuidesUrl + g.Slug + "/"));
            }

            // Groups in first-seen order. Guides without a category (the built-in
            // list, or a site list that lacks them) go last as header-less single
            // rows, so a flat list still splits evenly across the columns.
            var groups = new List<(string? Title, List<(string Title, string Url)> Links)>();
            var bySlug = new Dictionary<string, List<(string Title, string Url)>>(StringComparer.Ordinal);
            var uncategorized = new List<(string? Title, List<(string Title, string Url)> Links)>();
            foreach (var g in guides)
            {
                if (g.Category == null)
                {
                    uncategorized.Add((null, new List<(string Title, string Url)> { (g.Title, g.Url) }));
                    continue;
                }
                if (!bySlug.TryGetValue(g.Category, out var links))
                {
                    links = new List<(string Title, string Url)>();
                    bySlug[g.Category] = links;
                    int c = Array.FindIndex(AboutGuideCategories, a => a.Slug == g.Category);
                    groups.Add((c >= 0 ? AboutGuideCategories[c].Title() : g.CategoryTitle ?? g.Category, links));
                }
                links.Add((g.Title, g.Url));
            }
            groups.AddRange(uncategorized);

            // Whole groups per column, split where the taller column is shortest
            // (left wins ties). A header counts as one row.
            int Rows(int i) => groups[i].Links.Count + (groups[i].Title != null ? 1 : 0);
            int total = 0;
            for (int i = 0; i < groups.Count; i++) total += Rows(i);
            int split = 0, bestTaller = int.MaxValue, leftRows = 0;
            for (int k = 0; k <= groups.Count; k++)
            {
                if (k > 0) leftRows += Rows(k - 1);
                int taller = Math.Max(leftRows, total - leftRows);
                if (taller <= bestTaller) { bestTaller = taller; split = k; }
            }

            GuidesLeftColumn.Children.Clear();
            GuidesRightColumn.Children.Clear();
            var brush = TryFindResource("CyanBrush") as Brush;
            var font = TryFindResource("FontUi") as FontFamily;
            var headerStyle = TryFindResource("SectionTitleText") as Style;
            for (int i = 0; i < groups.Count; i++)
            {
                var column = i < split ? GuidesLeftColumn : GuidesRightColumn;
                if (groups[i].Title != null)
                {
                    var header = new TextBlock
                    {
                        Text = groups[i].Title,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, column.Children.Count == 0 ? 0 : 8, 0, 4),
                    };
                    if (headerStyle != null) header.Style = headerStyle;
                    column.Children.Add(header);
                }
                foreach (var (title, url) in groups[i].Links)
                {
                    var link = new Hyperlink(new Run(title)) { ToolTip = url };
                    link.Click += (s, e) => UiHelpers.OpenExternalUrl(url);
                    if (brush != null) link.Foreground = brush;
                    var text = new TextBlock(link)
                    {
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 13,
                        Margin = new Thickness(0, 0, 0, 6),
                    };
                    if (font != null) text.FontFamily = font;
                    column.Children.Add(text);
                }
            }
        }

        // Live state TextBlocks were removed (the FULL DIAGNOSTIC REPORT expander
        // shows the same content); BuildDiagnosticsDump now sources every line
        // straight from DiagnosticsTextBuilder.

        private void DiagCopyAll_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            try { ClipboardText.Set(this, BuildDiagnosticsDump(AzomPlugin.IsStreamerMode)); }
            catch { /* clipboard may be contested under Wine */ }
        }

        // maskIds: Streamer Mode render; the bundle passes false.
        private string BuildDiagnosticsDump(bool maskIds)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("=== Plugin ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildPluginInfo());
            sb.AppendLine();
            sb.AppendLine("=== Profiles ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildProfiles(_plugin));
            sb.AppendLine();
            sb.AppendLine("=== Control Mapper ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildControlMapper(_plugin));
            sb.AppendLine();
            sb.AppendLine("=== USB detection ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildUsbDetection(_plugin, maskIds));
            sb.AppendLine();
            sb.AppendLine("=== Standalone peripherals (own USB port) ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildStandalonePeripherals(_plugin, _data));
            sb.AppendLine();
            sb.AppendLine("=== mBooster pedals ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildMBoosterDevices(_plugin, _data, maskIds));
            sb.AppendLine();
            sb.AppendLine("=== S12 pedal vibration ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildPedalHaptics(_plugin, _data));
            sb.AppendLine();
            sb.AppendLine("=== Motion controller ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildMotionController(_plugin, maskIds));
            sb.AppendLine();
            sb.AppendLine("=== Stalks ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildStalks(_plugin, _data));
            sb.AppendLine();
            sb.AppendLine("=== Wheel identity ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildWheelIdentity(_data, _plugin.DetectionState, maskIds));
            sb.AppendLine();
            sb.AppendLine("=== Wheel LED zones ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildWheelLedZones(_plugin, _data));
            sb.AppendLine();
            sb.AppendLine("=== Base identity ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildBaseIdentity(_plugin, _data, maskIds));
            sb.AppendLine();
            sb.AppendLine("=== Pedals identity ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildPedalsIdentity(_plugin, _data));
            sb.AppendLine();
            sb.AppendLine("=== Wheel display identity ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildDisplayIdentity(_data.WheelDisplay, maskIds));
            sb.AppendLine();
            sb.AppendLine("=== Dash display identity ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildDisplayIdentity(_data.DashDisplay, maskIds));
            sb.AppendLine();
            sb.AppendLine("=== Standalone dashboard ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildStandaloneDashboardState(_plugin));
            sb.AppendLine();
            sb.AppendLine("=== Dashboard state ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildDashboardState(_plugin));
            sb.AppendLine();
            sb.AppendLine("=== Tile-server state ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildTileServer(_plugin));
            sb.AppendLine();
            sb.AppendLine("=== Session state ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildSessionState(_plugin));
            sb.AppendLine();
            sb.AppendLine("=== Wheel channel catalog ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildWheelCatalog(_plugin));
            sb.AppendLine();
            sb.AppendLine("=== Last subscription sent ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildSubscription(_plugin));
            sb.AppendLine();
            sb.AppendLine("=== Wheel response on the tier-def session (post-subscription window) ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildSubscriptionResponse(_plugin));
            sb.AppendLine();
            sb.AppendLine("=== Firmware debug (wire group 0x0E) ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildFirmwareDebug(_plugin));
            sb.AppendLine();
            sb.AppendLine("=== Device display log (session FF kind=14) ===");
            sb.AppendLine(DiagnosticsTextBuilder.BuildDeviceLog(_plugin, maskIds));
            return sb.ToString();
        }

        // ── Diagnostics bundle export ────────────────────────────────────
        // Capture is always-on (dual-segment ring in SerialTrafficCapture). The
        // "Export bundle" button (in the Report-a-problem card) saves the same
        // bundle locally; BuildBundleContent lives in SettingsControl.BugReport.cs.

        private async void SerialCaptureExport_Click(object sender, System.Windows.RoutedEventArgs e)
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            var modelSlug = DiagnosticsBundleWriter.BuildWheelModelFilenameSlug(_data?.WheelModelName);
            var prefix = string.IsNullOrEmpty(modelSlug) ? "" : modelSlug + "-";
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"{prefix}moza-diagnostics-bundle-{stamp}.zip",
                Filter = Strings.Diag_ZipFilter,
                DefaultExt = ".zip",
                AddExtension = true,
                OverwritePrompt = true,
            };
            if (dlg.ShowDialog(System.Windows.Window.GetWindow(this)) != true) return;

            var button = sender as System.Windows.Controls.Button;
            try
            {
                if (button != null) button.IsEnabled = false;
                // Diagnostics dump, two capture redaction passes, settings JSON and
                // the zip — seconds on a big capture, so off the dispatcher.
                string path = dlg.FileName;
                await System.Threading.Tasks.Task.Run(() =>
                    DiagnosticsBundleWriter.Write(path, BuildBundleContent(reportText: null)));
                SetBugReportStatus(string.Format(Strings.Status_ExportedTo, path));
            }
            catch (Exception ex)
            {
                MozaLog.Error($"[AZOM] Diagnostics export failed: {ex}");
                System.Windows.MessageBox.Show(
                    System.Windows.Window.GetWindow(this),
                    string.Format(Strings.Dialog_ExportFailed, ex.Message),
                    "AZOM",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
            }
            finally
            {
                if (button != null) button.IsEnabled = true;
            }
        }

    }
}
