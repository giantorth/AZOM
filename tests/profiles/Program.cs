// Profile store tests against a built AzomPlugin.dll and SimHub's own profile classes.
// The AppDomain is rooted here, beside the plugin under test, and not at the SimHub
// installation: that folder usually holds a deployed AzomPlugin.dll, which would win.
// Every public static void Test* method of this assembly is a test.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace ProfileTests
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            string simhub = null, plugin = null, filter = "";
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--simhub": simhub = args[++i]; break;
                    case "--plugin": plugin = args[++i]; break;
                    default: filter = args[i]; break;
                }
            }
            if (simhub == null || plugin == null)
            {
                Console.Error.WriteLine("usage: profile-tests --simhub <dir> --plugin <AzomPlugin.dll> [Class.Method filter]");
                return 2;
            }
            string config = Path.Combine(simhub, "SimHubWPF.exe.config");
            string here = Path.GetDirectoryName(typeof(Runner).Assembly.Location);
            var domain = AppDomain.CreateDomain("profile-tests", null, new AppDomainSetup
            {
                ApplicationBase = here,
                ConfigurationFile = File.Exists(config) ? config : null,
            });
            var runner = (Runner)domain.CreateInstanceFromAndUnwrap(typeof(Runner).Assembly.Location, typeof(Runner).FullName);
            return runner.Run(Path.GetFullPath(simhub), Path.GetFullPath(plugin), filter);
        }
    }

    internal sealed class Runner : MarshalByRefObject
    {
        public int Run(string simhub, string pluginPath, string filter)
        {
            var plugin = Assembly.LoadFile(pluginPath);
            AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
            {
                string name = new AssemblyName(e.Name).Name;
                if (name == plugin.GetName().Name) return plugin;
                string file = Path.Combine(simhub, name + ".dll");
                return File.Exists(file) ? Assembly.LoadFrom(file) : null;
            };

            int failed = 0;
            // WPF objects (the stores' weak events) belong to an STA thread.
            var thread = new Thread(() => failed = RunAll(filter));
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            return failed;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static Assembly UsedPlugin() => typeof(Azom.Settings.MozaProfile).Assembly;

        private static int RunAll(string filter)
        {
            var used = UsedPlugin();
            Console.WriteLine($"Plugin: {used.Location}");
            var tests = typeof(Runner).Assembly.GetTypes()
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                .Where(m => m.Name.StartsWith("Test", StringComparison.Ordinal) && m.GetParameters().Length == 0)
                .Where(m => $"{m.DeclaringType.Name}.{m.Name}".Contains(filter))
                .OrderBy(m => m.DeclaringType.Name).ThenBy(m => m.Name).ToList();
            int failed = 0;
            foreach (var m in tests)
            {
                string name = $"{m.DeclaringType.Name}.{m.Name}";
                try { m.Invoke(null, null); Console.WriteLine($"PASS {name}"); }
                catch (TargetInvocationException ex)
                {
                    failed++;
                    Console.WriteLine($"FAIL {name}: {ex.InnerException}");
                }
            }
            Console.WriteLine($"{tests.Count - failed}/{tests.Count} passed");
            return failed == 0 && tests.Count > 0 ? 0 : 1;
        }
    }

    internal static class Check
    {
        public static void True(bool cond, string what) { if (!cond) throw new Exception(what); }
        public static void Equal<T>(T expected, T actual, string what)
        {
            if (!Equals(expected, actual)) throw new Exception($"{what}: expected {expected}, got {actual}");
        }
    }
}
