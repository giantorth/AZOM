using Azom.Settings;

namespace Azom.Devices.Extensions
{
    /// <summary>
    /// FCS button-LED settings stored in SimHub device profiles (per game), via the
    /// extension's GetSettings()/SetSettings(). -1 / null = not included.
    /// Colours packed R&lt;&lt;16 | G&lt;&lt;8 | B.
    /// </summary>
    public class MozaFcsExtensionSettings
    {
        public int LightMode { get; set; } = -1;
        public int Brightness { get; set; } = -1;
        public int StandbyMode { get; set; } = -1;
        public int[]? Colors { get; set; }
        public int[]? StandbyIntervals { get; set; }

        /// <summary>Capture from the FCS profile, falling back to what the device reported.</summary>
        public void CaptureFromCurrent(MozaData data, MozaFcsDeviceProfile? profile)
        {
            var d = data.Fcs;
            int Pick(int p, int dev) => p >= 0 ? p : dev;
            LightMode = Pick(profile?.LightMode ?? -1, d.LightMode);
            Brightness = Pick(profile?.Brightness ?? -1, d.Brightness);
            StandbyMode = Pick(profile?.StandbyMode ?? -1, d.StandbyMode);
            Colors = Merge(profile?.Colors, d.Colors);
            StandbyIntervals = Merge(profile?.StandbyIntervals, d.StandbyIntervals);
        }

        /// <summary>
        /// One-time migration of this device JSON into the FCS profile, FILL-ONLY: a
        /// value lands only where the profile is still unset. Brightness is never unset
        /// (<see cref="BrightnessMax"/>), so it stays the profile's. Called once
        /// (<c>HardwareApplier.ApplyFcsExtensionSettings</c>).
        /// </summary>
        internal void DrainInto(MozaFcsDeviceProfile profile)
        {
            if (profile.LightMode   < 0 && LightMode   >= 0) profile.LightMode   = LightMode;
            if (profile.StandbyMode < 0 && StandbyMode >= 0) profile.StandbyMode = StandbyMode;
            if (profile.Colors           == null && Colors           != null) profile.Colors           = (int[])Colors.Clone();
            if (profile.StandbyIntervals == null && StandbyIntervals != null) profile.StandbyIntervals = (int[])StandbyIntervals.Clone();
        }

        private static int[] Merge(int[]? profile, int[] device)
        {
            var r = new int[device.Length];
            for (int i = 0; i < r.Length; i++)
                r[i] = profile != null && i < profile.Length && profile[i] >= 0 ? profile[i] : device[i];
            return r;
        }
    }
}
