using System;
using System.Collections.Generic;
using System.Linq;
using GameReaderCommon.Enums;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device.MotorsWithFrequency;
using SimHub.Plugins.DataPlugins.ShakeItV3.EffectsContainers;
using SimHub.Plugins.DataPlugins.ShakeItV3.Settings;
using SimHub.Plugins.Devices;

namespace Azom.Integration
{
    /// <summary>
    /// ShakeIt Motors channels provider for the wheelbase LFE (cmd 0x2D/0x77,
    /// fw >= 1.2.10.10). The base runs three identical concurrent oscillators
    /// (wire ids 1/2/0) and sums them in firmware — "engine / ABS / gearshift" are
    /// just how the plugin's own LFE modes fill them, not distinct hardware. All
    /// three are exposed as generic ShakeIt channels the user can route effects to.
    /// SimHub's tone mixer calls <see cref="UpdateOutput"/> every data tick with the
    /// mixed per-channel (gain 0..1, frequency Hz); values are forwarded to
    /// <see cref="Devices.BaseLfeEffectWorker"/> through
    /// <see cref="AzomPlugin.Instance"/> so the worker stays the single wire owner.
    ///
    /// A NEW effect defaults to ONE enabled output (Oscillator 1). The base sums
    /// all three slots into one physical actuator, so enabling all three by
    /// default multiplied the output; the user opts into the others per effect.
    /// SimHub's <see cref="CreateDefaultActivationFor"/> hook has no channel index,
    /// so the default is seeded explicitly in <see cref="LoadDefaultPlatformSettings"/>.
    ///
    /// Installed over SimHub's own <c>StandardProtocolMotorsChannelsSettingsProvider</c>
    /// on the wheelbase device's Haptics section — see
    /// <see cref="Devices.Haptics.MozaBaseHapticsBridge.TryInstallChannelsProvider"/>.
    /// The declarative HapticsFeature path has no way to name a provider, and
    /// SimHub's default one enables EVERY channel on every new effect, which on a
    /// summing base is a silent 3× — so the swap is what keeps the defaults sane.
    ///
    /// Constructed by the bridge (and previously by SimHub via a generic new()
    /// constraint) — MUST stay public with a parameterless ctor, and MUST NOT
    /// touch plugin state at construction time (may precede plugin Init).
    /// </summary>
    public sealed class MozaWheelbaseLfeChannelsProvider : ChannelsProviderBase
    {
        // Index order is the wire mapping the worker applies:
        // 0 → wire id 1, 1 → wire id 2, 2 → wire id 0. Three identical oscillators.
        private readonly List<ChannelInformation> _channels = Named(new[] { "Oscillator 1", "Oscillator 2", "Oscillator 3" });

        public override string DefaultSettingsKey => "MozaWheelbaseLfe";

        public override bool IsConnected => AzomPlugin.Instance?.IsBaseLfeHapticsReady == true;

        public override List<ChannelInformation> GetChannels(MotorsWithFrequencyOutputManagerBase manager) => _channels;

        // A new effect drives exactly Oscillator 1, on every placement so the
        // default holds whichever one the effect emits.
        public override void LoadDefaultPlatformSettings(EffectsContainerBase effectsContainerBase, ShakeItProfile shakeItProfile)
        {
            base.LoadDefaultPlatformSettings(effectsContainerBase, shakeItProfile);
            SeedChannels(effectsContainerBase, Enum.GetValues(typeof(FFBPlacement)).Cast<FFBPlacement>(),
                _channels.Count, ch => ch == 0);
        }

        public override void UpdateOutput(Dictionary<int, ChannelValue> values)
        {
            var plugin = AzomPlugin.Instance;
            if (plugin == null) return;
            var (g0, f0) = Read(values, 0);
            var (g1, f1) = Read(values, 1);
            var (g2, f2) = Read(values, 2);
            plugin.PostShakeItLfeChannels(g0, f0, g1, f1, g2, f2);
        }

        public override void Stop() => AzomPlugin.Instance?.ClearShakeItLfeChannels();

        // Capture-verified oscillator band: ABS runs down to 5 Hz; the wire freq
        // field saturates at 200 Hz.
        public override FrequencyRange HardwareFrequencyRange() => new FrequencyRange(5, 200);
    }
}
