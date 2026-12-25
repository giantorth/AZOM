using System.Windows.Controls;
using GameReaderCommon;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;
using SimHub.Plugins.Devices.DeviceExtensions;
using Azom.Devices.Haptics;
using Azom.Resources;

namespace Azom.Devices.Extensions
{
    /// <summary>
    /// Device extension for the mBooster pedals' ShakeIt device. Two jobs, as
    /// on the S12 combined device minus its oscillator sweep (one oscillator per
    /// pedal leaves nothing to assign):
    ///
    /// <list type="number">
    /// <item>Take over SimHub's <c>StandardProtocolConnectionDevice</c> and drop
    /// it: its manager is what hands ShakeIt's output to the plugin, and its
    /// Connection tab offers nothing (the Configuration tab shows the units).
    /// It was the composite's only primary, so dropping it also means nothing
    /// can hold the device inert.</item>
    /// <item>Keep <see cref="Integration.MozaMBoosterChannelsProvider"/>
    /// installed; a profile switch stamps the stock provider back.</item>
    /// </list>
    /// Its Configuration tab hosts the plugin's mBooster settings while the
    /// vibration source is Device (<see cref="Ui.MozaMBoosterSettingsControl"/>).
    /// </summary>
    internal class MozaMBoosterDeviceExtension : DeviceExtension
    {
        private readonly HapticsTakeover _haptics;
        private bool _registeredActive;

        public MozaMBoosterDeviceExtension() => _haptics = new HapticsTakeover(() => LinkedDevice, "mBooster");

        public override string ExtentionTabTitle => Strings.TabHeader_Configuration;

        public override void Init(PluginManager pluginManager)
        {
            if (!_registeredActive)
            {
                AzomPlugin.MBoosterDeviceExtensionStarted();
                _registeredActive = true;
            }

            TryInstallProvider();
            TakeOverConnectionSubDevice();

            // The page is live: the mBooster settings can move onto it (no-op
            // unless the source is Device).
            AzomPlugin.Instance?.MBoosterSettingsHome?.Settle();
        }

        // Retried from DataUpdate for a composite that wasn't finished at Init.
        private void TakeOverConnectionSubDevice()
            => _haptics.TakeOverConnection(MozaMBoosterHapticsBridge.CreateConnectionManager, dropSubDevice: true);

        private void TryInstallProvider() => _haptics.InstallProvider(MozaMBoosterHapticsBridge.TryInstallChannelsProvider);

        public override void DataUpdate(PluginManager pluginManager, ref GameData data)
        {
            TakeOverConnectionSubDevice();
            _haptics.TickProviderInstall(MozaMBoosterHapticsBridge.TryInstallChannelsProvider);
        }

        public override void End(PluginManager pluginManager)
        {
            _haptics.Release();

            if (_registeredActive)
            {
                AzomPlugin.MBoosterDeviceExtensionEnded();
                _registeredActive = false;
            }
        }

        // The effects live in ShakeIt; the rest is the plugin's mBooster tab,
        // shown here (CreateSettingControl) while the source is Device.
        public override void LoadDefaultSettings() => TryInstallProvider();

        public override JToken GetSettings() => new JObject();

        public override void SetSettings(JToken settings, bool isDefault) => TryInstallProvider();

        public override Control CreateSettingControl() => new Ui.MozaMBoosterSettingsControl();

        public override System.Collections.Generic.IEnumerable<DynamicButtonAction> GetDynamicButtonActions()
        {
            yield break;
        }
    }
}
