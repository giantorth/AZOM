using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Azom.UI
{
    /// <summary>Status-tab header badge: rows needing attention; red when any is an error.</summary>
    internal sealed class StatusTabBadge : IEquatable<StatusTabBadge>
    {
        public string Text { get; }
        public bool IsError { get; }

        public StatusTabBadge(int count, bool isError)
        {
            Text = count.ToString();
            IsError = isError;
        }

        public bool Equals(StatusTabBadge? other) =>
            other != null && Text == other.Text && IsError == other.IsError;

        public override bool Equals(object? obj) => obj is StatusTabBadge b && Equals(b);
        public override int GetHashCode() => Text.GetHashCode() ^ (IsError ? 1 : 0);
    }

    public partial class SettingsControl : UserControl
    {
        private IReadOnlyList<DeviceStatusRow>? _statusDevices;
        private IReadOnlyList<DeviceStatusRow>? _statusOffline;
        private StatusTabBadge? _statusBadge;
        // Row traffic counters change once a second: every other 500 ms refresh.
        private readonly IntervalGate _statusCounterGate = new IntervalGate(900);

        // The badge every tick; the lists only while the tab is shown. Runs after
        // the per-tab refreshes, which settle the tab visibility CanOpenSettings reads.
        private void RefreshStatusTab()
        {
            var now = DateTime.UtcNow;
            bool shown = StatusTab.IsSelected;
            var report = DeviceStatusBuilder.Build(_plugin, now, StatusHintBuilder.Build(_plugin, now),
                includeSimHubDevices: shown, includeLive: shown);

            var badge = report.AttentionCount > 0 ? new StatusTabBadge(report.AttentionCount, report.HasError) : null;
            if (!Equals(badge, _statusBadge))
            {
                StatusTab.Tag = badge;
                _statusBadge = badge;
            }

            if (!shown) return;

            RefreshFirmwareUpdateCard();
            foreach (var row in report.Devices) row.CanOpenSettings = IsTabShown(TabFor(row.Tab));
            bool counter = _statusCounterGate.TryPass();
            if (!DeviceStatusRow.ListEquals(_statusDevices, report.Devices))
            {
                StatusDeviceList.ItemsSource = report.Devices;
                _statusDevices = report.Devices;
            }
            else
            {
                for (int i = 0; i < report.Devices.Count; i++)
                {
                    _statusDevices![i].Traffic.CopyFrom(report.Devices[i].Traffic, counter);
                    _statusDevices[i].BaseTelemetry.CopyFrom(report.Devices[i].BaseTelemetry);
                    _statusDevices[i].Dashboard.CopyFrom(report.Devices[i].Dashboard);
                }
            }
            if (!DeviceStatusRow.ListEquals(_statusOffline, report.Offline))
            {
                StatusOfflineList.ItemsSource = report.Offline;
                _statusOffline = report.Offline;
            }
            StatusEmptyText.Visibility = report.Devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            StatusOfflineCard.Visibility = report.Offline.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private TabItem? TabFor(DeviceStatusTab tab)
        {
            switch (tab)
            {
                case DeviceStatusTab.Base: return BaseTab;
                case DeviceStatusTab.Pedals: return PedalsTab;
                case DeviceStatusTab.Handbrake: return HandbrakeTab;
                case DeviceStatusTab.Hgp: return HgpTab;
                case DeviceStatusTab.Sgp: return SgpTab;
                case DeviceStatusTab.Ab9: return Ab9Tab;
                case DeviceStatusTab.Stalks: return StalksTab;
                case DeviceStatusTab.MBooster: return MBoosterTab;
                case DeviceStatusTab.PedalHaptics: return PedalHapticsTab;
                default: return null;
            }
        }

        private static bool IsTabShown(TabItem? tab) => tab != null && tab.Visibility == Visibility.Visible;

        // In-app target of the plugin-pane banner's summary line.
        private void NavigateToStatus() => MainTabs.SelectedItem = StatusTab;

        private void StatusRowOpenSettings_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is DeviceStatusRow row) OpenStatusRowSettings(row);
        }

        private void OpenStatusRowSettings(DeviceStatusRow row)
        {
            var tab = TabFor(row.Tab);
            if (IsTabShown(tab)) MainTabs.SelectedItem = tab;
        }

        // Also raised as the row follows the device: only an index other than the
        // row's own is a pick.
        private void StatusRowDashboard_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!(sender is ComboBox combo) || !(combo.DataContext is DeviceStatusRow row)) return;
            int index = combo.SelectedIndex;
            if (index < 0 || index == row.Dashboard.Selected) return;
            DeviceStatusBuilder.SwitchDashboard(_plugin, row, index);
            // Back to what the screen shows if the switch didn't go out.
            row.Dashboard.CopyFrom(DeviceStatusBuilder.ReadDashboard(_plugin, row.Key));
            combo.SetCurrentValue(ComboBox.SelectedIndexProperty, row.Dashboard.Selected);
        }

        // A row click is a press and release on the same row; its buttons take
        // their own presses, so those never start one.
        private object? _statusRowPressed;

        private void StatusRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _statusRowPressed = sender;
        }

        private void StatusRow_MouseLeave(object sender, MouseEventArgs e)
        {
            if (ReferenceEquals(sender, _statusRowPressed)) _statusRowPressed = null;
        }

        private void StatusRow_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            bool same = ReferenceEquals(sender, _statusRowPressed);
            _statusRowPressed = null;
            if (!same || !((sender as FrameworkElement)?.DataContext is DeviceStatusRow row)) return;
            if (row.CanOpenSettings) OpenStatusRowSettings(row);
            else if (row.CanOpenDevice) OpenStatusRowDevice(row);
        }

        private void StatusRowRestart_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button != null) button.IsEnabled = false;
            bool ok = _plugin.RestartSimHub();
            if (!ok && button != null) button.IsEnabled = true;
        }

        private void StatusRowOpenDevice_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is DeviceStatusRow row) OpenStatusRowDevice(row);
        }

        private void OpenStatusRowDevice(DeviceStatusRow row)
        {
            if (!row.SimHubInstanceId.HasValue) return;
            try { _plugin.ShowSimHubDevice(row.SimHubInstanceId.Value, row.Tab); }
            catch (Exception ex) { MozaLog.Warn($"[AZOM] Status tab: opening the SimHub device page failed: {ex.Message}"); }
        }

        private async void StatusRowAdd_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.DataContext is DeviceStatusRow row)) return;
            var button = sender as Button;
            if (button != null) button.IsEnabled = false;
            try
            {
                await AddToSimHub(row.Identity);
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Status tab: adding the SimHub device failed: {ex.Message}");
            }
            finally
            {
                if (button != null) button.IsEnabled = true;
            }
        }

        /// <summary>
        /// SimHub's own add flow, run the way its detection prompt runs it: no name
        /// prompt, auto-named, then the Devices page. One matching definition is
        /// added directly; several (the per-pedal S12 layout) or none open SimHub's
        /// Add device picker. Kept out of line so a SimHub missing these members
        /// fails inside the caller's try rather than when the caller is compiled.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private Task AddToSimHub(DeviceIdentity identity)
        {
            var dp = _plugin.SimHubDevicesPlugin;
            if (dp == null) return Task.CompletedTask;

            var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var descriptor in dp.DevicesPluginSettings.DeviceDescriptors)
            {
                var id = descriptor?.DeviceTypeID;
                if (descriptor == null || descriptor.IsDeprecated || string.IsNullOrEmpty(id)) continue;
                if (identity.Matches(id!, forAdd: true)) matches.Add(id!);
            }

            if (matches.Count != 1)
                return dp.ShowAddDevice(null);
            foreach (var id in matches)
                return dp.ShowAddDevice(null, id, false, true);
            return Task.CompletedTask;
        }
    }
}
