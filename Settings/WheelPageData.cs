using System;
using System.Collections.Generic;
using System.Linq;

namespace Azom.Settings
{
    /// <summary>
    /// The per-wheel-page entries on <see cref="AzomPluginSettings"/> (every
    /// <c>Dictionary&lt;Guid, …&gt;</c> keyed by a wheel page GUID), so a new wheel device
    /// can start as a copy of the model's device, and a forgotten one can be cleared
    /// (docs/multi-wheel-same-model.md). The device profile store is handled separately
    /// (<c>DeviceProfileCoordinator.CloneWheelStore</c> / <c>RemoveWheelStore</c>).
    /// tests/simhub-interface checks every such dictionary is listed here or excluded.
    /// </summary>
    internal static class WheelPageData
    {
        private sealed class Entry
        {
            public readonly string Name;
            public readonly Action<AzomPluginSettings, Guid, Guid> Copy;
            public readonly Action<AzomPluginSettings, Guid> Remove;
            public readonly Func<AzomPluginSettings, IEnumerable<Guid>> Keys;

            public Entry(string name, Action<AzomPluginSettings, Guid, Guid> copy,
                Action<AzomPluginSettings, Guid> remove, Func<AzomPluginSettings, IEnumerable<Guid>> keys)
            {
                Name = name;
                Copy = copy;
                Remove = remove;
                Keys = keys;
            }
        }

        private static Entry For<T>(string name, Func<AzomPluginSettings, Dictionary<Guid, T>?> get,
            Action<AzomPluginSettings, Dictionary<Guid, T>> set, Func<T, T> clone) =>
            new Entry(name,
                (s, f, t) => set(s, CopyMissing(get(s), f, t, clone)),
                (s, g) => set(s, Without(get(s), g)),
                s => get(s)?.Keys ?? Enumerable.Empty<Guid>());

        private static readonly Entry[] Dictionaries =
        {
            For(nameof(AzomPluginSettings.WheelMzdashFolderByPageGuid),
                s => s.WheelMzdashFolderByPageGuid, (s, d) => s.WheelMzdashFolderByPageGuid = d, v => v),
            For(nameof(AzomPluginSettings.WheelTelemetryEnabledByPageGuid),
                s => s.WheelTelemetryEnabledByPageGuid, (s, d) => s.WheelTelemetryEnabledByPageGuid = d, v => v),
            For(nameof(AzomPluginSettings.WheelSleepByPageGuid),
                s => s.WheelSleepByPageGuid, (s, d) => s.WheelSleepByPageGuid = d, v => v.Clone()),
            For(nameof(AzomPluginSettings.WheelIdleByPageGuid),
                s => s.WheelIdleByPageGuid, (s, d) => s.WheelIdleByPageGuid = d, v => v.Clone()),
            For(nameof(AzomPluginSettings.WheelMultiDialByPageGuid),
                s => s.WheelMultiDialByPageGuid, (s, d) => s.WheelMultiDialByPageGuid = d, v => v.Clone()),
            For(nameof(AzomPluginSettings.WheelNaturalInertiaByPageGuid),
                s => s.WheelNaturalInertiaByPageGuid, (s, d) => s.WheelNaturalInertiaByPageGuid = d, v => v),
            For(nameof(AzomPluginSettings.WheelGlobalLedByPageGuid),
                s => s.WheelGlobalLedByPageGuid, (s, d) => s.WheelGlobalLedByPageGuid = d, v => v.Clone()),
            For(nameof(AzomPluginSettings.Fsr1ActiveDashboardByWheelGuid),
                s => s.Fsr1ActiveDashboardByWheelGuid, (s, d) => s.Fsr1ActiveDashboardByWheelGuid = d, v => v),
            For(nameof(AzomPluginSettings.IdleDashboardByPageGuid),
                s => s.IdleDashboardByPageGuid, (s, d) => s.IdleDashboardByPageGuid = d, v => v),
            For(nameof(AzomPluginSettings.IdleDashboardIndexByPageGuid),
                s => s.IdleDashboardIndexByPageGuid, (s, d) => s.IdleDashboardIndexByPageGuid = d, v => v),
            For(nameof(AzomPluginSettings.IdleDashboardWhenNotDrivingByPageGuid),
                s => s.IdleDashboardWhenNotDrivingByPageGuid, (s, d) => s.IdleDashboardWhenNotDrivingByPageGuid = d, v => v),
        };

        /// <summary>GUID-keyed dictionaries that aren't wheel pages.</summary>
        private static readonly string[] Excluded =
        {
            nameof(AzomPluginSettings.Cm1ActiveDashboardByGuid),
        };

        internal static IEnumerable<string> ClonedNames => Dictionaries.Select(d => d.Name);

        internal static IEnumerable<string> ExcludedNames => Excluded;

        /// <summary>
        /// Copy every per-page entry <paramref name="from"/> has and <paramref name="to"/>
        /// lacks. Absent stays absent ("no opinion"); an entry <paramref name="to"/> already
        /// has is kept. Copy-on-write: the save debounce serializes these dicts off-thread.
        /// </summary>
        internal static void CopyMissing(AzomPluginSettings settings, Guid from, Guid to)
        {
            if (settings == null || from == to) return;
            foreach (var d in Dictionaries)
                d.Copy(settings, from, to);
        }

        /// <summary>Drop every per-page entry of <paramref name="page"/>. Copy-on-write.</summary>
        internal static void Remove(AzomPluginSettings settings, Guid page)
        {
            if (settings == null) return;
            foreach (var d in Dictionaries)
                d.Remove(settings, page);
        }

        /// <summary>Every page GUID any per-page dictionary holds.</summary>
        internal static HashSet<Guid> Pages(AzomPluginSettings settings)
        {
            var pages = new HashSet<Guid>();
            if (settings == null) return pages;
            foreach (var d in Dictionaries)
                pages.UnionWith(d.Keys(settings));
            return pages;
        }

        private static Dictionary<Guid, T> CopyMissing<T>(Dictionary<Guid, T>? dict, Guid from, Guid to, Func<T, T> clone)
        {
            if (dict == null || !dict.TryGetValue(from, out var value) || dict.ContainsKey(to)) return dict!;
            return new Dictionary<Guid, T>(dict) { [to] = value == null ? value : clone(value) };
        }

        private static Dictionary<Guid, T> Without<T>(Dictionary<Guid, T>? dict, Guid page)
        {
            if (dict == null || !dict.ContainsKey(page)) return dict!;
            var next = new Dictionary<Guid, T>(dict);
            next.Remove(page);
            return next;
        }
    }
}
