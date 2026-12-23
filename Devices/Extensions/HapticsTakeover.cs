using System;
using System.Linq;
using SimHub.Plugins.Devices;
using Azom.Devices.Haptics;
using Azom.Devices.Led;

namespace Azom.Devices.Extensions
{
    /// <summary>
    /// What every device extension with a Haptics section does to SimHub's
    /// sub-devices: swap a MozaHapticsConnectionManager in for the
    /// StandardProtocolConnectionDevice one (restored by <see cref="Release"/>), and
    /// keep the plugin's channels provider on the motors sub-device. The provider is
    /// re-asserted about once a second: a profile switch or settings reload runs
    /// CreateOutputManager again and stamps SimHub's stock one back, a rare event,
    /// and each install is several reflective reads.
    /// </summary>
    internal sealed class HapticsTakeover
    {
        private const int ProviderInstallEveryNFrames = 60;

        private readonly Func<DeviceInstance> _linkedDevice;
        private readonly string _label;
        // Starts at the limit so the first tick tries.
        private int _providerInstallTick = ProviderInstallEveryNFrames;
        private object? _connectionDevice;
        private object? _originalConnectionManager;

        internal HapticsTakeover(Func<DeviceInstance> linkedDevice, string label)
        {
            _linkedDevice = linkedDevice;
            _label = label;
        }

        /// <summary>SimHub's motors (Haptics) sub-device, once found; only present when the definition declares HapticsFeature.</summary>
        public object? MotorsDevice { get; private set; }

        /// <summary>Ours, once the takeover succeeded. Typed object: this class loads on
        /// every SimHub, the manager type only on 9.12+.</summary>
        public object? ConnectionManager { get; private set; }

        /// <summary>A connection sub-device was found and the takeover tried.</summary>
        public bool ConnectionSwapAttempted { get; private set; }

        /// <summary>The motors sub-device, looked up now.</summary>
        public object? FindMotorsDevice()
        {
            try
            {
                foreach (var instance in _linkedDevice().GetInstances())
                    if (MozaBaseHapticsBridge.IsMotorsDeviceExtension(instance))
                        return instance;
            }
            catch (Exception ex)
            {
                MozaLog.Debug($"[AZOM] Could not locate the {_label} Haptics sub-device: {ex.Message}");
            }
            return null;
        }

        /// <summary>Run <paramref name="install"/> on the motors sub-device, once there is one.</summary>
        public void InstallProvider(Action<object> install)
        {
            try
            {
                if (MotorsDevice == null)
                    MotorsDevice = FindMotorsDevice();
                if (MotorsDevice == null) return;
                install(MotorsDevice);
            }
            catch (Exception ex)
            {
                MozaLog.Debug($"[AZOM] {_label} provider install skipped: {ex.Message}");
            }
        }

        /// <summary><see cref="InstallProvider"/> about once a second, from DataUpdate.</summary>
        public void TickProviderInstall(Action<object> install)
        {
            if (++_providerInstallTick < ProviderInstallEveryNFrames) return;
            _providerInstallTick = 0;
            InstallProvider(install);
        }

        /// <summary>
        /// Swap our manager in once the composite has a connection sub-device; until
        /// then (SimHub may still be composing it) every call retries.
        /// <paramref name="dropSubDevice"/> also removes the sub-device, Connection tab
        /// and all: see <see cref="LedDriverInjection.TakeOverConnectionDevice"/>.
        /// </summary>
        public void TakeOverConnection(Func<object> createManager, bool dropSubDevice)
        {
            if (ConnectionSwapAttempted) return;
            // The manager binds 9.12-era SimHub/BA63 members: never load it without them.
            if (!MozaBaseHapticsBridge.IsSupported) return;
            try
            {
                if (!(_linkedDevice() is CompositeDeviceInstance composite)) return;
                object? device = composite.Devices.FirstOrDefault(d => LedDriverInjection.IsConnectionDevice(d));
                if (device == null) return;
                ConnectionSwapAttempted = true;

                var manager = createManager();
                object? previous;
                if (dropSubDevice)
                    (device, previous) = LedDriverInjection.TakeOverConnectionDevice(composite, manager);
                else
                    previous = LedDriverInjection.SwapConnectionManager(device, manager);
                if (device == null || previous == null)
                {
                    MozaLog.Warn($"[AZOM] Could not take over the {_label} connection manager");
                    return;
                }
                _connectionDevice = device;
                ConnectionManager = manager;
                _originalConnectionManager = previous;
                MozaLog.Info($"[AZOM] Took over the {_label} device's connection manager"
                           + (dropSubDevice ? " and removed its Connection tab" : ""));
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not take over the {_label} connection sub-device: {ex.Message}");
            }
        }

        /// <summary>Restore SimHub's manager (if ours is still in) and forget both sub-devices.</summary>
        public void Release()
        {
            LedDriverInjection.RestoreConnectionManager(_connectionDevice, ConnectionManager, _originalConnectionManager);
            _connectionDevice = null;
            ConnectionManager = null;
            _originalConnectionManager = null;
            ConnectionSwapAttempted = false;
            MotorsDevice = null;
        }
    }
}
