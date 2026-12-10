using System;
using System.Linq;
using System.Windows.Controls;
using GameReaderCommon;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;
using SimHub.Plugins.Devices;
using SimHub.Plugins.Devices.DeviceExtensions;
using Azom.Devices.Haptics;
using Azom.Devices.Led;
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
        private const int ProviderInstallEveryNFrames = 60;
        private int _providerInstallTick = ProviderInstallEveryNFrames;

        // Set once a connection sub-device was found and the takeover tried.
        private bool _connectionSwapAttempted;
        private bool _registeredActive;

        private object? _motorsDevice;
        private object? _connectionDevice;
        private MozaHapticsConnectionManager? _connectionManager;
        private object? _originalConnectionManager;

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

        /// <summary>See <see cref="LedDriverInjection.TakeOverConnectionDevice"/>.
        /// Retried from DataUpdate for a composite that wasn't finished at Init.</summary>
        private void TakeOverConnectionSubDevice()
        {
            if (_connectionSwapAttempted) return;
            // The manager binds 9.12-era SimHub/BA63 members.
            if (!MozaMBoosterHapticsBridge.IsSupported) return;
            try
            {
                if (!(LinkedDevice is CompositeDeviceInstance composite)
                    || !composite.Devices.Any(d => LedDriverInjection.IsConnectionDevice(d)))
                    return;
                _connectionSwapAttempted = true;

                var manager = (MozaHapticsConnectionManager)MozaMBoosterHapticsBridge.CreateConnectionManager();
                var (device, previous) = LedDriverInjection.TakeOverConnectionDevice(LinkedDevice, manager);
                if (device == null)
                {
                    MozaLog.Warn("[AZOM] Could not take over the mBooster connection manager");
                    return;
                }
                _connectionDevice = device;
                _connectionManager = manager;
                _originalConnectionManager = previous;
                MozaLog.Info("[AZOM] Took over the mBooster device's connection manager and removed its Connection tab");
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not take over the mBooster connection sub-device: {ex.Message}");
            }
        }

        private void TryInstallProvider()
        {
            try
            {
                if (_motorsDevice == null)
                    _motorsDevice = FindMotorsDevice();
                if (_motorsDevice == null) return;

                MozaMBoosterHapticsBridge.TryInstallChannelsProvider(_motorsDevice);
            }
            catch (Exception ex)
            {
                MozaLog.Debug($"[AZOM] mBooster provider install skipped: {ex.Message}");
            }
        }

        private object? FindMotorsDevice()
        {
            try
            {
                foreach (var instance in LinkedDevice.GetInstances())
                {
                    if (MozaBaseHapticsBridge.IsMotorsDeviceExtension(instance))
                        return instance;
                }
            }
            catch (Exception ex)
            {
                MozaLog.Debug($"[AZOM] Could not locate the mBooster Haptics sub-device: {ex.Message}");
            }
            return null;
        }

        public override void DataUpdate(PluginManager pluginManager, ref GameData data)
        {
            TakeOverConnectionSubDevice();

            if (++_providerInstallTick >= ProviderInstallEveryNFrames)
            {
                _providerInstallTick = 0;
                TryInstallProvider();
            }
        }

        public override void End(PluginManager pluginManager)
        {
            LedDriverInjection.RestoreConnectionManager(
                _connectionDevice, _connectionManager, _originalConnectionManager);
            _connectionDevice = null;
            _connectionManager = null;
            _originalConnectionManager = null;
            _connectionSwapAttempted = false;
            _motorsDevice = null;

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
