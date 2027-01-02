using System.Windows;
using Azom.UI.Import;

namespace Azom.UI
{
    /// <summary>
    /// The top bar's preset import button, beside the profile selector: presets for the
    /// device of the tab shown, and Motion Manager presets on the tabs without one while
    /// an HMA150 is attached (it has no tab here).
    /// </summary>
    public partial class SettingsControl
    {
        private PresetImportKinds _importKinds;

        // After the per-tab refreshes and ApplyShowAllTabs: the offer follows the tabs shown.
        private void RefreshImportPresetButton()
        {
            var kinds = PresetImportKinds.None;
            var tab = MainTabs.SelectedItem;
            if (ReferenceEquals(tab, BaseTab) || ReferenceEquals(tab, BaseLfeTab)) kinds = PresetImportKinds.Motor;
            else if (ReferenceEquals(tab, MBoosterTab)) kinds = PresetImportKinds.MBooster;
            // With an mBooster attached, a Pedals preset always goes to the mBooster.
            else if (ReferenceEquals(tab, PedalsTab))
                kinds = _plugin.MBoosterRegistry?.Devices.Count > 0 ? PresetImportKinds.MBooster : PresetImportKinds.CrpPedals;
            else if (_plugin.IsMotionPresent && !ReferenceEquals(tab, ProfilesTab) && SelectedTabProfileStore() == null) kinds = PresetImportKinds.Motion;

            _importKinds = kinds;
            var vis = kinds != PresetImportKinds.None ? Visibility.Visible : Visibility.Collapsed;
            if (ImportPresetButton.Visibility != vis) ImportPresetButton.Visibility = vis;
        }

        private void ImportPresetButton_Click(object sender, RoutedEventArgs e)
            => PitHouseImportDialog.Open(ImportPresetButton, _importKinds);
    }
}
