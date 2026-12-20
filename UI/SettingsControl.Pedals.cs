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
using Azom.Devices.MBooster;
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

        // ===== Pedals Tab =====

        // Passive pedals an mBooster hosts (a CRP2 throttle/clutch behind an
        // active brake), indexed by role — see
        // MozaMBoosterRegistry.IsPedalsTabPassive. A group with an entry here
        // edits that pedal's mBooster config and writes mbooster-{role}-*
        // through its controller; a group without one drives CRP/SRP pedals.
        private (MBoosterDeviceController Controller, int Axis)?[] _passivePedals =
            new (MBoosterDeviceController, int)?[3];

        // The brake card is a CRP/SRP set's (not an mBooster's passive pedal),
        // so its live load cell may show. Set by RefreshPedalsTab.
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

        private static int PedalRoleIndex(string pedal) =>
            pedal == "throttle" ? 0 : pedal == "brake" ? 1 : pedal == "clutch" ? 2 : -1;

        private (MBoosterDeviceController Controller, int Axis)? PassivePedalFor(string pedal)
        {
            int role = PedalRoleIndex(pedal);
            return role >= 0 ? _passivePedals[role] : null;
        }

        private void RefreshPedalsTab()
        {
            // An mBooster on a base/hub pedal port answers as device 0x19 and so
            // latches PedalsDetected, but every pedals-* write lands on the
            // mBooster's own registers (same group/cmd bytes as mbooster-*) —
            // including the calibration routine, which would run against a
            // motorized pedal. So CRP/SRP mode only without a routed lane; the
            // passive pedals an mBooster hosts are shown instead.
            bool plainPedals = _plugin.IsPedalsDetected
                               && !(_plugin.MBoosterRegistry?.AnyRoutedPedalLane ?? false);
            _passivePedals = _plugin.MBoosterRegistry?.PedalsTabPassivePedals()
                             ?? new (MBoosterDeviceController, int)?[3];
            bool passive = _passivePedals[0] != null || _passivePedals[1] != null || _passivePedals[2] != null;
            bool detected = plainPedals || passive;
            _pedalsForceShown = plainPedals && !passive;
            PedalsTab.Visibility = detected ? Visibility.Visible : Visibility.Collapsed;
            if (!detected || !PedalsTab.IsSelected) return;

            ApplyPedalGroupAvailability(passive);
            if (passive)
            {
                SeedPassivePedal("throttle", ThrottleDirCheck, ThrottleRange, ThrottleRangeText, _throttleCurveSliders!);
                SeedPassivePedal("brake", BrakeDirCheck, BrakeRange, BrakeRangeText, _brakeCurveSliders!);
                SeedPassivePedal("clutch", ClutchDirCheck, ClutchRange, ClutchRangeText, _clutchCurveSliders!);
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

        /// <summary>
        /// Role picker on a passive pedal's column — the only place its role can
        /// be changed, since the mBooster tab lists just the pedals it configures
        /// (MBoosterSettingsPanel.MBoosterTabAxes); Pit House puts it on the mechanical
        /// pedal's page too. Same path as the mBooster tab's row combo
        /// (<see cref="MBoosterRoleChanges"/>): on a USB lane a
        /// hardware swap with the pedal holding the new role, the passive one
        /// written to its host channel register (Pit House: `24 12 23 00
        /// &lt;role&gt;`); on a routed lane the profile's role. The pedal moves
        /// to the new role's column once the host's role map reads back.
        /// </summary>
        private void PassivePedalRole_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            if (!(sender is ComboBox combo) || !(combo.Tag is string pedal)) return;
            var target = PassivePedalFor(pedal);
            int picked = combo.SelectedIndex;
            if (target == null || picked < 0 || picked > 2 || picked == PedalRoleIndex(pedal)) return;
            MBoosterRoleChanges.Apply(_plugin, target.Value.Controller.Identity, target.Value.Axis,
                (MBoosterRole)(picked + 1));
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

        /// <summary>
        /// Persist one passive-pedal edit to its mBooster config and park the
        /// write on its unit — flash-backed, so a drag coalesces to one write
        /// (MBoosterDeviceController.QueueCalibWrite). The config is also what
        /// the connect-time apply replays.
        /// </summary>
        private void WritePassivePedal(string pedal, (MBoosterDeviceController Controller, int Axis) target,
            Action<IMBoosterPedalConfig> store, string field, Action<MBoosterDeviceController, byte> push)
        {
            var c = target.Controller;
            var cfg = MozaMBoosterRegistry.GetOrCreatePedalConfig(
                _plugin.GetOrCreateMBoosterSettings(c.Identity), target.Axis, c.SoleConnectedAxis());
            if (cfg == null) return;
            bool haveDev = c.TryCalibDeviceForAxis(target.Axis, out byte dev);
            // Curve and range are one setting; pin the rest as shown.
            if (field != "dir")
                MozaMBoosterRegistry.PinOutputMapping(cfg,
                    f => haveDev ? c.OutputRegisterValue(dev, $"mbooster-{pedal}-{f}") : -1);
            store(cfg);
            if (!haveDev) return;
            c.QueueCalibWrite($"{dev:x2}:mbooster-{pedal}-{field}", () => push(c, dev));
        }

        private void PedalDirClick(string pedal, System.Windows.Controls.Primitives.ToggleButton check, Action<int> plain)
        {
            if (_suppressEvents) return;
            int v = check.IsChecked == true ? 1 : 0;
            var target = PassivePedalFor(pedal);
            if (target == null) plain(v);
            else WritePassivePedal(pedal, target.Value, cfg => cfg.Direction = v, "dir",
                (c, dev) => c.SendIntWrite($"mbooster-{pedal}-dir", v, dev));
            _plugin.SaveSettings();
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

        private void PedalRangeChanged(string pedal, MozaControls.MozaRangeSlider range, TextBlock text,
            Action<int> plainMin, Action<int> plainMax)
        {
            if (_suppressEvents) return;
            int role = PedalRoleIndex(pedal);
            int lo = (int)Math.Round(range.LowValue), hi = (int)Math.Round(range.HighValue);
            text.Text = PedalRangeText(lo, hi);
            bool minMoved = lo != _pedalRangeLo[role], maxMoved = hi != _pedalRangeHi[role];
            if (!minMoved && !maxMoved) return;
            _pedalRangeLo[role] = lo;
            _pedalRangeHi[role] = hi;

            var target = PassivePedalFor(pedal);
            if (minMoved) Commit("min", lo, plainMin);
            if (maxMoved) Commit("max", hi, plainMax);
            _plugin.SaveSettings();

            void Commit(string field, int v, Action<int> plain)
            {
                if (target == null) { plain(v); return; }
                bool isMin = field == "min";
                WritePassivePedal(pedal, target.Value, cfg => { if (isMin) cfg.Min = v; else cfg.Max = v; }, field,
                    (c, dev) => c.SendIntWrite($"mbooster-{pedal}-{field}", v, dev));
            }
        }

        private void PedalCurveChanged(string pedal, double newValue, Slider[] sliders, Action<int> plain)
        {
            var target = PassivePedalFor(pedal);
            OnIntSliderChanged(newValue, v =>
            {
                if (target == null) plain(v);
                else WritePassiveCurve(pedal, target.Value, sliders);
            });
        }

        /// <summary>All five nodes as one write set — the curve has no
        /// partial form worth keeping apart, and one key keeps a drag
        /// across nodes latest-wins.</summary>
        private void WritePassiveCurve(string pedal, (MBoosterDeviceController Controller, int Axis) target, Slider[] sliders)
        {
            var curve = new float[5];
            for (int i = 0; i < 5; i++) curve[i] = (float)Math.Round(sliders[i].Value);
            WritePassivePedal(pedal, target, cfg => cfg.HardwareCurveY = curve, "curve", (c, dev) =>
            {
                for (int i = 0; i < 5; i++)
                    c.SendFloatWrite($"mbooster-{pedal}-y{i + 1}", curve[i], dev);
            });
        }

        /// <summary>
        /// The pot calibration: CRP/SRP pedals over pedals-*, a passive pedal
        /// over its mBooster's mbooster-{role}-cal-start/-stop, both with the
        /// CRP pedals-bus param 1.
        /// </summary>
        private void StartPedalCalibration(string pedal, Button button, TextBlock status)
        {
            var target = PassivePedalFor(pedal);
            if (target == null)
            {
                RunCalibrationCountdown(button, status, Strings.Hint_CalibratePedal,
                    () => _plugin.HardwareApplier.WriteIfPedalsDetected($"pedals-{pedal}-cal-start", 1),
                    () => _plugin.HardwareApplier.WriteIfPedalsDetected($"pedals-{pedal}-cal-stop", 1));
                return;
            }

            var c = target.Value.Controller;
            int axis = target.Value.Axis;
            string? error = !c.IsConnected ? "device not connected"
                : !c.TryCalibDeviceForAxis(axis, out _) ? "pedal unit not resolved yet"
                // A motor routine reboots the whole unit mid-countdown.
                : (_plugin.MBoosterRegistry?.CalibrationRunnerOrNull?.Snapshot().IsRunning ?? false) ? "a calibration is already running"
                : null;
            if (error != null)
            {
                status.Text = string.Format(Strings.Status_CalibrationFailed, error);
                status.Visibility = Visibility.Visible;
                return;
            }
            RunCalibrationCountdown(button, status, Strings.Hint_CalibratePedal,
                () => { if (c.TryCalibDeviceForAxis(axis, out byte dev)) c.SendIntWrite($"mbooster-{pedal}-cal-start", 1, dev); },
                () => { if (c.TryCalibDeviceForAxis(axis, out byte dev)) c.SendIntWrite($"mbooster-{pedal}-cal-stop", 1, dev); });
        }

        private void ApplyPedalCurvePreset(string pedal, int[] curve, int[] dataArray, Slider[] sliders)
        {
            var passive = PassivePedalFor(pedal);
            using (_suppressor.Begin())
            {
                for (int i = 0; i < 5; i++)
                {
                    sliders[i].Value = curve[i];
                    if (passive == null) dataArray[i] = curve[i];
                }
            }
            if (passive != null)
                WritePassiveCurve(pedal, passive.Value, sliders);
            else
                for (int i = 0; i < 5; i++)
                    _plugin.HardwareApplier.WriteFloatIfPedalsDetected($"pedals-{pedal}-y{i + 1}", curve[i]);
            _plugin.SaveSettings();
        }

        // Throttle presets
        private void ThrottleCurvePreset_Linear(object s, RoutedEventArgs e)      => ApplyPedalCurvePreset("throttle", PedalCurvePresets[0], _data.PedalsThrottleCurve, _throttleCurveSliders!);
        private void ThrottleCurvePreset_SCurve(object s, RoutedEventArgs e)      => ApplyPedalCurvePreset("throttle", PedalCurvePresets[1], _data.PedalsThrottleCurve, _throttleCurveSliders!);
        private void ThrottleCurvePreset_Exponential(object s, RoutedEventArgs e) => ApplyPedalCurvePreset("throttle", PedalCurvePresets[2], _data.PedalsThrottleCurve, _throttleCurveSliders!);
        private void ThrottleCurvePreset_Parabolic(object s, RoutedEventArgs e)   => ApplyPedalCurvePreset("throttle", PedalCurvePresets[3], _data.PedalsThrottleCurve, _throttleCurveSliders!);

        // Brake presets
        private void BrakeCurvePreset_Linear(object s, RoutedEventArgs e)      => ApplyPedalCurvePreset("brake", PedalCurvePresets[0], _data.PedalsBrakeCurve, _brakeCurveSliders!);
        private void BrakeCurvePreset_SCurve(object s, RoutedEventArgs e)      => ApplyPedalCurvePreset("brake", PedalCurvePresets[1], _data.PedalsBrakeCurve, _brakeCurveSliders!);
        private void BrakeCurvePreset_Exponential(object s, RoutedEventArgs e) => ApplyPedalCurvePreset("brake", PedalCurvePresets[2], _data.PedalsBrakeCurve, _brakeCurveSliders!);
        private void BrakeCurvePreset_Parabolic(object s, RoutedEventArgs e)   => ApplyPedalCurvePreset("brake", PedalCurvePresets[3], _data.PedalsBrakeCurve, _brakeCurveSliders!);

        // Clutch presets
        private void ClutchCurvePreset_Linear(object s, RoutedEventArgs e)      => ApplyPedalCurvePreset("clutch", PedalCurvePresets[0], _data.PedalsClutchCurve, _clutchCurveSliders!);
        private void ClutchCurvePreset_SCurve(object s, RoutedEventArgs e)      => ApplyPedalCurvePreset("clutch", PedalCurvePresets[1], _data.PedalsClutchCurve, _clutchCurveSliders!);
        private void ClutchCurvePreset_Exponential(object s, RoutedEventArgs e) => ApplyPedalCurvePreset("clutch", PedalCurvePresets[2], _data.PedalsClutchCurve, _clutchCurveSliders!);
        private void ClutchCurvePreset_Parabolic(object s, RoutedEventArgs e)   => ApplyPedalCurvePreset("clutch", PedalCurvePresets[3], _data.PedalsClutchCurve, _clutchCurveSliders!);

        // Throttle direction + range + curve sliders
        private void ThrottleDirCheck_Click(object sender, RoutedEventArgs e) => PedalDirClick("throttle", ThrottleDirCheck, v => { _data.PedalsThrottleDir = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-throttle-dir", v); });
        private void ThrottleRange_RangeChanged(object s, EventArgs e) => PedalRangeChanged("throttle", ThrottleRange, ThrottleRangeText,
            v => { _data.PedalsThrottleMin = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-throttle-min", v); },
            v => { _data.PedalsThrottleMax = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-throttle-max", v); });
        private void ThrottleY1Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("throttle", e.NewValue, _throttleCurveSliders!, v => { _data.PedalsThrottleCurve[0] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-throttle-y1", v); });
        private void ThrottleY2Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("throttle", e.NewValue, _throttleCurveSliders!, v => { _data.PedalsThrottleCurve[1] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-throttle-y2", v); });
        private void ThrottleY3Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("throttle", e.NewValue, _throttleCurveSliders!, v => { _data.PedalsThrottleCurve[2] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-throttle-y3", v); });
        private void ThrottleY4Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("throttle", e.NewValue, _throttleCurveSliders!, v => { _data.PedalsThrottleCurve[3] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-throttle-y4", v); });
        private void ThrottleY5Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("throttle", e.NewValue, _throttleCurveSliders!, v => { _data.PedalsThrottleCurve[4] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-throttle-y5", v); });

        // Throttle calibration
        private void ThrottleCalStartButton_Click(object sender, RoutedEventArgs e) =>
            StartPedalCalibration("throttle", ThrottleCalStartButton, ThrottleCalStatus);

        // Brake direction + range + curve sliders
        private void BrakeDirCheck_Click(object sender, RoutedEventArgs e) => PedalDirClick("brake", BrakeDirCheck, v => { _data.PedalsBrakeDir = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-brake-dir", v); });
        private void BrakeAngleRatioSlider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) { if (_suppressEvents) return; int v = (int)Math.Round(e.NewValue); BrakeAngleRatioValue.Text = $"{v}%"; _data.PedalsBrakeAngleRatio = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-brake-angle-ratio", v); _plugin.SaveSettings(); }
        private void BrakeRange_RangeChanged(object s, EventArgs e) => PedalRangeChanged("brake", BrakeRange, BrakeRangeText,
            v => { _data.PedalsBrakeMin = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-brake-min", v); },
            v => { _data.PedalsBrakeMax = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-brake-max", v); });
        private void BrakeY1Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("brake", e.NewValue, _brakeCurveSliders!, v => { _data.PedalsBrakeCurve[0] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-brake-y1", v); });
        private void BrakeY2Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("brake", e.NewValue, _brakeCurveSliders!, v => { _data.PedalsBrakeCurve[1] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-brake-y2", v); });
        private void BrakeY3Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("brake", e.NewValue, _brakeCurveSliders!, v => { _data.PedalsBrakeCurve[2] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-brake-y3", v); });
        private void BrakeY4Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("brake", e.NewValue, _brakeCurveSliders!, v => { _data.PedalsBrakeCurve[3] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-brake-y4", v); });
        private void BrakeY5Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("brake", e.NewValue, _brakeCurveSliders!, v => { _data.PedalsBrakeCurve[4] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-brake-y5", v); });

        // Brake calibration
        private void BrakeCalStartButton_Click(object sender, RoutedEventArgs e) =>
            StartPedalCalibration("brake", BrakeCalStartButton, BrakeCalStatus);

        // Clutch direction + range + curve sliders
        private void ClutchDirCheck_Click(object sender, RoutedEventArgs e) => PedalDirClick("clutch", ClutchDirCheck, v => { _data.PedalsClutchDir = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-clutch-dir", v); });
        private void ClutchRange_RangeChanged(object s, EventArgs e) => PedalRangeChanged("clutch", ClutchRange, ClutchRangeText,
            v => { _data.PedalsClutchMin = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-clutch-min", v); },
            v => { _data.PedalsClutchMax = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-clutch-max", v); });
        private void ClutchY1Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("clutch", e.NewValue, _clutchCurveSliders!, v => { _data.PedalsClutchCurve[0] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-clutch-y1", v); });
        private void ClutchY2Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("clutch", e.NewValue, _clutchCurveSliders!, v => { _data.PedalsClutchCurve[1] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-clutch-y2", v); });
        private void ClutchY3Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("clutch", e.NewValue, _clutchCurveSliders!, v => { _data.PedalsClutchCurve[2] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-clutch-y3", v); });
        private void ClutchY4Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("clutch", e.NewValue, _clutchCurveSliders!, v => { _data.PedalsClutchCurve[3] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-clutch-y4", v); });
        private void ClutchY5Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("clutch", e.NewValue, _clutchCurveSliders!, v => { _data.PedalsClutchCurve[4] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-clutch-y5", v); });

        // Clutch calibration
        private void ClutchCalStartButton_Click(object sender, RoutedEventArgs e) =>
            StartPedalCalibration("clutch", ClutchCalStartButton, ClutchCalStatus);

    }
}
