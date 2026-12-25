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

        // Only used for an inverse HID estimate. A reported angle remains usable
        // on both sides of the output mapping's end deadzone.
        internal static bool IsLowerBound(double travelPct, double outputPct, int max, float[] curve) =>
            travelPct >= 0 && travelPct < 99.95 && outputPct > 0 &&
            (outputPct >= 100 || (max < 100 && curve.Length > 0 && outputPct == curve[curve.Length - 1]));

        // On the tested firmware theta already includes the load-cell share.
        // Only a known angle-only configuration can supply position directly.
        internal static double AnglePct(int raw, bool reversed, double loadCellPct)
        {
            if (loadCellPct != 0 || raw < 0 || raw > ushort.MaxValue) return double.NaN;
            return (reversed ? ushort.MaxValue - raw : raw) * 100.0 / ushort.MaxValue;
        }

        internal static double ForcePct(double kg, double deadzone, double limit)
        {
            if (!(limit > deadzone)) return double.NaN;
            return 100 * Math.Max(0, Math.Min(1, (kg - deadzone) / (limit - deadzone)));
        }

        internal static double DistanceMm(double travelPct, double usableMm) =>
            usableMm > 0 ? usableMm * (travelPct / 100) : double.NaN;
    }
}
