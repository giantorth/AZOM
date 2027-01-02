using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Azom.Settings;
using Azom.UI;
using Azom.UI.Import;

namespace Azom.Devices.Ui
{
    /// <summary>
    /// The mBooster device page's Configuration tab: the plugin pane's mBooster
    /// tab, here while the vibration source is Device, and the Pedals tab while an
    /// mBooster hosts passive pedals; with the mBooster's profile list and Pedals
    /// preset import.
    /// </summary>
    public partial class MozaMBoosterSettingsControl : UserControl, IDeviceTabPage
    {
        private AzomPlugin? _plugin;

        public MozaMBoosterSettingsControl()
        {
            InitializeComponent();
            DeviceProfileSelector.CenterOnDropdown(ImportPresetButton, DeviceProfileList);
            _plugin = AzomPlugin.Instance;

            new DevicePageHost(this, () => _plugin, "mBooster", Refresh, refreshOnLoad: true);
        }

        private void Refresh()
        {
            // Re-resolved every tick: a game switch replaces the plugin while this
            // page lives on.
            var plugin = _plugin = AzomPlugin.Instance;
            bool routed = plugin?.MBoosterRoutedToShakeIt == true;

            // Same gate as the pane's tab: a unit is connected, or Show all tabs.
            bool showMBooster = routed
                && (plugin!.MBoosterRegistry?.Devices.Count > 0 || plugin.Settings?.ShowAllTabs == true);
            // A passive pedal's settings are its mBooster's entry.
            bool showPedals = plugin != null && PedalsSettingsPanel.HasPassivePedals(plugin);

            DeviceProfileSelector.Bind(DeviceProfileRow, DeviceProfileList,
                showMBooster || showPedals ? plugin!.DeviceProfiles?.Store(DeviceProfileKind.MBooster) : null);
            var importVis = showMBooster ? Visibility.Visible : Visibility.Collapsed;
            if (ImportPresetButton.Visibility != importVis) ImportPresetButton.Visibility = importVis;
            MBoosterSettingsTab.Visibility = showMBooster ? Visibility.Visible : Visibility.Collapsed;
            PedalsTab.Visibility = showPedals ? Visibility.Visible : Visibility.Collapsed;
            ApplyHeaderless(!showPedals);
            Tabs.EnsureVisibleSelected();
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

        // The tab to land on whenever it's visible: mBooster until the user picks one,
        // then mBooster, else Pedals.
        private PreferredTab? _tabs;
        private PreferredTab Tabs => _tabs ??= new PreferredTab(MBoosterTabs, new[] { MBoosterSettingsTab, PedalsTab });

        void IDeviceTabPage.ShowTab(DeviceStatusTab tab)
        {
            if (tab == DeviceStatusTab.MBooster) Tabs.Prefer(MBoosterSettingsTab);
            else if (tab == DeviceStatusTab.Pedals) Tabs.Prefer(PedalsTab);
        }

        private void MBoosterTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!Tabs.OnSelectionChanged(e, IsLoaded)) return;
            if (_plugin != null) EnsureTabContent(_plugin);
        }

        private void ImportPresetButton_Click(object sender, RoutedEventArgs e)
            => PitHouseImportDialog.Open(ImportPresetButton, PresetImportKinds.MBooster);
    }
}
