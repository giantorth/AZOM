using System.Windows;
using Azom.UI.Import;

namespace Azom.UI
{
    /// <summary>
    /// The top bar's preset import button, for what the main profiles hold: Motor
    /// presets while the Base tab is in this pane, Pedals presets while the mBooster
    /// tab is (or CRP/SRP pedals are attached with no mBooster), Motion Manager
    /// presets while an HMA150 is attached. The wizard shows each offered kind as
    /// its own tab. While the wheelbase or mBooster settings live on their device
    /// page, that page's own button imports them instead.
    /// </summary>
    public partial class SettingsControl
    {
        private PresetImportKinds _importKinds;

        // After the per-tab refreshes and ApplyShowAllTabs: the offer follows the tabs shown.
        private void RefreshImportPresetButton()
        {
            var kinds = PresetImportKinds.None;
            if (BaseTab.Visibility == Visibility.Visible) kinds |= PresetImportKinds.Motor;
            if (MBoosterTab.Visibility == Visibility.Visible) kinds |= PresetImportKinds.MBooster;
            // The Pedals tab in CRP/SRP mode: with an mBooster attached, a Pedals
            // preset always goes to the mBooster.
            if (PedalsTab.Visibility == Visibility.Visible && !(_plugin.MBoosterRegistry?.Devices.Count > 0))
                kinds |= PresetImportKinds.CrpPedals;
            if (_plugin.IsMotionPresent) kinds |= PresetImportKinds.Motion;

            _importKinds = kinds;
            var vis = kinds != PresetImportKinds.None ? Visibility.Visible : Visibility.Collapsed;
            if (ImportPresetButton.Visibility != vis) ImportPresetButton.Visibility = vis;
        }

        private void ImportPresetButton_Click(object sender, RoutedEventArgs e)
            => PitHouseImportDialog.Open(ImportPresetButton, _importKinds);
    }
}
