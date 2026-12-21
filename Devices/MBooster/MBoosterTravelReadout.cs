using System;

namespace Azom.Devices.MBooster
{
    // Display only. The HID output already includes the device's mapping
    // and must never be mixed with a second copy of the force signal.
    internal static class MBoosterTravelReadout
    {
        // The Throttle role can report zero theta while its USB axis moves.
        // Only angle-only output is safe to invert as an angle measurement.
        internal static bool NeedsMappedTravel(double ratio, double anglePct, double outputPct) =>
            ratio == 0 && (double.IsNaN(anglePct) || (anglePct < 0.05 && outputPct > 0));

        internal static double AnglePct(int raw, bool reversed)
        {
            if (raw < 0 || raw > ushort.MaxValue) return double.NaN;
            // Provisional full scale for the two-byte theta response. Keep
            // the raw sample visible in the tooltip for hardware verification.
            return (reversed ? ushort.MaxValue - raw : raw) * 100.0 / ushort.MaxValue;
        }

        internal static double ForcePct(double kg, double deadzone, double limit)
        {
            if (!(limit > deadzone)) return double.NaN;
            return 100 * Math.Max(0, Math.Min(1, (kg - deadzone) / (limit - deadzone)));
        }

        internal static double DistanceMm(double travelPct, double usableMm) =>
            usableMm > 0 ? usableMm * (travelPct / 100) : double.NaN;

        internal static double Blend(double anglePct, double forcePct, double loadCellRatioPct)
        {
            // At either endpoint the other sensor can be unavailable.
            if (loadCellRatioPct == 0) return anglePct;
            if (loadCellRatioPct == 100) return forcePct;
            if (loadCellRatioPct < 0 || loadCellRatioPct > 100) return double.NaN;
            return anglePct + (forcePct - anglePct) * (loadCellRatioPct / 100);
        }
    }
}
