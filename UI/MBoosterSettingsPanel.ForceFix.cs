using System;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using Azom.Devices.MBooster;
using Azom.Protocol;

namespace Azom.UI
{
    public partial class MBoosterSettingsPanel
    {
        private static readonly CultureInfo FactorCulture = CultureInfo.InvariantCulture;

        // Never derive a new nominal threshold from a device read-back: it can
        // already contain the factor, or another profile's Brake Fade override.
        private void RefreshForceFix(IMBoosterPedalConfig? cfg, bool seed = false)
        {
            if (seed)
            {
                int factor = cfg?.LoadCellFactor10000 ?? MBoosterLoadCell.DefaultFactor;
                ForceFixFactor.Text = (factor / 10000m).ToString("F4", FactorCulture);
            }
            if (ForceFixPanel.Visibility != Visibility.Visible && !seed) return;
            bool loadCell = cfg?.SensorOutputRatioPct == 100;
            bool hasThreshold = (cfg?.MaxThresholdKg ?? -1) > 0;
            bool enabled = cfg?.LoadCellCompensation == true;
            using (_suppressor.Begin()) ForceFixToggle.IsChecked = enabled;
            ForceFixToggle.IsEnabled = enabled || (loadCell && hasThreshold);
            ForceFixApply.IsEnabled = ForceFixFactor.IsEnabled = hasThreshold;
            float kg = MBoosterLoadCell.DeviceKg(cfg, MBoosterSelectedPedalRole());
            ForceFixEffective.Text = kg >= 0 ? kg.ToString("F4", FactorCulture) + " kg" : "—";
            int raw = MBoosterReportedPedalFeel()("mbooster-brake-threshold");
            ForceFixReported.Text = raw < 0 ? "—" :
                MozaMBoosterProtocol.DecodeThresholdKg(raw).ToString("F2", FactorCulture) + " kg";
            ForceFixHint.Text = !loadCell ? "Set Sensor Ratio to 100% Load Cell."
                : !hasThreshold ? "Set Max Threshold above zero in this profile first."
                : kg > 0 && raw >= 0 && raw != MozaMBoosterProtocol.EncodeThresholdKg(kg)
                    ? "Device differs from the base threshold. Check Brake Fade or wait for the update."
                    : "";
        }

        private void PushMBoosterThreshold(IMBoosterPedalConfig cfg, bool restore = false)
        {
            float kg = MBoosterLoadCell.DeviceKg(cfg, MBoosterSelectedPedalRole());
            if (kg >= 0)
            {
                int raw = MozaMBoosterProtocol.EncodeThresholdKg(kg);
                bool readBack = restore || cfg.LoadCellCompensation;
                QueueMBoosterPedalFeelPush("brake-threshold", (c, dev) =>
                {
                    // A previous write may not have echoed. On explicit OFF,
                    // never let a stale cache suppress the nominal restore.
                    const string register = "mbooster-brake-threshold";
                    if (c.SendIntWrite(register, raw, dev, force: restore) && readBack)
                        c.SendRead(register, dev);
                });
            }
            RefreshForceFix(cfg);
        }

        private bool TryGetForceFixFactor(out int result)
        {
            string text = ForceFixFactor.Text.Trim().Replace(',', '.');
            if (decimal.TryParse(text, NumberStyles.AllowDecimalPoint, FactorCulture, out decimal factor)
                && factor >= 0.5m && factor <= 1m && decimal.Round(factor, 4) == factor)
            {
                result = (int)(factor * 10000m);
                return true;
            }
            result = 0;
            MessageBox.Show("Enter a factor from 0.5000 to 1.0000 with up to four decimal places.",
                "Load Cell Compensation", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        private void ForceFixToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var cfg = CurrentMBoosterEffectTarget();
            bool enable = ForceFixToggle.IsChecked == true;
            int factor = 0;
            if (cfg == null || MBoosterSelectedPedalRole() != MBoosterRole.Brake ||
                (enable && (cfg.SensorOutputRatioPct != 100 || cfg.MaxThresholdKg <= 0 ||
                            !TryGetForceFixFactor(out factor))))
            {
                RefreshForceFix(cfg, seed: true);
                return;
            }
            if (enable) cfg.LoadCellFactor10000 = factor;
            cfg.LoadCellCompensation = enable;
            RefreshForceFix(cfg, seed: true);
            PushMBoosterThreshold(cfg, restore: !enable);
            _plugin.SaveSettings();
        }

        private void ForceFixFactor_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            ForceFixApply_Click(sender, e);
        }

        private void ForceFixApply_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || MBoosterSelectedPedalRole() != MBoosterRole.Brake) return;
            var cfg = CurrentMBoosterEffectTarget();
            if (cfg == null || !TryGetForceFixFactor(out int factor)) return;
            bool changed = cfg.LoadCellFactor10000 != factor;
            cfg.LoadCellFactor10000 = factor;
            RefreshForceFix(cfg, seed: true);
            if (!changed) return;
            if (cfg.LoadCellCompensation) PushMBoosterThreshold(cfg);
            _plugin.SaveSettings();
        }
    }
}
