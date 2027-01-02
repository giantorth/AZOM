using System;
using System.IO;
using System.Linq;
using Azom.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ProfileTests
{
    /// <summary>The split on whole settings files: the round-trip fixtures, and any file named
    /// in PROFILE_TESTS_SETTINGS (a user's AzomPlugin.Settings.json, say; only read).</summary>
    public static class SettingsFileTests
    {
        public static void TestSplit()
        {
            string fixtures = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\..\settings-roundtrip\fixtures"));
            var files = Directory.GetFiles(fixtures, "*.json").ToList();
            string extra = Environment.GetEnvironmentVariable("PROFILE_TESTS_SETTINGS");
            if (!string.IsNullOrEmpty(extra)) files.Add(extra);
            foreach (var file in files) Split(file);
        }

        private static void Split(string file)
        {
            string name = Path.GetFileName(file);
            var s = JsonConvert.DeserializeObject<AzomPluginSettings>(File.ReadAllText(file));
            string main = JsonConvert.SerializeObject(s.ProfileStore);
            var mainProfiles = s.ProfileStore.Profiles.ToList();
            var onPage = s.BaseTabDevicePages?.ToArray() ?? new Guid[0];
            var before = onPage.Where(g => s.DeviceProfiles?.Bases?.ContainsKey(g) == true)
                .ToDictionary(g => g, g => s.DeviceProfiles.Bases[g].Profiles.Select(p => (p.ProfileId, p.Limit, p.FfbStrength, p.Equalizer1)).ToList());

            DeviceProfileMigration.Run(s);
            DeviceProfileMigration.SplitMain(s);

            Check.Equal(main, JsonConvert.SerializeObject(s.ProfileStore), name + ": the main list is untouched");
            var r = s.DeviceProfiles;
            Console.WriteLine($"  {name}: main {mainProfiles.Count} -> pedals {r.Pedals.Profiles.Count}, handbrake {r.Handbrake.Profiles.Count}, "
                + $"HGP {r.Hgp.Profiles.Count}, SGP {r.Sgp.Profiles.Count}, AB9 {r.Ab9.Profiles.Count}, S12 {r.PedalHaptics.Profiles.Count}, "
                + $"motion {r.Motion.Profiles.Count}, stalks {r.Stalks.Profiles.Count}, mBooster {string.Join("/", r.MBoosters.Values.Select(m => m.Profiles.Count))}, "
                + $"bases {string.Join("/", r.Bases.Values.Select(b => b.Profiles.Count))}");
            foreach (var kv in before)
            {
                var now = r.Bases[kv.Key].Profiles.Select(p => (p.ProfileId, p.Limit, p.FfbStrength, p.Equalizer1)).ToList();
                Check.True(kv.Value.SequenceEqual(now), name + ": a base's own tuning is untouched");
            }
            if (r.Pedals.Profiles.Count > 1)
                foreach (var p in mainProfiles)
                    Check.Equal(p.PedalsThrottleMax, r.Pedals.Profiles.Single(x => x.ProfileId == p.ProfileId).PedalsThrottleMax, name + ": pedals of " + p.Name);
            else
                Check.True(mainProfiles.All(p => p.PedalsThrottleMax < 0 || p.PedalsThrottleMax == r.Pedals.Profiles[0].PedalsThrottleMax), name + ": one pedals profile fits all");
            foreach (var kv in r.Bases.Where(b => !onPage.Contains(b.Key) && b.Value.Profiles.Count > 1))
                foreach (var p in mainProfiles)
                    Check.Equal(p.FfbStrength, kv.Value.Profiles.Single(x => x.ProfileId == p.ProfileId).FfbStrength, name + ": strength of " + p.Name);
            var loaded = JsonConvert.DeserializeObject<AzomPluginSettings>(JsonConvert.SerializeObject(s));
            Check.True(JToken.DeepEquals(JObject.FromObject(s), JObject.FromObject(loaded)), name + ": saving and loading changes nothing");
        }
    }
}
