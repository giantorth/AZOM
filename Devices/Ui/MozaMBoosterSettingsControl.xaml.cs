using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Azom.UI;
using Azom.UI.Import;

namespace Azom.Devices.Ui
{
    /// <summary>
    /// The mBooster device page's Configuration tab: the plugin pane's mBooster
    /// tab, here while the vibration source is Device, with this page's own
    /// profile list and Pedals preset import once it holds the mBooster settings
    /// (MBoosterSettingsHome).
    /// </summary>
    public partial class MozaMBoosterSettingsControl : UserControl
    {
        private AzomPlugin? _plugin;
        private readonly DispatcherTimer _refreshTimer;

        public MozaMBoosterSettingsControl()
        {
            InitializeComponent();
            DeviceProfileSelector.CenterOnDropdown(ImportPresetButton, DeviceProfileList);
            _plugin = AzomPlugin.Instance;

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _refreshTimer.Tick += OnRefreshTick;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;

            // Interaction counts as activity, so auto-standby never powers the
            // base down mid-configuration (the plugin pane does the same).
            PreviewMouseDown  += (s, ev) => _plugin?.Standby?.NotifyUserActivity();
            PreviewKeyDown    += (s, ev) => _plugin?.Standby?.NotifyUserActivity();
            PreviewMouseWheel += (s, ev) => _plugin?.Standby?.NotifyUserActivity();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_refreshTimer.IsEnabled) return;
            _refreshTimer.Start();
            // Settle before first paint rather than 500 ms later.
            OnRefreshTick(this, EventArgs.Empty);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _refreshTimer.Stop();
        }

        private void OnRefreshTick(object? sender, EventArgs e)
        {
            try { Refresh(); }
            catch (Exception ex) { MozaLog.DebugIfChanged("ui-tick-mbooster-page", $"[AZOM] mBooster page tick failed: {ex}"); }
        }

        private void Refresh()
        {
            // Re-resolved every tick: a game switch replaces the plugin while this
            // page lives on.
            var plugin = _plugin = AzomPlugin.Instance;
            bool routed = plugin?.MBoosterRoutedToShakeIt == true;

            DeviceProfileSelector.Bind(DeviceProfileRow, DeviceProfileList,
                routed && plugin!.MBoosterSettingsHome?.OnDevice == true
                    ? plugin.DeviceProfiles?.MBoosterStore(seed: false) : null);

            // Same gate as the pane's tab: a unit is connected, or Show all tabs.
            bool show = routed
                && (plugin!.MBoosterRegistry?.Devices.Count > 0 || plugin.Settings?.ShowAllTabs == true);
            // Inside the profile row, so it only shows while this page's list holds the settings.
            var importVis = show ? Visibility.Visible : Visibility.Collapsed;
            if (ImportPresetButton.Visibility != importVis) ImportPresetButton.Visibility = importVis;
            if (MBoosterSettingsHost.Content is MBoosterSettingsPanel built
                && (!show || !ReferenceEquals(built.Plugin, plugin)))
                // Dropped while hidden (a collapsed panel stays loaded and keeps
                // its timers), and rebuilt for a new plugin instance.
                MBoosterSettingsHost.Content = null;
            if (show && MBoosterSettingsHost.Content == null)
                MBoosterSettingsHost.Content = new MBoosterSettingsPanel(plugin!, hostScrolls: true);
        }

        private void ImportPresetButton_Click(object sender, RoutedEventArgs e)
            => PitHouseImportDialog.Open(ImportPresetButton, PresetImportKinds.MBooster);
    }
}
