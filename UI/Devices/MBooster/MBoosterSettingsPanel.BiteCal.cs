using System.Windows;

namespace Azom.UI
{
    /// <summary>
    /// Clutch bite point calibration row of the Pedal Feel card's Automatic bite point
    /// (per game and car, learned from standing starts while calibration is on; see Plugin/AzomPlugin.MBoosterBitePoint.cs).
    /// </summary>
    public partial class MBoosterSettingsPanel
    {
        /// <summary>Repaint from plugin state. Runs under the refresh tick's suppressor.</summary>
        private void RefreshMBoosterBiteCal()
        {
            var info = _plugin.ClutchBitePointInfo();
            MBoosterBiteCalState.Text = AzomPlugin.BitePointValueText(info);
            MBoosterBiteCalIndicator.Show(info, _plugin.BitePointCalibrationState, _plugin.BitePointLastLaunch);
            MBoosterBiteCalButton.Content = AzomPlugin.ClutchCalibrationButtonText(_plugin.ClutchCalibrationOn);
            MBoosterBiteCalButton.IsEnabled = _plugin.ClutchCalibratesOnDemand;
            MBoosterBiteCalResetButton.IsEnabled = info.IsCalibrated && !info.Inherited;
        }

        private void MBoosterBiteCal_Click(object sender, RoutedEventArgs e)
        {
            _plugin.ToggleClutchCalibration();
            using (_suppressor.Begin())
            {
                RefreshMBoosterBiteCal();
                ApplyMBoosterAutoBiteState(PeekMBoosterEffectTarget(), showCurve: true);
            }
        }

        private void MBoosterBiteCalReset_Click(object sender, RoutedEventArgs e)
        {
            _plugin.ResetClutchBitePoint();
            using (_suppressor.Begin()) RefreshMBoosterBiteCal();
        }
    }
}
