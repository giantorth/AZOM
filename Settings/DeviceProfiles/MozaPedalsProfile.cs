using System.Windows.Controls;
using Newtonsoft.Json;
using SimHub.Plugins.ProfilesCommon;

namespace Azom.Settings
{
    /// <summary>The wheelbase-relayed pedals (CRP / SRP). -1 / null = not set.</summary>
    public class MozaPedalsProfile
        : ProfileBase<MozaPedalsProfile, MozaPedalsProfileStore>,
          IProfile, IProfile<MozaPedalsProfile, MozaPedalsProfileStore>
    {
        [JsonIgnore]
        public override Control ProfileContentControl => null!;

        public int PedalsThrottleDir { get; set; } = -1;
        public int PedalsThrottleMin { get; set; } = -1;   // range start, 0-100
        public int PedalsThrottleMax { get; set; } = -1;   // range end, 0-100
        public int PedalsBrakeDir { get; set; } = -1;
        public int PedalsBrakeMin { get; set; } = -1;
        public int PedalsBrakeMax { get; set; } = -1;
        public int PedalsBrakeAngleRatio { get; set; } = -1; // 0=angle sensor, 100=load cell
        public int PedalsClutchDir { get; set; } = -1;
        public int PedalsClutchMin { get; set; } = -1;
        public int PedalsClutchMax { get; set; } = -1;
        public int[]? PedalsThrottleCurve { get; set; }          // [5] values 0-100
        public int[]? PedalsBrakeCurve { get; set; }             // [5] values 0-100
        public int[]? PedalsClutchCurve { get; set; }            // [5] values 0-100

        public override void CopyProfilePropertiesFrom(MozaPedalsProfile p)
        {
            if (p != null) SettingsCopy.SameNamed(p, this);
        }
    }

    public class MozaPedalsProfileStore
        : ActiveProfileTrackingStore<MozaPedalsProfile, MozaPedalsProfileStore>,
          IProfileSettings<MozaPedalsProfile>, IProfileSettings
    {
        public override string FileFilter => "Moza pedals profile (*.shmozapedals)|*.shmozapedals";

        public override void InitProfile(MozaPedalsProfile p) { }
    }
}
