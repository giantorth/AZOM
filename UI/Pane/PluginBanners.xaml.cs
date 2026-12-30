using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Azom.Devices;
using Azom.Integration;
using Azom.Resources;
using Azom.UI.UpdateCheck;

namespace Azom.UI
{
    /// <summary>
    /// Unified, self-contained banner stack shown at the top of the plugin pane
    /// and every SimHub device page: status hints + update notification + SDK
    /// nudge. Resolves <see cref="AzomPlugin.Instance"/> and repaints itself on a
    /// 500 ms tick (only while loaded), so hosts just drop the tag in — no wiring
    /// required beyond the optional in-app navigation delegates below.
    ///
    /// The update install is driven through the session-scoped <see
    /// cref="UpdateInstallCoordinator"/> so this control and the plugin pane's
    /// Updates tab share one install flow + in-progress state and
    /// never diverge.
    /// </summary>
    public partial class PluginBanners : UserControl
    {
        private readonly DispatcherTimer _timer;
        private IReadOnlyList<StatusHint>? _lastHints;
        private bool _coordinatorHooked;

        /// <summary>
        /// Optional in-app navigation for the SDK nudge's "Configure" button
        /// (plugin pane: switch to the Options tab, where the SDK toggles live).
        /// Null on device pages → the Configure button is hidden (there is no
        /// such tab to reach from a device
        /// page); Dismiss still works and persists.
        /// </summary>
        public Action? ConfigureSdkInApp { get; set; }

        /// <summary>
        /// Plugin pane only: opens its Status tab. When set, device-specific hints
        /// (<see cref="StatusHint.DeviceKey"/>) leave the banner stack for that tab
        /// and one summary line points there. Null on device pages, which keep
        /// every hint as its own banner.
        /// </summary>
        public Action? OpenStatusInApp { get; set; }

        /// <summary>Plugin pane only: the Status tab is showing, so the summary line is hidden.</summary>
        public Func<bool>? StatusInView { get; set; }

        /// <summary>Plugin pane only: the Updates tab is showing its own update banner, so this one is hidden.</summary>
        public Func<bool>? UpdatesInView { get; set; }

        public PluginBanners()
        {
            InitializeComponent();
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _timer.Tick += (_, __) => Refresh();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (!_coordinatorHooked)
            {
                UpdateInstallCoordinator.Instance.Progress += OnInstallProgress;
                UpdateInstallCoordinator.Instance.Completed += OnInstallCompleted;
                _coordinatorHooked = true;
            }
            Refresh();
            if (!_timer.IsEnabled) _timer.Start();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _timer.Stop();
            // Unsubscribe (a device page may unload/reload), but do NOT cancel an
            // in-flight install — the coordinator runs it to completion regardless
            // of which UI is showing.
            if (_coordinatorHooked)
            {
                UpdateInstallCoordinator.Instance.Progress -= OnInstallProgress;
                UpdateInstallCoordinator.Instance.Completed -= OnInstallCompleted;
                _coordinatorHooked = false;
            }
        }

        internal void Refresh()
        {
            RefreshLegacyPluginBanner();
            RefreshNewBaseBanner();
            RefreshHints();
            // Skip the update repaint mid-install so it doesn't clobber the live
            // progress line (progress + completion are event-driven instead).
            if (!UpdateInstallCoordinator.Instance.InstallInProgress) RefreshUpdateBanner();
            HeaderUpdateHost.Visibility = UpdatesInView?.Invoke() == true ? Visibility.Collapsed : Visibility.Visible;
            RefreshSdkPrompt();
            RefreshLegacyLfeBanner();
            RefreshDashUpdateBanner();
        }

        // ===== 0. AZOM 1.x coexistence =====

        private void RefreshLegacyPluginBanner()
        {
            if (!LegacyPlugin.RestartRequired)
            {
                LegacyPluginBanner.Visibility = Visibility.Collapsed;
                return;
            }
            LegacyPluginBanner.Visibility = Visibility.Visible;
            // MozaPlugin.dll couldn't be renamed, so it would load again after a restart.
            string? error = LegacyPlugin.RetireError;
            LegacyPluginBannerErrorText.Text = error == null ? "" : Strings.Status_InstallFailedWriteDenied;
            LegacyPluginBannerErrorText.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        }

        // Device pages can outlive the plugin instance across a reload, so there may be no Instance.
        private void LegacyPluginRestart_Click(object sender, RoutedEventArgs e)
        {
            LegacyPluginRestartButton.IsEnabled = false;
            var plugin = AzomPlugin.Instance;
            bool ok = plugin != null ? plugin.RestartSimHub() : AzomPlugin.RequestSimHubRestart(null);
            if (!ok) LegacyPluginRestartButton.IsEnabled = true;
        }

        // ===== 0b. Wheelbase of another torque =====

        private void RefreshNewBaseBanner()
        {
            var offer = AzomPlugin.Instance?.BaseFfbRescale?.Pending;
            NewBaseBanner.Visibility = offer != null ? Visibility.Visible : Visibility.Collapsed;
            if (offer == null) return;
            // Torque ratio, always shown above 1.
            bool stronger = offer.To.RatedNm > offer.From.RatedNm;
            double ratio = stronger ? offer.To.RatedNm / offer.From.RatedNm : offer.From.RatedNm / offer.To.RatedNm;
            NewBaseBannerText.Text = string.Format(
                stronger ? Strings.Banner_NewBaseStrongerFmt : Strings.Banner_NewBaseWeakerFmt,
                BaseModelInfo.GetFriendlyName(offer.From.Model), offer.From.RatedNm.ToString("0.#"),
                BaseModelInfo.GetFriendlyName(offer.To.Model), offer.To.RatedNm.ToString("0.#"),
                ratio.ToString("0.00"));
        }

        private void NewBaseRescale_Click(object sender, RoutedEventArgs e)
        {
            try { AzomPlugin.Instance?.BaseFfbRescale?.Accept(); }
            catch (Exception ex) { MozaLog.Warn($"[PluginBanners] FFB rescale failed: {ex}"); }
            RefreshNewBaseBanner();
        }

        private void NewBaseCancel_Click(object sender, RoutedEventArgs e)
        {
            AzomPlugin.Instance?.BaseFfbRescale?.Decline();
            RefreshNewBaseBanner();
        }

        // ===== 1. Status hints (device ones fold into the Status tab on the plugin pane) =====

        private void RefreshHints()
        {
            var plugin = AzomPlugin.Instance;
            var now = DateTime.UtcNow;
            IReadOnlyList<StatusHint> hints = plugin == null
                ? Array.Empty<StatusHint>()
                : StatusHintBuilder.Build(plugin, now);

            int attention = 0;
            if (OpenStatusInApp != null && plugin != null)
            {
                // Unguarded, a throw reaches SimHub's dispatcher handler twice a
                // second. On failure the device hints stay up as banners.
                try
                {
                    attention = DeviceStatusBuilder.Build(plugin, now, hints, includeSimHubDevices: false).AttentionCount;
                    var global = new List<StatusHint>(hints.Count);
                    foreach (var h in hints)
                        if (h.DeviceKey == null) global.Add(h);
                    hints = global;
                }
                catch (Exception ex)
                {
                    MozaLog.DebugIfChanged("ui-tick-banner-status", $"[PluginBanners] Status count failed: {ex}");
                }
            }

            if (!StatusHint.ListEquals(_lastHints, hints))
            {
                HintList.ItemsSource = hints;
                _lastHints = hints;
            }
            PaintStatusSummary(attention);
        }

        private void PaintStatusSummary(int attention)
        {
            bool inView = false;
            try { inView = StatusInView?.Invoke() == true; } catch { }
            bool show = attention > 0 && !inView;
            StatusSummaryBanner.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show)
                StatusSummaryText.Text = string.Format(Strings.Banner_DevicesNeedAttentionFmt, attention);
        }

        private void StatusSummaryOpen_Click(object sender, RoutedEventArgs e)
        {
            try { OpenStatusInApp?.Invoke(); }
            catch (Exception ex) { MozaLog.Debug($"[PluginBanners] Status nav failed: {ex.Message}"); }
            RefreshHints();
        }

        // Restart button on the device-definition-deployed banner. It lives inside
        // the ItemsControl template (no x:Name), so disable the clicked button
        // directly to block a double-fire, re-enabling only if the exit request
        // couldn't be issued.
        private void HintRestart_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button != null) button.IsEnabled = false;
            bool ok = AzomPlugin.Instance?.RestartSimHub() ?? false;
            if (!ok && button != null) button.IsEnabled = true;
        }

        // ===== 2. Update banner =====

        private void RefreshUpdateBanner()
        {
            var s = AzomPlugin.Instance?.Settings;
            string current = DiagnosticsTextBuilder.GetPluginVersion();
            string latest = s?.LastSeenLatestVersion ?? "";
            UpdateInstallCoordinator.Instance.Compute(
                s, current, latest, out bool visible, out bool pendingRestart, out bool hasAsset);
            PaintHeaderBanner(visible, pendingRestart, hasAsset, current, latest);
        }

        private void PaintHeaderBanner(
            bool visible, bool pendingRestart, bool hasAsset, string current, string latest)
        {
            if (HeaderUpdateBanner == null) return;
            if (!visible) { HeaderUpdateBanner.Visibility = Visibility.Collapsed; return; }

            HeaderUpdateBanner.Visibility = Visibility.Visible;
            if (HeaderUpdateBannerProgressText != null)
                HeaderUpdateBannerProgressText.Visibility = Visibility.Collapsed;

            if (pendingRestart)
            {
                if (HeaderUpdateBannerText != null)
                    HeaderUpdateBannerText.Text = string.Format(
                        Strings.Status_InstalledRestartRequired, latest);
                if (HeaderUpdateInstallButton != null)
                    HeaderUpdateInstallButton.Visibility = Visibility.Collapsed;
                if (HeaderUpdateRestartButton != null)
                {
                    HeaderUpdateRestartButton.Visibility = Visibility.Visible;
                    HeaderUpdateRestartButton.IsEnabled = true;
                }
            }
            else
            {
                if (HeaderUpdateBannerText != null)
                    HeaderUpdateBannerText.Text = $"{Strings.Label_UpdateAvailable}: v{current} → v{latest}";
                if (HeaderUpdateInstallButton != null)
                {
                    HeaderUpdateInstallButton.Visibility = hasAsset ? Visibility.Visible : Visibility.Collapsed;
                    HeaderUpdateInstallButton.IsEnabled = true;
                }
                if (HeaderUpdateRestartButton != null)
                    HeaderUpdateRestartButton.Visibility = Visibility.Collapsed;

                string failure = UpdateInstallCoordinator.Instance.FailureTextFor(latest);
                if (HeaderUpdateBannerProgressText != null && failure.Length > 0)
                {
                    HeaderUpdateBannerProgressText.Text = failure;
                    HeaderUpdateBannerProgressText.Visibility = Visibility.Visible;
                }
            }
        }

        // Disable Install + show an indeterminate progress line while the
        // download/extract/swap runs.
        private void SetHeaderState_Installing()
        {
            if (HeaderUpdateBanner == null) return;
            HeaderUpdateBanner.Visibility = Visibility.Visible;
            if (HeaderUpdateInstallButton != null) HeaderUpdateInstallButton.IsEnabled = false;
            if (HeaderUpdateRestartButton != null) HeaderUpdateRestartButton.Visibility = Visibility.Collapsed;
            if (HeaderUpdateBannerProgressText != null)
            {
                HeaderUpdateBannerProgressText.Visibility = Visibility.Visible;
                HeaderUpdateBannerProgressText.Text = Strings.Status_DownloadingStart;
            }
        }

        private async void HeaderUpdateInstall_Click(object sender, RoutedEventArgs e)
            => await UpdateInstallCoordinator.Instance.InstallLatestAsync(AzomPlugin.Instance?.Settings, SetHeaderState_Installing);

        private void HeaderUpdateRestart_Click(object sender, RoutedEventArgs e)
            => UpdateInstallCoordinator.RestartSimHub(HeaderUpdateRestartButton);

        private void HeaderUpdateNotes_Click(object sender, RoutedEventArgs e)
        {
            try { SettingsControl.ShowUpdatesTab(AzomPlugin.Instance); }
            catch (Exception ex) { MozaLog.Warn($"[PluginBanners] opening the Updates tab failed: {ex.Message}"); }
        }

        private void HeaderUpdateDismiss_Click(object sender, RoutedEventArgs e)
        {
            UpdateInstallCoordinator.DismissLatest(AzomPlugin.Instance);
            RefreshUpdateBanner();
            // Repaint the Updates tab now rather than on its next tick.
            try { SettingsControl.Instance?.RefreshUpdateNotifications(); } catch { }
        }

        // ----- install progress / completion (from the coordinator, on UI thread) -----

        private void OnInstallProgress(InstallProgress p)
        {
            if (HeaderUpdateBannerProgressText == null) return;
            string? text;
            switch (p.Phase)
            {
                case InstallPhase.Downloading:
                    text = p.TotalBytes <= 0
                        ? string.Format(Strings.Status_DownloadingIndeterminate, UiHelpers.FormatBytes(p.BytesDownloaded))
                        : string.Format(
                            Strings.Status_Downloading,
                            (int)Math.Round(p.Fraction * 100),
                            UiHelpers.FormatBytes(p.BytesDownloaded),
                            UiHelpers.FormatBytes(p.TotalBytes));
                    break;
                case InstallPhase.Extracting:
                    text = Strings.Status_Extracting;
                    break;
                case InstallPhase.Installing:
                    text = Strings.Status_Installing;
                    break;
                default:
                    return; // Done/Idle/Failed — final state set by OnInstallCompleted
            }
            HeaderUpdateBannerProgressText.Visibility = Visibility.Visible;
            HeaderUpdateBannerProgressText.Text = text;
        }

        // On success the repaint flips to the pending-restart state (the .old probe
        // now returns true); on failure it shows the available state plus the error.
        private void OnInstallCompleted(InstallResult r) => RefreshUpdateBanner();

        // ===== 3. SDK nudge =====

        private void RefreshSdkPrompt()
        {
            var s = AzomPlugin.Instance?.Settings;
            bool show = s != null && !s.SdkEmulationEnabled && !s.SdkPromptDismissed;
            SdkPromptBanner.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            // Configure can only reach the Options tab on the plugin pane.
            if (SdkPromptConfigureButton != null)
                SdkPromptConfigureButton.Visibility =
                    ConfigureSdkInApp != null ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SdkPromptConfigure_Click(object sender, RoutedEventArgs e)
        {
            try { ConfigureSdkInApp?.Invoke(); }
            catch (Exception ex) { MozaLog.Debug($"[PluginBanners] SDK nav failed: {ex.Message}"); }
            DismissSdkPrompt(); // both buttons dismiss permanently
        }

        private void SdkPromptDismiss_Click(object sender, RoutedEventArgs e) => DismissSdkPrompt();

        private void DismissSdkPrompt()
        {
            var plugin = AzomPlugin.Instance;
            var s = plugin?.Settings;
            if (s != null && !s.SdkPromptDismissed)
            {
                s.SdkPromptDismissed = true;
                try { plugin!.PersistSettings(); } catch { /* best-effort */ }
            }
            RefreshSdkPrompt();
        }

        // ===== 4. Pre-1.6 wheelbase haptics migration =====

        // Stays up across the restart AND the "add the model-named device" step, so
        // it is persisted rather than session-scoped. Cleared by the import itself
        // once the settings actually land on the new device.
        private void RefreshLegacyLfeBanner()
        {
            var s = AzomPlugin.Instance?.Settings;
            LegacyLfeBanner.Visibility =
                s != null && s.LegacyLfeMigrationPending ? Visibility.Visible : Visibility.Collapsed;
        }

        private void LegacyLfeDismiss_Click(object sender, RoutedEventArgs e)
        {
            var plugin = AzomPlugin.Instance;
            var s = plugin?.Settings;
            if (s != null && s.LegacyLfeMigrationPending)
            {
                s.LegacyLfeMigrationPending = false;
                try { plugin!.PersistSettings(); } catch { /* best-effort */ }
            }
            RefreshLegacyLfeBanner();
        }

        // ===== 5. Generated dashboard update =====

        private void RefreshDashUpdateBanner()
        {
            var names = Integration.ControlDash.DashTemplateInstaller.PendingNames;
            DashUpdateBanner.Visibility = names.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (names.Count > 0)
                DashUpdateBannerText.Text = string.Format(Strings.Banner_DashUpdate, string.Join(", ", names));
        }

        private void DashUpdateInstall_Click(object sender, RoutedEventArgs e)
        {
            Integration.ControlDash.DashTemplateInstaller.InstallPending();
            RefreshDashUpdateBanner();
        }

        private void DashUpdateDismiss_Click(object sender, RoutedEventArgs e)
        {
            var plugin = AzomPlugin.Instance;
            if (plugin != null) Integration.ControlDash.DashTemplateInstaller.DismissPending(plugin);
            RefreshDashUpdateBanner();
        }
    }
}
