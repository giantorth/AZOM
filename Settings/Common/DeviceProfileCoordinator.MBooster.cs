using System;
using System.Collections.Generic;
using System.Linq;
using Azom.Devices.MBooster;
using Newtonsoft.Json.Linq;

namespace Azom.Settings
{
    // The units in the mBooster list: every profile holds each unit's settings under its key.
    internal sealed partial class DeviceProfileCoordinator
    {
        /// <summary>The settings key of a unit: what its entry in the current profile is under.</summary>
        internal string? MBoosterKey(MBoosterDeviceController c)
        {
            var own = _plugin.GetOrCreateMBoosterSettings(c.Identity);
            lock (_plugin.MBoosterSettingsLock)
                return MBoosterProfile?.MBoosterSettings.FirstOrDefault(kv => ReferenceEquals(kv.Value, own)).Key;
        }

        /// <summary>The connected units, then every other one a profile has settings for.
        /// Lanes of ordinary pedals behind a base have none of their own.</summary>
        internal List<(string Key, MBoosterDeviceController? Connected)> MBoosterUnits()
        {
            var units = new List<(string Key, MBoosterDeviceController? Connected)>();
            bool Has(string key) => units.Any(u => string.Equals(u.Key, key, StringComparison.OrdinalIgnoreCase));
            foreach (var c in _plugin.MBoosterRegistry?.Devices ?? (IReadOnlyList<MBoosterDeviceController>)Array.Empty<MBoosterDeviceController>())
                if (c.IsConnected && MBoosterKey(c) is string key && !Has(key)) units.Add((key, c));

            var blank = JToken.FromObject(new MBoosterDeviceSettings());
            lock (_plugin.MBoosterSettingsLock)
                foreach (var key in (Store(DeviceProfileKind.MBooster)?.All.OfType<IMBoosterSettingsHolder>() ?? Enumerable.Empty<IMBoosterSettingsHolder>())
                             .SelectMany(p => p.MBoosterSettings)
                             .Where(kv => kv.Value != null && !kv.Key.StartsWith("routedpedals:", StringComparison.OrdinalIgnoreCase) && !Has(kv.Key)
                                 && !JToken.DeepEquals(blank, JToken.FromObject(kv.Value)))
                             .Select(kv => kv.Key).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList())
                    if (!Has(key)) units.Add((key, null));
            return units;
        }

        /// <summary>Delete what is stored for one mBooster, with other units in the list: its
        /// settings in every profile and what AZOM remembers of it. Returns the undo. UI thread.</summary>
        internal Action DeleteMBooster(string key)
        {
            var s = _plugin.Settings;
            var undo = new List<Action>();
            void Take<T>(Func<Dictionary<string, T>?> get, Action<Dictionary<string, T>> set, string at)
            {
                if (get() is not { } old || !old.TryGetValue(at, out var held)) return;
                var left = new Dictionary<string, T>(old, old.Comparer);
                left.Remove(at);
                set(left);
                undo.Add(() => set(new Dictionary<string, T>(get() ?? left, old.Comparer) { [at] = held }));
            }
            lock (_plugin.MBoosterSettingsLock)
            {
                foreach (var p in _plugin.AllMBoosterSettingsHolders()) Take(() => p.MBoosterSettings, v => p.MBoosterSettings = v, key);
                Take(() => s.MBoosterKnownPedals, v => s.MBoosterKnownPedals = v, key);
                Take(() => s.MBoosterKnownChainRoles, v => s.MBoosterKnownChainRoles = v, key);
                Take(() => s.MBoosterKnownPedalTypes, v => s.MBoosterKnownPedalTypes = v, key);
                Take(() => s.MBoosterKnownAxes, v => s.MBoosterKnownAxes = v, key);
                Take(() => s.MBoosterSleepMinutes, v => s.MBoosterSleepMinutes = v, key);
                Take(() => s.MBoosterLoadCells, v => s.MBoosterLoadCells = v, key.StartsWith("mbooster:", StringComparison.OrdinalIgnoreCase) ? key.Substring(9) : key);
            }
            MozaLog.Info($"[AZOM] Deleted every setting of mBooster {MBoosterDeviceController.ShortIdentity(key)}");
            return () =>
            {
                lock (_plugin.MBoosterSettingsLock)
                    for (int i = undo.Count - 1; i >= 0; i--) undo[i]();
                RaiseChanged();
            };
        }
    }
}
