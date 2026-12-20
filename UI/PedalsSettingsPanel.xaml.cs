using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Azom.Devices.MBooster;
using Azom.Resources;
using static Azom.UI.UiHelpers;

namespace Azom.UI
{
    /// <summary>
    /// The pedal settings: CRP/SRP pedals over pedals-*, or the passive pedals an
    /// mBooster hosts over its mbooster-{role}-* registers. Hosted by the plugin
    /// pane's Pedals tab, by the wheelbase device page while CRP/SRP pedals are
    /// plugged into that base (<see cref="AzomPlugin.PlainPedalsOnBase"/>) and by
    /// the mBooster device page while an mBooster hosts passive pedals.
    /// Self-contained: its timers run only while it is loaded, i.e. shown.
    /// </summary>
    public partial class PedalsSettingsPanel : UserControl
    {
        private readonly AzomPlugin _plugin;
        private readonly MozaData _data;
        private readonly EventSuppressor _suppressor = new EventSuppressor();
        private bool _suppressEvents => _suppressor.Suppressed;
        private readonly SliderValueEntry _sliderEntry;

        private readonly DispatcherTimer _refreshTimer;
        private readonly DispatcherTimer _liveTimer;
        private readonly PedalTrace _trace;

        // Per-pedal Y-curve sliders, so ApplyPedalCurvePreset can take one array instead of 5 args.
        private readonly Slider[] _throttleCurveSliders, _brakeCurveSliders, _clutchCurveSliders;

        // Passive pedals an mBooster hosts (a CRP2 throttle/clutch behind an
        // active brake), indexed by role — see
        // MozaMBoosterRegistry.IsPedalsTabPassive. A group with an entry here
        // edits that pedal's mBooster config and writes mbooster-{role}-*
        // through its controller; a group without one drives CRP/SRP pedals.
        private (MBoosterDeviceController Controller, int Axis)?[] _passivePedals =
            new (MBoosterDeviceController, int)?[3];

        /// <summary>The plugin instance this panel was built for. A game switch
        /// replaces the plugin, so a host that outlives it must rebuild the panel.</summary>
        internal AzomPlugin Plugin => _plugin;

        public PedalsSettingsPanel(AzomPlugin plugin)
        {
            _plugin = plugin;
            _data = plugin.Data;
            _sliderEntry = new SliderValueEntry(_suppressor);

            using (_suppressor.Begin())
            {
                InitializeComponent();
                _throttleCurveSliders = new[] { ThrottleY1Slider, ThrottleY2Slider, ThrottleY3Slider, ThrottleY4Slider, ThrottleY5Slider };
                _brakeCurveSliders    = new[] { BrakeY1Slider,    BrakeY2Slider,    BrakeY3Slider,    BrakeY4Slider,    BrakeY5Slider };
                _clutchCurveSliders   = new[] { ClutchY1Slider,   ClutchY2Slider,   ClutchY3Slider,   ClutchY4Slider,   ClutchY5Slider };
                // Two-way bindings: CurveEditor.YN ↔ the hidden data-store sliders.
                BindEditorToSliders(ThrottleCurveEditor, _throttleCurveSliders);
                BindEditorToSliders(BrakeCurveEditor, _brakeCurveSliders);
                BindEditorToSliders(ClutchCurveEditor, _clutchCurveSliders);
            }
            _trace = new PedalTrace(PedalTraceViz);

            _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _refreshTimer.Tick += OnRefreshTick;
            _liveTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _liveTimer.Tick += OnLiveTick;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        // ===== What there is to show =====

        /// <summary>Anything for this panel to configure: CRP/SRP pedals, or
        /// passive pedals an mBooster hosts.</summary>
        internal static bool HasPedals(AzomPlugin plugin) =>
            plugin.IsPlainPedalsDetected || HasPassivePedals(plugin);

        /// <summary>An mBooster hosts a passive pedal this panel configures
        /// (MozaMBoosterRegistry.IsPedalsTabPassive).</summary>
        internal static bool HasPassivePedals(AzomPlugin plugin) => AnyPassive(PassivePedals(plugin));

        private static (MBoosterDeviceController Controller, int Axis)?[] PassivePedals(AzomPlugin plugin) =>
            plugin.MBoosterRegistry?.PedalsTabPassivePedals() ?? new (MBoosterDeviceController, int)?[3];

        private static bool AnyPassive((MBoosterDeviceController Controller, int Axis)?[] pedals) =>
            pedals[0] != null || pedals[1] != null || pedals[2] != null;

        // ===== Lifecycle =====

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // WPF can fire Loaded more than once if the control is reparented;
            // Start() twice would double the tick rate.
            if (_refreshTimer.IsEnabled) return;
            _refreshTimer.Start();
            _liveTimer.Start();
            // A genuine (re)load: paint now rather than show up to 500 ms of the
            // values from whenever this panel was last shown.
            OnRefreshTick(this, EventArgs.Empty);
        }

        // Stop only — a running DispatcherTimer roots this panel and its host.
        // Calibration countdowns are left to finish (CalibrationCountdown).
        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _refreshTimer.Stop();
            _liveTimer.Stop();
        }

        // Unguarded, a throw reaches SimHub's dispatcher handler, which logs an
        // Error and flushes the log (up to 2 s) — twice a second.
        private void OnRefreshTick(object? sender, EventArgs e)
        {
            try
            {
                using (_suppressor.Begin()) RefreshControls();
            }
            catch (Exception ex)
            {
                MozaLog.DebugIfChanged("ui-tick-pedals", $"[AZOM] Pedals settings tick failed: {ex}");
            }
        }

        // Live bars, brake load cell and the trace at 30 Hz.
        private void OnLiveTick(object? sender, EventArgs e)
        {
            try
            {
                bool connected = HidConnected;
                _trace.Push(_data, connected);
                ThrottleLiveBar.Value = connected ? _data.ThrottlePosition : 0;
                BrakeLiveBar.Value = connected ? _data.BrakePosition : 0;
                ClutchLiveBar.Value = connected ? _data.ClutchPosition : 0;
                UpdatePedalsLiveForce();
            }
            catch (Exception ex)
            {
                MozaLog.DebugIfChanged("ui-tick-pedals-live", $"[AZOM] Pedals live tick failed: {ex}");
            }
        }

        private bool HidConnected => _plugin.HidReader != null && _data.IsHidConnected;

        /// <summary>Feed the trace while this panel is off screen, so its history
        /// is there when it is shown again; its own timer feeds it while shown.</summary>
        internal void FeedTraceWhileHidden()
        {
            if (!_liveTimer.IsEnabled) _trace.Push(_data, HidConnected);
        }

        // ===== Refresh =====

        // The brake card is a CRP/SRP set's (not an mBooster's passive pedal),
        // so its live load cell may show. Set by RefreshControls.
        private bool _pedalsForceShown;
        private long _pedalsForcePolledAt;
        private static readonly TimeSpan PedalsForceMaxAge = TimeSpan.FromSeconds(2);

        /// <summary>The CRP2 / SRP2 brake load cell, as Pit House shows it: read
        /// every 250 ms (500 ms while the window isn't active) and shown as kg.
        /// Hidden until the pedal set reports one.</summary>
        private void UpdatePedalsLiveForce()
        {
            double n = double.NaN;
            if (_pedalsForceShown && _data.PedalsReportForce && BrakePedalGroup.IsVisible)
            {
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                int intervalMs = Window.GetWindow(this)?.IsActive == true ? 250 : 500;
                if (now - _pedalsForcePolledAt >= intervalMs * System.Diagnostics.Stopwatch.Frequency / 1000)
                {
                    _pedalsForcePolledAt = now;
                    _plugin.RequestPedalsForce();
                }
                n = _data.PedalsForceN(PedalsForceMaxAge);
            }
            if (double.IsNaN(n))
            {
                BrakeLiveForceText.Visibility = Visibility.Collapsed;
                return;
            }
            BrakeLiveForceText.Text = $"{Strings.Label_InputForce}: {PitHouseKg(n):F1} kg";
            BrakeLiveForceText.Visibility = Visibility.Visible;
        }

        // Paint every control from _data / the passive pedals' mBooster configs.
        // Runs inside the suppressor, which swallows the events these assignments raise.
        private void RefreshControls()
        {
            bool plainPedals = _plugin.IsPlainPedalsDetected;
            _passivePedals = PassivePedals(_plugin);
            bool passive = AnyPassive(_passivePedals);
            _pedalsForceShown = plainPedals && !passive;
            // Nothing attached (the pane's Show all tabs): leave the defaults.
            if (!plainPedals && !passive) return;

            ApplyPedalGroupAvailability(passive);
            if (passive)
            {
                SeedPassivePedal("throttle", ThrottleDirCheck, ThrottleRange, ThrottleRangeText, _throttleCurveSliders);
                SeedPassivePedal("brake", BrakeDirCheck, BrakeRange, BrakeRangeText, _brakeCurveSliders);
                SeedPassivePedal("clutch", ClutchDirCheck, ClutchRange, ClutchRangeText, _clutchCurveSliders);
                // A column's pedal holds that column's role.
                SeedPassiveRoleCombo(ThrottlePassiveRoleCombo, 0);
                SeedPassiveRoleCombo(BrakePassiveRoleCombo, 1);
                SeedPassiveRoleCombo(ClutchPassiveRoleCombo, 2);
                return;
            }

            ThrottleDirCheck.IsChecked = _data.PedalsThrottleDir != 0;
            SeedPedalRange("throttle", ThrottleRange, ThrottleRangeText, _data.PedalsThrottleMin, _data.PedalsThrottleMax);
            SetDataSlider(ThrottleY1Slider, _data.PedalsThrottleCurve[0], 0, 100);
            SetDataSlider(ThrottleY2Slider, _data.PedalsThrottleCurve[1], 0, 100);
            SetDataSlider(ThrottleY3Slider, _data.PedalsThrottleCurve[2], 0, 100);
            SetDataSlider(ThrottleY4Slider, _data.PedalsThrottleCurve[3], 0, 100);
            SetDataSlider(ThrottleY5Slider, _data.PedalsThrottleCurve[4], 0, 100);

            BrakeDirCheck.IsChecked = _data.PedalsBrakeDir != 0;
            SeedPedalRange("brake", BrakeRange, BrakeRangeText, _data.PedalsBrakeMin, _data.PedalsBrakeMax);
            BrakeAngleRatioSlider.Value = Clamp(_data.PedalsBrakeAngleRatio, 0, 100);
            SetValueText(BrakeAngleRatioValue, $"{_data.PedalsBrakeAngleRatio}%");
            SetDataSlider(BrakeY1Slider, _data.PedalsBrakeCurve[0], 0, 100);
            SetDataSlider(BrakeY2Slider, _data.PedalsBrakeCurve[1], 0, 100);
            SetDataSlider(BrakeY3Slider, _data.PedalsBrakeCurve[2], 0, 100);
            SetDataSlider(BrakeY4Slider, _data.PedalsBrakeCurve[3], 0, 100);
            SetDataSlider(BrakeY5Slider, _data.PedalsBrakeCurve[4], 0, 100);

            ClutchDirCheck.IsChecked = _data.PedalsClutchDir != 0;
            SeedPedalRange("clutch", ClutchRange, ClutchRangeText, _data.PedalsClutchMin, _data.PedalsClutchMax);
            SetDataSlider(ClutchY1Slider, _data.PedalsClutchCurve[0], 0, 100);
            SetDataSlider(ClutchY2Slider, _data.PedalsClutchCurve[1], 0, 100);
            SetDataSlider(ClutchY3Slider, _data.PedalsClutchCurve[2], 0, 100);
            SetDataSlider(ClutchY4Slider, _data.PedalsClutchCurve[3], 0, 100);
            SetDataSlider(ClutchY5Slider, _data.PedalsClutchCurve[4], 0, 100);
        }

        /// <summary>
        /// Passive mode shows only the columns a passive pedal holds (the active
        /// pedal stays on the mBooster tab), and drops Sensor Ratio — a
        /// brake-named singleton register that would land on the active pedal.
        /// </summary>
        private void ApplyPedalGroupAvailability(bool passive)
        {
            ThrottlePedalGroup.Visibility = !passive || _passivePedals[0] != null ? Visibility.Visible : Visibility.Collapsed;
            BrakePedalGroup.Visibility = !passive || _passivePedals[1] != null ? Visibility.Visible : Visibility.Collapsed;
            ClutchPedalGroup.Visibility = !passive || _passivePedals[2] != null ? Visibility.Visible : Visibility.Collapsed;
            BrakeAngleRatioRow.Visibility = passive ? Visibility.Collapsed : Visibility.Visible;
            // Role picker only on a column holding an mBooster passive pedal
            // (CRP/SRP pedals have fixed roles).
            ThrottlePassiveRoleRow.Visibility = passive && _passivePedals[0] != null ? Visibility.Visible : Visibility.Collapsed;
            BrakePassiveRoleRow.Visibility = passive && _passivePedals[1] != null ? Visibility.Visible : Visibility.Collapsed;
            ClutchPassiveRoleRow.Visibility = passive && _passivePedals[2] != null ? Visibility.Visible : Visibility.Collapsed;
            // A passive pedal's column edits its mBooster's settings entry —
            // read-only until that entry is final, same as the mBooster tab.
            ThrottlePedalGroup.IsEnabled = PassiveGroupEditable(0, passive);
            BrakePedalGroup.IsEnabled = PassiveGroupEditable(1, passive);
            ClutchPedalGroup.IsEnabled = PassiveGroupEditable(2, passive);
        }

        private static void SeedPassiveRoleCombo(ComboBox combo, int roleIndex)
        {
            // Not while the user has it open: the refresh tick would fight the pick.
            if (!combo.IsDropDownOpen && combo.SelectedIndex != roleIndex) combo.SelectedIndex = roleIndex;
        }

        private bool PassiveGroupEditable(int role, bool passive)
        {
            if (!passive) return true;
            var t = _passivePedals[role];
            return t != null && _plugin.IsMBoosterSettingsResolved(t.Value.Controller);
        }

        /// <summary>
        /// Seed one passive pedal's group: the profile's override where set,
        /// else what the device last reported, else the CRP defaults.
        /// </summary>
        private void SeedPassivePedal(string pedal, System.Windows.Controls.Primitives.ToggleButton dir,
            MozaControls.MozaRangeSlider range, TextBlock rangeText, Slider[] curveSliders)
        {
            var target = PassivePedalFor(pedal);
            if (target == null) return;
            var c = target.Value.Controller;
            int axis = target.Value.Axis;
            var cfg = MozaMBoosterRegistry.PeekPedalConfig(
                _plugin.GetOrCreateMBoosterSettings(c.Identity), axis, c.SoleConnectedAxis());
            bool haveDev = c.TryCalibDeviceForAxis(axis, out byte dev);
            int Device(string field) => haveDev ? c.OutputRegisterValue(dev, $"mbooster-{pedal}-{field}") : -1;
            int Pick(int stored, string field, int fallback)
            {
                if (stored >= 0) return stored;
                int reported = Device(field);
                return reported >= 0 ? reported : fallback;
            }

            dir.IsChecked = Pick(cfg?.Direction ?? -1, "dir", 0) != 0;
            MozaMBoosterRegistry.ResolveOutputMapping(cfg, Device, out int lo, out int hi, out float[] curve);
            SeedPedalRange(pedal, range, rangeText, lo, hi);
            for (int i = 0; i < 5; i++)
                SetDataSlider(curveSliders[i], (int)Math.Round(curve[i]), 0, 100);
        }

        // Last seeded/committed bounds per role, so a range change writes only
        // the end that moved.
        private readonly int[] _pedalRangeLo = { 0, 0, 0 };
        private readonly int[] _pedalRangeHi = { 100, 100, 100 };

        private static string PedalRangeText(int lo, int hi) => $"{lo} – {hi}%";

        private void SeedPedalRange(string pedal, MozaControls.MozaRangeSlider range, TextBlock text, int lo, int hi)
        {
            int role = PedalRoleIndex(pedal);
            lo = (int)Clamp(lo, 0, 100);
            hi = (int)Clamp(hi, 0, 100);
            _pedalRangeLo[role] = lo;
            _pedalRangeHi[role] = hi;
            range.LowValue = lo;
            range.HighValue = hi;
            text.Text = PedalRangeText(lo, hi);
        }

        private static int PedalRoleIndex(string pedal) =>
            pedal == "throttle" ? 0 : pedal == "brake" ? 1 : pedal == "clutch" ? 2 : -1;

        private (MBoosterDeviceController Controller, int Axis)? PassivePedalFor(string pedal)
        {
            int role = PedalRoleIndex(pedal);
            return role >= 0 ? _passivePedals[role] : null;
        }

        // ===== Slider helpers =====

        // The hidden data-store sliders behind the curve editors, which have no
        // value box: commit the rounded value, then queue a settings save.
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
