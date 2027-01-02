using System;
using System.Runtime.CompilerServices;
using System.Windows.Controls;
using GameReaderCommon;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;
using SimHub.Plugins.Devices.DeviceExtensions;
using Azom.Devices.Haptics;
using Azom.Protocol;

namespace Azom.Devices.Extensions
{
    /// <summary>
    /// Device extension for the pedal-haptics unit's SimHub device. Much
    /// smaller than <see cref="MozaBaseDeviceExtension"/>: that one juggles an
    /// LED module, an ambient strip and a legacy settings import alongside the
    /// haptics takeover, whereas this definition declares HapticsFeature and
    /// nothing else. Three jobs:
    ///
    /// <list type="number">
    /// <item>Swap our connection manager in for SimHub's
    /// <c>StandardProtocolConnectionDevice</c> one. Load-bearing, not cosmetic:
    /// a haptics definition's connection sub-device is the composite's only
    /// primary, and if it never reports Connected the device is inert.</item>
    /// <item>Keep <see cref="MozaPedalHapticsChannelsProvider"/> installed over
    /// SimHub's stock channels provider, so the three motors read as Clutch /
    /// Brake / Throttle, in the unit's port order. Re-asserted on a ~1 Hz tick
    /// because a profile switch runs <c>CreateOutputManager</c> again and stamps
    /// the stock one back.</item>
    /// <item>Keep oscillator assignments in step with which effects are switched
    /// on (<see cref="MozaPedalHapticsBridge.SyncOscillatorAssignments"/>).</item>
    /// </list>
    ///
    /// Unlike the wheelbase, the Connection tab is left in place — there is no
    /// LEDs tab here for its state and identity to live on instead.
    ///
    /// Also serves the combined all-pedals device, which swaps in
    /// <see cref="MozaPedalHapticsCombinedChannelsProvider"/> and the per-pedal
    /// oscillator sweep instead.
    /// </summary>
    internal class MozaPedalHapticsDeviceExtension : DeviceExtension
    {
        // Faster than the provider install: this is the delay between switching an
        // effect on and it reaching an oscillator.
        private const int OscillatorSweepEveryNFrames = 10;
        private int _oscillatorSweepTick = OscillatorSweepEveryNFrames;

        private readonly HapticsTakeover _haptics;
        // Cached: DataUpdate passes them every tick.
        private readonly Action<object> _installProvider;
        private readonly Func<object> _createConnectionManager;
        private bool _registeredActive;

        // Which motor port this device drives. Resolved in Init from the
        // DeviceTypeID; the three pedal devices differ only by this.
        private byte _pedal = (byte)PedalHapticsPedal.Throttle;

        // The combined device: every pedal, one channel each. _pedal is unused.
        private bool _combined;

        public MozaPedalHapticsDeviceExtension()
        {
            _haptics = new HapticsTakeover(() => LinkedDevice, "pedal-haptics");
            _installProvider = InstallProvider;
            _createConnectionManager = CreateConnectionManager;
        }

        public override string ExtentionTabTitle => _combined
            ? "MOZA Pedal Haptics"
            : "MOZA " + MozaPedalHapticsProtocol.PedalLabel(_pedal) + " Haptics";

        public override void Init(PluginManager pluginManager)
        {
            string typeId = LinkedDevice.DeviceDescriptor?.DeviceTypeID ?? "";
            _combined = MozaDeviceConstants.IsPedalHapticsCombinedDevice(typeId);
            byte pedal = MozaDeviceConstants.PedalHapticsPedalFor(typeId);
            if (pedal != 0) _pedal = pedal;

            if (!_registeredActive)
            {
                AzomPlugin.PedalHapticsDeviceExtensionStarted(_combined);
                _registeredActive = true;
            }

            // The connection takeover waits for DataUpdate — running it here would
            // beat SimHub's own sub-device setup, same as on the wheelbase.
            TryInstallProvider();
        }

        private void TryInstallProvider() => _haptics.InstallProvider(_installProvider);

        private void InstallProvider(object motorsDevice)
        {
            if (_combined)
                MozaPedalHapticsBridge.TryInstallCombinedChannelsProvider(motorsDevice);
            else
                MozaPedalHapticsBridge.TryInstallChannelsProvider(motorsDevice, _pedal);
        }

        private object CreateConnectionManager() => _combined
            ? MozaPedalHapticsBridge.CreateCombinedConnectionManager()
            : MozaPedalHapticsBridge.CreateConnectionManager(_pedal);

        public override void DataUpdate(PluginManager pluginManager, ref GameData data)
        {
            // The Connection tab stays: it is the only place this device's state shows.
            _haptics.TakeOverConnection(_createConnectionManager, dropSubDevice: false);
            if (_haptics.ConnectionManager != null) UpdateConnectionState(_haptics.ConnectionManager);

            _haptics.TickProviderInstall(_installProvider);

            if (++_oscillatorSweepTick >= OscillatorSweepEveryNFrames)
            {
                _oscillatorSweepTick = 0;
                SyncOscillators();
            }
        }

        // Its own method: the manager type binds 9.12-era members, so only JIT it once one exists.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UpdateConnectionState(object manager)
            => ((MozaHapticsConnectionManager)manager).UpdateConnectionState();

        private void SyncOscillators()
        {
            var motors = _haptics.MotorsDevice;
            if (motors == null) return;
            var (assigned, released) = _combined
                ? MozaPedalHapticsBridge.SyncCombinedOscillatorAssignments(motors)
                : MozaPedalHapticsBridge.SyncOscillatorAssignments(motors);
            if (assigned > 0 || released > 0)
                MozaLog.Debug($"[AZOM] Pedal-haptics "
                            + (_combined ? "combined" : MozaPedalHapticsProtocol.PedalLabel(_pedal).ToLowerInvariant())
                            + $" oscillators: {assigned} effect(s) assigned, {released} released");
        }

        public override void End(PluginManager pluginManager)
        {
            _haptics.Release();

            if (_registeredActive)
            {
                AzomPlugin.PedalHapticsDeviceExtensionEnded(_combined);
                _registeredActive = false;
            }
        }

        // The unit has no per-device settings of its own — every knob lives in
        // ShakeIt. These stay minimal rather than persisting an empty object.
        public override void LoadDefaultSettings() => TryInstallProvider();

        public override JToken GetSettings() => new JObject();

        public override void SetSettings(JToken settings, bool isDefault) => TryInstallProvider();

        public override Control CreateSettingControl() => null!;

        public override System.Collections.Generic.IEnumerable<DynamicButtonAction> GetDynamicButtonActions()
        {
            yield break;
        }
    }
}
