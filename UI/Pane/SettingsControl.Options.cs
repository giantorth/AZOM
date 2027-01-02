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
using Azom.Devices.Ui;
using Azom.Resources;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;
using Azom.UI;
using SimHub.Plugins.OutputPlugins.Dash.GLCDTemplating;
using SimHub.Plugins.OutputPlugins.Dash.TemplatingCommon;
using SimHub.Plugins.OutputPlugins.EditorControls;
using SimHub.Plugins.OutputPlugins.GraphicalDash.Models;
using static Azom.UI.UiHelpers;
using SerialTrafficCapture = Azom.Diagnostics.SerialTrafficCapture;
using CaptureRedactor = Azom.Diagnostics.CaptureRedactor;
using Azom.Settings;
using Azom.Devices.Extensions;

namespace Azom.UI
{
    public partial class SettingsControl : UserControl
    {

        // ===== Connection toggle =====

        private void ConnectionToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            _plugin.SetConnectionEnabled(ConnectionToggle.IsChecked == true);
        }

        // ===== Options tab =====

        // Settings-backed controls, on page load and after Clear all settings.
        private void SeedOptionsControls()
        {
            using (_suppressor.Begin())
            {
                var s = _plugin.Settings;
                ConnectionToggle.IsChecked = s.ConnectionEnabled;
                AutoApplyProfileCheck.IsChecked = s.AutoApplyProfileOnLaunch;
                SyncLanguageCombo();
                SyncDefaultTabCombo();
                StreamerModeCheck.IsChecked = s.StreamerMode;
                ShowAllTabsCheck.IsChecked = s.ShowAllTabs;
                MultipleWheelsCheck.IsChecked = s.MultipleWheelsPerModel;
                Ab9DetectionCheck.IsChecked = s.Ab9DetectionEnabled;
                PauseHapticsWithoutWheelCheck.IsChecked = s.PauseWheelbaseHapticsWhenWheelRemoved;
                SyncPedalHapticsSourceCombo();
                SyncWheelbaseLfeSourceCombo();
                SyncMBoosterSourceCombo();
                int kaSec = s.WheelKeepaliveTimeoutSec;
                KeepaliveTimeoutSlider.Value = Math.Max(KeepaliveTimeoutSlider.Minimum, Math.Min(KeepaliveTimeoutSlider.Maximum, kaSec));
                KeepaliveTimeoutValue.Text = $"{kaSec} s";
                LiveTorqueIntervalSlider.Value = s.LiveTorquePollIntervalMs;
                LiveTorqueIntervalValue.Text = $"{(int)LiveTorqueIntervalSlider.Value} ms";
                SyncSdkToggles();
                SyncMcpToggle();
            }
        }

        private void AutoApplyProfileCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            _plugin.Settings.AutoApplyProfileOnLaunch = AutoApplyProfileCheck.IsChecked == true;
            _plugin.SaveSettings();
        }

        // ===== Default tab =====

        // One entry per MainTabs tab, labelled with its header.
        private void InitDefaultTabCombo()
        {
            DefaultTabCombo.Items.Clear();
            foreach (var item in MainTabs.Items)
            {
                if (item is TabItem tab)
                    DefaultTabCombo.Items.Add(new ComboBoxItem { Content = tab.Header, Tag = tab });
            }
            SyncDefaultTabCombo();
        }

        private void SyncDefaultTabCombo()
        {
            var tab = ResolveDefaultTab();
            foreach (var item in DefaultTabCombo.Items)
            {
                if (item is ComboBoxItem ci && ReferenceEquals(ci.Tag, tab))
                {
                    DefaultTabCombo.SelectedItem = ci;
                    return;
                }
            }
        }

        private TabItem ResolveDefaultTab()
        {
            string? name = _plugin.Settings.DefaultTab;
            if (!string.IsNullOrEmpty(name))
            {
                foreach (var item in MainTabs.Items)
                {
                    if (item is TabItem t && t.Name == name) return t;
                }
            }
            return StatusTab;
        }

        // Takes effect the next time the pane is built; doesn't switch tabs now.
        private void DefaultTabCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            if (!(DefaultTabCombo.SelectedItem is ComboBoxItem ci && ci.Tag is TabItem tab)) return;
            _plugin.Settings.DefaultTab = tab.Name;
            _plugin.SaveSettings();
        }

        private void StreamerModeCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            _plugin.Settings.StreamerMode = StreamerModeCheck.IsChecked == true;
            _plugin.SaveSettings();
            // The report box is a snapshot; re-render it under the new mode.
            if (_fullDiagExpanded) RenderFullDiagReport();
        }

        private void PauseHapticsWithoutWheelCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            _plugin.Settings.PauseWheelbaseHapticsWhenWheelRemoved = PauseHapticsWithoutWheelCheck.IsChecked == true;
            _plugin.SaveSettings();
        }

        private void Ab9DetectionCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            _plugin.SetAb9DetectionEnabled(Ab9DetectionCheck.IsChecked == true);
        }

        private void KeepaliveTimeoutSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int sec = (int)Math.Round(e.NewValue);
            KeepaliveTimeoutValue.Text = $"{sec} s";
            _plugin.Settings.WheelKeepaliveTimeoutSec = sec;
            _plugin.SaveSettings();
        }

        private void LiveTorqueIntervalSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressEvents) return;
            int ms = (int)Math.Round(e.NewValue);
            LiveTorqueIntervalValue.Text = $"{ms} ms";
            _plugin.Settings.LiveTorquePollIntervalMs = ms;
            _plugin.SaveSettings();
        }

        // Forza Horizon compatibility — a persistent wheelbase mode, not a plugin
        // setting: the write goes to the device and the toggle is re-synced from
        // main-get-compat-mode, so a value PitHouse set is reflected here.
        // Polarity is plain 1/0 — do NOT copy BluetoothCheck's inverted 0/85.
        private void ForzaCompatCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            int val = ForzaCompatCheck.IsChecked == true ? 1 : 0;
            _data.CompatMode = val;
            _plugin.HardwareApplier.WriteIfBaseConnected("main-set-compat-mode", val);
        }

        // Periodic re-sync for Options-tab controls backed by DEVICE state rather
        // than plugin settings. Settings-driven toggles here are one-shot (nothing
        // else can change them), but compat-mode lives on the base and PitHouse or
        // another host can flip it behind our back, so it is re-read every tick.
        // Called from RefreshDisplay inside the event suppressor.
        private void RefreshOptionsTab()
        {
            if (!OptionsTab.IsSelected) return;
            ApplyOptionsDeviceRowVisibility();
            if (ForzaCompatCheck != null)
                ForzaCompatCheck.IsChecked = _data.CompatMode == 1;
            UpdateWheelbaseLfeSourceStatus();
            RefreshWheelDevicesList();
        }

        // Device-specific rows show only while their device is attached;
        // ShowAllTabs forces them all on, like the device tabs.
        private void ApplyOptionsDeviceRowVisibility()
        {
            bool all = _plugin.Settings?.ShowAllTabs == true;
            bool baseOn = all || _plugin.IsBaseDetected;
            SetRowVisible(WheelbaseLfeSourceRow, baseOn);
            SetRowVisible(PauseHapticsWithoutWheelRow, baseOn);
            SetRowVisible(ForzaCompatRow, baseOn);
            SetRowVisible(LiveTorqueIntervalRow, baseOn);
            bool s12On = all || _plugin.PedalHapticsRegistry?.AnyDetected == true;
            bool mboosterOn = all || _plugin.MBoosterRegistry?.Devices.Count > 0;
            SetRowVisible(PedalHapticsSourceRow, s12On);
            SetRowVisible(MBoosterSourceRow, mboosterOn);
            bool hapticsOn = baseOn || s12On || mboosterOn;
            SetRowVisible(HapticsCard, hapticsOn);
            Grid.SetColumn(WheelsCard, hapticsOn ? 1 : 0);
            Grid.SetColumnSpan(WheelsCard, hapticsOn ? 1 : 2);
            WheelsCard.Margin = new Thickness(hapticsOn ? 7 : 0, 0, 0, 14);
            SetRowVisible(Ab9DetectionRow, all || IsAb9Attached());
        }

        private static void SetRowVisible(UIElement row, bool visible)
            => row.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        // Port enumeration too: with detection off the lane never opens the
        // port, and the toggle must stay reachable to turn it back on.
        private bool IsAb9Attached()
        {
            if (_plugin.IsAb9Detected || _plugin.Ab9Manager?.IsConnected == true) return true;
            var ports = Protocol.MozaPortDiscovery.Instance.Enumerate();
            for (int i = 0; i < ports.Count; i++)
                if (Protocol.MozaUsbIds.IsAb9Pid(ports[i].Pid)) return true;
            return false;
        }

        private void RedeployDefinitionsButton_Click(object sender, RoutedEventArgs e)
        {
            var result = MessageBox.Show(
                Strings.Dialog_RedeployDefinitions_Body,
                Strings.Dialog_RedeployDefinitions_Caption,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes)
                return;

            var wheelbasePid = DeviceDefinitionDeployer.ResolveWheelbasePid(_plugin.Connection);
            var deployed = DeviceDefinitionDeployer.DeployAllKnown(
                wheelbasePid, DeviceDefinitionDeployer.ResolveDashboardPid(wheelbasePid),
                _plugin.WheelbaseWantsShakeItHaptics);

            if (deployed.Written > 0)
                _plugin.DeviceDefinitionDeployed = true;

            RedeployDefinitionsStatusText.Text = string.Format(
                Strings.Status_RedeployedFmt, deployed.Written, deployed.Total, wheelbasePid);
        }

        /// <summary>
        /// Seed the LFE-source selector and disable the ShakeIt option on a SimHub
        /// that has no device haptics feature (pre-9.12) — the definition would
        /// declare a block that build can't read.
        /// </summary>
        private void SyncWheelbaseLfeSourceCombo()
        {
            bool supported = Devices.Haptics.MozaBaseHapticsBridge.IsSupported;
            WheelbaseLfeSourceCombo.IsEnabled = supported;

            var source = _plugin.Settings.WheelbaseLfeSource;
            if (!supported) source = WheelbaseLfeSource.PluginTab;
            WheelbaseLfeSourceCombo.SelectedIndex = source == WheelbaseLfeSource.ShakeIt ? 1 : 0;

            UpdateWheelbaseLfeSourceStatus();
        }

        // Set once the LFE-source switch has redeployed the base definition.
        private bool _lfeSourceRestartPending;

        // Re-run every Options tick: the base firmware version lands after connect.
        // A pre-LFE base gets a firmware note instead of a restart prompt — neither
        // source does anything on that firmware.
        private void UpdateWheelbaseLfeSourceStatus()
        {
            string text;
            if (!Devices.Haptics.MozaBaseHapticsBridge.IsSupported)
                text = Strings.Status_WheelbaseLfeShakeItUnavailable;
            else if (_data.BaseFwVersion != 0 && !_data.BaseSupportsLfe)
                text = string.Format(Strings.Status_WheelbaseLfeFirmwareTooOldFmt, _data.BaseFwVersionText);
            else if (_lfeSourceRestartPending)
                text = Strings.Status_WheelbaseLfeSourceRestartRequired;
            else
                text = "";
            if (WheelbaseLfeSourceStatusText.Text != text)
            {
                WheelbaseLfeSourceStatusText.Text = text;
                WheelbaseLfeSourceStatusText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private void WheelbaseLfeSource_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;

            var chosen = WheelbaseLfeSourceCombo.SelectedIndex == 1
                ? WheelbaseLfeSource.ShakeIt
                : WheelbaseLfeSource.PluginTab;
            if (chosen == _plugin.Settings.WheelbaseLfeSource) return;

            _plugin.Settings.WheelbaseLfeSource = chosen;
            _plugin.PersistSettings();

            // Otherwise the last ShakeIt values keep playing until they go stale.
            _plugin.ClearShakeItLfeChannels();

            // The choice IS the HapticsFeature block, so the definition has to be
            // rewritten and SimHub restarted before it takes effect. The effects
            // wait out the plugin tab in the device's own settings
            // (MozaBaseDeviceExtension.BackUpHapticsFromSavedFile).
            if (DeviceDefinitionDeployer.DeployForBaseModel(
                    _plugin.Data?.BaseModelName,
                    _plugin.Connection?.DiscoveredPid,
                    _plugin.DetectionState.BaseAmbientLedSupported,
                    _plugin.WheelbaseWantsShakeItHaptics))
                _plugin.DeviceDefinitionDeployed = true;

            _lfeSourceRestartPending = _plugin.DeviceDefinitionDeployed;
            UpdateWheelbaseLfeSourceStatus();
        }

        // ===== S12 source: plugin tab | ShakeIt per pedal | ShakeIt combined =====

        // Set once a source switch has deployed an S12 definition.
        private bool _pedalHapticsRestartPending;

        /// <summary>
        /// Seed the S12 source selector. On a SimHub without device haptics
        /// (pre-9.12) the ShakeIt items are disabled and the plugin tab is shown
        /// as the effective source; the stored preference is left alone.
        /// </summary>
        private void SyncPedalHapticsSourceCombo()
        {
            bool supported = Devices.Haptics.MozaPedalHapticsBridge.IsSupported;
            PedalHapticsSourceShakeItItem.IsEnabled = supported;
            PedalHapticsSourceCombinedItem.IsEnabled = supported;

            var s = _plugin.Settings;
            int idx = !_plugin.PedalHapticsRoutedToShakeIt ? 0 : (s.PedalHapticsCombinedDevice ? 2 : 1);
            PedalHapticsSourceCombo.SelectedIndex = idx;
            UpdatePedalHapticsSourceStatus();
        }

        private void UpdatePedalHapticsSourceStatus()
        {
            string text;
            if (!Devices.Haptics.MozaPedalHapticsBridge.IsSupported)
                text = Strings.Status_PedalHapticsShakeItUnavailable;
            else if (_pedalHapticsRestartPending)
                text = Strings.Status_WheelbaseLfeSourceRestartRequired;
            else
                text = "";
            if (PedalHapticsSourceStatusText.Text != text)
            {
                PedalHapticsSourceStatusText.Text = text;
                PedalHapticsSourceStatusText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private void PedalHapticsSource_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            int idx = PedalHapticsSourceCombo.SelectedIndex;
            if (idx < 0) return;

            var source = idx == 0 ? PedalHapticsSource.PluginTab : PedalHapticsSource.ShakeIt;
            // Picking the plugin tab keeps the remembered ShakeIt layout.
            bool combined = idx == 0 ? _plugin.Settings.PedalHapticsCombinedDevice : idx == 2;
            if (_plugin.SetPedalHapticsMode(source, combined))
                _pedalHapticsRestartPending = true;
            UpdatePedalHapticsSourceStatus();
        }

        // ===== mBooster source: plugin tab | ShakeIt =====

        // Set once a source switch has deployed the mBooster definition.
        private bool _mboosterRestartPending;

        /// <summary>
        /// Seed the mBooster source selector. On a SimHub without device haptics
        /// (pre-9.12) ShakeIt is disabled and the plugin tab shown as the
        /// effective source; the stored preference is left alone.
        /// </summary>
        private void SyncMBoosterSourceCombo()
        {
            MBoosterSourceShakeItItem.IsEnabled = Devices.Haptics.MozaMBoosterHapticsBridge.IsSupported;
            MBoosterSourceCombo.SelectedIndex = _plugin.MBoosterRoutedToShakeIt ? 1 : 0;
            UpdateMBoosterSourceStatus();
        }

        private void UpdateMBoosterSourceStatus()
        {
            string text;
            if (!Devices.Haptics.MozaMBoosterHapticsBridge.IsSupported)
                text = Strings.Status_MBoosterShakeItUnavailable;
            else if (_mboosterRestartPending)
                text = Strings.Status_WheelbaseLfeSourceRestartRequired;
            else
                text = "";
            if (MBoosterSourceStatusText.Text != text)
            {
                MBoosterSourceStatusText.Text = text;
                MBoosterSourceStatusText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private void MBoosterSource_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            int idx = MBoosterSourceCombo.SelectedIndex;
            if (idx < 0) return;

            var source = idx == 1 ? MBoosterHapticsSource.ShakeIt : MBoosterHapticsSource.PluginTab;
            if (source == _plugin.Settings.MBoosterHapticsSource) return;

            if (_plugin.SetMBoosterHapticsSource(source))
                _mboosterRestartPending = true;
            UpdateMBoosterSourceStatus();
            MBoosterPanel?.OnVibrationSourceChanged();
        }

        private void ClearAllSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            var result = MessageBox.Show(
                Strings.Dialog_ClearAllSettings_Body,
                Strings.Dialog_ClearAllSettings_Caption,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes)
                return;

            bool wasCombined = _plugin.PedalHapticsCombined;
            bool wasShakeIt = _plugin.PedalHapticsRoutedToShakeIt;
            bool wasMBoosterShakeIt = _plugin.MBoosterRoutedToShakeIt;
            _plugin.ClearSettings();
            // Multiple wheels per model is off again: the attached wheel is device 1.
            _plugin.WheelDeviceBindings?.Reconcile();
            if ((_plugin.PedalHapticsCombined != wasCombined || _plugin.PedalHapticsRoutedToShakeIt != wasShakeIt)
                && _plugin.ApplyPedalHapticsLayout())
                _pedalHapticsRestartPending = true;
            if (_plugin.MBoosterRoutedToShakeIt != wasMBoosterShakeIt)
            {
                if (_plugin.ApplyMBoosterHapticsSource())
                    _mboosterRestartPending = true;
                MBoosterPanel?.OnVibrationSourceChanged();
            }

            using (_suppressor.Begin())
            {
                SeedOptionsControls();
                BindProfileList();
            }
            ApplySdkServers();
            ApplyMcpServer();
            if (_stalksWired)
            {
                BuildStalkRows();
                SeedStalksControls();
            }
        }

        // ===== Profile system (SimHub native) =====

        // The profile list of the tab shown. Status, Options, Updates and Help have none;
        // the Profiles tab has every list, with its own buttons.
        private object? SelectedTabProfileStore()
        {
            var lists = _plugin.DeviceProfiles;
            var tab = MainTabs.SelectedItem;
            DeviceProfileKind? kind =
                ReferenceEquals(tab, BaseTab) || ReferenceEquals(tab, BaseLfeTab) ? DeviceProfileKind.Base
                : ReferenceEquals(tab, HandbrakeTab) ? DeviceProfileKind.Handbrake
                // Passive pedals on an mBooster are that mBooster's settings.
                : ReferenceEquals(tab, PedalsTab) ? (PedalsSettingsPanel.HasPassivePedals(_plugin) ? DeviceProfileKind.MBooster : DeviceProfileKind.Pedals)
                : ReferenceEquals(tab, PedalHapticsTab) ? DeviceProfileKind.PedalHaptics
                : ReferenceEquals(tab, MBoosterTab) ? DeviceProfileKind.MBooster
                : ReferenceEquals(tab, Ab9Tab) ? DeviceProfileKind.Ab9
                : ReferenceEquals(tab, HgpTab) ? DeviceProfileKind.Hgp
                : ReferenceEquals(tab, SgpTab) ? DeviceProfileKind.Sgp
                : ReferenceEquals(tab, StalksTab) ? DeviceProfileKind.Stalks
                : (DeviceProfileKind?)null;
            if (lists == null || kind == null) return null;
            return lists.Store(kind.Value, kind == DeviceProfileKind.Base ? lists.BasePage ?? Guid.Empty : Guid.Empty);
        }

        private ProfilesPanel BuildProfilesPanel() => new ProfilesPanel(_plugin) { OpenDevice = OpenerFor };

        /// <summary>Opens where a device is edited: its tab while that is shown, else the SimHub page that has it. Null without either.</summary>
        private Action? OpenerFor(DeviceProfileKind kind, Guid page)
        {
            var tab = kind switch
            {
                DeviceProfileKind.Base when _plugin.DeviceProfiles?.BasePage == page => DeviceStatusTab.Base,
                DeviceProfileKind.Pedals => DeviceStatusTab.Pedals,
                DeviceProfileKind.Handbrake => DeviceStatusTab.Handbrake,
                DeviceProfileKind.Hgp => DeviceStatusTab.Hgp,
                DeviceProfileKind.Sgp => DeviceStatusTab.Sgp,
                DeviceProfileKind.Ab9 => DeviceStatusTab.Ab9,
                DeviceProfileKind.PedalHaptics => DeviceStatusTab.PedalHaptics,
                DeviceProfileKind.MBooster => DeviceStatusTab.MBooster,
                DeviceProfileKind.Stalks => DeviceStatusTab.Stalks,
                _ => DeviceStatusTab.None,
            };
            var paneTab = TabFor(tab);
            if (IsTabShown(paneTab)) return () => MainTabs.SelectedItem = paneTab;
            return DeviceStatusBuilder.SimHubDeviceFor(_plugin, kind, page, tab) is Guid instance ? () => _plugin.ShowSimHubDevice(instance, tab) : null;
        }

        private void BindProfileList() =>
            DeviceProfileSelector.Bind(ProfileListControl, ProfileListControl, SelectedTabProfileStore());

        // ===== Telemetry (Options tab) =====

        private bool _telemetryUIInitialized;

        private void InitTelemetryTab()
        {
            // One-shot init for controls whose state is purely settings-driven
            // and doesn't change after load (upload/download toggles — hidden
            // anyway).
            if (!_telemetryUIInitialized)
            {
                _telemetryUIInitialized = true;
                using (_suppressor.Begin())
                {
                    var s = _plugin.Settings;
                    UploadDashboardCheck.IsChecked = s.TelemetryUploadDashboard;
                    DownloadDashboardCheck.IsChecked = s.TelemetryDownloadDashboard;
                }
            }
        }

        private void UploadDashboard_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            _plugin.Settings.TelemetryUploadDashboard = UploadDashboardCheck.IsChecked == true;
            _plugin.SaveSettings();
            _plugin.RestartTelemetry();
        }

        private void DownloadDashboard_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            _plugin.Settings.TelemetryDownloadDashboard = DownloadDashboardCheck.IsChecked == true;
            _plugin.SaveSettings();
            _plugin.RestartTelemetry();
        }

        // ------- Language picker (Options tab) -------
        // null Culture = "Auto" row; otherwise a BCP-47 tag the user picked
        // explicitly. Display is the language's own name so a user who can't
        // read the current UI can still find theirs.
        private sealed class LanguageOption
        {
            public string? Culture { get; set; }
            public string Display { get; set; } = "";
            public override string ToString() => Display;
        }

        private void InitLanguageCombo()
        {
            using (_suppressor.Begin())
            {
                var items = new List<LanguageOption>
                {
                    new LanguageOption { Culture = null, Display = "Auto" },
                };
                foreach (var code in LanguageResolver.SupportedCultures)
                {
                    var display = LanguageResolver.DisplayNames.TryGetValue(code, out var name) ? name : code;
                    items.Add(new LanguageOption { Culture = code, Display = display });
                }
                LanguageCombo.ItemsSource = items;
            }
        }

        private void SyncLanguageCombo()
        {
            if (!(LanguageCombo.ItemsSource is List<LanguageOption> items)) return;
            var current = _plugin.Settings.PreferredLanguage;
            LanguageCombo.SelectedItem = items.Find(i =>
                string.Equals(i.Culture ?? "", current ?? "", StringComparison.OrdinalIgnoreCase))
                ?? items[0];
        }

        private void LanguageCombo_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            if (LanguageCombo.SelectedItem is not LanguageOption opt) return;
            _plugin.Settings.PreferredLanguage = opt.Culture; // null = Auto
            _plugin.SaveSettings();
        }
    }
}
