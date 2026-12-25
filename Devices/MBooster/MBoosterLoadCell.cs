using System.Collections.Generic;

namespace Azom.Devices.MBooster
{
    public sealed class MBoosterLoadCellPreference
    {
        public bool Enabled { get; set; }
        public int Factor10000 { get; set; } = MBoosterLoadCell.DefaultFactor;
    }

    // Keep MaxThresholdKg in user units. Only profile values pass through this
    // conversion. Read-backs and Brake Fade override records are in device kg.
    internal static class MBoosterLoadCell
    {
        internal const int DefaultFactor = 9153;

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
            // Threshold scales only the load-cell channel. The pedal applies
            // Sensor Ratio separately, including zero weight in angle-only mode.
            if (kg <= 0 || role != MBoosterRole.Brake || preference?.Enabled != true) return kg;
            int factor = preference.Factor10000;
            return ValidFactor(factor) ? (float)(kg * (double)factor / 10000.0) : kg;
        }
    }
}
