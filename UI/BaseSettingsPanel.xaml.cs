using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Azom.Devices;
using Azom.Settings;
using static Azom.UI.UiHelpers;

namespace Azom.UI
{
    /// <summary>
    /// The wheelbase settings: FFB, effects, EQ and output curve, protection and
    /// the live telemetry header. Hosted by the plugin pane's Base tab, or by the
    /// wheelbase device page while <see cref="AzomPlugin.BaseTabOnDevicePage"/>.
    /// Self-contained: its timers run only while it is loaded, i.e. shown.
    /// </summary>
    public partial class BaseSettingsPanel : UserControl
    {
        private readonly AzomPlugin _plugin;
        private readonly MozaDeviceManager _device;
        private readonly MozaData _data;
        private readonly EventSuppressor _suppressor = new EventSuppressor();
        private bool _suppressEvents => _suppressor.Suppressed;
        private readonly SliderValueEntry _sliderEntry;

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

        // Reads go out from Loaded rather than the constructor: a host can build
        // this panel without ever showing it. Reparent Unload/Load bursts share one.
        private readonly IntervalGate _settingsRequestGate = new IntervalGate(2000);

        /// <summary>The plugin instance this panel was built for. A game switch
        /// replaces the plugin, so a host that outlives it must rebuild the panel.</summary>
        internal AzomPlugin Plugin => _plugin;

        public BaseSettingsPanel(AzomPlugin plugin)
        {
            _plugin = plugin;
            _device = plugin.DeviceManager;
            _data = plugin.Data;
            _sliderEntry = new SliderValueEntry(_suppressor);

            using (_suppressor.Begin())
            {
                InitializeComponent();
                BindCurveEditors();
                SyncAutoStandbyCombo();
                SyncBaseGraphMode();
            }
            InitLiveDisplays();

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _refreshTimer.Tick += OnRefreshTick;

            _steeringAngleTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(33)
            };
            _steeringAngleTimer.Tick += OnSteeringAngleTick;

            _rotationReadbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _rotationReadbackTimer.Tick += OnRotationReadbackTick;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        // Two-way bindings: CurveEditor.YN/XN ↔ the hidden data-store sliders.
        private void BindCurveEditors()
        {
            BindEditorToSliders(FfbCurveEditor, new[]
            {
                FfbCurveY1Slider, FfbCurveY2Slider, FfbCurveY3Slider,
                FfbCurveY4Slider, FfbCurveY5Slider
            });
            // X1..X4 draggable (point 5 pinned at input=100 via LockLastNodeX).
            BindEditorXToSliders(FfbCurveEditor, new[]
            {
                FfbCurveX1Slider, FfbCurveX2Slider, FfbCurveX3Slider, FfbCurveX4Slider
            });
            // The FFB EQ uses the same line-graph control as the output curve,
            // configured via MozaEqualizerLineStyle / MozaEqualizerLineStyle10.
            BindEditorToSliders(FfbEqualizer, new[]
            {
                Eq1Slider, Eq2Slider, Eq3Slider, Eq4Slider, Eq5Slider, Eq6Slider
            });
            // 10-band editor: node order is FREQUENCY order (5..100 Hz), which
            // interleaves the new-band sliders — Y10 = Eq6 = 100 Hz, the node
            // LastNodeYMax caps. Both editors stay bound; ApplyEqBandMode only
            // swaps Visibility.
            BindEditorToSliders(FfbEqualizer10, Eq10Sliders());
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // WPF can fire Loaded more than once if the control is reparented
            // (SimHub's tab containers do this during settings-panel layout).
            // Calling Start() twice would double the tick rate.
            bool wasRunning = _refreshTimer.IsEnabled;
            if (!_refreshTimer.IsEnabled) _refreshTimer.Start();
            if (!_steeringAngleTimer.IsEnabled) _steeringAngleTimer.Start();

            // A genuine (re)load: paint now rather than up to 500 ms of stale
            // values from whenever this panel was last shown.
            if (!wasRunning)
            {
                if (_settingsRequestGate.TryPass()) RequestSettings();
                OnRefreshTick(this, EventArgs.Empty);
            }
        }

        // Stop only — leave Tick handlers attached so a subsequent Loaded
        // re-Start picks up where it left off. A running DispatcherTimer roots
        // this panel (and the host holding it) past the page closing. The
        // one-shots (rotation readback, base-cal status) stop themselves within
        // a second or two, so they're left to finish: a tab switch must not
        // drop the readback that snaps the slider to the firmware's clamp.
        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _refreshTimer.Stop();
            _steeringAngleTimer.Stop();
        }

        private void RequestSettings()
        {
            _device.ReadSettings(
                "base-limit", "base-max-angle", "base-ffb-strength", "base-torque", "base-speed",
                "base-damper", "base-friction", "base-inertia", "base-spring",
                "main-get-damper-gain", "main-get-friction-gain",
                "main-get-inertia-gain", "main-get-spring-gain",
                "base-protection", "base-natural-inertia",
                "base-speed-damping", "base-speed-damping-point",
                "base-soft-limit-stiffness", "base-soft-limit-strength", "base-soft-limit-retain",
                "base-ffb-reverse", "main-get-work-mode", "main-get-led-status",
                "main-get-ble-mode",
                "base-music-enabled-get", "base-music-index-get", "base-music-volume-get",
                "base-mcu-temp", "base-mosfet-temp", "base-motor-temp"
            );
            if (_data.BaseSupportsFfbStyle)
                _device.ReadSettings("base-ffb-style");
        }

        // Unguarded, a throw reaches SimHub's dispatcher handler, which logs an
        // Error and flushes the log (up to 2 s) — twice a second. The live
        // displays are guarded separately so a fault there can't freeze the controls.
        private void OnRefreshTick(object? sender, EventArgs e)
        {
            try
            {
                using (_suppressor.Begin())
                {
                    // Re-read every tick: the other host may have changed it.
                    SyncBaseGraphMode();
                    RefreshControls();
                }
            }
            catch (Exception ex)
            {
                MozaLog.DebugIfChanged("ui-tick-base-settings", $"[AZOM] Base settings tick failed: {ex}");
            }
            RefreshLiveDisplays();
        }

        private void RefreshLiveDisplays()
        {
            try { UpdateLiveDisplays(); }
            catch (Exception ex) { MozaLog.DebugIfChanged("ui-tick-base-live", $"[AZOM] Base live displays failed: {ex.Message}"); }
        }

        private void OnSteeringAngleTick(object? sender, EventArgs e)
        {
            try
            {
                var hidReader = _plugin.HidReader;
                bool connected = hidReader != null && _data.IsHidConnected;
                SteeringArcViz.Angle = connected && _data.MaxAngle > 0
                    ? hidReader!.GetCurrentAngleDegrees(_data.MaxAngle * 2)
                    : 0;
            }
            catch (Exception ex) { MozaLog.DebugIfChanged("ui-tick-base-steering", $"[AZOM] Steering angle tick failed: {ex}"); }
        }

        // Paint every control from _data / the active profile. Runs inside the
        // suppressor, which swallows the ValueChanged events these assignments raise.
        private void RefreshControls()
        {
            var settings = _plugin.Settings;
            var gsProfile = _plugin.BaseTabProfile;

            // Reverse expression: *2 (raw → display degrees)
            // Floor 60° = measured firmware clamp (PitHouse stops at 90°);
            // must stay even — the wire's half-degree raw makes odd degrees
            // unrepresentable — and matched to the XAML slider Minimum.
            double rot = Clamp(_data.Limit * 2.0, 60, 2700);
            RotationSlider.Value = rot;
            SetValueText(RotationValue, $"{rot:F0}°");

            double ffb = Clamp(_data.FfbStrength / 10.0, 0, 200);   // PitHouse range 0-200 %
            FfbStrengthSlider.Value = ffb;
            SetValueText(FfbStrengthValue, $"{ffb:F0}%");

            double interp = Clamp(_data.Interpolation / 10.0, 0, 10);   // wire 0-100 -> display 0-10
            InterpolationSlider.Value = interp;
            SetValueText(InterpolationValue, $"{interp:F0}");

            int torque = (int)Clamp(_data.Torque, TorqueMinPct, TorqueMaxPct);
            LayoutTorqueSlider(_data.BaseRatedNm);
            TorqueSlider.Value = TorqueSliderValue(torque);
            SetValueText(TorqueValue, TorqueBoxText(torque));
            TorquePercentRun.Text = TorquePercentText(torque);

            // Performance output (cmd 0x1E base = TempStrategy): 0 = Reserved, 1 = Full
            int perf = _data.TempStrategy;
            if (perf >= 0 && perf < PerformanceOutputCombo.Items.Count)
                PerformanceOutputCombo.SelectedIndex = perf;
            // Gearshift vibration intensity (cmd 0x2E base): 0..5
            int gs = _data.GearshiftVibration;
            if (gs < 0) gs = 0;
            if (gs > 5) gs = 5;
            GearshiftVibrationSlider.Value = gs;
            SetValueText(GearshiftVibrationValue, gs.ToString());

            // Plugin-side gearshift event coalescing — per-profile (so each
            // game can pick its own tuning) with flat-field fallback. Refreshed
            // on every tick so a profile-switch with the panel open pulls the
            // new game's values; without this, the controls held stale values
            // from the previous profile and any user edit silently overwrote
            // the new active profile's stored values.
            bool von = gsProfile?.GearshiftVibrateOnNeutral == 1
                || (gsProfile?.GearshiftVibrateOnNeutral == -1 && settings.GearshiftVibrateOnNeutral);
            GearshiftVibrateOnNeutralCheck.IsChecked = von;
            int dbMs = gsProfile?.GearshiftDebounceMs ?? -1;
            if (dbMs < 0) dbMs = settings.GearshiftDebounceMs;
            if (dbMs < 0) dbMs = 500;
            if (dbMs > 1000) dbMs = 1000;
            dbMs = ((dbMs + 25) / 50) * 50;
            GearshiftDebounceSlider.Value = dbMs;
            SetValueText(GearshiftDebounceValue, $"{dbMs} ms");

            // FFB EQ band mode (6 legacy bands vs 10-band fw >= 1.2.10.10) —
            // re-evaluated each tick so it follows the firmware-version read.
            bool eq10 = _data.BaseSupportsEq10;
            ApplyEqBandMode(eq10);

            double spd = Clamp(_data.Speed / 10.0, 0, 200);
            SpeedSlider.Value = spd;
            SetValueText(SpeedValue, $"{spd:F0}%");

            SetSliderPercent(DamperSlider, DamperValue, _data.Damper / 10.0, 0, 100);
            SetSliderPercent(FrictionSlider, FrictionValue, _data.Friction / 10.0, 0, 100);
            double inertia = Clamp(_data.Inertia / 10.0, 100, 500);
            InertiaSlider.Value = inertia;
            SetValueText(InertiaValue, $"{inertia:F0}");
            SetSliderPercent(SpringSlider, SpringValue, _data.Spring / 10.0, 0, 100);

            FfbReverseCheck.IsChecked = _data.FfbReverse > 0;

            SetSliderPercent(GameDamperSlider, GameDamperValue, _data.GameDamper / 2.55, 0, 100);
            SetSliderPercent(GameFrictionSlider, GameFrictionValue, _data.GameFriction / 2.55, 0, 100);
            SetSliderPercent(GameInertiaSlider, GameInertiaValue, _data.GameInertia / 2.55, 0, 100);
            SetSliderPercent(GameSpringSlider, GameSpringValue, _data.GameSpring / 2.55, 0, 100);

            double spdDamp = Clamp(_data.SpeedDamping, 0, 100);
            SpeedDampingSlider.Value = spdDamp;
            SetValueText(SpeedDampingValue, $"{spdDamp:F0}%");
            double spdDampPt = Clamp(_data.SpeedDampingPoint, 0, 400);
            SpeedDampingPointSlider.Value = spdDampPt;
            SetValueText(SpeedDampingPointValue, $"{spdDampPt:F0} kph");

            ProtectionCheck.IsChecked = _data.Protection > 0;
            double natInertia = Clamp(_data.NaturalInertia, 100, 4000);
            NaturalInertiaSlider.Value = natInertia;
            SetValueText(NaturalInertiaValue, $"{natInertia:F0}");

            double stiff = (_data.SoftLimitStiffness / (400.0 / 9.0)) - 2.25 + 1.0;
            stiff = Math.Round(Clamp(stiff, 1, 10));
            SoftLimitStiffnessSlider.Value = stiff;
            SetValueText(SoftLimitStiffnessValue, $"{stiff:F0}");
            SoftLimitRetainCheck.IsChecked = _data.SoftLimitRetain > 0;

            // Soft limit strength (cmd 0x1B): highlight the nearest of 50/75/100,
            // nothing until the base has reported it.
            int sls = _data.SoftLimitStrength;
            SoftLimitStrengthCombo.SelectedIndex = sls < 0 ? -1
                : sls < 63 ? 0 : sls < 88 ? 1 : 2;

            // FFB style (cmd 0x36): bases on fw >= 1.2.12.0 only;
            // nothing selected until the base has reported it.
            bool ffbStyle = _data.BaseSupportsFfbStyle;
            FfbStyleSelector.Visibility = ffbStyle ? Visibility.Visible : Visibility.Collapsed;
            int style = _data.FfbStyle;
            FfbStyleSelector.SelectedIndex = ffbStyle && style >= 0 && style <= 2 ? style : -1;

            StandbyCheck.IsChecked = _data.WorkMode > 0;
            SyncAutoStandbyCombo();
            LedStatusCheck.IsChecked = _data.LedStatus != 0;
            BluetoothCheck.IsChecked = _data.BleMode == 0;

            bool music = _data.BaseSupportsStartupMusic;
            StartupMusicCard.Visibility = music ? Visibility.Visible : Visibility.Collapsed;
            if (music)
            {
                StartupMusicCheck.IsChecked = _data.BaseMusicEnabled != 0;
                int track = _data.BaseMusicIndex;
                StartupMusicTrackCombo.SelectedIndex = track >= 1 && track <= 10 ? track - 1 : -1;
                if (_data.BaseMusicVolume >= 0)
                    SetSliderPercent(StartupMusicVolumeSlider, StartupMusicVolumeValue, _data.BaseMusicVolume / 2.55, 0, 100);
            }

            // FFB Equalizer (100% = flat). Ranges depend on the band mode:
            // legacy 0-400 on all six; 10-band fw is 0-500 except the 100 Hz
            // band (Eq6), which keeps its 0-100 cap. SetDataSlider clamps, so
            // the ranges are load-bearing.
            int eqHi = eq10 ? 500 : 400;
            SetDataSlider(Eq1Slider, _data.Equalizer1, 0, eqHi);
            SetDataSlider(Eq2Slider, _data.Equalizer2, 0, eqHi);
            SetDataSlider(Eq3Slider, _data.Equalizer3, 0, eqHi);
            SetDataSlider(Eq4Slider, _data.Equalizer4, 0, eqHi);
            SetDataSlider(Eq5Slider, _data.Equalizer5, 0, eqHi);
            SetDataSlider(Eq6Slider, _data.Equalizer6, 0, eq10 ? 100 : 400);
            if (eq10)
            {
                SetDataSlider(Eq7Slider, _data.Equalizer7, 0, 500);
                SetDataSlider(Eq8Slider, _data.Equalizer8, 0, 500);
                SetDataSlider(Eq9Slider, _data.Equalizer9, 0, 500);
                SetDataSlider(Eq10Slider, _data.Equalizer10, 0, 500);
            }
            EqSensitivitySelector.SelectedIndex = BaseSettingCatalog.EqSensitivitySelection(_data);

            // FFB Curve — X1..X4 are the draggable input positions of points 1-4
            // (point 5 fixed at input=100%); Y1..Y5 the output values.
            SetDataSlider(FfbCurveX1Slider, _data.FfbCurveX1, 0, 100);
            SetDataSlider(FfbCurveX2Slider, _data.FfbCurveX2, 0, 100);
            SetDataSlider(FfbCurveX3Slider, _data.FfbCurveX3, 0, 100);
            SetDataSlider(FfbCurveX4Slider, _data.FfbCurveX4, 0, 100);
            SetDataSlider(FfbCurveY1Slider, _data.FfbCurveY1, 0, 100);
            SetDataSlider(FfbCurveY2Slider, _data.FfbCurveY2, 0, 100);
            SetDataSlider(FfbCurveY3Slider, _data.FfbCurveY3, 0, 100);
            SetDataSlider(FfbCurveY4Slider, _data.FfbCurveY4, 0, 100);
            SetDataSlider(FfbCurveY5Slider, _data.FfbCurveY5, 0, 100);

            // Deadzone compensation has no register; read it back off the curve.
            int dz = DeadzoneCompFromCurve();
            DeadzoneCompSlider.Value = dz;
            SetValueText(DeadzoneCompValue, $"{dz}");
        }

        // ===== Slider helpers =====

        // The hidden data-store sliders behind the curve/EQ editors, which have
        // no value box: commit the rounded value, then queue a settings save.
        private void OnIntSliderChanged(double newValue, Action<int> commit)
        {
            if (_suppressEvents) return;
            commit((int)Math.Round(newValue));
            _plugin.SaveSettings();
        }

        private void SliderValueBox_GotFocus(object sender, RoutedEventArgs e) => _sliderEntry.GotFocus(sender);
        private void SliderValueBox_KeyDown(object sender, KeyEventArgs e) => _sliderEntry.KeyDown(sender, e);
        private void SliderValueBox_LostFocus(object sender, RoutedEventArgs e) => _sliderEntry.LostFocus(sender);
    }
}
