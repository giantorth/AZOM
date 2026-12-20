using System;
using System.Windows;
using System.Windows.Controls;
using Azom.Devices.MBooster;
using Azom.Resources;
using static Azom.UI.UiHelpers;

namespace Azom.UI
{
    // User edits: CRP/SRP pedals write pedals-* through HardwareApplier; a
    // passive pedal's column writes its mBooster config and mbooster-{role}-*.
    public partial class PedalsSettingsPanel
    {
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
                CalibrationCountdown.Start($"pedals-{pedal}", button, status, Strings.Hint_CalibratePedal,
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
            CalibrationCountdown.Start($"mbooster-{c.Identity}-{axis}", button, status, Strings.Hint_CalibratePedal,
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
        private void ThrottleCurvePreset_Linear(object s, RoutedEventArgs e)      => ApplyPedalCurvePreset("throttle", PedalCurvePresets[0], _data.PedalsThrottleCurve, _throttleCurveSliders);
        private void ThrottleCurvePreset_SCurve(object s, RoutedEventArgs e)      => ApplyPedalCurvePreset("throttle", PedalCurvePresets[1], _data.PedalsThrottleCurve, _throttleCurveSliders);
        private void ThrottleCurvePreset_Exponential(object s, RoutedEventArgs e) => ApplyPedalCurvePreset("throttle", PedalCurvePresets[2], _data.PedalsThrottleCurve, _throttleCurveSliders);
        private void ThrottleCurvePreset_Parabolic(object s, RoutedEventArgs e)   => ApplyPedalCurvePreset("throttle", PedalCurvePresets[3], _data.PedalsThrottleCurve, _throttleCurveSliders);

        // Brake presets
        private void BrakeCurvePreset_Linear(object s, RoutedEventArgs e)      => ApplyPedalCurvePreset("brake", PedalCurvePresets[0], _data.PedalsBrakeCurve, _brakeCurveSliders);
        private void BrakeCurvePreset_SCurve(object s, RoutedEventArgs e)      => ApplyPedalCurvePreset("brake", PedalCurvePresets[1], _data.PedalsBrakeCurve, _brakeCurveSliders);
        private void BrakeCurvePreset_Exponential(object s, RoutedEventArgs e) => ApplyPedalCurvePreset("brake", PedalCurvePresets[2], _data.PedalsBrakeCurve, _brakeCurveSliders);
        private void BrakeCurvePreset_Parabolic(object s, RoutedEventArgs e)   => ApplyPedalCurvePreset("brake", PedalCurvePresets[3], _data.PedalsBrakeCurve, _brakeCurveSliders);

        // Clutch presets
        private void ClutchCurvePreset_Linear(object s, RoutedEventArgs e)      => ApplyPedalCurvePreset("clutch", PedalCurvePresets[0], _data.PedalsClutchCurve, _clutchCurveSliders);
        private void ClutchCurvePreset_SCurve(object s, RoutedEventArgs e)      => ApplyPedalCurvePreset("clutch", PedalCurvePresets[1], _data.PedalsClutchCurve, _clutchCurveSliders);
        private void ClutchCurvePreset_Exponential(object s, RoutedEventArgs e) => ApplyPedalCurvePreset("clutch", PedalCurvePresets[2], _data.PedalsClutchCurve, _clutchCurveSliders);
        private void ClutchCurvePreset_Parabolic(object s, RoutedEventArgs e)   => ApplyPedalCurvePreset("clutch", PedalCurvePresets[3], _data.PedalsClutchCurve, _clutchCurveSliders);

        // Throttle direction + range + curve sliders
        private void ThrottleDirCheck_Click(object sender, RoutedEventArgs e) => PedalDirClick("throttle", ThrottleDirCheck, v => { _data.PedalsThrottleDir = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-throttle-dir", v); });
        private void ThrottleRange_RangeChanged(object s, EventArgs e) => PedalRangeChanged("throttle", ThrottleRange, ThrottleRangeText,
            v => { _data.PedalsThrottleMin = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-throttle-min", v); },
            v => { _data.PedalsThrottleMax = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-throttle-max", v); });
        private void ThrottleY1Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("throttle", e.NewValue, _throttleCurveSliders, v => { _data.PedalsThrottleCurve[0] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-throttle-y1", v); });
        private void ThrottleY2Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("throttle", e.NewValue, _throttleCurveSliders, v => { _data.PedalsThrottleCurve[1] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-throttle-y2", v); });
        private void ThrottleY3Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("throttle", e.NewValue, _throttleCurveSliders, v => { _data.PedalsThrottleCurve[2] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-throttle-y3", v); });
        private void ThrottleY4Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("throttle", e.NewValue, _throttleCurveSliders, v => { _data.PedalsThrottleCurve[3] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-throttle-y4", v); });
        private void ThrottleY5Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("throttle", e.NewValue, _throttleCurveSliders, v => { _data.PedalsThrottleCurve[4] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-throttle-y5", v); });

        // Throttle calibration
        private void ThrottleCalStartButton_Click(object sender, RoutedEventArgs e) =>
            StartPedalCalibration("throttle", ThrottleCalStartButton, ThrottleCalStatus);

        // Brake direction + range + curve sliders
        private void BrakeDirCheck_Click(object sender, RoutedEventArgs e) => PedalDirClick("brake", BrakeDirCheck, v => { _data.PedalsBrakeDir = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-brake-dir", v); });
        private void BrakeAngleRatioSlider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) { if (_suppressEvents) return; int v = (int)Math.Round(e.NewValue); BrakeAngleRatioValue.Text = $"{v}%"; _data.PedalsBrakeAngleRatio = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-brake-angle-ratio", v); _plugin.SaveSettings(); }
        private void BrakeRange_RangeChanged(object s, EventArgs e) => PedalRangeChanged("brake", BrakeRange, BrakeRangeText,
            v => { _data.PedalsBrakeMin = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-brake-min", v); },
            v => { _data.PedalsBrakeMax = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-brake-max", v); });
        private void BrakeY1Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("brake", e.NewValue, _brakeCurveSliders, v => { _data.PedalsBrakeCurve[0] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-brake-y1", v); });
        private void BrakeY2Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("brake", e.NewValue, _brakeCurveSliders, v => { _data.PedalsBrakeCurve[1] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-brake-y2", v); });
        private void BrakeY3Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("brake", e.NewValue, _brakeCurveSliders, v => { _data.PedalsBrakeCurve[2] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-brake-y3", v); });
        private void BrakeY4Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("brake", e.NewValue, _brakeCurveSliders, v => { _data.PedalsBrakeCurve[3] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-brake-y4", v); });
        private void BrakeY5Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("brake", e.NewValue, _brakeCurveSliders, v => { _data.PedalsBrakeCurve[4] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-brake-y5", v); });

        // Brake calibration
        private void BrakeCalStartButton_Click(object sender, RoutedEventArgs e) =>
            StartPedalCalibration("brake", BrakeCalStartButton, BrakeCalStatus);

        // Clutch direction + range + curve sliders
        private void ClutchDirCheck_Click(object sender, RoutedEventArgs e) => PedalDirClick("clutch", ClutchDirCheck, v => { _data.PedalsClutchDir = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-clutch-dir", v); });
        private void ClutchRange_RangeChanged(object s, EventArgs e) => PedalRangeChanged("clutch", ClutchRange, ClutchRangeText,
            v => { _data.PedalsClutchMin = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-clutch-min", v); },
            v => { _data.PedalsClutchMax = v; _plugin.HardwareApplier.WriteIfPedalsDetected("pedals-clutch-max", v); });
        private void ClutchY1Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("clutch", e.NewValue, _clutchCurveSliders, v => { _data.PedalsClutchCurve[0] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-clutch-y1", v); });
        private void ClutchY2Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("clutch", e.NewValue, _clutchCurveSliders, v => { _data.PedalsClutchCurve[1] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-clutch-y2", v); });
        private void ClutchY3Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("clutch", e.NewValue, _clutchCurveSliders, v => { _data.PedalsClutchCurve[2] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-clutch-y3", v); });
        private void ClutchY4Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("clutch", e.NewValue, _clutchCurveSliders, v => { _data.PedalsClutchCurve[3] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-clutch-y4", v); });
        private void ClutchY5Slider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) => PedalCurveChanged("clutch", e.NewValue, _clutchCurveSliders, v => { _data.PedalsClutchCurve[4] = v; _plugin.HardwareApplier.WriteFloatIfPedalsDetected("pedals-clutch-y5", v); });

        // Clutch calibration
        private void ClutchCalStartButton_Click(object sender, RoutedEventArgs e) =>
            StartPedalCalibration("clutch", ClutchCalStartButton, ClutchCalStatus);
    }
}
