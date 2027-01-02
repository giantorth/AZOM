using System.Windows.Controls;
using Newtonsoft.Json;
using SimHub.Plugins.ProfilesCommon;

namespace Azom.Settings
{
    /// <summary>The handbrake (HBP). -1 / null = not set.</summary>
    public class MozaHandbrakeProfile
        : ProfileBase<MozaHandbrakeProfile, MozaHandbrakeProfileStore>,
          IProfile, IProfile<MozaHandbrakeProfile, MozaHandbrakeProfileStore>
    {
        [JsonIgnore]
        public override Control ProfileContentControl => null!;

        public int HandbrakeMode { get; set; } = -1;             // 0=Axis, 1=Button
        public int HandbrakeButtonThreshold { get; set; } = -1;  // 0-100
        public int HandbrakeDirection { get; set; } = -1;        // 0=Normal, 1=Reversed
        public int HandbrakeMin { get; set; } = -1;
        public int HandbrakeMax { get; set; } = -1;
        public int[]? HandbrakeCurve { get; set; }               // [5] values 0-100

        public override void CopyProfilePropertiesFrom(MozaHandbrakeProfile p)
        {
            if (p != null) SettingsCopy.SameNamed(p, this);
        }
    }

    public class MozaHandbrakeProfileStore
        : ActiveProfileTrackingStore<MozaHandbrakeProfile, MozaHandbrakeProfileStore>,
          IProfileSettings<MozaHandbrakeProfile>, IProfileSettings
    {
        public override string FileFilter => "Moza handbrake profile (*.shmozahandbrake)|*.shmozahandbrake";

        public override void InitProfile(MozaHandbrakeProfile p) { }
    }
}
