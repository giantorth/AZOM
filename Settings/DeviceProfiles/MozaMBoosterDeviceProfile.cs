using System;
using System.Collections.Generic;
using System.Windows.Controls;
using Newtonsoft.Json;
using SimHub.Plugins.ProfilesCommon;
using Azom.Devices.MBooster;

namespace Azom.Settings
{
    /// <summary>
    /// A profile carrying the per-unit mBooster settings (keyed as on
    /// <see cref="MozaProfile.MBoosterSettings"/>): the mBooster's, or a main profile
    /// not split yet.
    /// </summary>
    public interface IMBoosterSettingsHolder
    {
        string Name { get; }
        Dictionary<string, MBoosterDeviceSettings> MBoosterSettings { get; set; }
    }

    /// <summary>
    /// The mBooster settings (<see cref="DeviceProfileRegistry.MBoosters"/>, one list for
    /// every unit, keyed by <c>MozaDeviceConstants.MBoosterShakeItGuid</c>).
    /// </summary>
    public class MozaMBoosterDeviceProfile
        : ProfileBase<MozaMBoosterDeviceProfile, MozaMBoosterDeviceProfileStore>,
          IProfile, IProfile<MozaMBoosterDeviceProfile, MozaMBoosterDeviceProfileStore>,
          IMBoosterSettingsHolder
    {
        [JsonIgnore]
        public override Control ProfileContentControl => null!;

        public Dictionary<string, MBoosterDeviceSettings> MBoosterSettings { get; set; }
            = new Dictionary<string, MBoosterDeviceSettings>(StringComparer.OrdinalIgnoreCase);

        public override void CopyProfilePropertiesFrom(MozaMBoosterDeviceProfile p)
        {
            if (p == null) return;
            MBoosterSettings = DeviceProfileCopy.MBooster(p.MBoosterSettings);
        }
    }

    public class MozaMBoosterDeviceProfileStore
        : ActiveProfileTrackingStore<MozaMBoosterDeviceProfile, MozaMBoosterDeviceProfileStore>,
          IProfileSettings<MozaMBoosterDeviceProfile>, IProfileSettings
    {
        public override string FileFilter => "Moza mBooster profile (*.shmozambooster)|*.shmozambooster";

        public override void InitProfile(MozaMBoosterDeviceProfile p) { }
    }
}
