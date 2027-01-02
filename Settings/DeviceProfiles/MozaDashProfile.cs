using System;
using System.Collections.Generic;
using System.Windows.Controls;
using Newtonsoft.Json;
using SimHub.Plugins.ProfilesCommon;

namespace Azom.Settings
{
    /// <summary>
    /// One dash's per-game settings (CM2 or CM1), in that dash's own profile store
    /// (<see cref="DeviceProfileRegistry.Dashes"/>, keyed by
    /// <c>AzomPlugin.Cm2PageGuid</c> / <c>AzomPlugin.Cm1PageGuid</c>).
    /// -1 / null = leave the dash's stored value alone, except brightness, which is
    /// never unset (<see cref="BrightnessMax"/>).
    /// </summary>
    public class MozaDashProfile
        : ProfileBase<MozaDashProfile, MozaDashProfileStore>,
          IProfile, IProfile<MozaDashProfile, MozaDashProfileStore>, IDashboardKeyProfile
    {
        [JsonIgnore]
        public override Control ProfileContentControl => null!;

        private int _dashRpmBrightness = BrightnessMax.Percent;
        private int _dashFlagsBrightness = BrightnessMax.Percent;
        private int _dashDisplayBrightness = BrightnessMax.Percent;
        public int DashRpmBrightness { get => _dashRpmBrightness; set => _dashRpmBrightness = BrightnessMax.Fill(value, BrightnessMax.Percent); }
        public int DashFlagsBrightness { get => _dashFlagsBrightness; set => _dashFlagsBrightness = BrightnessMax.Fill(value, BrightnessMax.Percent); }
        // Brightness and standby: only the starting value of the device's own
        // (DeviceProfileCoordinator.ScreenSettings).
        public int DashDisplayBrightness { get => _dashDisplayBrightness; set => _dashDisplayBrightness = BrightnessMax.Fill(value, BrightnessMax.Percent); }
        public int DashDisplayStandbyMin { get; set; } = -1;
        public int DashRpmIndicatorMode { get; set; } = -1;
        public int DashRpmDisplayMode { get; set; } = -1;
        public int DashFlagsIndicatorMode { get; set; } = -1;
        public int[]? DashRpmColors { get; set; }
        public int[]? DashRpmBlinkColors { get; set; }
        public int[]? DashFlagColors { get; set; }

        /// <summary>CM2 dashboard pick (screenless-wheel / no-wheel rigs drive it from here).</summary>
        public string? TelemetryDashboardKey { get; set; }
        public int TelemetryDashboardPage { get; set; } = -1;

        /// <summary>CM2: dashboard key → channel URL → SimHub property path.</summary>
        public Dictionary<string, Dictionary<string, string>> ChannelMappings { get; set; }
            = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>CM1 group-0x35 fields: field id → mapping.</summary>
        public Dictionary<string, Fsr1FieldMapping> Cm1Mappings { get; set; }
            = new Dictionary<string, Fsr1FieldMapping>(StringComparer.OrdinalIgnoreCase);

        public override void CopyProfilePropertiesFrom(MozaDashProfile p)
        {
            if (p == null) return;
            DashRpmBrightness = p.DashRpmBrightness;
            DashFlagsBrightness = p.DashFlagsBrightness;
            DashDisplayBrightness = p.DashDisplayBrightness;
            DashDisplayStandbyMin = p.DashDisplayStandbyMin;
            DashRpmIndicatorMode = p.DashRpmIndicatorMode;
            DashRpmDisplayMode = p.DashRpmDisplayMode;
            DashFlagsIndicatorMode = p.DashFlagsIndicatorMode;
            DashRpmColors = DeviceProfileCopy.Arr(p.DashRpmColors);
            DashRpmBlinkColors = DeviceProfileCopy.Arr(p.DashRpmBlinkColors);
            DashFlagColors = DeviceProfileCopy.Arr(p.DashFlagColors);
            TelemetryDashboardKey = p.TelemetryDashboardKey;
            TelemetryDashboardPage = p.TelemetryDashboardPage;
            ChannelMappings = DeviceProfileCopy.Mappings(p.ChannelMappings);
            Cm1Mappings = DeviceProfileCopy.FieldMap(p.Cm1Mappings);
        }

        /// <summary>Fill sentinels from the plugin-wide defaults. Idempotent; SimHub
        /// creates per-game profiles all-sentinel.</summary>
        public void SeedBaselineFromFlatFields(AzomPluginSettings settings)
        {
            if (settings == null) return;
            if (DashDisplayStandbyMin < 0) DashDisplayStandbyMin = settings.DashDisplayStandbyMin;
            if (DashRpmBlinkColors == null && settings.DashRpmBlinkColors != null)
                DashRpmBlinkColors = (int[])settings.DashRpmBlinkColors.Clone();
        }
    }

    public class MozaDashProfileStore
        : ActiveProfileTrackingStore<MozaDashProfile, MozaDashProfileStore>,
          IProfileSettings<MozaDashProfile>, IProfileSettings
    {
        public override string FileFilter => "Moza dash profile (*.shmozadash)|*.shmozadash";

        public override void InitProfile(MozaDashProfile p) { }
    }
}
