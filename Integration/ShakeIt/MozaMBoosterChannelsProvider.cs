using System.Collections.Generic;
using System.Linq;
using GameReaderCommon.Enums;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device.MotorsWithFrequency;
using SimHub.Plugins.DataPlugins.ShakeItV3.EffectsContainers;
using SimHub.Plugins.DataPlugins.ShakeItV3.Settings;
using SimHub.Plugins.Devices;
using Azom.Devices.MBooster;
using Azom.Protocol;

namespace Azom.Integration
{
    /// <summary>
    /// ShakeIt Motors channels provider for the mBooster pedals device: one
    /// channel per pedal role (Throttle / Brake / Clutch), each one oscillator on
    /// whichever pedal holds that role. The tone mixer sums an effect set into one
    /// tone per channel, which suits the motor: it plays one waveform at a time.
    ///
    /// Constructed by the bridge — MUST stay public, parameterless, and MUST NOT
    /// touch plugin state at construction time.
    /// </summary>
    public sealed class MozaMBoosterChannelsProvider : ChannelsProviderBase
    {
        internal const int ChannelCount = 3;

        private readonly List<ChannelInformation> _channels = Named(new[] { "Throttle", "Brake", "Clutch" });

        public override string DefaultSettingsKey => "MozaMBooster";

        public override bool IsConnected => AzomPlugin.Instance?.IsMBoosterShakeItActive == true;

        public override List<ChannelInformation> GetChannels(MotorsWithFrequencyOutputManagerBase manager) => _channels;

        // Every pedal on by default, as SimHub's stock providers do; the user
        // unticks the pedals an effect should not play on.
        public override ChannelActivation CreateDefaultActivationFor(FFBPlacement placement, MotorsWithFrequencyOutputManagerBase manager)
            => new ChannelActivation { IsEnabled = true };

        public override void LoadDefaultPlatformSettings(EffectsContainerBase effectsContainerBase, ShakeItProfile shakeItProfile)
        {
            base.LoadDefaultPlatformSettings(effectsContainerBase, shakeItProfile);

            // The clutch effects play on the clutch pedal, as Bite Point does on the plugin tab.
            if (effectsContainerBase is MozaClutchBitePointContainer || effectsContainerBase is MozaClutchEngineContainer)
                SeedSingleChannel(effectsContainerBase, MBoosterDeviceController.RoleIndexOf(MBoosterRole.Clutch));
            // Traction control is felt through the throttle.
            else if (effectsContainerBase is MozaTractionControlContainer)
                SeedSingleChannel(effectsContainerBase, MBoosterDeviceController.RoleIndexOf(MBoosterRole.Throttle));
        }

        private static void SeedSingleChannel(EffectsContainerBase container, int channel)
            => SeedChannels(container, container.Effects.Select(e => e.Placement), ChannelCount, ch => ch == channel);

        public override void UpdateOutput(Dictionary<int, ChannelValue> values)
        {
            var plugin = AzomPlugin.Instance;
            if (plugin == null) return;

            for (int role = 0; role < ChannelCount; role++)
            {
                var (gain, freq) = Read(values, role);
                plugin.PostShakeItMBooster(role, gain, freq);
            }
        }

        public override void Stop() => AzomPlugin.Instance?.ClearShakeItMBooster();

        public override FrequencyRange HardwareFrequencyRange()
            => new FrequencyRange(MozaMBoosterProtocol.ShakeItMinFrequencyHz, MozaMBoosterProtocol.ShakeItMaxFrequencyHz);
    }
}
