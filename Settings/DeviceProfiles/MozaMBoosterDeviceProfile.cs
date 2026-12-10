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
    /// <see cref="MozaProfile.MBoosterSettings"/>): the main profile, or the
    /// mBooster page's own while <see cref="MBoosterSettingsHome"/> keeps them there.
    /// </summary>
    public interface IMBoosterSettingsHolder
    {
        string Name { get; }
        Dictionary<string, MBoosterDeviceSettings> MBoosterSettings { get; set; }
    }

    /// <summary>
    /// The mBooster settings per game, in the mBooster page's own profile store
    /// (<see cref="DeviceProfileRegistry.MBoosters"/>, keyed by
    /// <c>MozaDeviceConstants.MBoosterShakeItGuid</c>) while the vibration source is
    /// Device (<see cref="MBoosterSettingsHome"/>). Empty otherwise.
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
