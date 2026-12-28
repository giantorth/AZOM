using System.Collections.Generic;

namespace Azom.Devices.MBooster
{
    public sealed class MBoosterLoadCellPreference
    {
        public bool Enabled { get; set; }
        /// <summary>Device/nominal threshold × 10000; 0 = not calibrated.</summary>
        public int Factor10000 { get; set; }
    }

    // Keep MaxThresholdKg in user units. Only profile values pass through this
    // conversion. Read-backs and Brake Fade override records are in device kg.
    internal static class MBoosterLoadCell
    {
        internal const float MaxKg = 200f;
        internal const int Unity = 10000;

        internal static bool ValidFactor(int value) => value >= 5000 && value <= 10000;

        internal static MBoosterLoadCellPreference? Find(
            IReadOnlyDictionary<string, MBoosterLoadCellPreference>? map, string? serial)
        {
            if (string.IsNullOrWhiteSpace(serial) || map == null || !map.TryGetValue(serial!, out var saved))
                return null;
            return saved != null && ValidFactor(saved.Factor10000) ? saved : null;
        }

        internal static float DeviceKg(IMBoosterPedalConfig? cfg, MBoosterRole role, MBoosterLoadCellPreference? preference)
        {
            if (cfg == null) return -1;
            float kg = cfg.MaxThresholdKg;
            return kg <= 0 ? kg : (float)(kg * Factor(role, preference));
        }

        // Threshold scales only the load-cell channel. The pedal applies
        // Sensor Ratio separately, including zero weight in angle-only mode.
        internal static double Factor(MBoosterRole role, MBoosterLoadCellPreference? preference) =>
            role == MBoosterRole.Brake && preference?.Enabled == true && ValidFactor(preference.Factor10000)
                ? preference.Factor10000 / (double)Unity : 1;

        /// <summary>Inverse of <see cref="DeviceKg"/>: a register's kg in user units.</summary>
        internal static float NominalKg(float deviceKg, double factor) =>
            deviceKg <= 0 ? deviceKg : (float)System.Math.Min(MaxKg, deviceKg / factor);
    }
}
