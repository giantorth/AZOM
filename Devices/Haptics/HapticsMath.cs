namespace Azom.Devices.Haptics
{
    /// <summary>Small numeric helpers shared by the haptics workers, ShakeIt
    /// containers and their graphs.</summary>
    internal static class HapticsMath
    {
        /// <summary><paramref name="v"/> clamped to 0..1; NaN (a formula with no
        /// value) reads as 0.</summary>
        public static double Clamp01(double v) => double.IsNaN(v) || v < 0 ? 0 : v > 1 ? 1 : v;
    }
}
