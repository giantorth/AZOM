using System;
using System.Collections.Generic;

namespace Azom.Settings
{
    /// <summary>Which kind of device page a profile store belongs to.</summary>
    public enum DeviceProfileKind
    {
        Wheel = 0,
        Base = 1,
        Dash = 2,
        Fcs = 3,
        MBooster = 4,
        Pedals = 5,
        Handbrake = 6,
        Hgp = 7,
        Sgp = 8,
        Ab9 = 9,
        PedalHaptics = 10,
        Motion = 11,
        Stalks = 12,
    }

    /// <summary>
    /// Every device page's own profile store, keyed by the page GUID (wheel / base:
    /// the model's registry GUID; dash: <c>AzomPlugin.Cm2PageGuid</c> /
    /// <c>AzomPlugin.Cm1PageGuid</c>). Serialized inside <see cref="AzomPluginSettings"/>
    /// so a migration and its sentinel land in one save. A device with no model of its
    /// own (pedals, shifters, ...) has one list per rig.
    ///
    /// The dicts are copy-on-write: the save debounce serializes them off-thread, so
    /// a new store is added by swapping in a new dict (see <c>DeviceProfileCoordinator</c>),
    /// never by mutating in place.
    /// </summary>
    public sealed class DeviceProfileRegistry
    {
        public Dictionary<Guid, MozaWheelProfileStore> Wheels { get; set; }
            = new Dictionary<Guid, MozaWheelProfileStore>();

        public Dictionary<Guid, MozaBaseDeviceProfileStore> Bases { get; set; }
            = new Dictionary<Guid, MozaBaseDeviceProfileStore>();

        public Dictionary<Guid, MozaDashProfileStore> Dashes { get; set; }
            = new Dictionary<Guid, MozaDashProfileStore>();

        public Dictionary<Guid, MozaFcsDeviceProfileStore> Fcs { get; set; }
            = new Dictionary<Guid, MozaFcsDeviceProfileStore>();

        public Dictionary<Guid, MozaMBoosterDeviceProfileStore> MBoosters { get; set; }
            = new Dictionary<Guid, MozaMBoosterDeviceProfileStore>();

        // Null only before DeviceProfileMigration.SplitMain.
        public MozaPedalsProfileStore? Pedals { get; set; }
        public MozaHandbrakeProfileStore? Handbrake { get; set; }
        public MozaHgpProfileStore? Hgp { get; set; }
        public MozaSgpProfileStore? Sgp { get; set; }
        public MozaAb9ProfileStore? Ab9 { get; set; }
        public MozaPedalHapticsProfileStore? PedalHaptics { get; set; }
        public MozaMotionProfileStore? Motion { get; set; }
        public MozaStalksProfileStore? Stalks { get; set; }
    }

    /// <summary>Deep-copy helpers shared by the device profiles and the migration.</summary>
    internal static class DeviceProfileCopy
    {
        internal static int[]? Arr(int[]? a) => a != null ? (int[])a.Clone() : null;

        /// <summary>Per-unit mBooster settings, each entry cloned.</summary>
        internal static Dictionary<string, Devices.MBooster.MBoosterDeviceSettings> MBooster(
            Dictionary<string, Devices.MBooster.MBoosterDeviceSettings>? src)
        {
            var dst = new Dictionary<string, Devices.MBooster.MBoosterDeviceSettings>(StringComparer.OrdinalIgnoreCase);
            if (src == null) return dst;
            foreach (var kv in src)
                if (kv.Value != null) dst[kv.Key] = kv.Value.Clone();
            return dst;
        }

        internal static Dictionary<string, Dictionary<string, string>> Mappings(
            Dictionary<string, Dictionary<string, string>>? src)
        {
            var dst = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            if (src == null) return dst;
            foreach (var kv in src)
                if (kv.Value != null)
                    dst[kv.Key] = new Dictionary<string, string>(kv.Value, StringComparer.OrdinalIgnoreCase);
            return dst;
        }

        internal static Dictionary<string, Fsr1FieldMapping> FieldMap(Dictionary<string, Fsr1FieldMapping>? src)
        {
            var dst = new Dictionary<string, Fsr1FieldMapping>(StringComparer.OrdinalIgnoreCase);
            if (src == null) return dst;
            foreach (var kv in src)
                if (kv.Value != null) dst[kv.Key] = kv.Value.Clone();
            return dst;
        }

        internal static Dictionary<string, Dictionary<string, Fsr1FieldMapping>> Fsr1(
            Dictionary<string, Dictionary<string, Fsr1FieldMapping>>? src)
        {
            var dst = new Dictionary<string, Dictionary<string, Fsr1FieldMapping>>(StringComparer.OrdinalIgnoreCase);
            if (src == null) return dst;
            foreach (var kv in src)
                if (kv.Value != null) dst[kv.Key] = FieldMap(kv.Value);
            return dst;
        }
    }
}
