using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Azom.Devices.MBooster;
using Azom.Protocol;

namespace Azom.UI
{
    public partial class MBoosterSettingsPanel
    {
        private static readonly CultureInfo FactorCulture = CultureInfo.InvariantCulture;
        private IMBoosterPedalConfig? _factorOwner;
        private bool _factorDirty;

        private void SetFactorText(IMBoosterPedalConfig? cfg, string status = "")
        {
            _factorOwner = cfg;
            _factorDirty = false;
            int factor = cfg?.LoadCellFactor10000 ?? MBoosterLoadCell.DefaultFactor;
            using (_suppressor.Begin()) ForceFixFactor.Text = (factor / 10000m).ToString("F4", FactorCulture);
            ForceFixEditStatus.Text = status;
        }

        // Never derive a new nominal threshold from a device read-back: it can
        // already contain the factor, or another profile's Brake Fade override.
        private void RefreshForceFix(IMBoosterPedalConfig? cfg, bool seed = false)
        {
            if (seed || !ReferenceEquals(_factorOwner, cfg)) SetFactorText(cfg);
            if (ForceFixPanel.Visibility != Visibility.Visible && !seed) return;
            bool loadCell = cfg?.SensorOutputRatioPct == 100;
            bool hasThreshold = (cfg?.MaxThresholdKg ?? -1) > 0;
            bool enabled = cfg?.LoadCellCompensation == true;
            using (_suppressor.Begin()) ForceFixToggle.IsChecked = enabled;
            bool idle = _forceDialog == null;
            ForceFixToggle.IsEnabled = idle && (enabled || (loadCell && hasThreshold));
            ForceFixFactor.IsEnabled = idle && hasThreshold;
            ForceFixAuto.IsEnabled = idle && hasThreshold && loadCell;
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

        private void ForceFixFactor_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressEvents || _factorOwner == null || ForceFixEditStatus == null) return;
            _factorDirty = true;
            ForceFixEditStatus.Text = "Enter or click away to save. Esc cancels.";
        }

        private void SaveManualFactor()
        {
            if (!_factorDirty || _suppressEvents) return;
            var cfg = PeekMBoosterEffectTarget();
            if (cfg == null || !ReferenceEquals(_factorOwner, cfg) || MBoosterSelectedPedalRole() != MBoosterRole.Brake)
            {
                SetFactorText(cfg);
                return;
            }
            if (!TryParseFactor(ForceFixFactor.Text, out int value))
            {
                SetFactorText(cfg, "Not saved. Enter 0.5000–1.0000 with up to 4 decimal places.");
                return;
            }
            if (value == cfg.LoadCellFactor10000) { SetFactorText(cfg); return; }
            cfg.LoadCellFactor10000 = value;
            _plugin.SaveSettings();
            if (cfg.LoadCellCompensation) PushMBoosterThreshold(cfg);
            SetFactorText(cfg, cfg.LoadCellCompensation ? "Factor saved." : "Factor saved. Compensation is OFF.");
        }

        internal static bool TryParseFactor(string input, out int result)
        {
            string text = input.Trim().Replace(',', '.');
            if (decimal.TryParse(text, NumberStyles.AllowDecimalPoint, FactorCulture, out decimal factor)
                && factor >= 0.5m && factor <= 1m && decimal.Round(factor, 4) == factor)
            {
                result = (int)(factor * 10000m);
                return true;
            }
            result = 0;
            return false;
        }

        private void ForceFixToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            var cfg = CurrentMBoosterEffectTarget();
            bool enable = ForceFixToggle.IsChecked == true;
            if (cfg == null || MBoosterSelectedPedalRole() != MBoosterRole.Brake ||
                (enable && (cfg.SensorOutputRatioPct != 100 || cfg.MaxThresholdKg <= 0 ||
                            !MBoosterLoadCell.ValidFactor(cfg.LoadCellFactor10000))))
            {
                RefreshForceFix(cfg, seed: true);
                return;
            }
            cfg.LoadCellCompensation = enable;
            RefreshForceFix(cfg, seed: true);
            PushMBoosterThreshold(cfg, restore: !enable);
            _plugin.SaveSettings();
        }

        private void ForceFixFactor_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter && e.Key != Key.Escape) return;
            e.Handled = true;
            if (e.Key == Key.Escape) SetFactorText(PeekMBoosterEffectTarget());
            else SaveManualFactor();
        }

        private void ForceFixFactor_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => SaveManualFactor();
    }
}
