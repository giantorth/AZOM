using System;
using System.Diagnostics;
using System.Windows;
using Azom.Devices.MBooster;
using Azom.Protocol;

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
                return MozaMBoosterRegistry.OutputMappingTravelAt(Min, Max, Curve, brakePct) / 100.0;
            }
        }

        private ForceRun? _forceRun;

        private ForceCalibrationDialog? _forceDialog;
        private Target? _temporaryTarget;
        private Target? _restoreTarget;
        private long _restoreDeadline;
        private int _originalRatio;

        private void RestoreRatio()
        {
            var p = _temporaryTarget;
            if (p == null) return;
            _temporaryTarget = null;
            var c = p.Controller;
            try
            {
                // Never undo a new profile's setting or address another pedal.
                if (Current(p) && c.SendFloatWrite(RatioRegister, _originalRatio, p.Unit, force: true))
                {
                    c.SendRead(RatioRegister, p.Unit);
                    _restoreTarget = p;
                    _restoreDeadline = Stopwatch.GetTimestamp() + 2 * Stopwatch.Frequency;
                    return;
                }
            }
            catch (Exception ex) { MozaLog.Warn($"[AZOM] Restoring Sensor Ratio failed: {ex.Message}"); }
            ForceFixEditStatus.Text = $"Reconnect the brake and verify Sensor Ratio ({_originalRatio}%).";
        }

        private void CheckRestoredRatio(Target p)
        {
            if (_restoreTarget == null) return;
            if (p != _restoreTarget || p.Controller.UnitHoldsFloat(p.Unit, RatioRegister, _originalRatio))
                _restoreTarget = null;
            else if (Stopwatch.GetTimestamp() >= _restoreDeadline)
            {
                _restoreTarget = null;
                ForceFixEditStatus.Text = $"The pedal did not confirm Sensor Ratio. Check that it is set to {_originalRatio}%.";
            }
        }

        private void ForceFixAuto_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || _forceDialog != null) return;
            var dialog = new ForceCalibrationDialog { Owner = this };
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
                FailForceFixCalibration("Проверь подключение тормоза, Max Threshold и отключи Brake Fade.", "Check the brake connection and Max Threshold. Stop Brake Fade before calibration.");
                return;
            }
            var c = p.Controller;
            var cfg = p.Config;
            CheckRestoredRatio(p);
            if (_restoreTarget != null)
            {
                FailForceFixCalibration("Подожди возврата Sensor Ratio и повтори.", "Wait for Sensor Ratio to be restored, then retry.");
                return;
            }
            int axis = p.Axis;
            byte dev = p.Unit;
            int ratio = c.OutputRegisterValue(dev, RatioRegister);
            if (ratio < 0 || ratio > 100 || !c.UnitHoldsFloat(dev, RatioRegister, ratio) ||
                (cfg.SensorOutputRatioPct >= 0 && cfg.SensorOutputRatioPct != ratio))
            {
                c.SendRead(RatioRegister, dev);
                FailForceFixCalibration("Дождись подтверждения Sensor Ratio педалью и повтори.", "Wait for the pedal to confirm Sensor Ratio, then retry.");
                return;
            }
            foreach (string field in new[] { "threshold", "angle-ratio", "min", "max", "y1", "y2", "y3", "y4", "y5" })
                c.SendRead("mbooster-brake-" + field, dev);
            int raw = c.OutputRegisterValue(dev, "mbooster-brake-threshold");
            if (raw <= 0 || !MozaMBoosterRegistry.ResolveOutputMapping(cfg, c, axis,
                    out int min, out int max, out float[] curve))
            {
                FailForceFixCalibration("Дождись появления значения Device в Sim Input Mapping и повтори.", "Waiting for the pedal settings. Check Device and retry.");
                return;
            }
            for (int i = 0; i < curve.Length; i++)
                if (!(curve[i] > (i == 0 ? 0 : curve[i - 1]) && curve[i] <= 100))
                {
                    FailForceFixCalibration("Кривая не должна идти вниз или оставаться на одном уровне. Выбери Linear в Sim Input Mapping.", "The mapping must rise at every point. Choose Linear in Sim Input Mapping.");
                    return;
                }
            if (raw != MozaMBoosterProtocol.EncodeThresholdKg(c.ThresholdKg(cfg, MBoosterRole.Brake, dev)))
            {
                FailForceFixCalibration("Проверь порог на устройстве.", "Wait for Device to match Effective, then retry.");
                return;
            }
            _forceRun = new ForceRun(c, cfg, axis, dev, _plugin.MBoosterSettingsProfileName,
                raw, min, max, curve, _plugin.LoadCellPreference(p.Serial, cfg).Factor10000);
            // A mixed (or angle-only) HID report cannot identify the force
            // scale. Isolate that channel without editing the profile or curve.
            if (ratio != 100)
            {
                _temporaryTarget = p;
                _originalRatio = ratio;
                if (!c.SendFloatWrite(RatioRegister, 100, dev, force: true))
                {
                    FailForceFixCalibration("Педаль не ответила.", "Could not isolate the load cell. Reconnect and retry.");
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

        private (string Ru, string En)? ForceRunProblem(ForceRun run, bool hid)
        {
            var c = run.Controller;
            if (!hid || !c.IsConnected || !c.IsAxisConnected(run.Axis))
                return ("Нет сигнала BRAKE. Проверь подключение педали и повтори.", "Brake disconnected. Reconnect and retry.");
            if (Busy(c))
                return ("Останови Motor Cal., Travel Cal. и Brake Fade перед замером.", "Stop motor or travel calibration and Brake Fade before measuring.");
            int Read(string field) => c.OutputRegisterValue(run.Unit, "mbooster-brake-" + field);
            var cfg = run.Config;
            if (!c.UnitHoldsFloat(run.Unit, RatioRegister, 100) ||
                Read("threshold") != run.ThresholdRaw ||
                MozaMBoosterProtocol.EncodeThresholdKg(c.ThresholdKg(cfg, MBoosterRole.Brake, run.Unit)) != run.ThresholdRaw)
                return ("Педаль не подтвердила параметры замера. Повтори попытку.", "The pedal did not confirm the calibration settings. Retry.");
            if (Read("min") != run.Min || Read("max") != run.Max ||
                (cfg.Min >= 0 && cfg.Min != run.Min) || (cfg.Max >= 0 && cfg.Max != run.Max))
                return ("Диапазон педали отличается от Sim Input Mapping. Дождись обновления и повтори.", "The pedal range differs from Sim Input Mapping. Wait for the update and retry.");
            for (int i = 0; i < run.Curve.Length; i++)
                if (!c.UnitHoldsFloat(run.Unit, "mbooster-brake-y" + (i + 1), run.Curve[i]) ||
                    (cfg.HardwareCurveY?.Length == 5 && cfg.HardwareCurveY[i] != run.Curve[i]))
                    return ("Педаль не подтвердила кривую Sim Input Mapping. Проверь её и повтори.", "The pedal curve differs from Sim Input Mapping. Wait for the update and retry.");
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
                if (elapsed > 2) FailForceFixCalibration(problem.Value.Ru, problem.Value.En);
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
                FailForceFixCalibration("За две минуты движение не завершилось. Убери ногу с тормоза и повтори.",
                    "No complete sweep in two minutes. Take your foot off the pedal and restart.");
                return;
            }
            if ((now - run.LastForce) / (double)Stopwatch.Frequency > 2)
            {
                FailForceFixCalibration("Датчик перестал отвечать. Проверь подключение педали и повтори.", "No fresh load-cell data. Check the connection and retry.");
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
            if (problem != null) { FailForceFixCalibration(problem.Value.Ru, problem.Value.En); return; }
            bool enabled = run.Fit.Factor != 10000;
            Commit(Pedal!, enabled, run.Fit.Factor, enabled
                ? "Calibration saved for this pedal. Compensation is ON."
                : "Calibration saved for this pedal. Compensation is OFF.");
            CloseForceFixCalibration();
        }

        private void FailForceFixCalibration(string ru, string en)
        {
            RestoreRatio();
            _forceRun = null;
            _forceDialog?.Stop(ru, en);
        }

        private void CloseForceFixCalibration()
        {
            RestoreRatio();
            _forceRun = null;
            _forceDialog?.Close();
        }
    }
}
