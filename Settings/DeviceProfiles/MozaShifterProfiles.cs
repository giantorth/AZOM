using System.Windows.Controls;
using Newtonsoft.Json;
using SimHub.Plugins.ProfilesCommon;

namespace Azom.Settings
{
    /// <summary>The HGP shifter. -1 = not set. The shifter type is device identity, never on a profile.</summary>
    public class MozaHgpProfile
        : ProfileBase<MozaHgpProfile, MozaHgpProfileStore>,
          IProfile, IProfile<MozaHgpProfile, MozaHgpProfileStore>
    {
        [JsonIgnore]
        public override Control ProfileContentControl => null!;

        public int HgpDirection { get; set; } = -1;   // 0=Normal, 1=Reversed
        public int HgpPaddleSync { get; set; } = -1;  // 1/2
        public int HgpHidMode { get; set; } = -1;     // 0/1 game-compat mode

        public override void CopyProfilePropertiesFrom(MozaHgpProfile p)
        {
            if (p != null) SettingsCopy.SameNamed(p, this);
        }
    }

    public class MozaHgpProfileStore
        : ActiveProfileTrackingStore<MozaHgpProfile, MozaHgpProfileStore>,
          IProfileSettings<MozaHgpProfile>, IProfileSettings
    {
        public override string FileFilter => "Moza HGP shifter profile (*.shmozahgp)|*.shmozahgp";

        public override void InitProfile(MozaHgpProfile p) { }
    }

    /// <summary>The SGP shifter. -1 = not set.</summary>
    public class MozaSgpProfile
        : ProfileBase<MozaSgpProfile, MozaSgpProfileStore>,
          IProfile, IProfile<MozaSgpProfile, MozaSgpProfileStore>
    {
        [JsonIgnore]
        public override Control ProfileContentControl => null!;

        public int SgpDirection { get; set; } = -1;
        public int SgpPaddleSync { get; set; } = -1;
        public int SgpHidMode { get; set; } = -1;
        private int _sgpBrightness = BrightnessMax.Sgp;
        public int SgpBrightness { get => _sgpBrightness; set => _sgpBrightness = BrightnessMax.Fill(value, BrightnessMax.Sgp); }  // 0-10, -1 reads as full
        public int SgpLed1Index { get; set; } = -1;   // LED S1 palette index 0-7
        public int SgpLed2Index { get; set; } = -1;   // LED S2 palette index 0-7

        public override void CopyProfilePropertiesFrom(MozaSgpProfile p)
        {
            if (p != null) SettingsCopy.SameNamed(p, this);
        }
    }

    public class MozaSgpProfileStore
        : ActiveProfileTrackingStore<MozaSgpProfile, MozaSgpProfileStore>,
          IProfileSettings<MozaSgpProfile>, IProfileSettings
    {
        public override string FileFilter => "Moza SGP shifter profile (*.shmozasgp)|*.shmozasgp";

        public override void InitProfile(MozaSgpProfile p) { }
    }
}
