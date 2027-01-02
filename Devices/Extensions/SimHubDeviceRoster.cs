using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;

namespace Azom.Devices.Extensions
{
    /// <summary>One device instance SimHub has saved settings for.</summary>
    internal sealed class SimHubDeviceEntry
    {
        public string InstanceId = "";
        public string DeviceTypeId = "";
        public JObject Document = new JObject();
    }

    /// <summary>
    /// Read-only walk of SimHub's saved device instances
    /// (<c>PluginsData\Common\Devices\{InstanceId}\settings.json</c>). Includes
    /// devices that are added but not connected, and orphaned ones whose definition
    /// is gone — SimHub only deletes the folder when the user removes the device.
    /// Never writes; unreadable entries are skipped.
    /// </summary>
    internal static class SimHubDeviceRoster
    {
        private static string Root => Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory, "PluginsData", "Common", "Devices");

        public static IEnumerable<SimHubDeviceEntry> Enumerate()
        {
            var root = Root;
            if (!Directory.Exists(root)) yield break;

            foreach (var dir in Directory.GetDirectories(root))
            {
                // SimHub keeps rolling copies of index.json under _Backups.
                var folder = Path.GetFileName(dir);
                if (folder.StartsWith("_", StringComparison.Ordinal)) continue;

                var doc = ReadSettings(dir);
                var typeId = doc?["DeviceTypeID"]?.Value<string>() ?? "";
                if (typeId.Length == 0) continue;

                yield return new SimHubDeviceEntry { InstanceId = folder, DeviceTypeId = typeId, Document = doc! };
            }
        }

        /// <summary>One instance's saved settings.json as SimHub last wrote it, or null.</summary>
        public static JObject? Read(Guid instanceId) => ReadSettings(Path.Combine(Root, instanceId.ToString()));

        private static JObject? ReadSettings(string dir)
        {
            var path = Path.Combine(dir, "settings.json");
            if (!File.Exists(path)) return null;
            try { return JObject.Parse(File.ReadAllText(path)); }
            catch (Exception ex)
            {
                MozaLog.Debug($"[AZOM] Skipping unreadable device settings '{Path.GetFileName(dir)}': {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Pull one composite section out of a device's saved Settings node.
        ///
        /// CompositeDeviceInstance.GetSettings writes { "&lt;CompositeCode&gt;": … } per
        /// sub-device, but a device added as a standalone root serialises its own
        /// settings directly. Both shapes exist, so probe for the named child and
        /// fall back to the node itself — validated by <paramref name="requiredChild"/>
        /// so a wrong-shaped blob is rejected rather than handed to SetSettings.
        /// </summary>
        public static JToken? Section(JToken? settings, string compositeCode, string? requiredChild)
        {
            if (!(settings is JObject obj)) return null;

            var section = obj[compositeCode] ?? settings;
            if (!(section is JObject sectionObj) || !sectionObj.HasValues) return null;
            if (requiredChild != null && sectionObj[requiredChild] == null) return null;
            return section;
        }
    }
}
