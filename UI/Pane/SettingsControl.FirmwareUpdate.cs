using System.Windows;
using System.Windows.Controls;
using Azom.Devices;
using Azom.Resources;

namespace Azom.UI
{
    // Status tab → Devices card header (docs/firmware-update.md).
    public partial class SettingsControl : UserControl
    {
        private void InitFirmwareUpdateCard()
        {
            FirmwareBranchCombo.Items.Clear();
            foreach (var branch in FirmwareUpdateCoordinator.Branches)
            {
                FirmwareBranchCombo.Items.Add(new ComboBoxItem
                {
                    Content = branch == "beta" ? Strings.FirmwareBranch_Beta : Strings.Option_ReleaseChannelStable,
                    Tag = branch,
                });
            }
            string current = FirmwareUpdateCoordinator.NormalizeBranch(_plugin.Settings.FirmwareUpdateBranch);
            foreach (ComboBoxItem item in FirmwareBranchCombo.Items)
                if ((string)item.Tag == current) FirmwareBranchCombo.SelectedItem = item;
        }

        private string SelectedFirmwareBranch =>
            (FirmwareBranchCombo.SelectedItem as ComboBoxItem)?.Tag as string
            ?? FirmwareUpdateCoordinator.Branches[0];

        private void FirmwareBranchCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents) return;
            _plugin.Settings.FirmwareUpdateBranch = SelectedFirmwareBranch;
            _plugin.SaveSettings();
        }

        private void FirmwareUpdateButton_Click(object sender, RoutedEventArgs e)
        {
            var fw = _plugin.FirmwareUpdate;
            if (fw == null) return;
            var answer = MessageBox.Show(
                Strings.Dialog_UpdateFirmware_Body,
                Strings.Button_UpdateFirmware,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;

            switch (fw.Start(SelectedFirmwareBranch))
            {
                case FirmwareUpdateStart.NotInstalled:
                    FirmwareUpdateStatusText.Text = Strings.FirmwareUpdate_NotInstalled;
                    break;
                case FirmwareUpdateStart.UploadInFlight:
                    FirmwareUpdateStatusText.Text = Strings.FirmwareUpdate_BusyUpload;
                    break;
                case FirmwareUpdateStart.CalibrationRunning:
                    FirmwareUpdateStatusText.Text = Strings.FirmwareUpdate_BusyCalibration;
                    break;
                default:
                    RefreshFirmwareUpdateCard();
                    break;
            }
        }

        private void FirmwareUpdateCancelButton_Click(object sender, RoutedEventArgs e)
        {
            _plugin.FirmwareUpdate?.Cancel();
            RefreshFirmwareUpdateCard();
        }

        // Every Status-tab refresh while the tab is shown.
        private void RefreshFirmwareUpdateCard()
        {
            var fw = _plugin.FirmwareUpdate;
            var phase = fw?.Phase ?? FirmwareUpdatePhase.Idle;
            bool idle = phase == FirmwareUpdatePhase.Idle;

            FirmwareUpdateButton.IsEnabled = fw != null && idle;
            FirmwareBranchCombo.IsEnabled = idle;
            var cancel = phase == FirmwareUpdatePhase.Releasing ? Visibility.Visible : Visibility.Collapsed;
            if (FirmwareUpdateCancelButton.Visibility != cancel) FirmwareUpdateCancelButton.Visibility = cancel;

            string? text;
            switch (phase)
            {
                case FirmwareUpdatePhase.Releasing:
                    var handles = fw!.BlockingHandles;
                    text = handles.Length == 0
                        ? Strings.FirmwareUpdate_Releasing
                        : string.Format(Strings.FirmwareUpdate_WaitingForPortsFmt, string.Join(", ", handles));
                    break;
                case FirmwareUpdatePhase.Running:
                    text = Strings.FirmwareUpdate_Running;
                    break;
                case FirmwareUpdatePhase.WaitingForService:
                    text = Strings.FirmwareUpdate_WaitingForService;
                    break;
                default:
                    // Idle: keep a refusal shown by the click, else the last launch error.
                    if (fw?.LastError is string err) text = string.Format(Strings.FirmwareUpdate_LaunchFailedFmt, err);
                    else if (FirmwareUpdateCoordinator.FindTool() == null) text = Strings.FirmwareUpdate_NotInstalled;
                    else if (FirmwareRefusalStillApplies()) return;
                    else text = "";
                    break;
            }
            if (FirmwareUpdateStatusText.Text != text) FirmwareUpdateStatusText.Text = text;
        }

        // A refusal from the last click stays up while its cause does.
        private bool FirmwareRefusalStillApplies()
        {
            string t = FirmwareUpdateStatusText.Text;
            if (t == Strings.FirmwareUpdate_BusyUpload) return _plugin.IsDashboardUploadInFlight;
            if (t == Strings.FirmwareUpdate_BusyCalibration)
                return _plugin.MBoosterRegistry?.CalibrationRunnerOrNull?.Snapshot().IsRunning ?? false;
            return false;
        }
    }
}
