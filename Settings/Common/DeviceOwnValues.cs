using System;
using System.Collections.Generic;

namespace Azom.Settings
{
    /// <summary>
    /// The values each device held when AZOM first read them, per profile list
    /// (<see cref="AzomPluginSettings.DeviceOwnValues"/>). They fill what a profile leaves
    /// unset, so a switch always writes every setting. The first reading stays: later ones
    /// only repeat what a profile wrote.
    /// </summary>
    internal sealed class DeviceOwnValues
    {
        private readonly Func<AzomPluginSettings?> _settings;
        private readonly object _lock = new object();

        internal DeviceOwnValues(Func<AzomPluginSettings?> settings) => _settings = settings;

        internal static string KeyOf(DeviceProfileKind kind, Guid page) =>
            kind == DeviceProfileKind.Base ? $"base:{page:N}" : kind.ToString().ToLowerInvariant();

        internal int? Get(string device, string setting)
        {
            var all = _settings()?.DeviceOwnValues;
            return all != null && all.TryGetValue(device, out var held) && held != null
                && held.TryGetValue(setting, out int v) ? v : (int?)null;
        }

        /// <summary>Drop a device's readings, so the next unit's are taken. Returns the undo.</summary>
        internal Action Forget(string device)
        {
            Dictionary<string, int>? held = null;
            void Put(Dictionary<string, int>? values)
            {
                lock (_lock)
                {
                    var settings = _settings();
                    if (settings == null) return;
                    var all = new Dictionary<string, Dictionary<string, int>>(
                        settings.DeviceOwnValues ?? new Dictionary<string, Dictionary<string, int>>());
                    if (values != null) all[device] = values;
                    else if (all.TryGetValue(device, out held)) all.Remove(device);
                    settings.DeviceOwnValues = all;
                }
            }
            Put(null);
            return () => { if (held != null) Put(held); };
        }

        /// <summary>Record a reading. True when it is the first for this setting.</summary>
        internal bool Note(string device, string setting, int value)
        {
            if (Get(device, setting).HasValue) return false;
            lock (_lock)
            {
                var settings = _settings();
                if (settings == null || Get(device, setting).HasValue) return false;
                // COW: the save debounce serializes this off-thread.
                var all = new Dictionary<string, Dictionary<string, int>>(
                    settings.DeviceOwnValues ?? new Dictionary<string, Dictionary<string, int>>());
                all[device] = all.TryGetValue(device, out var held) && held != null
                    ? new Dictionary<string, int>(held) { [setting] = value }
                    : new Dictionary<string, int> { [setting] = value };
                settings.DeviceOwnValues = all;
                return true;
            }
        }
    }
}
