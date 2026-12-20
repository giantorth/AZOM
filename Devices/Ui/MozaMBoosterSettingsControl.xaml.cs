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
    /// (MBoosterSettingsHome); and the Pedals tab while an mBooster hosts
    /// passive pedals.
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
            bool showMBooster = routed
                && (plugin!.MBoosterRegistry?.Devices.Count > 0 || plugin.Settings?.ShowAllTabs == true);
            // Whichever profiles hold the mBooster settings: a passive pedal's
            // settings are its mBooster's entry.
            bool showPedals = plugin != null && PedalsSettingsPanel.HasPassivePedals(plugin);

            // Inside the profile row, so it only shows while this page's list holds the settings.
            var importVis = showMBooster ? Visibility.Visible : Visibility.Collapsed;
            if (ImportPresetButton.Visibility != importVis) ImportPresetButton.Visibility = importVis;
            MBoosterSettingsTab.Visibility = showMBooster ? Visibility.Visible : Visibility.Collapsed;
            PedalsTab.Visibility = showPedals ? Visibility.Visible : Visibility.Collapsed;
            ApplyHeaderless(!showPedals);
            EnsureVisibleTabSelected();
            EnsureTabContent(plugin);
        }

        // Without the Pedals tab the page keeps its single-page look: no strip,
        // the profile row on its own line above the mBooster settings.
        private void ApplyHeaderless(bool headerless)
        {
            object? tag = headerless ? "headerless" : null;
            if (Equals(MBoosterTabs.Tag, tag)) return;
            MBoosterTabs.Tag = tag;
            MBoosterTabs.Margin = headerless ? default : new Thickness(0, 4, 0, 0);
            DeviceProfileRow.Margin = headerless ? new Thickness(0, 4, 0, 8) : default;
        }

        // Each panel is built on first show and rebuilt for a new plugin instance.
        // Dropped while hidden: with no tab left to step to, a hidden tab stays
        // selected and its panel loaded, timers running.
        private void EnsureTabContent(AzomPlugin? plugin)
        {
            if (MBoosterSettingsHost.Content is MBoosterSettingsPanel built
                && (MBoosterSettingsTab.Visibility != Visibility.Visible || !ReferenceEquals(built.Plugin, plugin)))
                MBoosterSettingsHost.Content = null;
            if (plugin != null && MBoosterSettingsHost.Content == null && IsShownAndSelected(MBoosterSettingsTab))
                MBoosterSettingsHost.Content = new MBoosterSettingsPanel(plugin, hostScrolls: true);

            if (PedalsHost.Content is PedalsSettingsPanel pedals
                && (PedalsTab.Visibility != Visibility.Visible || !ReferenceEquals(pedals.Plugin, plugin)))
                PedalsHost.Content = null;
            if (plugin != null && PedalsHost.Content == null && IsShownAndSelected(PedalsTab))
                PedalsHost.Content = new PedalsSettingsPanel(plugin);
        }

        private bool IsShownAndSelected(TabItem tab) =>
            tab.Visibility == Visibility.Visible && ReferenceEquals(MBoosterTabs.SelectedItem, tab);

        // The tab to land on whenever it's visible: mBooster until the user picks one.
        private TabItem? _preferredTab;
        private bool _autoTabSwitch;

        // Inner selectors' SelectionChanged bubbles through MBoosterTabs too — ignore those.
        private void MBoosterTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, MBoosterTabs)) return;
            if (!_autoTabSwitch && IsLoaded && MBoosterTabs.SelectedItem is TabItem picked)
                _preferredTab = picked;
            if (_plugin != null) EnsureTabContent(_plugin);
        }

        // A collapsed TabItem keeps showing its content while selected, so step
        // off a tab that went away, and back to the preferred one once it returns.
        private void EnsureVisibleTabSelected()
        {
            var preferred = _preferredTab ?? MBoosterSettingsTab;
            TabItem? target = preferred.Visibility == Visibility.Visible ? preferred
                : MBoosterSettingsTab.Visibility == Visibility.Visible ? MBoosterSettingsTab
                : PedalsTab.Visibility == Visibility.Visible ? PedalsTab
                : null;
            if (target == null || ReferenceEquals(MBoosterTabs.SelectedItem, target)) return;

            _autoTabSwitch = true;
            try { MBoosterTabs.SelectedItem = target; }
            finally { _autoTabSwitch = false; }
        }

        private void ImportPresetButton_Click(object sender, RoutedEventArgs e)
            => PitHouseImportDialog.Open(ImportPresetButton, PresetImportKinds.MBooster);
    }
}
