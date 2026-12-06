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
        // The loaded (on-screen) instance, for background callbacks that repaint
        // the pane. Set on Loaded, cleared on Unloaded, so a control SimHub
        // builds but never shows isn't pinned.
        internal static SettingsControl? Instance { get; private set; }

        private readonly AzomPlugin _plugin;
        private readonly MozaDeviceManager _device;
        private readonly MozaData _data;
        private readonly DispatcherTimer _refreshTimer;
        private readonly DispatcherTimer _steeringAngleTimer;
        // Rotation-limit readback: the slider floor (60°) sits below PitHouse's
        // 90°, and firmware clamps silently — measured floor 60° on tested
        // base, other firmware may differ. After the last slider tick re-read
        // the stored value and log write vs. device truth. Two-phase one-shot:
        // debounce → issue reads, then one more tick to log the settled reply.
        private readonly DispatcherTimer _rotationReadbackTimer;
        private bool _rotationReadbackLogPhase;
        private int _rotationLastWrittenDeg;
        private readonly EventSuppressor _suppressor = new EventSuppressor();
        private bool _suppressEvents => _suppressor.Suppressed;

        // Per-pedal Y-curve sliders, cached after InitializeComponent so
        // ApplyPedalCurvePreset can take one array instead of 5 args.
        private Slider[]? _throttleCurveSliders, _brakeCurveSliders, _clutchCurveSliders;


        public SettingsControl(AzomPlugin plugin)
        {
            _plugin = plugin;
            _device = plugin.DeviceManager;
            _data = plugin.Data;

            using (_suppressor.Begin())
            {
                InitializeComponent();
                _throttleCurveSliders = new[] { ThrottleY1Slider, ThrottleY2Slider, ThrottleY3Slider, ThrottleY4Slider, ThrottleY5Slider };
                _brakeCurveSliders    = new[] { BrakeY1Slider,    BrakeY2Slider,    BrakeY3Slider,    BrakeY4Slider,    BrakeY5Slider };
                _clutchCurveSliders   = new[] { ClutchY1Slider,   ClutchY2Slider,   ClutchY3Slider,   ClutchY4Slider,   ClutchY5Slider };
                ConnectionToggle.IsChecked = plugin.ConnectionEnabled;
                AutoApplyProfileCheck.IsChecked = plugin.Settings.AutoApplyProfileOnLaunch;
                InitDefaultTabCombo();
                _preferredTab = ResolveDefaultTab();
                MainTabs.SelectedItem = _preferredTab;
                StreamerModeCheck.IsChecked = plugin.Settings.StreamerMode;
                ShowAllTabsCheck.IsChecked = plugin.Settings.ShowAllTabs;
                Ab9DetectionCheck.IsChecked = plugin.Settings.Ab9DetectionEnabled;
                SyncPedalHapticsSourceCombo();
                SyncWheelbaseLfeSourceCombo();
                SyncMBoosterSourceCombo();
                SyncAutoStandbyCombo();
                int kaSec = plugin.Settings.WheelKeepaliveTimeoutSec;
                KeepaliveTimeoutSlider.Value = Math.Max(KeepaliveTimeoutSlider.Minimum, Math.Min(KeepaliveTimeoutSlider.Maximum, kaSec));
                KeepaliveTimeoutValue.Text = $"{kaSec} s";
                // Gearshift coalescing controls (GearshiftVibrateOnNeutralCheck,
                // GearshiftDebounceSlider) are profile-sourced — populated by
                // RefreshBaseTab on every 500 ms tick so a profile switch with
                // the panel open tracks the new game's values. See the comment
                // in RefreshBaseTab for why the constructor copy was removed.
            }

            InitProfilesTab();
            InitRedesignControls();
            InitSdkCard();
            InitLanguageCombo();

            // Inline PitHouse import wizard (Import tab). Instantiated here
            // rather than as a named XAML element because a generated typed
            // field of Azom.UI.Import.* collides with the AzomPlugin
            // class name. Hand it the plugin and route Apply to ApplyImportPlan.
            var importControl = new UI.Import.PitHouseImportControl();
            importControl.Initialize(_plugin);
            importControl.ApplyRequested += ApplyImportPlan;
            ImportTab.Content = importControl;

            // Host the shared banner control (instantiated here — a generated
            // typed field of Azom.UI.* collides with the AzomPlugin class
            // name). Wire its in-app navigation; device-page hosts leave these
            // null and fall back to the external URL / a hidden Configure button
            // / per-device banners.
            BannersHost.Content = new UI.PluginBanners
            {
                OpenReleaseNotesInApp = OpenReleaseNotes,
                ConfigureSdkInApp = NavigateToSdkSettings,
                OpenStatusInApp = NavigateToStatus,
                StatusInView = () => StatusTab.IsSelected,
            };

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _refreshTimer.Tick += RefreshDisplay;
            MainTabs.SelectionChanged += MainTabs_SelectionChanged;

            _steeringAngleTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(33)
            };
            _steeringAngleTimer.Tick += OnSteeringAngleTick;

            _rotationReadbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _rotationReadbackTimer.Tick += OnRotationReadbackTick;

            Loaded   += OnLoadedStartTimers;
            Unloaded += OnUnloadedStopTimers;

            // Any interaction with the settings pane counts as activity, so
            // auto-standby never powers the wheel down mid-configuration.
            // Preview (tunneling) events fire on the root first regardless of
            // which child handles them.
            PreviewMouseDown  += (s, ev) => _plugin?.Standby?.NotifyUserActivity();
            PreviewKeyDown    += (s, ev) => _plugin?.Standby?.NotifyUserActivity();
            PreviewMouseWheel += (s, ev) => _plugin?.Standby?.NotifyUserActivity();
        }

        private void OnSteeringAngleTick(object? sender, EventArgs e)
        {
            try { UpdateHidInputDisplays(); }
            catch (Exception ex) { MozaLog.DebugIfChanged("ui-tick-hid", $"[AZOM] HID display tick failed: {ex}"); }
        }

        private void OnLoadedStartTimers(object sender, RoutedEventArgs e)
        {
            // WPF can fire Loaded more than once if the control is reparented
            // (SimHub's tab containers do this during settings-panel layout).
            // Calling Start() twice would double the tick rate.
            Instance = this;
            bool wasRunning = _refreshTimer.IsEnabled;
            if (!_refreshTimer.IsEnabled) _refreshTimer.Start();
            if (!_steeringAngleTimer.IsEnabled) _steeringAngleTimer.Start();
            if (_bandwidthTimer != null && !_bandwidthTimer.IsEnabled) _bandwidthTimer.Start();
            // Card visibility only — the torque sampler is plugin-side and always on.
            ApplyBaseGraphMode();

            // A genuine (re)load — not just a redundant Loaded firing while
            // everything's already running — means this control's timers were
            // stopped (OnUnloadedStopTimers) for however long it was off-screen
            // (navigated away to another plugin's page, or the settings window
            // was closed). RefreshMBoosterTab never ran during that window, so
            // if the active SimHub profile changed while this page was hidden,
            // waiting for _refreshTimer's first post-reload tick would show up
            // to 500ms of the PREVIOUS profile's mBooster values the instant the
            // tab becomes visible again. Force one immediate, synchronous
            // refresh instead of waiting for that first tick — it also settles
            // tab visibility so the default tab is selected before first paint.
            if (!wasRunning)
            {
                RequestAllSettingsThrottled();
                _mboosterUiSeeded = false;
                RefreshDisplay(this, EventArgs.Empty);
            }
        }

        private void OnUnloadedStopTimers(object sender, RoutedEventArgs e)
        {
            // Stop only — leave Tick handlers attached so a subsequent Loaded
            // re-Start picks up where it left off. Detaching here permanently
            // killed the timers if the control was reloaded. The _bandwidthTimer
            // MUST be stopped on Unload too: its Tick captures `this`, so a
            // running DispatcherTimer roots the entire SettingsControl past
            // panel-close. Across many open/close cycles this leaked one
            // SettingsControl + _plugin/_data graph per cycle until process exit.
            _refreshTimer.Stop();
            _steeringAngleTimer.Stop();
            _rotationReadbackTimer.Stop();
            _bandwidthTimer?.Stop();
            // Calibration countdowns and the base-cal status timer are left to
            // finish (a few seconds at most) so their stop write / status
            // restore still happens.
            // Detach from the mBooster calibration runner (which lives on the
            // registry and outlives this panel): its ProgressChanged handler
            // captures `this`, so staying subscribed would root the whole
            // SettingsControl graph past panel-close. A run in flight keeps
            // running — that's the point of it not living here — and
            // re-subscribes on the next Loaded via EnsureMBoosterCalRunner.
            if (_mboosterCalRunner != null)
            {
                _mboosterCalRunner.ProgressChanged -= OnMBoosterCalProgress;
                _mboosterCalRunner = null;
            }

            UnsubscribeStalks();
            // Closing the settings panel takes every mBooster Test toggle out
            // of view — stop them so a forgotten toggle doesn't leave the
            // pedal buzzing indefinitely with no UI left to turn it off.
            StopMBoosterPedalTests();
            if (ReferenceEquals(Instance, this)) Instance = null;
        }

    }
}
