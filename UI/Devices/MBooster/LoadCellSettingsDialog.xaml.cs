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
using Azom.Resources;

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
                return $"{Strings.Option_Brake}   ·   {Controller.PortName}   ·   #{Axis + 1}   ·   {id}";
            }
        }

        private readonly AzomPlugin _plugin;
        private readonly DispatcherTimer _timer = new DispatcherTimer(DispatcherPriority.Render)
            { Interval = TimeSpan.FromMilliseconds(33) };
        private Target? Pedal => Pedals.SelectedItem as Target;
        private bool _suppressEvents, _factorDirty;
        private long _refreshAt, _pollAt;
        private const string RatioRegister = LoadCellRatioRecovery.Register;
        private const string ThresholdRegister = "mbooster-brake-threshold";

        internal LoadCellSettingsDialog(AzomPlugin plugin, MBoosterDeviceController controller, byte unit)
        {
            _plugin = plugin;
            InitializeComponent();
            Reload(controller, unit);
            _timer.Tick += Tick;
            Loaded += (s,e) => _timer.Start();
            Closed += (s,e) => { _timer.Stop(); CloseForceFixCalibration(); };
        }

        internal static void Open(AzomPlugin plugin, FrameworkElement opener,
            MBoosterDeviceController controller, byte unit)
        {
            var dialog = new LoadCellSettingsDialog(plugin, controller, unit) { Owner = GetWindow(opener) };
            HostBackdrop.Attach(dialog, opener, "load cell settings");
            dialog.ShowDialog();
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
            ConnectionHint.Text = Strings.LoadCell_Select;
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
                if (p == null)
                {
                    CheckRestoredRatio();
                    Reload(null, null);
                }
                else if (p != null && !Current(p)) Reload(p.Controller, p.Unit);
                else if (p != null) RefreshInfo(p);
            }
            catch (Exception ex)
            {
                if (_forceDialog != null)
                    FailForceFixCalibration(Strings.LoadCell_Signal);
                else ForceFixEditStatus.Text = Strings.LoadCell_Check;
                MozaLog.Warn($"[AZOM] Load cell update failed: {ex.Message}");
            }
        }

        private void Seed(Target p, string status = "")
        {
            var pref = _plugin.LoadCellPreference(p.Serial);
            _suppressEvents = true;
            ForceFixFactor.Text = pref == null ? "" : (pref.Factor10000 / 10000m).ToString("F4", CultureInfo.CurrentCulture);
            ForceFixToggle.IsChecked = pref?.Enabled == true;
            _suppressEvents = _factorDirty = false;
            ForceFixEditStatus.Text = status;
        }

        private void RefreshInfo(Target p)
        {
            bool restored = CheckRestoredRatio();
            var c = p.Controller;
            float kg = c.ThresholdKg(p.Config, MBoosterRole.Brake, p.Unit);
            int raw = c.OutputRegisterValue(p.Unit, ThresholdRegister);
            int ratio = c.OutputRegisterValue(p.Unit, RatioRegister);
            string device = raw < 0 ? "—" : $"{MozaMBoosterProtocol.DecodeThresholdKg(raw):F2} kg";
            string requested = kg <= 0 ? "—" : $"{kg:F4} kg";
            string nominal = kg <= 0 ? "—" : $"{p.Config.MaxThresholdKg:0.##} kg";
            string weight = ratio < 0 ? "—" : $"{ratio}%";
            ProfileInfo.Text = _plugin.MBoosterSettingsProfileName ?? "";
            Nominal.Text = nominal;
            SensorRatio.Text = weight;
            ThresholdInfo.Text = requested;
            DeviceThreshold.Text = device;
            bool busy = Busy(c);
            ForceFixAuto.IsEnabled = restored && kg > 0 && raw > 0 && ratio >= 0 && ratio <= 100 && !busy;
            ForceFixFactor.IsEnabled = !busy && kg > 0;
            // Nothing to compensate with until this pedal has a factor.
            ForceFixToggle.IsEnabled = ForceFixFactor.IsEnabled && _plugin.LoadCellPreference(p.Serial) != null;
            ForceFixHint.Text = busy ? Strings.LoadCell_Busy
                : kg <= 0 ? Strings.LoadCell_Range
                : !restored || ratio < 0 || ratio > 100 || raw != MozaMBoosterProtocol.EncodeThresholdKg(kg)
                    ? Strings.LoadCell_Checking
                : ratio == 100 ? Strings.LoadCell_Shared
                : (ratio == 0 ? Strings.LoadCell_AngleOnly + " " : "") +
                  string.Format(Strings.LoadCell_Temporary, Strings.SliderLabel_SensorRatio, ratio);
        }

        private bool Busy(MBoosterDeviceController c) =>
            _plugin.MBoosterRegistry?.CalibrationRunnerOrNull?.Snapshot().IsRunning == true ||
            c.BrakeFadeStatus.Fade01 > 0;

        private void Commit(Target p, bool enabled, int factor, string status)
        {
            if (!Current(p) || Busy(p.Controller) || p.Config.MaxThresholdKg <= 0)
            {
                Seed(p, Strings.LoadCell_Check);
                return;
            }
            var preference = new MBoosterLoadCellPreference { Enabled = enabled, Factor10000 = factor };
            _plugin.SaveLoadCellPreference(p.Serial, preference);
            float deviceKg = MBoosterLoadCell.DeviceKg(p.Config, MBoosterRole.Brake, preference);
            int raw = MozaMBoosterProtocol.EncodeThresholdKg(deviceKg);
            if (!p.Controller.SendIntWrite(ThresholdRegister, raw, p.Unit, force: !enabled))
                status = Strings.LoadCell_Saved + " " + Strings.LoadCell_Check;
            p.Controller.SendRead(ThresholdRegister, p.Unit);
            Seed(p, status);
            RefreshInfo(p);
        }

        private void ForceFixToggle_Changed(object sender, RoutedEventArgs e)
        {
            var p = Pedal;
            if (_suppressEvents || p == null) return;
            var pref = _plugin.LoadCellPreference(p.Serial);
            if (pref == null) { Seed(p); return; }
            Commit(p, ForceFixToggle.IsChecked == true, pref.Factor10000, Strings.LoadCell_Saved);
        }

        private void ForceFixFactor_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressEvents || ForceFixEditStatus == null) return;
            _factorDirty = true;
            ForceFixEditStatus.Text = Strings.LoadCell_Edit;
        }

        private void SaveManualFactor()
        {
            var p = Pedal;
            if (!_factorDirty || p == null) return;
            var pref = _plugin.LoadCellPreference(p.Serial);
            if (pref == null && string.IsNullOrWhiteSpace(ForceFixFactor.Text)) { Seed(p); return; }
            if (!TryParseFactor(ForceFixFactor.Text, out int value))
            {
                Seed(p, Strings.LoadCell_Invalid);
                return;
            }
            if (value == pref?.Factor10000) { Seed(p); return; }
            Commit(p, pref?.Enabled == true, value, Strings.LoadCell_Saved);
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
