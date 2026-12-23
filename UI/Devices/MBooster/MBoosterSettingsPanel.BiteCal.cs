using System;
using System.Windows;
using System.Windows.Controls;
using Azom.Devices.MBooster;
using static Azom.UI.UiHelpers;

namespace Azom.UI
{
    /// <summary>
    /// Clutch bite point calibration section of the mBooster Clutch Bite Point card
    /// (per game and car, learned from standing starts; see Plugin/AzomPlugin.MBoosterBitePoint.cs).
    /// No clutch source picker: the card's effect reads the mBooster clutch (AzomPlugin.BitePointSource).
    /// Trigger Input Level shows the Pedal Feel's Manual bite point while set, which
    /// the effect then uses, or the calibrated value while the calibration is in
    /// use, both read-only, else the fallback.
    /// </summary>
    public partial class MBoosterSettingsPanel
    {

        /// <summary>Repaint from plugin state. Runs under the refresh tick's suppressor.</summary>
        private void RefreshMBoosterBiteCal()
        {
            var info = _plugin.ClutchBitePointInfo();
            MBoosterBiteCalState.Text = AzomPlugin.BitePointValueText(info);
            MBoosterBiteCalIndicator.Show(info, _plugin.BitePointCalibrationState, _plugin.BitePointLastLaunch);
            MBoosterBiteCalResetButton.IsEnabled = info.IsCalibrated && !info.Inherited;

            var vis = info.IsCalibrated ? Visibility.Visible : Visibility.Collapsed;
            if (MBoosterBiteCalValuePanel.Visibility != vis) MBoosterBiteCalValuePanel.Visibility = vis;

            var fx = PeekMBoosterEffectTarget();
            double manual = _plugin.ClutchBiteManualPct;
            bool showsManual = !double.IsNaN(manual);
            MBoosterBitePointSource.IsEnabled = !showsManual;
            bool showsCalibration = BiteTriggerShowsCalibration(fx, out _);
            int shown = showsManual ? (int)Math.Round(manual, MidpointRounding.AwayFromZero)
                : showsCalibration ? info.Pct : fx?.BitePoint?.TriggerLevelPct ?? 50;
            // The calibrated value is read-only here; Manual makes it editable.
            MBoosterBitePointTriggerLevel.IsEnabled = !showsCalibration && !showsManual;
            MBoosterBitePointTriggerLevelValue.IsEnabled = !showsCalibration && !showsManual;
            // Don't fight a drag.
            if ((int)Math.Round(MBoosterBitePointTriggerLevel.Value) != shown && !MBoosterBitePointTriggerLevel.IsMouseCaptureWithin)
            {
                MBoosterBitePointTriggerLevel.Value = shown;
                SetValueText(MBoosterBitePointTriggerLevelValue, shown.ToString());
            }
        }

        /// <summary>True when the effect triggers at the current game's calibration,
        /// so Trigger Input Level shows and edits that instead of the fallback.</summary>
        private bool BiteTriggerShowsCalibration(IMBoosterEffects? fx, out string game)
        {
            game = _plugin.CurrentGameName ?? "";
            return (fx?.BitePoint?.UseCalibratedBitePoint ?? true)
                   && game.Length > 0
                   && _plugin.ClutchBitePointInfo().IsCalibrated;
        }

        private void MBoosterBiteCalReset_Click(object sender, RoutedEventArgs e)
        {
            _plugin.ResetClutchBitePoint();
            using (_suppressor.Begin()) RefreshMBoosterBiteCal();
        }

        private void MBoosterBitePointSource_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || MBoosterBitePointSource.SelectedIndex < 0) return;
            var s = CurrentMBoosterEffectTarget();
            if (s == null) return;
            (s.BitePoint ??= new MBoosterEffectSettings()).UseCalibratedBitePoint = MBoosterBitePointSource.SelectedIndex == 0;
            _plugin.SaveSettings();
            using (_suppressor.Begin()) RefreshMBoosterBiteCal();
        }
    }
}
