using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using System.Windows.Media;
using GameReaderCommon;
using SimHub.Plugins;
using Azom.Devices;
using Azom.Devices.StalksTruckSim;
using Azom.Hardware;
using LfeSource = Azom.Settings.WheelbaseLfeSource;
using Azom.Protocol;
using Azom.Resources;
using Azom.Settings;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;
using Azom.Telemetry.Era;
using Azom.Telemetry.Frames;
using Azom.Telemetry.TileServer;
using Azom.UI.UpdateCheck;
using Timer = System.Timers.Timer;

namespace Azom
{
    public partial class AzomPlugin
    {
        // FeedbackCapabilities of the active game manager, re-queried on manager
        // change and at most once a second (some readers compute them from live state).
        private IGameManager? _feedbackCapsManager;
        private int _feedbackCapsTick;
        private GameReaderCommon.Feedback.FeedbackCapabilities? _feedbackCaps;

        // Exported haptics signals (AzomPlugin.WheelLockup / WheelSlip / RoadPosition).
        // Written on the data thread, read by SimHub's property poll and formulas.
        private readonly Devices.Haptics.WheelSlipDetector _wheelSlip = new Devices.Haptics.WheelSlipDetector();
        private double _hapticsRoadPosition = 50;
        private readonly Devices.Haptics.RoadPositionSignal _roadPositionSignal = new Devices.Haptics.RoadPositionSignal();

        internal int HapticsWheelLockup => _wheelSlip.Lock01 > 0 ? 1 : 0;
        internal int HapticsWheelSlip => _wheelSlip.Spin01 > 0 ? 1 : 0;
        internal double HapticsRoadPosition => Volatile.Read(ref _hapticsRoadPosition);

        /// <summary>Wheel lock / spin sources and state, for the diagnostics dump.</summary>
        internal string WheelSlipDiagnostics => _wheelSlip.Describe();

        private GameReaderCommon.Feedback.FeedbackCapabilities? FeedbackCaps(PluginManager pluginManager)
        {
            var gameManager = pluginManager.GameManager;
            int nowTick = Environment.TickCount;
            if (!ReferenceEquals(gameManager, _feedbackCapsManager) || unchecked(nowTick - _feedbackCapsTick) >= 1000)
            {
                _feedbackCapsManager = gameManager;
                _feedbackCapsTick = nowTick;
                try { _feedbackCaps = gameManager?.GetFeedbackCapabilities(); }
                catch { _feedbackCaps = null; }
            }
            return _feedbackCaps;
        }

        private void UpdateHapticsSignals(PluginManager pluginManager, GameData data, bool active, double heave)
        {
            _wheelSlip.Update(active, data, data.GameRunning ? FeedbackCaps(pluginManager) : null);
            _roadPositionSignal.Update(active, heave);
            Volatile.Write(ref _hapticsRoadPosition, _roadPositionSignal.Position);
        }

        // Wheelbase LFE momentary test triggers (from the UI test buttons). No-op
        // when the firmware doesn't support LFE. Each plays a fixed pattern:
        // engine = 2 s sweep, ABS = 1 s burst, gearshift = two rapid bumps.
        public void TriggerBaseLfeEngineTest() { if (_data.BaseSupportsLfe) _baseLfeWorker?.PostEngineTest(); }
        public void TriggerBaseLfeAbsTest() { if (_data.BaseSupportsLfe) _baseLfeWorker?.PostAbsTest(); }
        public void TriggerBaseLfeGearshiftTest() { if (_data.BaseSupportsLfe) _baseLfeWorker?.PostGearshiftTest(); }

        // ── ShakeIt haptics bridge (ShakeIt/) ─────────────────────────────────
        // The provider is constructed by SimHub (generic new()) and reaches the
        // live plugin through Instance; these forwarders keep the worker the
        // single wire owner.

        /// <summary>
        /// True when the user routed wheelbase LFE to SimHub's ShakeIt motors editor
        /// rather than the plugin's own LFE tab.
        ///
        /// Gated on <see cref="Devices.Haptics.MozaBaseHapticsBridge.IsSupported"/>: the
        /// declarative HapticsFeature path needs SimHub 9.12. Without the gate a settings
        /// file that says ShakeIt would, on a 9.11 host, write a definition that host
        /// cannot build AND silence the plugin's own LFE worker with nothing to replace
        /// it. Gating here rather than at the setter keeps the stored value a preference,
        /// so it starts working by itself once the user updates SimHub.
        /// </summary>
        internal bool WheelbaseLfeRoutedToShakeIt =>
            Settings?.WheelbaseLfeSource == LfeSource.ShakeIt
            && Devices.Haptics.MozaBaseHapticsBridge.IsSupported;

        /// <summary>
        /// True when the Base tab's contents live on the wheelbase device page
        /// instead of the plugin pane: LFE is routed to the device and the attached
        /// base's page exists. Without the page the tab stays in the pane, or the
        /// settings would have nowhere to show.
        /// </summary>
        internal bool BaseTabOnDevicePage => WheelbaseLfeRoutedToShakeIt && AttachedBaseHasDevicePage;

        /// <summary>True when the base's device definition should carry a HapticsFeature block: LFE-capable firmware AND the user routed LFE to ShakeIt.</summary>
        internal bool WheelbaseWantsShakeItHaptics => WheelbaseLfeRoutedToShakeIt && _data.BaseSupportsLfe;

        /// <summary>True while wheelbase LFE (both sources) and the classic gearshift bump are held off because the detected wheel was removed. Not a disconnect: <see cref="IsBaseLfeHapticsReady"/> is unaffected.</summary>
        internal bool WheelbaseHapticsPaused =>
            Settings?.PauseWheelbaseHapticsWhenWheelRemoved == true && DetectionState.WheelRemoved;

        /// <summary>True when the wheelbase can accept ShakeIt-driven LFE frames (drives the haptics device's connected state).</summary>
        internal bool IsBaseLfeHapticsReady =>
            _baseLfeWorker != null && _data.BaseSupportsLfe
            && DetectionState.BaseDetected && _deviceManager?.IsConnected == true;

        /// <summary>The four <see cref="IsBaseLfeHapticsReady"/> conjuncts, broken out for the diagnostics dump so a bundle names which one is false instead of just reporting the device disconnected. Kept beside the predicate so the two can't drift.</summary>
        internal (bool Worker, bool Firmware, bool BaseDetected, bool PipeConnected) BaseLfeHapticsReadyParts =>
            (_baseLfeWorker != null, _data.BaseSupportsLfe,
             DetectionState.BaseDetected, _deviceManager?.IsConnected == true);

        // Last value IsShakeItLfeDeviceDeployed returned, stamped by the settings
        // pane's 500 ms refresh (the one UI-thread caller). Read by the diagnostics
        // dump, which the bug-report bundle writer builds off an arbitrary thread —
        // enumerating SimHub's WPF-owned device collection from there is exactly
        // what the getter's UI-thread-only note forbids. Stale-by-500ms is fine for
        // a diagnostics line; -1 = the pane has never refreshed, so unknown.
        private volatile int _shakeItLfeDeviceDeployedCache = -1;

        /// <summary>Last <see cref="IsShakeItLfeDeviceDeployed"/> reading taken on the UI thread, or null if the settings pane has never refreshed. Safe from any thread.</summary>
        internal bool? ShakeItLfeDeviceDeployedCached
        {
            get { int v = _shakeItLfeDeviceDeployedCache; return v < 0 ? (bool?)null : v != 0; }
            set { _shakeItLfeDeviceDeployedCache = value == null ? -1 : (value.Value ? 1 : 0); }
        }

        /// <summary>SimHub's Devices plugin, or null. Its device list is WPF-owned: enumerate it on the UI thread only.</summary>
        internal SimHub.Plugins.Devices.DevicesPlugin? SimHubDevicesPlugin
        {
            get
            {
                try { return _pluginManager?.GetPlugin<SimHub.Plugins.Devices.DevicesPlugin>(); }
                catch { return null; }
            }
        }

        /// <summary>
        /// Open SimHub's Devices page on one device, the way SimHub does after adding
        /// one: select it, then show the page, on <paramref name="tab"/> when that page
        /// holds it. UI thread. False when it's gone. Out of line so a SimHub missing
        /// these members fails inside the caller's try.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal bool ShowSimHubDevice(Guid instanceId, UI.DeviceStatusTab tab = UI.DeviceStatusTab.None)
        {
            var settings = SimHubDevicesPlugin?.DevicesPluginSettings;
            if (settings == null || _pluginManager == null) return false;
            foreach (var d in settings.Devices)
            {
                if (d == null || d.InstanceId != instanceId) continue;
                settings.SelectedDeviceInstance = d;
                _pluginManager.ShowPluginUI<SimHub.Plugins.Devices.DevicesPlugin>();
                if (DevicePageOf(tab).Kind != UI.DeviceIdentityKind.None) SelectDevicePageTab(d, tab);
                return true;
            }
            return false;
        }

        // SimHub wraps each of a device's controls in a tab, most in a ScrollViewer.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void SelectDevicePageTab(SimHub.Plugins.Devices.DeviceInstance device, UI.DeviceStatusTab tab)
        {
            if (!(device.SettingsControl is System.Windows.Controls.TabControl tabs)) return;
            foreach (var item in tabs.Items)
            {
                if (!(item is System.Windows.Controls.TabItem host)) continue;
                var content = host.Content is System.Windows.Controls.ScrollViewer scroller ? scroller.Content : host.Content;
                if (!(content is UI.IDeviceTabPage page)) continue;
                tabs.SelectedItem = host;
                page.ShowTab(tab);
                return;
            }
        }

        /// <summary>Switch SimHub to this plugin's pane. UI thread.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal void ShowPluginPane() => _pluginManager?.ShowPluginUI<AzomPlugin>();

        /// <summary>True when a wheelbase device carrying the ShakeIt Haptics section is present in SimHub's device list, regardless of enable/game state. Diagnostics only — the LFE tab is gated by <see cref="WheelbaseLfeRoutedToShakeIt"/>, not by device presence. UI-thread callers only (enumerates SimHub's WPF-owned device collection); off-thread readers use <see cref="ShakeItLfeDeviceDeployedCached"/>.</summary>
        internal bool IsShakeItLfeDeviceDeployed
        {
            get
            {
                try
                {
                    var dp = SimHubDevicesPlugin;
                    if (dp == null) return false;
                    foreach (var d in dp.GetDevices())
                    {
                        var id = d?.DeviceDescriptor?.DeviceTypeID;
                        if (string.IsNullOrEmpty(id)) continue;
                        if (Devices.MozaDeviceConstants.GetBaseModelPrefix(id!) is string prefix
                            && prefix.Length != 0)
                            return true;
                    }
                    return false;
                }
                catch { return false; }
            }
        }

        /// <summary>Latest ShakeIt per-oscillator (gain 0..1, freq Hz) for the three summed LFE slots — from the provider on the SimHub data thread.</summary>
        internal void PostShakeItLfeChannels(double g0, double f0, double g1, double f1, double g2, double f2)
        {
            // Hard gate: with LFE routed to the plugin's own tab, a stray haptics
            // device must not reach the wire — the worker's ShakeIt takeover would
            // otherwise mute the user's configured effects.
            if (!WheelbaseLfeRoutedToShakeIt) return;
            _baseLfeWorker?.PostShakeItChannels(g0, f0, g1, f1, g2, f2);
        }

        internal void ClearShakeItLfeChannels() => _baseLfeWorker?.ClearShakeItChannels();

        /// <summary>Latest (carrier freq Hz, amplitude 0..1) for the 3 LFE slots — drives the settings scope.</summary>
        public (double freq, double amp)[] GetLfeScopeSamples()
        {
            var w = _baseLfeWorker;
            if (w == null) return new[] { (0.0, 0.0), (0.0, 0.0), (0.0, 0.0) };
            return new[] { (w.ScopeEngineFreq, w.ScopeEngineAmp), (w.ScopeAbsFreq, w.ScopeAbsAmp), (w.ScopeGearFreq, w.ScopeGearAmp) };
        }

    }
}
