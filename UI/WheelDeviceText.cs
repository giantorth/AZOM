using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Azom.Devices;
using Azom.Devices.Extensions;
using Azom.Resources;

namespace Azom.UI
{
    /// <summary>
    /// How the plugin's own UI names and identifies a wheel device while multiple wheels
    /// per model is on (docs/multi-wheel-same-model.md § Names).
    /// </summary>
    internal static class WheelDeviceText
    {
        /// <summary>"serial …A1B2" / "MCU UID …A1B2"; "" for none. The tail is masked
        /// in Streamer Mode.</summary>
        internal static string Identity(string? key, string? tail)
        {
            var shown = AzomPlugin.ScreenId(tail ?? "");
            if (WheelIdentity.IsSerial(key)) return string.Format(Strings.Label_WheelSerialFmt, shown);
            if (WheelIdentity.IsUid(key)) return string.Format(Strings.Label_WheelUidFmt, shown);
            return "";
        }

        /// <summary>"#2 · serial …A1B2" for the attached wheel; "" while it has none.</summary>
        internal static string Attached(AzomPlugin plugin)
        {
            var d = plugin.DetectionState;
            var device = plugin.GetCurrentWheelDevice();
            if (device == null || d == null) return "";
            var identity = Identity(d.WheelIdentityKey, d.WheelIdentityTail);
            var number = "#" + device.Number;
            return identity.Length == 0 ? number : number + " · " + identity;
        }

        /// <summary>
        /// Each wheel device's name in SimHub (the user's rename, else the definition's),
        /// for the devices SimHub has. UI thread. Empty when SimHub's device list can't be
        /// read.
        /// </summary>
        internal static Dictionary<WheelDeviceRef, string> SimHubNames(AzomPlugin plugin)
        {
            try { return ReadSimHubNames(plugin); }
            catch (Exception ex)
            {
                MozaLog.DebugIfChanged("wheel-device-names", $"[AZOM] SimHub device names unavailable: {ex.Message}");
                return new Dictionary<WheelDeviceRef, string>();
            }
        }

        /// <summary>A device's name from <paramref name="simHubNames"/>, else its
        /// definition name ("MOZA CS Pro #2").</summary>
        internal static string DeviceName(Dictionary<WheelDeviceRef, string> simHubNames, string prefix, int number)
        {
            var device = WheelDeviceRef.ForModel(prefix, number);
            if (device != null && simHubNames.TryGetValue(device, out var name) && !string.IsNullOrEmpty(name))
                return name;
            return DeviceDefinitionDeployer.WheelDeviceName(WheelModelInfo.GetFriendlyName(prefix), number);
        }

        // Out of line so a SimHub missing one of these members fails inside the caller's try.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Dictionary<WheelDeviceRef, string> ReadSimHubNames(AzomPlugin plugin)
        {
            var names = new Dictionary<WheelDeviceRef, string>();
            var dp = plugin.SimHubDevicesPlugin;
            if (dp == null) return names;
            foreach (var d in dp.DevicesPluginSettings.Devices)
            {
                var device = WheelDeviceRef.FromDeviceTypeId(d?.DeviceDescriptor?.DeviceTypeID);
                if (device == null || !device.IsModelSpecific || names.ContainsKey(device)) continue;
                names[device] = d!.MainDisplayName ?? d.DeviceDescriptor?.Name ?? "";
            }
            return names;
        }
    }
}
