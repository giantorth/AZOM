namespace Azom.Devices.MBooster
{
    public sealed class MBoosterLoadCellPreference
    {
        public bool Enabled { get; set; }
        public int Factor10000 { get; set; } = MBoosterLoadCell.DefaultFactor;

        internal static MBoosterLoadCellPreference FromProfile(IMBoosterPedalConfig cfg) =>
            new MBoosterLoadCellPreference
            {
                Enabled = cfg.LoadCellCompensation && MBoosterLoadCell.ValidFactor(cfg.LoadCellFactor10000),
                Factor10000 = MBoosterLoadCell.ValidFactor(cfg.LoadCellFactor10000)
                    ? cfg.LoadCellFactor10000 : MBoosterLoadCell.DefaultFactor
            };
    }

    // Keep MaxThresholdKg in user units. Only profile values pass through this
    // conversion. Read-backs and Brake Fade override records are in device kg.
    internal static class MBoosterLoadCell
    {
        internal const int DefaultFactor = 9153;

        internal static bool ValidFactor(int value) => value >= 5000 && value <= 10000;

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
