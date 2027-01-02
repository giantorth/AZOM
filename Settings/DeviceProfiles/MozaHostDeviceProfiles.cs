using System.Windows.Controls;
using Newtonsoft.Json;
using SimHub.Plugins.ProfilesCommon;
using Azom.Devices.StalksTruckSim;

namespace Azom.Settings
{
    /// <summary>The AB9 active shifter.</summary>
    public class MozaAb9Profile
        : ProfileBase<MozaAb9Profile, MozaAb9ProfileStore>,
          IProfile, IProfile<MozaAb9Profile, MozaAb9ProfileStore>
    {
        [JsonIgnore]
        public override Control ProfileContentControl => null!;

        public Ab9Settings Ab9 { get; set; } = new Ab9Settings();

        public override void CopyProfilePropertiesFrom(MozaAb9Profile p)
        {
            if (p != null) SettingsCopy.SameNamed(p, this);
        }
    }

    public class MozaAb9ProfileStore
        : ActiveProfileTrackingStore<MozaAb9Profile, MozaAb9ProfileStore>,
          IProfileSettings<MozaAb9Profile>, IProfileSettings
    {
        public override string FileFilter => "Moza AB9 profile (*.shmozaab9)|*.shmozaab9";

        public override void InitProfile(MozaAb9Profile p) { }
    }

    /// <summary>The S12 pedal haptics (plugin-tab mode).</summary>
    public class MozaPedalHapticsProfile
        : ProfileBase<MozaPedalHapticsProfile, MozaPedalHapticsProfileStore>,
          IProfile, IProfile<MozaPedalHapticsProfile, MozaPedalHapticsProfileStore>
    {
        [JsonIgnore]
        public override Control ProfileContentControl => null!;

        public PedalHapticsSettings PedalHaptics { get; set; } = new PedalHapticsSettings();

        public override void CopyProfilePropertiesFrom(MozaPedalHapticsProfile p)
        {
            if (p != null) SettingsCopy.SameNamed(p, this);
        }
    }

    public class MozaPedalHapticsProfileStore
        : ActiveProfileTrackingStore<MozaPedalHapticsProfile, MozaPedalHapticsProfileStore>,
          IProfileSettings<MozaPedalHapticsProfile>, IProfileSettings
    {
        public override string FileFilter => "Moza S12 haptics profile (*.shmozas12)|*.shmozas12";

        public override void InitProfile(MozaPedalHapticsProfile p) { }
    }

    /// <summary>The HMA150 motion effects.</summary>
    public class MozaMotionProfile
        : ProfileBase<MozaMotionProfile, MozaMotionProfileStore>,
          IProfile, IProfile<MozaMotionProfile, MozaMotionProfileStore>
    {
        [JsonIgnore]
        public override Control ProfileContentControl => null!;

        // Null until set from the HMA150 panel or a Motion Manager preset import: the
        // controller then keeps its own values.
        public MotionEffectsSettings? MotionEffects { get; set; }

        public override void CopyProfilePropertiesFrom(MozaMotionProfile p)
        {
            if (p != null) SettingsCopy.SameNamed(p, this);
        }
    }

    public class MozaMotionProfileStore
        : ActiveProfileTrackingStore<MozaMotionProfile, MozaMotionProfileStore>,
          IProfileSettings<MozaMotionProfile>, IProfileSettings
    {
        public override string FileFilter => "Moza motion platform profile (*.shmozamotion)|*.shmozamotion";

        public override void InitProfile(MozaMotionProfile p) { }
    }

    /// <summary>The Multi-Function Stalks.</summary>
    public class MozaStalksProfile
        : ProfileBase<MozaStalksProfile, MozaStalksProfileStore>,
          IProfile, IProfile<MozaStalksProfile, MozaStalksProfileStore>
    {
        [JsonIgnore]
        public override Control ProfileContentControl => null!;

        public StalkMode StalksMode { get; set; } = StalkMode.ButtonBox;
        public StalkTruckSimSettings StalksTruckSim { get; set; } = new StalkTruckSimSettings();

        public override void CopyProfilePropertiesFrom(MozaStalksProfile p)
        {
            if (p != null) SettingsCopy.SameNamed(p, this);
        }
    }

    public class MozaStalksProfileStore
        : ActiveProfileTrackingStore<MozaStalksProfile, MozaStalksProfileStore>,
          IProfileSettings<MozaStalksProfile>, IProfileSettings
    {
        public override string FileFilter => "Moza stalks profile (*.shmozastalks)|*.shmozastalks";

        public override void InitProfile(MozaStalksProfile p) { }
    }
}
