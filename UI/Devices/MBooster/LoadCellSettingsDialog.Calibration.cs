using System;
using System.Diagnostics;
using System.Windows;
using Azom.Devices.MBooster;
using Azom.Protocol;
using Azom.Resources;

namespace Azom.UI
{
    public partial class LoadCellSettingsDialog
    {
        private sealed class ForceRun
        {
            public readonly MBoosterDeviceController Controller;
            public readonly IMBoosterPedalConfig Config;
            public readonly int Axis, ThresholdRaw, Min, Max;
            public readonly byte Unit;
            public readonly string? Profile;
            public readonly float[] Curve;
            public readonly bool Linear;
            public readonly LoadCellCalibration Fit;
            public long Start = Stopwatch.GetTimestamp();
            public long LastForce, LastHid;
            public double PreviousHid;

            public ForceRun(MBoosterDeviceController controller, IMBoosterPedalConfig cfg,
                int axis, byte unit, string? profile, int raw, int min, int max, float[] curve, int factor)
            {
                Controller = controller;
                Config = cfg;
                Axis = axis;
                Unit = unit;
                Profile = profile;
                ThresholdRaw = raw;
                Min = min;
                Max = max;
                Curve = curve;
                Linear = true;
                for (int i = 0; i < curve.Length; i++)
                    if (Math.Abs(curve[i] - (i + 1) * 20) > 0.01) Linear = false;
                Fit = new LoadCellCalibration(MozaMBoosterProtocol.DecodeThresholdKg(raw),
                    min / 100.0, max / 100.0, factor / 10000.0);
                LastForce = Start;
            }

            public double Unmap(double brakePct)
            {
                if (brakePct <= 0) return Min / 100.0;
                if (brakePct >= Curve[4]) return Max / 100.0;
                if (Linear) return (Min + brakePct * (Max - Min) / 100.0) / 100.0;
                return MBoosterCurveMath.OutputMappingTravelAt(Min, Max, Curve, brakePct) / 100.0;
            }
        }

        private ForceRun? _forceRun;

        private ForceCalibrationDialog? _forceDialog;
        private Target? _temporaryTarget;
        private string? _restoreSerial;
        private long _restoreDeadline;

        private void RestoreRatio()
        {
            var p = _temporaryTarget;
            if (p == null) return;
            _temporaryTarget = null;
            _plugin.RatioRecovery.End(p.Serial);
            _restoreSerial = p.Serial;
            _restoreDeadline = Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency;
            try
            {
                // A profile switch invalidates the old config, not the physical pedal.
                _plugin.ServiceLoadCellRatio(p.Controller, p.Axis, p.Serial);
                if (!p.Controller.IsConnected || !p.Controller.IsAxisConnected(p.Axis))
                    _restoreDeadline = 0;
            }
            catch (Exception ex)
            {
                _restoreDeadline = 0;
                MozaLog.Warn($"[AZOM] Restoring Sensor Ratio failed: {ex.Message}");
            }
            CheckRestoredRatio();
        }

        private bool CheckRestoredRatio()
        {
            try { return CheckPendingRestore(); }
            catch (Exception ex)
            {
                MozaLog.DebugIfChanged("mbooster-ratio-recovery", $"[AZOM] Sensor Ratio recovery: {ex.Message}");
                RestoreWarning.Text = Strings.LoadCell_SaveFailed;
                return false;
            }
        }

        private bool CheckPendingRestore()
        {
            var p = Pedal;
            if (p != null && _plugin.RatioRecovery.Previous(p.Serial).HasValue && _temporaryTarget == null)
            {
                _restoreSerial ??= p.Serial;
                _plugin.ServiceLoadCellRatio(p.Controller, p.Axis);
            }
            if (_restoreSerial == null) return true;
            int? previous = _plugin.RatioRecovery.Previous(_restoreSerial);
            if (!previous.HasValue)
            {
                _restoreSerial = null;
                RestoreWarning.Text = "";
                return true;
            }
            float configured = p != null && p.Serial == _restoreSerial && Current(p)
                ? p.Config.SensorOutputRatioPct : -1;
            RestoreWarning.Text = Stopwatch.GetTimestamp() < _restoreDeadline ? Strings.LoadCell_Checking :
                string.Format(Strings.LoadCell_Restore, Strings.SliderLabel_SensorRatio,
                    configured >= 0 ? configured : previous.Value);
            return false;
        }

        private void ForceFixAuto_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _forceDialog != null) return;
            var dialog = new ForceCalibrationDialog { Owner = this };
            HostBackdrop.Attach(dialog, this, "load cell calibration");
            _forceDialog = dialog;
            dialog.Retry += StartForceCalibration;
            dialog.Accept += AcceptForceCalibration;
            dialog.More += ContinueForceCalibration;
            try
            {
                StartForceCalibration();
                dialog.ShowDialog();
            }
            finally
            {
                RestoreRatio();
                _forceRun = null;
                _forceDialog = null;
                if (Pedal != null && IsLoaded) RefreshInfo(Pedal);
            }
        }

        private void ContinueForceCalibration()
        {
            var run = _forceRun;
            if (run == null || run.Fit.Phase != LoadCellCalibration.Stage.More) return;
            if (!SameForceTarget(run)) { CloseForceFixCalibration(); return; }
            run.Fit.Continue();
            run.Start = run.LastForce = Stopwatch.GetTimestamp();
            run.LastHid = 0;
            _forceDialog?.UpdateReading(run.Fit, 0, run.Config.MaxThresholdKg);
        }

        private void StartForceCalibration()
        {
            RestoreRatio();
            _forceRun = null;
            _forceDialog?.Waiting();
            ForceFixEditStatus.Text = "";
            var p = Pedal;
            if (p == null || !Current(p) || p.Config.MaxThresholdKg <= 0 || Busy(p.Controller))
            {
                FailForceFixCalibration(Strings.LoadCell_Check);
                return;
            }
            var c = p.Controller;
            var cfg = p.Config;
            if (!CheckRestoredRatio())
            {
                FailForceFixCalibration(Strings.LoadCell_Checking);
                return;
            }
            int axis = p.Axis;
            byte dev = p.Unit;
            int ratio = c.OutputRegisterValue(dev, RatioRegister);
            if (ratio < 0 || ratio > 100 || !c.UnitHoldsFloat(dev, RatioRegister, ratio) ||
                (cfg.SensorOutputRatioPct >= 0 && cfg.SensorOutputRatioPct != ratio))
            {
                c.SendRead(RatioRegister, dev);
                FailForceFixCalibration(Strings.LoadCell_Checking);
                return;
            }
            foreach (string field in new[] { "threshold", "angle-ratio", "min", "max", "y1", "y2", "y3", "y4", "y5" })
                c.SendRead("mbooster-brake-" + field, dev);
            int raw = c.OutputRegisterValue(dev, "mbooster-brake-threshold");
            if (raw <= 0 || !MBoosterCurveMath.ResolveOutputMapping(cfg, c, axis,
                    out int min, out int max, out float[] curve))
            {
                FailForceFixCalibration(Strings.LoadCell_Checking);
                return;
            }
            for (int i = 0; i < curve.Length; i++)
                if (!(curve[i] > (i == 0 ? 0 : curve[i - 1]) && curve[i] <= 100))
                {
                    FailForceFixCalibration(Strings.LoadCell_Linear);
                    return;
                }
            if (raw != MozaMBoosterProtocol.EncodeThresholdKg(c.ThresholdKg(cfg, MBoosterRole.Brake, dev)))
            {
                FailForceFixCalibration(Strings.LoadCell_Checking);
                return;
            }
            _forceRun = new ForceRun(c, cfg, axis, dev, _plugin.MBoosterSettingsProfileName,
                raw, min, max, curve, _plugin.LoadCellPreference(p.Serial)?.Factor10000 ?? MBoosterLoadCell.Unity);
            // A mixed (or angle-only) HID report cannot identify the force
            // scale. Isolate that channel without editing the profile or curve.
            if (ratio != 100)
            {
                try
                {
                    if (!_plugin.RatioRecovery.TryBegin(p.Serial, ratio))
                    {
                        FailForceFixCalibration(Strings.LoadCell_Checking);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] Could not record Sensor Ratio: {ex.Message}");
                    FailForceFixCalibration(Strings.LoadCell_SaveFailed);
                    return;
                }
                _temporaryTarget = p;
                if (!Current(p))
                {
                    FailForceFixCalibration(Strings.LoadCell_Check);
                    return;
                }
                if (!c.SendFloatWrite(RatioRegister, 100, dev, force: true))
                {
                    FailForceFixCalibration(Strings.LoadCell_Signal);
                    return;
                }
                c.SendRead(RatioRegister, dev);
            }
        }

        private bool SameForceTarget(ForceRun run) =>
            Pedal is Target p && Current(p) && p.Axis == run.Axis &&
            _plugin.MBoosterSettingsProfileName == run.Profile &&
            ReferenceEquals(p.Controller, run.Controller) &&
            ReferenceEquals(p.Config, run.Config) && p.Unit == run.Unit;

        private string? ForceRunProblem(ForceRun run, bool hid)
        {
            var c = run.Controller;
            if (!hid || !c.IsConnected || !c.IsAxisConnected(run.Axis))
                return Strings.LoadCell_Signal;
            if (Busy(c))
                return Strings.LoadCell_Busy;
            int Read(string field) => c.OutputRegisterValue(run.Unit, "mbooster-brake-" + field);
            var cfg = run.Config;
            if (!c.UnitHoldsFloat(run.Unit, RatioRegister, 100) ||
                Read("threshold") != run.ThresholdRaw ||
                MozaMBoosterProtocol.EncodeThresholdKg(c.ThresholdKg(cfg, MBoosterRole.Brake, run.Unit)) != run.ThresholdRaw)
                return Strings.LoadCell_Check;
            if (Read("min") != run.Min || Read("max") != run.Max ||
                (cfg.Min >= 0 && cfg.Min != run.Min) || (cfg.Max >= 0 && cfg.Max != run.Max))
                return Strings.LoadCell_Linear;
            for (int i = 0; i < run.Curve.Length; i++)
                if (!c.UnitHoldsFloat(run.Unit, "mbooster-brake-y" + (i + 1), run.Curve[i]) ||
                    (cfg.HardwareCurveY?.Length == 5 && cfg.HardwareCurveY[i] != run.Curve[i]))
                    return Strings.LoadCell_Linear;
            return null;
        }

        private void TickForceFixCalibration(bool hid)
        {
            var run = _forceRun;
            if (run == null) return;
            if (_forceDialog == null || !SameForceTarget(run))
            {
                CloseForceFixCalibration();
                return;
            }
            long now = Stopwatch.GetTimestamp();
            double elapsed = (now - run.Start) / (double)Stopwatch.Frequency;
            if (elapsed < 0.5) return; // settle the read-back burst
            var problem = ForceRunProblem(run, hid);
            if (problem != null)
            {
                if (elapsed > 2) FailForceFixCalibration(problem);
                return;
            }
            var fit = run.Fit;
            if (fit.Finished)
            {
                if (fit.Phase == LoadCellCalibration.Stage.Failed)
                {
                    _forceDialog.UpdateReading(fit, 0, run.Config.MaxThresholdKg);
                    RestoreRatio();
                    _forceRun = null;
                }
                return;
            }
            if (fit.Phase == LoadCellCalibration.Stage.More) return;
            if (elapsed > 120)
            {
                FailForceFixCalibration(Strings.LoadCell_Timeout);
                return;
            }
            if ((now - run.LastForce) / (double)Stopwatch.Frequency > 2)
            {
                FailForceFixCalibration(Strings.LoadCell_Signal);
                return;
            }
            // Use this physical axis, not the merged output of multiple pedals.
            // A routed pedal sends its HID reports through the wheelbase.
            double brake = run.Controller.IsRouted ? _plugin.Data.BrakeHidTenths / 10.0 :
                run.Controller.AxisPedalPosition(run.Axis) * 100;
            var sample = run.Controller.LastPressureWeight(run.Unit);
            long previous = run.LastHid;
            double oldBrake = run.PreviousHid;
            run.LastHid = now;
            run.PreviousHid = brake;
            if (previous == 0 || sample.Ticks <= run.LastForce || sample.Ticks < previous ||
                sample.Ticks > now || now <= previous || now - previous > Stopwatch.Frequency / 5) return;
            run.LastForce = sample.Ticks;
            double paired = oldBrake + (brake - oldBrake) * (sample.Ticks - previous) / (now - previous);
            double kg = UiHelpers.PitHouseKg(sample.Newtons);
            fit.Add(sample.Ticks / (double)Stopwatch.Frequency, kg, run.Unmap(paired));
            _forceDialog.UpdateReading(fit, paired, run.Config.MaxThresholdKg);
            if (fit.Phase == LoadCellCalibration.Stage.Failed) { RestoreRatio(); _forceRun = null; }
        }

        private void AcceptForceCalibration()
        {
            var run = _forceRun;
            if (run == null || run.Fit.Phase != LoadCellCalibration.Stage.Result) return;
            if (!SameForceTarget(run)) { CloseForceFixCalibration(); return; }
            var problem = ForceRunProblem(run, _plugin.HidReader != null && _plugin.Data.IsHidConnected);
            if (problem != null) { FailForceFixCalibration(problem); return; }
            bool enabled = run.Fit.Factor != 10000;
            Commit(Pedal!, enabled, run.Fit.Factor, Strings.LoadCell_Saved);
            CloseForceFixCalibration();
        }

        private void FailForceFixCalibration(string message)
        {
            RestoreRatio();
            _forceRun = null;
            _forceDialog?.Stop(message);
        }

        private void CloseForceFixCalibration()
        {
            RestoreRatio();
            _forceRun = null;
            _forceDialog?.Close();
        }
    }
}
