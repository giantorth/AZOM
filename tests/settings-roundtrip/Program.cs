// Settings load/save round trip, run against a built AzomPlugin.dll the way SimHub
// runs it: ReadCommonSettings' deserializer and SaveCommonSettings' serializer, both
// default Newtonsoft (WoteverCommon.JsonExtensions passes null settings). Fixtures
// named v1-* go through the 1.x import instead (LegacySettingsMigration.TryMigrate:
// the 1.x name rewrite, then the same deserializer).
//
// For each fixture writes <name>.saved.json (load, save) and <name>.resaved.json
// (load that, save again) to --out. check.py compares them with expected/.
using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace SettingsRoundTrip
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            string simhub = null, plugin = null, outDir = null;
            var fixtures = new System.Collections.Generic.List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--simhub": simhub = args[++i]; break;
                    case "--plugin": plugin = args[++i]; break;
                    case "--out": outDir = args[++i]; break;
                    default: fixtures.Add(args[i]); break;
                }
            }
            if (simhub == null || plugin == null || outDir == null || fixtures.Count == 0)
            {
                Console.Error.WriteLine("usage: settings-roundtrip --simhub <dir> --plugin <AzomPlugin.dll> --out <dir> <fixture.json>...");
                return 2;
            }

            string config = Path.Combine(simhub, "SimHubWPF.exe.config");
            var setup = new AppDomainSetup
            {
                ApplicationBase = simhub.EndsWith("\\") || simhub.EndsWith("/") ? simhub : simhub + Path.DirectorySeparatorChar,
                ConfigurationFile = File.Exists(config) ? config : null,
            };
            var domain = AppDomain.CreateDomain("simhub-host", null, setup);
            try
            {
                var runner = (Runner)domain.CreateInstanceFromAndUnwrap(typeof(Runner).Assembly.Location, typeof(Runner).FullName);
                Directory.CreateDirectory(outDir);
                int failed = 0;
                foreach (var f in fixtures)
                {
                    string name = Path.GetFileNameWithoutExtension(f);
                    try
                    {
                        var (saved, resaved) = runner.RoundTrip(Path.GetFullPath(plugin), File.ReadAllText(f),
                            legacy: name.StartsWith("v1-", StringComparison.Ordinal));
                        File.WriteAllText(Path.Combine(outDir, name + ".saved.json"), saved, new UTF8Encoding(false));
                        File.WriteAllText(Path.Combine(outDir, name + ".resaved.json"), resaved, new UTF8Encoding(false));
                        Console.WriteLine($"ok    {name}");
                    }
                    catch (Exception e)
                    {
                        failed++;
                        Console.WriteLine($"FAIL  {name}: {e.GetBaseException()}");
                    }
                }
                return failed == 0 ? 0 : 1;
            }
            finally
            {
                try { AppDomain.Unload(domain); } catch { }
            }
        }
    }

    /// <summary>Runs inside the SimHub-rooted domain; every plugin and Newtonsoft member is reached by name.</summary>
    internal sealed class Runner : MarshalByRefObject
    {
        private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        public (string Saved, string Resaved) RoundTrip(string pluginPath, string text, bool legacy)
        {
            var plugin = Assembly.LoadFrom(pluginPath);
            var json = Assembly.Load("Newtonsoft.Json");
            var settingsType = plugin.GetType("Azom.Settings.AzomPluginSettings", true);

            if (legacy)
                text = (string)plugin.GetType("Azom.Settings.LegacySettingsMigration", true)
                    .GetMethod("RewriteLegacyNames", AnyStatic).Invoke(null, new object[] { text });

            string saved = Save(json, Load(json, settingsType, text));
            string resaved = Save(json, Load(json, settingsType, saved));
            return (saved, resaved);
        }

        // new JsonSerializer().Deserialize(new JsonTextReader(new StringReader(text)), type)
        private static object Load(Assembly json, Type type, string text)
        {
            var serializer = Activator.CreateInstance(json.GetType("Newtonsoft.Json.JsonSerializer", true));
            var readerType = json.GetType("Newtonsoft.Json.JsonTextReader", true);
            using (var reader = (IDisposable)Activator.CreateInstance(readerType, new StringReader(text)))
            {
                var deserialize = serializer.GetType().GetMethod("Deserialize",
                    new[] { json.GetType("Newtonsoft.Json.JsonReader", true), typeof(Type) });
                return deserialize.Invoke(serializer, new object[] { reader, type })
                    ?? throw new InvalidOperationException("deserialized to null");
            }
        }

        // JsonConvert.SerializeObject(item, Formatting.Indented, (JsonSerializerSettings)null)
        private static string Save(Assembly json, object item)
        {
            var formatting = Enum.Parse(json.GetType("Newtonsoft.Json.Formatting", true), "Indented");
            var settingsType = json.GetType("Newtonsoft.Json.JsonSerializerSettings", true);
            var serialize = json.GetType("Newtonsoft.Json.JsonConvert", true).GetMethod("SerializeObject",
                new[] { typeof(object), formatting.GetType(), settingsType });
            return (string)serialize.Invoke(null, new object[] { item, formatting, null });
        }
    }
}
