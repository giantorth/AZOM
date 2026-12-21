namespace Azom.Devices.MBooster
{
    // Keep MaxThresholdKg in user units. Only profile values pass through this
    // conversion. Read-backs and Brake Fade override records are in device kg.
    internal static class MBoosterLoadCell
    {
        internal const int DefaultFactor = 9153;

        internal static bool ValidFactor(int value) => value >= 5000 && value <= 10000;

        internal static float DeviceKg(IMBoosterPedalConfig? cfg, MBoosterRole role)
        {
            if (cfg == null) return -1;
            float kg = cfg.MaxThresholdKg;
            if (kg <= 0 || role != MBoosterRole.Brake || !cfg.LoadCellCompensation
                || cfg.SensorOutputRatioPct != 100) return kg;
            int factor = cfg.LoadCellFactor10000;
            return ValidFactor(factor) ? (float)(kg * (double)factor / 10000.0) : kg;
        }
    }
}
