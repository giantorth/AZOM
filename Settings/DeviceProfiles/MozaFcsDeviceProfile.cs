using System;
using System.Collections.Generic;
using System.Windows.Controls;
using Newtonsoft.Json;
using SimHub.Plugins.ProfilesCommon;

namespace Azom.Settings
{
    /// <summary>
    /// FCS button-LED settings per game, in the FCS page's own profile store
    /// (<see cref="DeviceProfileRegistry.Fcs"/>, keyed by <c>MozaDeviceConstants.FcsGuid</c>).
    /// Axis modes / thresholds are device-stored and not part of the profile.
    /// -1 / null = leave the device's stored value alone, except brightness, which is
    /// never unset (<see cref="BrightnessMax"/>).
    /// </summary>
    public class MozaFcsDeviceProfile
        : ProfileBase<MozaFcsDeviceProfile, MozaFcsDeviceProfileStore>,
          IProfile, IProfile<MozaFcsDeviceProfile, MozaFcsDeviceProfileStore>
    {
        [JsonIgnore]
        public override Control ProfileContentControl => null!;

        private int _brightness = BrightnessMax.Percent;
        public int LightMode { get; set; } = -1;     // 0 off, 1 non-telemetry, 2 telemetry
        public int Brightness { get => _brightness; set => _brightness = BrightnessMax.Fill(value, BrightnessMax.Percent); }
        public int StandbyMode { get; set; } = -1;   // 0..6
        // Six packed RGB colours (sparse, -1 = unset).
        public int[]? Colors { get; set; }
        // Interval in ms indexed by standby effect 0..6 (2..6 used).
        public int[]? StandbyIntervals { get; set; }

        /// <summary>Give every unset setting the value <paramref name="own"/> has for its
        /// command (the applier's fcs-* keys). Returns how many were filled.</summary>
        internal int FillUnset(Func<string, int?> own, ICollection<string> left)
        {
            int filled = 0;
            int Fill(int held, string key)
            {
                if (held >= 0) return held;
                if (own(key) is int v) { filled++; return v; }
                left.Add(key);
                return held;
            }
            int[] FillAll(int[]? held, string prefix, int from, int count)
            {
                var all = MozaProfile.GrowUnset(held, count);
                for (int i = from; i < count; i++) all[i] = Fill(all[i], prefix + i);
                return all;
            }
            LightMode = Fill(LightMode, "fcs-light-mode");
            StandbyMode = Fill(StandbyMode, "fcs-standby-mode");
            var colors = FillAll(Colors, "fcs-led-color", 0, MozaData.FcsState.LedCount);
            var intervals = FillAll(StandbyIntervals, "fcs-standby-interval", 2, 7);
            if (filled > 0) { Colors = colors; StandbyIntervals = intervals; }
            return filled;
        }

        public override void CopyProfilePropertiesFrom(MozaFcsDeviceProfile p)
        {
            if (p == null) return;
            LightMode = p.LightMode;
            Brightness = p.Brightness;
            StandbyMode = p.StandbyMode;
            Colors = DeviceProfileCopy.Arr(p.Colors);
            StandbyIntervals = DeviceProfileCopy.Arr(p.StandbyIntervals);
        }
    }

    public class MozaFcsDeviceProfileStore
        : ActiveProfileTrackingStore<MozaFcsDeviceProfile, MozaFcsDeviceProfileStore>,
          IProfileSettings<MozaFcsDeviceProfile>, IProfileSettings
    {
        public override string FileFilter => "Moza FCS profile (*.shmozafcs)|*.shmozafcs";

        public override void InitProfile(MozaFcsDeviceProfile p) { }
    }
}
