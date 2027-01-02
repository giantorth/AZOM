using System;
using System.Collections.Generic;
using System.Linq;

namespace Azom.Settings
{
    /// <summary>
    /// The per-wheel-page settings (<see cref="DevicePageSettings"/>) a new wheel device
    /// starts with as a copy of the model's device, and that a forgotten one drops
    /// (docs/multi-wheel-same-model.md). The device profile store is handled separately
    /// (<c>DeviceProfileCoordinator.CloneWheelStore</c> / <c>RemoveWheelStore</c>).
    /// tests/simhub-interface checks every DevicePageSettings member is listed here or excluded.
    /// </summary>
    internal static class WheelPageData
    {
        // Fill-only: a member the new device already has is kept.
        private static readonly (string Name, Action<DevicePageSettings, DevicePageSettings> CopyMissing)[] Cloned =
        {
            (nameof(DevicePageSettings.MzdashFolder), (f, t) => t.MzdashFolder ??= f.MzdashFolder),
            (nameof(DevicePageSettings.TelemetryEnabled), (f, t) => t.TelemetryEnabled ??= f.TelemetryEnabled),
            (nameof(DevicePageSettings.Sleep), (f, t) => t.Sleep ??= f.Sleep?.Clone()),
            (nameof(DevicePageSettings.Idle), (f, t) => t.Idle ??= f.Idle?.Clone()),
            (nameof(DevicePageSettings.MultiDial), (f, t) => t.MultiDial ??= f.MultiDial?.Clone()),
            (nameof(DevicePageSettings.NaturalInertia), (f, t) => t.NaturalInertia ??= f.NaturalInertia),
            (nameof(DevicePageSettings.GlobalLed), (f, t) => t.GlobalLed ??= f.GlobalLed?.Clone()),
            (nameof(DevicePageSettings.Fsr1ActiveDashboard), (f, t) => t.Fsr1ActiveDashboard ??= f.Fsr1ActiveDashboard),
            (nameof(DevicePageSettings.IdleDashboard), (f, t) => t.IdleDashboard ??= f.IdleDashboard),
            (nameof(DevicePageSettings.IdleDashboardIndex), (f, t) => t.IdleDashboardIndex ??= f.IdleDashboardIndex),
            (nameof(DevicePageSettings.IdleDashboardWhenNotDriving),
                (f, t) => t.IdleDashboardWhenNotDriving ??= f.IdleDashboardWhenNotDriving),
            (nameof(DevicePageSettings.SaveOnDeviceChanges), (f, t) => t.SaveOnDeviceChanges ??= f.SaveOnDeviceChanges),
            (nameof(DevicePageSettings.ScreenBrightness), (f, t) => t.ScreenBrightness ??= f.ScreenBrightness),
            (nameof(DevicePageSettings.ScreenStandbyMin), (f, t) => t.ScreenStandbyMin ??= f.ScreenStandbyMin),
        };

        /// <summary>Members that aren't wheel settings, or belong to the device instance.</summary>
        private static readonly string[] Excluded =
        {
            nameof(DevicePageSettings.BaseAmbient),
            nameof(DevicePageSettings.Cm1ActiveDashboard),
            nameof(DevicePageSettings.ExtensionDrained),
        };

        internal static IEnumerable<string> ClonedNames => Cloned.Select(c => c.Name);

        internal static IEnumerable<string> ExcludedNames => Excluded;

        /// <summary>
        /// Copy every per-page setting <paramref name="from"/> has and <paramref name="to"/>
        /// lacks. Absent stays absent ("no opinion"); a setting <paramref name="to"/> already
        /// has is kept.
        /// </summary>
        internal static void CopyMissing(AzomPluginSettings settings, Guid from, Guid to)
        {
            if (settings == null || from == to) return;
            var source = settings.Page(from);
            if (source == null || source.IsEmpty) return;
            settings.EditPage(to, target =>
            {
                foreach (var c in Cloned) c.CopyMissing(source, target);
            });
        }

        /// <summary>Drop every per-page setting of <paramref name="page"/>.</summary>
        internal static void Remove(AzomPluginSettings settings, Guid page) => settings?.RemovePage(page);

        /// <summary>Every page GUID holding a per-page setting.</summary>
        internal static HashSet<Guid> Pages(AzomPluginSettings settings)
        {
            var pages = new HashSet<Guid>();
            if (settings == null) return pages;
            foreach (var kv in settings.DevicePages)
                if (!kv.Value.IsEmpty) pages.Add(kv.Key);
            return pages;
        }
    }
}
