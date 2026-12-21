using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Azom.Devices.MBooster;
using Azom.Protocol;

namespace Azom.UI
{
    public partial class LoadCellSettingsDialog : Window
    {
        private sealed class Target
        {
            public MBoosterDeviceController Controller = null!;
            public IMBoosterPedalConfig Config = null!;
            public int Axis;
            public byte Unit;
            public string Serial = "";
            public override string ToString()
            {
                string id = Serial.Length > 10 ? Serial.Substring(0, 10) : Serial;
                return $"Brake   ·   {Controller.PortName}   ·   Pedal {Axis + 1}   ·   {id}";
            }
        }

        private readonly AzomPlugin _plugin;
        private readonly DispatcherTimer _timer = new DispatcherTimer(DispatcherPriority.Render)
            { Interval = TimeSpan.FromMilliseconds(33) };
        private Target? Pedal => Pedals.SelectedItem as Target;
        private bool _suppressEvents, _factorDirty;
        private long _refreshAt, _pollAt;
        private const string RatioRegister = "mbooster-brake-angle-ratio";
        private const string ThresholdRegister = "mbooster-brake-threshold";

        internal LoadCellSettingsDialog(AzomPlugin plugin, MBoosterDeviceController? controller = null, byte? unit = null)
        {
            _plugin = plugin;
            InitializeComponent();
            Reload(controller, unit);
            _timer.Tick += Tick;
            Loaded += (s,e) => _timer.Start();
            Closed += (s,e) => { _timer.Stop(); CloseForceFixCalibration(); };
        }

        private IEnumerable<Target> Connected()
        {
            var registry = _plugin.MBoosterRegistry;
            if (registry == null) yield break;
            foreach (var c in registry.Devices)
            {
                if (!c.IsConnected || !c.SettingsReady) continue;
                for (int axis = 0; axis < c.AxisSlotCount && axis < MBoosterDeviceController.MaxAxes; axis++)
                {
                    if (!c.IsAxisConnected(axis) || !c.OwnsSingletonRegisters(axis) ||
                        c.AxisRole(axis) != MBoosterRole.Brake || !c.TryCalibDeviceForAxis(axis, out byte dev)) continue;
                    string? serial = c.LoadCellSerial(dev);
                    var cfg = MozaMBoosterRegistry.PeekPedalConfig(c.CurrentSettings, axis, c.SoleConnectedAxis());
                    if (cfg != null && !string.IsNullOrEmpty(serial))
                        yield return new Target { Controller = c, Config = cfg, Axis = axis, Unit = dev, Serial = serial! };
                }
            }
        }

        private static bool Current(Target p)
        {
            var c = p.Controller;
            return c.IsConnected && c.IsAxisConnected(p.Axis) && c.OwnsSingletonRegisters(p.Axis) &&
                c.AxisRole(p.Axis) == MBoosterRole.Brake && c.TryCalibDeviceForAxis(p.Axis, out byte dev) &&
                dev == p.Unit && c.LoadCellSerial(dev) == p.Serial &&
                ReferenceEquals(p.Config, MozaMBoosterRegistry.PeekPedalConfig(c.CurrentSettings, p.Axis, c.SoleConnectedAxis()));
        }

        private void Reload(MBoosterDeviceController? selected, byte? unit)
        {
            var choices = Connected().ToArray();
            _suppressEvents = true;
            Pedals.ItemsSource = choices;
            Pedals.SelectedItem = selected == null ? choices.FirstOrDefault() :
                choices.FirstOrDefault(p => p.Controller == selected && p.Unit == unit);
            _suppressEvents = false;
            ShowTarget();
        }

        private void PedalChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_suppressEvents) ShowTarget();
        }

        private void ShowTarget()
        {
            var p = Pedal;
            ConnectionHint.Text = Pedals.Items.Count == 0 ? "Waiting for a connected mBooster brake and its serial number."
                : "Select a connected brake pedal.";
            ConnectionHint.Visibility = p == null ? Visibility.Visible : Visibility.Collapsed;
            Editor.Visibility = p == null ? Visibility.Collapsed : Visibility.Visible;
            if (p == null) return;
            p.Controller.SendRead(ThresholdRegister, p.Unit);
            p.Controller.SendRead(RatioRegister, p.Unit);
            Seed(p);
            RefreshInfo(p);
        }

        private void Tick(object? sender, EventArgs e)
        {
            try
            {
                long now = Stopwatch.GetTimestamp();
                if (_forceRun != null)
                {
                    if (now - _pollAt >= Stopwatch.Frequency * 80 / 1000)
                    {
                        _pollAt = now;
                        _forceRun.Controller.RequestPressureWeight(_forceRun.Unit);
                    }
                    TickForceFixCalibration(_plugin.HidReader != null && _plugin.Data.IsHidConnected);
                    return;
                }
                if (_forceDialog != null || now < _refreshAt) return;
                _refreshAt = now + Stopwatch.Frequency / 2;
                var p = Pedal;
                if (p == null && Pedals.Items.Count == 0) Reload(null, null);
                else if (p != null && !Current(p)) Reload(p.Controller, p.Unit);
                else if (p != null) RefreshInfo(p);
            }
            catch (Exception ex)
            {
                if (_forceDialog != null)
                    FailForceFixCalibration("Проверь подключение педали.", "Data interrupted. Check the pedal and retry.");
                else ForceFixEditStatus.Text = ex.Message;
            }
        }

        private void Seed(Target p, string status = "")
        {
            var pref = _plugin.LoadCellPreference(p.Serial, p.Config);
            _suppressEvents = true;
            ForceFixFactor.Text = (pref.Factor10000 / 10000m).ToString("F4", CultureInfo.InvariantCulture);
            ForceFixToggle.IsChecked = pref.Enabled;
            _suppressEvents = _factorDirty = false;
            ForceFixEditStatus.Text = status;
        }

        private void RefreshInfo(Target p)
        {
            CheckRestoredRatio(p);
            var c = p.Controller;
            float kg = c.ThresholdKg(p.Config, MBoosterRole.Brake, p.Unit);
            int raw = c.OutputRegisterValue(p.Unit, ThresholdRegister);
            int ratio = c.OutputRegisterValue(p.Unit, RatioRegister);
            string device = raw < 0 ? "—" : $"{MozaMBoosterProtocol.DecodeThresholdKg(raw):F2} kg";
            string requested = kg <= 0 ? "—" : $"{kg:F4} kg";
            string nominal = kg <= 0 ? "—" : $"{p.Config.MaxThresholdKg:0.##} kg";
            string weight = ratio < 0 ? "—" : $"{ratio}%";
            ProfileInfo.Text = "Active profile   ·   " + _plugin.MBoosterSettingsProfileName;
            Nominal.Text = $"Max Threshold   {nominal}      ·      Sensor Ratio   {weight}";
            ThresholdInfo.Text = $"Effective   {requested}      Device   {device}";
            bool busy = Busy(c);
            ForceFixAuto.IsEnabled = _restoreTarget == null && kg > 0 && raw > 0 && ratio >= 0 && ratio <= 100 && !busy;
            ForceFixToggle.IsEnabled = ForceFixFactor.IsEnabled = !busy && kg > 0;
            ForceFixHint.Text = busy ? "Stop Brake Fade and motor or travel calibration before editing."
                : _restoreTarget != null ? $"Restoring Sensor Ratio to {_originalRatio}%…"
                : kg <= 0 ? "Set a positive Max Threshold in the active profile first."
                : ratio < 0 || raw < 0 ? "Waiting for Sensor Ratio and Max Threshold from the pedal."
                : raw != MozaMBoosterProtocol.EncodeThresholdKg(kg) ? "Waiting for the pedal to confirm the effective threshold."
                : ratio == 100 ? "Press Calibrate and follow the guide. The factor is saved when you accept the result."
                : (ratio == 0 ? "Angle only. Compensation has no weight in this profile. " : "") +
                  $"Calibration temporarily uses 100% Load Cell, then restores {ratio}%.";
        }

        private bool Busy(MBoosterDeviceController c) =>
            _plugin.MBoosterRegistry?.CalibrationRunnerOrNull?.Snapshot().IsRunning == true ||
            c.BrakeFadeStatus.Fade01 > 0;

        private void Commit(Target p, bool enabled, int factor, string status)
        {
            if (!Current(p) || Busy(p.Controller) || p.Config.MaxThresholdKg <= 0)
            {
                Seed(p, "Settings changed. Check the active brake and try again.");
                return;
            }
            var preference = new MBoosterLoadCellPreference { Enabled = enabled, Factor10000 = factor };
            _plugin.SaveLoadCellPreference(p.Serial, preference);
            float deviceKg = MBoosterLoadCell.DeviceKg(p.Config, MBoosterRole.Brake, preference);
            int raw = MozaMBoosterProtocol.EncodeThresholdKg(deviceKg);
            if (!p.Controller.SendIntWrite(ThresholdRegister, raw, p.Unit, force: !enabled))
                status = "Saved. The pedal did not accept the update. Reconnect and verify Device.";
            p.Controller.SendRead(ThresholdRegister, p.Unit);
            Seed(p, status);
            RefreshInfo(p);
        }

        private void ForceFixToggle_Changed(object sender, RoutedEventArgs e)
        {
            var p = Pedal;
            if (_suppressEvents || p == null) return;
            var pref = _plugin.LoadCellPreference(p.Serial, p.Config);
            Commit(p, ForceFixToggle.IsChecked == true, pref.Factor10000, "Saved for all profiles on this pedal.");
        }

        private void ForceFixFactor_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressEvents || ForceFixEditStatus == null) return;
            _factorDirty = true;
            ForceFixEditStatus.Text = "Enter or click away to save. Esc cancels.";
        }

        private void SaveManualFactor()
        {
            var p = Pedal;
            if (!_factorDirty || p == null) return;
            if (!TryParseFactor(ForceFixFactor.Text, out int value))
            {
                Seed(p, "Not saved. Enter 0.5000–1.0000 with up to 4 decimal places.");
                return;
            }
            var pref = _plugin.LoadCellPreference(p.Serial, p.Config);
            if (value == pref.Factor10000) { Seed(p); return; }
            Commit(p, pref.Enabled, value, "Factor saved for all profiles on this pedal.");
        }

        internal static bool TryParseFactor(string input, out int result)
        {
            string text = input.Trim().Replace(',', '.');
            if (decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal factor)
                && factor >= 0.5m && factor <= 1m && decimal.Round(factor, 4) == factor)
            {
                result = (int)(factor * 10000m);
                return true;
            }
            result = 0;
            return false;
        }

        private void ForceFixFactor_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter && e.Key != Key.Escape) return;
            e.Handled = true;
            if (e.Key == Key.Escape && Pedal != null) Seed(Pedal);
            else SaveManualFactor();
        }

        private void ForceFixFactor_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => SaveManualFactor();
        private void CloseClick(object sender, RoutedEventArgs e) => Close();
    }
}
