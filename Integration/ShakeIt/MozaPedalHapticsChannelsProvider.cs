using System;
using System.Collections.Generic;
using System.Linq;
using GameReaderCommon.Enums;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device;
using SimHub.Plugins.DataPlugins.ShakeItV3.Device.MotorsWithFrequency;
using SimHub.Plugins.DataPlugins.ShakeItV3.EffectsContainers;
using SimHub.Plugins.DataPlugins.ShakeItV3.Settings;
using SimHub.Plugins.Devices;
using Azom.Protocol;

namespace Azom.Integration
{
    /// <summary>
    /// ShakeIt Motors channels provider for <b>one pedal</b> of an S12 module.
    /// Each pedal port is its own SimHub device, so each gets its own provider
    /// instance and its own ShakeIt profile — grouping all three into a single
    /// device made the channel list long and forced unrelated pedals to share
    /// one set of effect defaults.
    ///
    /// The channels are numbered, not named after the firmware's slot labels.
    /// Those labels (ABS, Lockup, Gear Shift…) describe nothing the hardware
    /// actually does — every slot produces the same vibration. One channel per
    /// oscillator (slots 0-7); each switched-on effect is given the least-used
    /// one, and effects share once all eight are taken. Road Texture (slot 8)
    /// takes a suspension position rather than a tone, so it is not a channel.
    /// Default activation stays off (the base's): only
    /// MozaPedalHapticsBridge.SyncOscillatorAssignments hands oscillators out, and
    /// only to switched-on effects; on by default would put every effect on every one.
    ///
    /// Constructed by the bridge — MUST stay public and constructible with no
    /// arguments (the pedal parameter is optional for exactly that reason), and
    /// MUST NOT touch plugin state at construction time.
    /// </summary>
    public sealed class MozaPedalHapticsChannelsProvider : ChannelsProviderBase
    {
        private readonly byte _pedal;
        private readonly int _pedalIndex;
        private readonly List<ChannelInformation> _channels;

        public MozaPedalHapticsChannelsProvider(
            byte pedal = (byte)PedalHapticsPedal.Throttle)
        {
            _pedal = pedal;
            _pedalIndex = pedal - MozaPedalHapticsProtocol.MinPedal;
            _channels = Named(Enumerable.Range(0, MozaPedalHapticsProtocol.ChannelsPerPedal)
                .Select(MozaPedalHapticsProtocol.ChannelName));
        }

        /// <summary>Which pedal this instance drives — lets the bridge spot a provider
        /// left behind by a different pedal's device and replace it.</summary>
        public byte PedalId => _pedal;

        /// <summary>
        /// Per-pedal so each device keeps its own effect defaults; a shared key
        /// would have all three pedals overwrite each other's.
        /// </summary>
        public override string DefaultSettingsKey
            => "MozaPedalHaptics" + MozaPedalHapticsProtocol.PedalLabel(_pedal);

        public override bool IsConnected => AzomPlugin.Instance?.IsPedalHapticsActive(combined: false) == true;

        /// <summary>
        /// The channel list SimHub sees — and deliberately not the same list in
        /// both directions.
        ///
        /// Only two things in SimHub call this, and they are cleanly separated by
        /// thread: the tone mixer (<c>MotorsWithFrequencyOutputManager.UpdateOutput</c>,
        /// data thread, every tick) and the per-effect checkbox list
        /// (<c>MotorsWithFrequencyOutputManagerEffectsChannelsModel.BuildOrUpdateModel</c>,
        /// WPF thread, once when an effect's settings control is built). The 10 Hz
        /// preview timer only calls <c>UpdateEffectsPreview</c> and never reaches
        /// the mixer, so nothing drives output from the UI thread.
        ///
        /// So the mixer is handed all eight oscillators, and the UI is handed
        /// none. Effects still get spread across the hardware — the routing is
        /// decided by <c>MozaPedalHapticsBridge.SyncOscillatorAssignments</c> — but the user is
        /// never shown a channel grid to fill in, which is the whole point: the
        /// oscillator an effect lands on is an implementation detail.
        ///
        /// Internal code must use <c>_channels</c> directly, never this: it runs
        /// on both threads and would otherwise see an empty list.
        /// </summary>
        public override List<ChannelInformation> GetChannels(MotorsWithFrequencyOutputManagerBase manager)
            => IsUiThread ? HiddenFromUi : _channels;

        private static readonly List<ChannelInformation> HiddenFromUi = new List<ChannelInformation>();

        public override void UpdateOutput(Dictionary<int, ChannelValue> values)
        {
            var plugin = AzomPlugin.Instance;
            if (plugin == null || plugin.PedalHapticsCombined) return;

            for (int i = 0; i < _channels.Count; i++)
            {
                var (gain, freq) = Read(values, i);
                plugin.PostShakeItPedalHapticsChannel(_pedalIndex, i, gain, freq);
            }
        }

        // Inactive layout must not clear what the active one is driving.
        public override void Stop()
        {
            var plugin = AzomPlugin.Instance;
            if (plugin != null && !plugin.PedalHapticsCombined)
                plugin.ClearShakeItPedalHaptics(_pedalIndex);
        }

        /// <summary>
        /// Band advertised to the ShakeIt tone mixer. The unit accepts 10-100 Hz
        /// and clamps outside it, so there is no point offering the user more.
        /// </summary>
        public override FrequencyRange HardwareFrequencyRange()
            => new FrequencyRange(MozaPedalHapticsProtocol.MinFrequencyHz, MozaPedalHapticsProtocol.MaxFrequencyHz);
    }

    /// <summary>
    /// ShakeIt Motors channels provider for the <b>combined</b> S12 device: one
    /// channel per pedal, which the user ticks per effect, over the same hidden
    /// oscillator assignment the per-pedal devices use.
    ///
    /// Channel ids carry two things in one activation dictionary:
    /// <list type="bullet">
    /// <item>0..2 — the pedal ticks, the only channels the UI is shown.</item>
    /// <item>3.. — every pedal's oscillators, pedal-major
    /// (<see cref="OscillatorChannel"/>), shown only to the mixer and
    /// assigned by <c>MozaPedalHapticsBridge.SyncCombinedOscillatorAssignments</c>.</item>
    /// </list>
    /// The mixer walks the pedal ids too and emits a tone for each; those are
    /// dropped in <see cref="UpdateOutput"/>, the oscillator ones are what play.
    /// Default activation stays off: the sweep seeds the pedal ticks (all on, as
    /// SimHub's stock providers default) and is the only one to hand out oscillators.
    ///
    /// Same construction rules as <see cref="MozaPedalHapticsChannelsProvider"/>:
    /// public, parameterless, no plugin state at construction.
    /// </summary>
    public sealed class MozaPedalHapticsCombinedChannelsProvider : ChannelsProviderBase
    {
        internal const int PedalChannels = MozaPedalHapticsProtocol.PedalCount;

        /// <summary>
        /// Never-enabled key the oscillator sweep writes once it has seeded a
        /// placement's pedal ticks, so a user unticking every pedal stays unticked.
        /// Negative: no mixer or UI walk ever reaches it.
        /// </summary>
        internal const int PedalsSeededMarker = -1;

        internal static int OscillatorChannel(int pedalIndex, int oscillator)
            => PedalChannels + pedalIndex * MozaPedalHapticsProtocol.ChannelsPerPedal + oscillator;

        private readonly List<ChannelInformation> _pedalChannels;
        private readonly List<ChannelInformation> _mixerChannels;

        public MozaPedalHapticsCombinedChannelsProvider()
        {
            _pedalChannels = new List<ChannelInformation>(PedalChannels);
            for (int p = 0; p < PedalChannels; p++)
                _pedalChannels.Add(new ChannelInformation
                {
                    Name = MozaPedalHapticsProtocol.PedalLabel(MozaPedalHapticsProtocol.PedalForIndex(p))
                });

            _mixerChannels = new List<ChannelInformation>(_pedalChannels);
            for (int p = 0; p < PedalChannels; p++)
                for (int o = 0; o < MozaPedalHapticsProtocol.ChannelsPerPedal; o++)
                    _mixerChannels.Add(new ChannelInformation
                    {
                        Name = MozaPedalHapticsProtocol.PedalLabel(MozaPedalHapticsProtocol.PedalForIndex(p))
                             + " " + MozaPedalHapticsProtocol.ChannelName(o)
                    });
        }

        public override string DefaultSettingsKey => "MozaPedalHapticsCombined";

        public override bool IsConnected => AzomPlugin.Instance?.IsPedalHapticsActive(combined: true) == true;

        /// <summary>
        /// UI thread gets the pedal ticks, the data-thread mixer gets ticks plus
        /// oscillators. See <see cref="MozaPedalHapticsChannelsProvider.GetChannels"/>
        /// for why the thread split is safe.
        /// </summary>
        public override List<ChannelInformation> GetChannels(MotorsWithFrequencyOutputManagerBase manager)
            => IsUiThread ? _pedalChannels : _mixerChannels;

        public override void UpdateOutput(Dictionary<int, ChannelValue> values)
        {
            var plugin = AzomPlugin.Instance;
            if (plugin == null || !plugin.PedalHapticsCombined) return;

            for (int p = 0; p < PedalChannels; p++)
            {
                for (int o = 0; o < MozaPedalHapticsProtocol.ChannelsPerPedal; o++)
                {
                    var (gain, freq) = Read(values, OscillatorChannel(p, o));
                    plugin.PostShakeItPedalHapticsChannel(p, o, gain, freq);
                }
            }
        }

        public override void Stop()
        {
            var plugin = AzomPlugin.Instance;
            if (plugin == null || !plugin.PedalHapticsCombined) return;
            for (int p = 0; p < PedalChannels; p++)
                plugin.ClearShakeItPedalHaptics(p);
        }

        public override FrequencyRange HardwareFrequencyRange()
            => new FrequencyRange(MozaPedalHapticsProtocol.MinFrequencyHz, MozaPedalHapticsProtocol.MaxFrequencyHz);
    }
}
