using System.Windows;
using Azom.Devices.MBooster;
using Azom.Protocol;

namespace Azom.UI
{
    public partial class MBoosterSettingsPanel
    {
        private void OpenLoadCellSettings(object sender, RoutedEventArgs e)
        {
            var c = CurrentMBoosterController();
            if (c == null || !c.TryCalibDeviceForAxis(_mboosterEffectPedalIndex, out byte dev)) return;
            LoadCellSettingsDialog.Open(_plugin, this, c, dev);
        }

        private float PedalThresholdKg(IMBoosterPedalConfig? cfg)
        {
            var c = CurrentMBoosterController();
            return c != null && c.TryCalibDeviceForAxis(_mboosterEffectPedalIndex, out byte dev)
                ? c.ThresholdKg(cfg, MBoosterSelectedPedalRole(), dev) : cfg?.MaxThresholdKg ?? -1;
        }

        private void PushMBoosterThreshold(IMBoosterPedalConfig cfg)
        {
            float kg = PedalThresholdKg(cfg);
            if (kg < 0) return;
            int raw = MozaMBoosterProtocol.EncodeThresholdKg(kg);
            QueueMBoosterPedalFeelPush("brake-threshold", (c, dev) =>
            {
                const string register = "mbooster-brake-threshold";
                if (c.SendIntWrite(register, raw, dev)) c.SendRead(register, dev);
            });
        }
    }
}
