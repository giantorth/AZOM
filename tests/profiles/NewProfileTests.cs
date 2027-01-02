using System;
using Azom.Settings;
using Newtonsoft.Json.Linq;
using SimHub.Plugins.ProfilesCommon;

namespace ProfileTests
{
    /// <summary>A profile made with the selector's New button (<c>SetProfileDefaults</c> on a
    /// blank one) starts as a copy of the profile in use, never all-unset.</summary>
    public static class NewProfileTests
    {
        private static TProfile New<TProfile, TStore>(TStore store, TProfile inUse)
            where TStore : ActiveProfileTrackingStore<TProfile, TStore>, IProfileSettings<TProfile>
            where TProfile : ProfileBase<TProfile, TStore>, IProfile, IProfile<TProfile, TStore>, new()
        {
            inUse.Name = "In use";
            inUse.ProfileId = Guid.NewGuid();
            store.Profiles.Add(new TProfile { Name = "First", ProfileId = Guid.NewGuid() });
            store.Profiles.Add(inUse);
            store.CurrentProfile = inUse;
            var made = new TProfile { Name = "New profile", ProfileId = Guid.NewGuid() };
            store.SetProfileDefaults(made);
            Check.Equal("New profile", made.Name, "keeps its own name");
            Check.True(made.ProfileId != inUse.ProfileId, "keeps its own id");
            return made;
        }

        public static void TestMain()
        {
            var made = New(new MozaProfileStore(), new MozaProfile
            {
                Limit = 270, FfbStrength = 55, Equalizer3 = 40, FfbCurveY2 = 33,
                PedalsThrottleMax = 91, HandbrakeMode = 1, HgpDirection = 1,
                PedalsBrakeCurve = new[] { 1, 2, 3, 4, 5 },
            });
            Check.Equal(270, made.Limit, "base register");
            Check.Equal(40, made.Equalizer3, "equalizer");
            Check.Equal(33, made.FfbCurveY2, "curve");
            Check.Equal(91, made.PedalsThrottleMax, "pedals");
            Check.Equal(1, made.HandbrakeMode, "handbrake");
            Check.Equal(1, made.HgpDirection, "shifter");
            Check.Equal(3, made.PedalsBrakeCurve[2], "pedal curve");
        }

        public static void TestCopyIsIndependent()
        {
            var inUse = new MozaFcsDeviceProfile { LightMode = 2, Colors = new[] { 1, 2, 3, 4, 5, 6 } };
            var made = New(new MozaFcsDeviceProfileStore(), inUse);
            Check.Equal(2, made.LightMode, "light mode");
            made.Colors[0] = 99;
            Check.Equal(1, inUse.Colors[0], "the profile in use keeps its colours");
        }

        public static void TestDeviceStores()
        {
            Check.Equal(2, New(new MozaWheelProfileStore(), new MozaWheelProfile { WheelPaddlesMode = 2 }).WheelPaddlesMode, "wheel");
            Check.Equal(3, New(new MozaDashProfileStore(), new MozaDashProfile { DashRpmIndicatorMode = 3 }).DashRpmIndicatorMode, "dash");
            Check.Equal(450, New(new MozaBaseDeviceProfileStore(), new MozaBaseDeviceProfile { Limit = 450 }).Limit, "base");
            var channels = new MozaChannelDefaultsProfile();
            channels.Mappings["v1/gameData/Rpm"] = "[Rpms]";
            Check.Equal("[Rpms]", New(new MozaChannelDefaultsStore(), channels).Mappings["v1/gameData/Rpm"], "channel defaults");
        }

        public static void TestFirstProfileOfAnEmptyList()
        {
            var store = new MozaProfileStore();
            var made = new MozaProfile();
            store.SetProfileDefaults(made);
            Check.Equal(-1, made.Limit, "nothing to copy");
        }
    }
}
