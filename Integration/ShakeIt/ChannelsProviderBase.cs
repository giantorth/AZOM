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
    /// Base of the plugin's ShakeIt channel providers (wheelbase LFE, mBooster, S12 per
    /// pedal and combined): each channel is a hardware oscillator, effects collapse to
    /// mono, and the mixer's per-channel (gain, frequency) goes to the plugin every tick.
    /// The bridges construct the subclasses: keep them public and parameterless-
    /// constructible, and touch no plugin state at construction (may precede Init).
    /// </summary>
    public abstract class ChannelsProviderBase : IShakeItChannelsInfoProvider
    {
        public abstract string DefaultSettingsKey { get; }
        public abstract bool IsConnected { get; }
        public abstract List<ChannelInformation> GetChannels(MotorsWithFrequencyOutputManagerBase manager);
        public abstract void UpdateOutput(Dictionary<int, ChannelValue> values);
        public abstract void Stop();
        public abstract FrequencyRange HardwareFrequencyRange();

        /// <summary>Off unless overridden: oscillators are handed out per effect.</summary>
        public virtual ChannelActivation CreateDefaultActivationFor(FFBPlacement placement, MotorsWithFrequencyOutputManagerBase manager)
            => new ChannelActivation { IsEnabled = false };

        /// <summary>Corner placements mean nothing on a single motor: collapse to mono
        /// where the effect allows it, as SimHub's own pedal providers do.</summary>
        public virtual void LoadDefaultPlatformSettings(EffectsContainerBase effectsContainerBase, ShakeItProfile shakeItProfile)
        {
            if (effectsContainerBase.EffectsAggregates.Any(i => i.Key == "Mono"))
                effectsContainerBase.AggregationMode = "Mono";
        }

        public void SetSettings(ShakeItSettings shakeItSettings) { }

        public IEnumerable<DeviceSettingControl> GetSettingsControls() { yield break; }

        protected static List<ChannelInformation> Named(IEnumerable<string> names)
            => names.Select(n => new ChannelInformation { Name = n }).ToList();

        /// <summary>The mixer's gain and frequency for <paramref name="channel"/>, zero when absent.</summary>
        protected static (double Gain, double Frequency) Read(Dictionary<int, ChannelValue>? values, int channel)
            => values != null && values.TryGetValue(channel, out var c) && c != null ? (c.Gain, c.Frequency) : (0, 0);

        /// <summary>
        /// Seed a container's channel activations for <paramref name="placements"/>: on
        /// exactly where <paramref name="enabled"/> says. GetSettings returns the persisted
        /// instance the tone mixer reads, so the write sticks.
        /// </summary>
        protected static void SeedChannels(EffectsContainerBase container, IEnumerable<FFBPlacement> placements,
            int channelCount, Func<int, bool> enabled)
        {
            var activation = container.SettingsStore.GetSettings<DeviceChannelActivationSettings>();
            foreach (var placement in placements)
            {
                if (!activation.Channels.TryGetValue(placement, out var pca))
                    activation.Channels[placement] = pca = new PlacementChannelsActivation();
                for (int ch = 0; ch < channelCount; ch++)
                    pca.Channels[ch] = new ChannelActivation { IsEnabled = enabled(ch) };
            }
        }

        /// <summary>The WPF UI thread (the device page's channel ticks), as opposed to
        /// the mixer. False with no WPF app (tests, headless).</summary>
        protected static bool IsUiThread
        {
            get
            {
                try { return System.Windows.Application.Current?.Dispatcher?.CheckAccess() == true; }
                catch { return false; }
            }
        }
    }
}
