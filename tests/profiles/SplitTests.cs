using System;
using System.Collections.Generic;
using System.Linq;
using Azom.Devices;
using Azom.Devices.MBooster;
using Azom.Devices.StalksTruckSim;
using Azom.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ProfileTests
{
    /// <summary>The one-time split of the main profiles into one list per device.</summary>
    public static class SplitTests
    {
        private static readonly Guid BaseA = Guid.Parse(MozaDeviceConstants.ResolveBaseGuid("R12"));
        private static readonly Guid BaseB = Guid.Parse(MozaDeviceConstants.ResolveBaseGuid("R5"));
        private static readonly Guid MBoosterPage = Guid.Parse(MozaDeviceConstants.MBoosterShakeItGuid);

        private static MozaProfile Profile(string name, string game, Action<MozaProfile> set = null)
        {
            var p = new MozaProfile { Name = name, ProfileId = Guid.NewGuid(), GameCode = game };
            set?.Invoke(p);
            return p;
        }

        private static AzomPluginSettings Settings(params MozaProfile[] profiles)
        {
            var s = new AzomPluginSettings { DeviceProfilesSplit = true, ProfileStore = new MozaProfileStore() };
            foreach (var p in profiles) s.ProfileStore.Profiles.Add(p);
            s.ProfileStore.CurrentProfile = profiles.Last();
            return s;
        }

        private static AzomPluginSettings Reload(AzomPluginSettings s) =>
            JsonConvert.DeserializeObject<AzomPluginSettings>(JsonConvert.SerializeObject(s));

        public static void TestListsKeepNamesIdsAndGames()
        {
            var a = Profile("Default", null, p => p.HandbrakeMode = 0);
            var b = Profile("GT3", "IRacing", p => p.HandbrakeMode = 1);
            var s = Reload(Settings(a, b));
            DeviceProfileMigration.SplitMain(s);
            var h = s.DeviceProfiles.Handbrake;
            Check.Equal(2, h.Profiles.Count, "one profile per main profile");
            var gt3 = h.Profiles.Single(p => p.Name == "GT3");
            Check.Equal(b.ProfileId, gt3.ProfileId, "id");
            Check.Equal("IRacing", gt3.GameCode, "game");
            Check.Equal(1, gt3.HandbrakeMode, "value");
            Check.Equal(0, h.Profiles.Single(p => p.Name == "Default").HandbrakeMode, "other value");
            Check.Equal(b.ProfileId, h.CurrentProfile.ProfileId, "the same profile stays in use");
        }

        public static void TestIdenticalSettingsBecomeOneProfile()
        {
            var s = Settings(
                Profile("Default", null, p => { p.PedalsThrottleMax = 90; p.HgpDirection = 1; }),
                // Unset isn't a difference: it kept what the previous profile had applied.
                Profile("GT3", "IRacing", p => { p.PedalsBrakeCurve = new[] { 1, 2, 3, 4, 5 }; p.HgpDirection = 0; }),
                Profile("Rally", "RBR", p => p.PedalsThrottleMax = 90));
            DeviceProfileMigration.SplitMain(s);
            var pedals = s.DeviceProfiles.Pedals;
            Check.Equal(1, pedals.Profiles.Count, "pedals: one profile for every game");
            Check.Equal("Default", pedals.CurrentProfile.Name, "name");
            Check.True(string.IsNullOrEmpty(pedals.CurrentProfile.GameCode), "no game link");
            Check.Equal(90, pedals.CurrentProfile.PedalsThrottleMax, "value set in two");
            Check.Equal(4, pedals.CurrentProfile.PedalsBrakeCurve[3], "value set in one");
            Check.Equal(3, s.DeviceProfiles.Hgp.Profiles.Count, "HGP differs: one each");
            Check.Equal(3, s.ProfileStore.Profiles.Count, "the main list is untouched");
        }

        public static void TestTwoBases()
        {
            var main = Profile("Default", null, p => { p.Limit = 450; p.FfbStrength = 700; p.BaseLfe = new BaseLfeSettings(); p.BaseLfe.Engine.Intensity = 77; });
            var main2 = Profile("GT3", "IRacing", p => { p.Limit = 270; p.FfbStrength = 600; p.BaseLfe = new BaseLfeSettings(); p.BaseLfe.Engine.Intensity = 33; });
            var s = Settings(main, main2);
            // Base A has its own settings already, in one profile with a twin on main and one without.
            var onPage = new MozaBaseDeviceProfileStore();
            onPage.Profiles.Add(new MozaBaseDeviceProfile { Name = "GT3", ProfileId = main2.ProfileId, GameCode = "IRacing", Limit = 111 });
            onPage.Profiles.Add(new MozaBaseDeviceProfile { Name = "Own", ProfileId = Guid.NewGuid(), Limit = 222 });
            var ambientOnly = new MozaBaseDeviceProfileStore();
            ambientOnly.Profiles.Add(new MozaBaseDeviceProfile { Name = "Default", ProfileId = Guid.NewGuid(), BaseAmbientStandbyMode = 3 });
            s.DeviceProfiles = new DeviceProfileRegistry
            {
                Bases = new Dictionary<Guid, MozaBaseDeviceProfileStore> { [BaseA] = onPage, [BaseB] = ambientOnly },
            };
            s.BaseTabDevicePages = new List<Guid> { BaseA };
            s.FfbStrengthBases = new Dictionary<Guid, FfbBaseReference>
            {
                [Guid.Empty] = new FfbBaseReference { Model = "R5" }, [BaseA] = new FfbBaseReference { Model = "R12" },
            };

            DeviceProfileMigration.SplitMain(s);

            var a = s.DeviceProfiles.Bases[BaseA];
            Check.Equal(111, a.Profiles.Single(p => p.Name == "GT3").Limit, "a base's own tuning wins");
            Check.Equal(222, a.Profiles.Single(p => p.Name == "Own").Limit, "and its extra profile stays");
            Check.Equal(33, a.Profiles.Single(p => p.Name == "GT3").BaseLfe.Engine.Intensity, "LFE comes from its twin on main");
            Check.Equal(33, a.Profiles.Single(p => p.Name == "Own").BaseLfe.Engine.Intensity, "or from the main profile in use");
            var b = s.DeviceProfiles.Bases[BaseB];
            Check.Equal(2, b.Profiles.Count, "the other base takes main's profiles");
            Check.Equal(450, b.Profiles.Single(p => p.Name == "Default").Limit, "Default");
            Check.Equal(270, b.Profiles.Single(p => p.Name == "GT3").Limit, "GT3");
            Check.Equal(77, b.Profiles.Single(p => p.Name == "Default").BaseLfe.Engine.Intensity, "LFE");
            Check.Equal(3, s.Page(BaseB).BaseAmbient.StandbyMode, "its ambient LEDs are kept");
            Check.Equal("R12", s.FfbStrengthBases[BaseA].Model, "base A's strength reference");
            Check.Equal("R5", s.FfbStrengthBases[BaseB].Model, "base B takes main's strength reference");
        }

        public static void TestMBooster()
        {
            MozaProfile Main() => Profile("Default", null, p => p.MBoosterSettings["unit"] = new MBoosterDeviceSettings { Direction = 1 });
            var onMain = Settings(Main());
            DeviceProfileMigration.SplitMain(onMain);
            Check.Equal(1, onMain.DeviceProfiles.MBoosters[MBoosterPage].CurrentProfile.MBoosterSettings["unit"].Direction, "from main");

            var onPage = Settings(Main());
            onPage.MBoosterSettingsOnDevicePage = true;
            var store = new MozaMBoosterDeviceProfileStore();
            store.Profiles.Add(new MozaMBoosterDeviceProfile { Name = "Mine", ProfileId = Guid.NewGuid() });
            onPage.DeviceProfiles = new DeviceProfileRegistry
            {
                MBoosters = new Dictionary<Guid, MozaMBoosterDeviceProfileStore> { [MBoosterPage] = store },
            };
            DeviceProfileMigration.SplitMain(onPage);
            Check.Equal("Mine", onPage.DeviceProfiles.MBoosters[MBoosterPage].CurrentProfile.Name, "the page's own list stays");
        }

        public static void TestStalksTakeThePluginWideSettings()
        {
            var own = new StalkTruckSimSettings { DebounceMs = 35 };
            var s = Settings(Profile("Default", null), Profile("ETS2", "ETS2", p => { p.StalksMode = StalkMode.TruckSim; p.StalksTruckSim = own; }));
            s.StalksMode = StalkMode.ButtonBox;
            s.StalksTruckSim = new StalkTruckSimSettings { DebounceMs = 80 };
            DeviceProfileMigration.SplitMain(s);
            var list = s.DeviceProfiles.Stalks;
            Check.Equal(80, list.Profiles.Single(p => p.Name == "Default").StalksTruckSim.DebounceMs, "plugin-wide");
            Check.Equal(StalkMode.TruckSim, list.Profiles.Single(p => p.Name == "ETS2").StalksMode, "own mode");
            Check.Equal(35, list.Profiles.Single(p => p.Name == "ETS2").StalksTruckSim.DebounceMs, "own keys");
        }

        public static void TestNewInstall()
        {
            var s = AzomPluginSettings.CreateForNewInstall();
            DeviceProfileMigration.SplitMain(s);
            var r = s.DeviceProfiles;
            Check.True(s.MainProfilesSplit, "done");
            foreach (var (name, count) in new[]
            {
                ("pedals", r.Pedals.Profiles.Count), ("handbrake", r.Handbrake.Profiles.Count), ("hgp", r.Hgp.Profiles.Count),
                ("sgp", r.Sgp.Profiles.Count), ("ab9", r.Ab9.Profiles.Count), ("s12", r.PedalHaptics.Profiles.Count),
                ("motion", r.Motion.Profiles.Count), ("stalks", r.Stalks.Profiles.Count), ("mbooster", r.MBoosters[MBoosterPage].Profiles.Count),
            }) Check.Equal(1, count, name);
            Check.Equal("Default", r.Pedals.CurrentProfile.Name, "name");
            Check.True(r.Pedals.CurrentProfile.ProfileId != Guid.Empty, "id");
            Check.Equal(1, DeviceProfileMigration.BuildBaseStore(s, BaseA).Profiles.Count, "a base first seen later");
        }

        public static void TestRunsOnceAndSurvivesSaving()
        {
            var s = Settings(Profile("Default", null, p => p.Ab9 = new Ab9Settings { Spring = 12 }),
                Profile("GT3", "IRacing", p => p.Ab9 = new Ab9Settings { Spring = 34 }));
            DeviceProfileMigration.SplitMain(s);
            s.DeviceProfiles.Ab9.Profiles.Single(p => p.Name == "GT3").Ab9.Spring = 56;
            var loaded = Reload(s);
            Check.True(JToken.DeepEquals(JObject.FromObject(s), JObject.FromObject(loaded)), "saving and loading changes nothing");
            DeviceProfileMigration.SplitMain(loaded);
            Check.Equal(56, loaded.DeviceProfiles.Ab9.Profiles.Single(p => p.Name == "GT3").Ab9.Spring, "a later edit isn't overwritten");
        }

        public static void TestEveryMainSettingHasAnOwner()
        {
            var main = typeof(MozaProfile).GetProperties().Where(p => p.DeclaringType == typeof(MozaProfile)).Select(p => p.Name);
            var owners = new HashSet<string>(new[]
            {
                typeof(MozaPedalsProfile), typeof(MozaHandbrakeProfile), typeof(MozaHgpProfile), typeof(MozaSgpProfile), typeof(MozaAb9Profile),
                typeof(MozaPedalHapticsProfile), typeof(MozaMotionProfile), typeof(MozaStalksProfile), typeof(MozaMBoosterDeviceProfile),
                typeof(MozaBaseDeviceProfile), typeof(MozaWheelProfile), typeof(MozaDashProfile),
            }.SelectMany(t => t.GetProperties()).Select(p => p.Name));
            // Renamed on the wheel and dash profiles, or global per device page.
            foreach (var n in new[] { "WheelOverridesByPageGuid", "TelemetryChannelMappings", "Fsr1DashboardMappings", "Cm1FieldMappings" }) owners.Add(n);
            var lost = main.Where(n => !owners.Contains(n)).ToList();
            Console.WriteLine("  main only: " + string.Join(", ", lost));
            foreach (var n in lost)
                Check.True(n.StartsWith("Wheel") || n.StartsWith("BaseAmbient"), $"{n} has no device profile");
        }
    }
}
