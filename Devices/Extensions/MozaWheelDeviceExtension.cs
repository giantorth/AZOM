using System;
using System.Collections.Generic;
using System.Reflection;
using System.Windows.Controls;
using GameReaderCommon;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;
using SimHub.Plugins.Devices;
using SimHub.Plugins.Devices.DeviceExtensions;
using SimHub.Plugins.OutputPlugins.GraphicalDash.LedModules;
using Azom.Devices.Led;
using Azom.Devices.Ui;
using Azom.Resources;

namespace Azom.Devices.Extensions
{
    /// <summary>
    /// SimHub device extension for MOZA wheels.
    /// Injects a fake LED device driver so SimHub's effects UI works,
    /// then bridges computed LED colors to MOZA hardware via the plugin's serial protocol.
    /// Also provides per-game profile persistence through GetSettings()/SetSettings().
    /// </summary>
    internal class MozaWheelDeviceExtension : MozaLedDeviceExtensionBase<MozaLedDeviceManager>
    {
        private MozaWheelExtensionSettings _settings = new MozaWheelExtensionSettings();
        // Last applied button count, used to detect when the source-of-truth
        // WheelModelInfo has changed and a fresh apply is needed. -1 = never
        // applied. Replaces a prior bool latch that one-shot-set the count
        // from whatever wheel happened to be attached during the first
        // injection, then never updated — produced cross-wheel-extension
        // pollution: the KS extension would latch with the W17's 8-button
        // count if the W17 happened to be attached at that moment, and a
        // later hot-swap to a KS left the SimHub effects pipeline pushing
        // 8 button updates to a 10-button wheel.
        private int _lastAppliedButtonsCount = -1;
        private int _lastAppliedEncodersCount = -1;

        /// <summary>
        /// Wheel device resolved from the DeviceTypeID. Null = unknown device (won't
        /// connect). Empty prefix = generic (any wheel).
        /// </summary>
        private WheelDeviceRef? _device;

        public override string ExtentionTabTitle => Strings.TabHeader_Configuration;

        public override void Init(PluginManager pluginManager)
        {
            // Resolve which wheel device this device instance represents
            var typeId = LinkedDevice.DeviceDescriptor.DeviceTypeID ?? "";
            _device = WheelDeviceRef.FromDeviceTypeId(typeId);

            MozaLog.Debug(
                $"[AZOM] WheelDeviceExtension Init — DeviceTypeID={typeId}, device={_device?.ToString() ?? "(null)"}");

            // Injection is deferred to DataUpdate() — calling it here would run before
            // LedModuleDevice.SetSettings(), causing a KeyNotFoundException in that call.

            AzomPlugin.DeviceExtensionActive = true;
            AzomPlugin.WheelDeviceExtensionStarted(_device);

            // Report active only when the attached wheel is this device (not while
            // device 1 stands in for another of the model's devices).
            pluginManager.AttachDelegate(
                LinkedDevice.DeviceDescriptor.Name + "_MozaWheelActive",
                this.GetType(),
                () => LedDriver?.IsAttached() ?? false);
        }

        protected override string LogLabel => "wheel";

        protected override MozaLedDeviceManager CreateDriver() => new MozaLedDeviceManager { ExpectedDevice = _device };

        // Button / knob LED counts are THIS extension's model (resolved from
        // DeviceTypeID), not whichever wheel happens to be attached. See ResolveModelInfo().
        protected override void OnInjected(LedModuleDevice lmd)
        {
            var modelInfoNow = ResolveModelInfo();
            if (modelInfoNow != null)
                ApplyCounts(lmd.ledModuleSettings, modelInfoNow);
            AzomPlugin.DeviceExtensionActive = true;
        }

        public override void End(PluginManager pluginManager)
        {
            pluginManager.DetachDelegate(
                LinkedDevice.DeviceDescriptor.Name + "_MozaWheelActive",
                this.GetType());

            AzomPlugin.DeviceExtensionActive = false;
            AzomPlugin.WheelDeviceExtensionEnded(_device);
            MozaLog.Debug("[AZOM] Device extension ended");

            // Restore SimHub's original driver, then drop ours from the registry so
            // neither is retained after the device detaches; a re-attach re-injects.
            RestoreLedDriver();
        }

        public override void DataUpdate(PluginManager pluginManager, ref GameData data)
        {
            // LED forwarding happens in MozaLedDeviceManager.Display() — SimHub calls
            // it directly as part of its LED pipeline.
            base.DataUpdate(pluginManager, ref data);

            // Re-apply counts whenever the resolved WheelModelInfo's layout
            // changes. For known-model extensions the resolved info is fixed
            // (so this is at most a single apply per session). For generic /
            // __old__ extensions the resolved info changes with the currently
            // attached wheel, so this loop handles wheel hot-swap re-binding
            // without a separate watchdog.
            if (LedDriver != null)
            {
                var modelInfo = ResolveModelInfo();
                if (modelInfo != null
                    && (_lastAppliedButtonsCount != modelInfo.ButtonLedCount
                        || _lastAppliedEncodersCount != modelInfo.KnobCount))
                {
                    foreach (var instance in LinkedDevice.GetInstances())
                    {
                        if (instance is LedModuleDevice lmd && lmd.ledModuleSettings != null)
                        {
                            ApplyCounts(lmd.ledModuleSettings, modelInfo);
                            break;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Pick the right <see cref="WheelModelInfo"/> for this extension:
        /// for known-model extensions (DeviceTypeID resolves to a wheel
        /// prefix in <see cref="WheelModelInfo.KnownModels"/>) resolve
        /// statically from the prefix so the per-model extension always
        /// reflects ITS model's layout regardless of which wheel is
        /// currently attached. For generic / <c>__old__</c> extensions
        /// (prefix is null, empty, or the old-protocol marker), defer to
        /// the plugin's currently-detected wheel — that's the only signal
        /// we have for those device types.
        /// </summary>
        private WheelModelInfo? ResolveModelInfo()
        {
            if (_device != null && _device.IsModelSpecific)
            {
                var info = WheelModelInfo.FromModelName(_device.Prefix);
                // FromModelName returns Default for unrecognized prefixes —
                // treat that as "no static match" and fall through to the
                // plugin's runtime info so we still get a reasonable layout.
                if (!ReferenceEquals(info, WheelModelInfo.Default))
                    return info;
            }
            return AzomPlugin.Instance?.WheelModelInfo;
        }

        /// <summary>
        /// Apply ButtonsCount + EncodersCount to the LedModuleSettings and
        /// stamp the per-extension trackers so DataUpdate can detect later
        /// changes (only meaningful for the deferred-resolution case where
        /// the plugin's WheelModelInfo can change across a wheel hot-swap).
        /// </summary>
        private void ApplyCounts(LedModuleSettings lmd, WheelModelInfo modelInfo)
        {
            lmd.ButtonsCount = modelInfo.ButtonLedCount;
            if (modelInfo.KnobCount > 0)
                SetEncodersCount(lmd, modelInfo.KnobCount);
            _lastAppliedButtonsCount = modelInfo.ButtonLedCount;
            _lastAppliedEncodersCount = modelInfo.KnobCount;
            MozaLog.Debug(
                $"[AZOM] Set ButtonsCount={modelInfo.ButtonLedCount}, " +
                $"EncodersCount={modelInfo.KnobCount} for " +
                $"{_device?.ToString() ?? "(generic)"}");
        }

        public override void LoadDefaultSettings()
        {
            _settings = new MozaWheelExtensionSettings();
            CaptureFromPlugin();
        }

        public override JToken GetSettings()
        {
            CaptureFromPlugin();
            return JToken.FromObject(_settings);
        }

        // Mirror this page's own wheel profile into the device JSON.
        private void CaptureFromPlugin()
        {
            var plugin = AzomPlugin.Instance;
            var settings = plugin?.Settings;
            if (plugin == null || settings == null) return;
            var dp = plugin.DeviceProfiles;
            var g = dp?.WheelPageGuidFor(_device);
            var profile = g.HasValue ? dp!.WheelStore(g.Value, seed: false)?.CurrentProfile : null;
            _settings.CaptureFromCurrent(settings, plugin.Data, profile, _device, g);
        }

        public override void SetSettings(JToken settings, bool isDefault)
        {
            _settings = settings.ToObject<MozaWheelExtensionSettings>() ?? new MozaWheelExtensionSettings();

            if (!isDefault)
            {
                var plugin = AzomPlugin.Instance;
                if (plugin != null)
                    plugin.HardwareApplier.ApplyWheelExtensionSettings(_settings, _device);
            }
        }

        public override Control CreateSettingControl()
        {
            return new MozaWheelSettingsControl { WheelDevice = _device };
        }

        public override IEnumerable<DynamicButtonAction> GetDynamicButtonActions()
        {
            yield break;
        }

        /// <summary>
        /// Set EncodersCount via reflection — property is private in SimHub's LedModuleSettings.
        /// </summary>
        private static void SetEncodersCount(LedModuleSettings settings, int count)
        {
            try
            {
                var prop = typeof(LedModuleSettings).GetProperty(
                    "EncodersCount",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                prop?.SetValue(settings, count);
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not set EncodersCount: {ex.Message}");
            }
        }
    }
}
