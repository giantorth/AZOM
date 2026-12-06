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
using Azom.Devices.Ui;
using Azom.Settings;

namespace Azom.UI
{
    public partial class SettingsControl : UserControl
    {


        // ===== Refresh =====

        // Device state the pane itself shows (the Options tab's Forza toggle);
        // the Base tab's panel issues its own reads. Issued from Loaded rather
        // than the constructor: SimHub builds this control on every game switch
        // but only loads it when the page opens. Each genuine (re)load re-reads;
        // reparent Unload/Load bursts share one.
        private readonly IntervalGate _optionsReadGate = new IntervalGate(2000);

        private void RequestOptionsDeviceStateThrottled()
        {
            if (_optionsReadGate.TryPass())
                _device.ReadSettings("main-get-compat-mode");
        }

        private int _shakeItProbeTick;

        private void RefreshDisplay(object sender, EventArgs e)
        {
            // All top-of-pane banners (status hints + update + SDK nudge) are
            // owned by the self-refreshing PluginBanners control now.

            try
            {
                using (_suppressor.Begin())
                {
                    UpdateConnectionPill();
                    RefreshBaseTab();
                    RefreshHandbrakeTab();
                    RefreshPedalsTab();
                    RefreshHgpTab();
                    RefreshSgpTab();
                    RefreshHubTab();
                    RefreshAb9Tab();
                    RefreshStalksTab();
                    RefreshMBoosterTab();
                    RefreshPedalHapticsTab();
                    RefreshOptionsTab();
                    InitTelemetryTab();
                    RefreshSdkStatusTick();
                    // Last: the per-tab refreshes above each set their own tab's
                    // Visibility from detection, so the override only sticks if it
                    // runs after them. Turning it back off needs no undo here —
                    // those same assignments re-collapse on the next tick.
                    ApplyShowAllTabs();
                    // After the tab visibility above: rows link only to shown tabs,
                    // and the import button offers only what they hold.
                    RefreshStatusTab();
                    RefreshImportPresetButton();
                }
                // Outside the suppressor: a switch re-enters via SelectionChanged.
                EnsureVisibleTabSelected();
                EnsureBaseTabContent();
                EnsureMBoosterTabContent();
            }
            catch (Exception ex)
            {
                // Unguarded, a throwing tab reaches SimHub's dispatcher handler, which
                // logs an Error and flushes the log (up to 2 s) — twice a second.
                MozaLog.DebugIfChanged("ui-tick-settings", $"[AZOM] Settings refresh tick failed: {ex}");
            }
        }

        // Tab contents only refresh while their tab is selected, so paint a
        // newly selected tab now rather than on the next tick. Inner selectors'
        // SelectionChanged bubbles through MainTabs too — ignore those.
        private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, MainTabs)) return;
            if (!_autoTabSwitch && MainTabs.SelectedItem is TabItem picked)
                _preferredTab = picked;
            if (!_refreshTimer.IsEnabled) return;
            RefreshDisplay(this, EventArgs.Empty);
        }

        // The tab to land on whenever it's visible: the configured default
        // until the user picks one.
        private TabItem? _preferredTab;
        private bool _autoTabSwitch;

        // A collapsed TabItem keeps showing its content while selected, so step
        // off a tab whose device went away, and back once it returns.
        private void EnsureVisibleTabSelected()
        {
            _preferredTab ??= StatusTab;
            TabItem? target = null;
            if (_preferredTab.Visibility == Visibility.Visible)
                target = _preferredTab;
            else if (!(MainTabs.SelectedItem is TabItem cur && cur.Visibility == Visibility.Visible))
            {
                foreach (var item in MainTabs.Items)
                {
                    if (item is TabItem t && t.Visibility == Visibility.Visible) { target = t; break; }
                }
            }
            if (target == null || ReferenceEquals(MainTabs.SelectedItem, target)) return;

            _autoTabSwitch = true;
            try { MainTabs.SelectedItem = target; }
            finally { _autoTabSwitch = false; }
        }

        // The detection-gated device tabs ShowAllTabs can force visible.
        private TabItem[] HideableTabs => new[]
        {
            BaseTab, BaseLfeTab, HandbrakeTab, PedalsTab, Ab9Tab,
            HgpTab, SgpTab, MBoosterTab, PedalHapticsTab, HubTab, StalksTab,
        };

        private void ApplyShowAllTabs()
        {
            if (_plugin?.Settings?.ShowAllTabs != true) return;

            // Not a detection gate: these tabs are shown on their device pages.
            bool baseMoved = _plugin.BaseTabOnDevicePage;
            bool mboosterMoved = _plugin.MBoosterTabOnDevicePage;
            foreach (var tab in HideableTabs)
            {
                if (tab == null) continue;
                if (baseMoved && ReferenceEquals(tab, BaseTab)) continue;
                if (mboosterMoved && ReferenceEquals(tab, MBoosterTab)) continue;
                tab.Visibility = Visibility.Visible;
            }
        }

        private void ShowAllTabsCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            _plugin.Settings.ShowAllTabs = ShowAllTabsCheck.IsChecked == true;
            _plugin.SaveSettings();
            // Show immediately; hiding falls out of the next tick's per-tab pass.
            ApplyShowAllTabs();
        }

        private void UpdateHidInputDisplays()
        {
            var hidReader = _plugin.HidReader;
            bool connected = hidReader != null && _data.IsHidConnected;

            // Readouts only for the tab that's shown; the next 33 ms tick
            // catches a newly selected one up. The Base tab's steering arc is
            // BaseSettingsPanel's own.
            if (HandbrakeTab.IsSelected)
            {
                HandbrakeBar.Value = connected ? _data.HandbrakePosition : 0;
                UpdateHandbrakeButtonStatus(connected);
            }

            // Pedals-tab live-input trace (replaced the throttle/brake/clutch
            // bars). Pushed every frame so the sparkline scrolls whether or not a
            // pedal is moving; same merged 0-100 values as the mBooster trace.
            // Fed while hidden too so the history is there when the tab opens;
            // the sparkline itself only redraws while visible.
            PushTraceSample(_pedalBrakeTraceSamples,    connected ? _data.BrakePosition : 0);
            PushTraceSample(_pedalThrottleTraceSamples, connected ? _data.ThrottlePosition : 0);
            PushTraceSample(_pedalClutchTraceSamples,   connected ? _data.ClutchPosition : 0);

            if (PedalsTab.IsSelected)
            {
                ThrottleLiveBar.Value = connected ? _data.ThrottlePosition : 0;
                BrakeLiveBar.Value = connected ? _data.BrakePosition : 0;
                ClutchLiveBar.Value = connected ? _data.ClutchPosition : 0;
            }
        }

        // Append one sample to a rolling trace buffer, trimming to PedalTraceSamples.
        private static void PushTraceSample(ObservableCollection<double> samples, double value)
            => UiHelpers.PushSample(samples, value, PedalTraceSamples);

        private void UpdateHandbrakeButtonStatus(bool connected)
        {
            if (_data.HandbrakeMode != 1) return;

            bool pressed = connected && _data.HandbrakeButtonPressed;
            HandbrakeButtonStatus.Text = pressed ? Strings.Status_Pressed : Strings.Status_Released;
            HandbrakeButtonStatus.FontWeight = pressed ? FontWeights.Bold : FontWeights.Normal;
            HandbrakeButtonStatus.Foreground = pressed ? Brushes.White : Brushes.Gray;
        }

        // Tab headers and diagnostics, every tick. The Base tab's contents are
        // BaseSettingsPanel, which refreshes itself while shown.
        private void RefreshBaseTab()
        {
            BaseTab.Visibility = _plugin.IsBaseDetected && !_plugin.BaseTabOnDevicePage
                ? Visibility.Visible : Visibility.Collapsed;

            // Stamp the cache while we're on the UI thread — the diagnostics dump
            // (built off the bundle writer's thread) can't enumerate SimHub's
            // device collection itself. A walk of SimHub's whole device list, so
            // every ~10 s rather than every 500 ms tick; it feeds a diagnostics line.
            if ((_shakeItProbeTick++ % 20) == 0)
                _plugin.ShakeItLfeDeviceDeployedCached = _plugin.IsShakeItLfeDeviceDeployed;

            // Wheelbase LFE effects tab (base fw >= 1.2.10.10), re-evaluated each
            // tick so it appears within one refresh of the firmware-version read
            // landing. Hidden when the user routed LFE to SimHub's ShakeIt
            // haptics — that owns the output, and the two must not both edit the base.
            bool lfeSupported = _data.BaseSupportsLfe && !_plugin.WheelbaseLfeRoutedToShakeIt;
            BaseLfeTab.Visibility = lfeSupported ? Visibility.Visible : Visibility.Collapsed;
            if (lfeSupported && BaseLfeTab.IsSelected)
                SeedBaseLfeControls(_plugin.Settings.ProfileStore?.CurrentProfile?.BaseLfe);
        }

        // Tab header only. The tab's contents are MBoosterSettingsPanel, which
        // refreshes itself while shown.
        private void RefreshMBoosterTab()
        {
            bool any = _plugin.MBoosterRegistry?.Devices.Count > 0;
            MBoosterTab.Visibility = any && !_plugin.MBoosterTabOnDevicePage
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private MBoosterSettingsPanel? MBoosterPanel => MBoosterTabHost.Content as MBoosterSettingsPanel;

        // Built on first show, like the Base tab's panel.
        private void EnsureMBoosterTabContent()
        {
            if (MBoosterTabHost.Content == null && MBoosterTab.Visibility == Visibility.Visible
                && ReferenceEquals(MainTabs.SelectedItem, MBoosterTab))
                MBoosterTabHost.Content = new MBoosterSettingsPanel(_plugin, hostScrolls: false);
        }

        // Built on first show: the panel is heavy, SimHub constructs this control
        // on every game switch, and while the panel lives on the device page this
        // tab never shows at all.
        private void EnsureBaseTabContent()
        {
            if (BaseTabHost.Content == null && BaseTab.Visibility == Visibility.Visible
                && ReferenceEquals(MainTabs.SelectedItem, BaseTab))
                BaseTabHost.Content = new BaseSettingsPanel(_plugin);
        }

    }
}
