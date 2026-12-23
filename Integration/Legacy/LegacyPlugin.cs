using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;

namespace Azom.Integration
{
    /// <summary>
    /// Coexistence with AZOM 1.x (MozaPlugin.dll, plugin class MozaPlugin.MozaPlugin).
    /// Only one of the two may be active in a session: both would attach
    /// same-named device extensions, open the same ports and deploy the same
    /// files. 1.7.8 and later go dormant while 2.0 is enabled; earlier 1.x
    /// doesn't know about 2.0, so while one of those is enabled 2.0 stays
    /// dormant instead. Either way 2.0 retires MozaPlugin.dll and asks for a
    /// restart. See docs/azom-2.0-migration.md.
    /// </summary>
    internal static class LegacyPlugin
    {
        internal const string DllName = "MozaPlugin.dll";
        private const string AssemblyName = "MozaPlugin";
        private const string ClassName = "MozaPlugin.MozaPlugin";
        // Carried by 1.7.8 and later: goes dormant while 2.0 is enabled.
        private const string SuccessorAwareKey = "AzomSuccessorAware";

        // The relative path SimHubWPF itself reads and writes (PluginsData\PluginsActivation.json).
        private static readonly string ActivationPath = Path.Combine("PluginsData", "PluginsActivation.json");
        // FromJsonFileWithVersionning's default fallback depth.
        private const int ActivationBackups = 5;

        private static readonly object s_lock = new object();
        // SimHub builds a new PluginManager, and a new plugin set, on every plugin
        // reload (game switch, plugin enable/disable), so the decision is per manager.
        private static PluginManager? s_decidedFor;
        private static bool s_dormant;
        private static bool s_selfEnabled;
        private static volatile bool s_activationRequested;
        private static volatile string? s_retireError;

        internal static string? DllPath
        {
            get
            {
                try
                {
                    string? dir = Path.GetDirectoryName(typeof(LegacyPlugin).Assembly.Location);
                    return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, DllName);
                }
                catch { return null; }
            }
        }

        /// <summary>
        /// 1.x assemblies loaded in this process. SimHub loads every DLL at startup
        /// and never unloads one, so a retired (.old) DLL stays here until a restart.
        /// </summary>
        private static List<Assembly> LoadedAssemblies()
        {
            var list = new List<Assembly>();
            try
            {
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (IsLegacy(a)) list.Add(a);
                }
            }
            catch { }
            return list;
        }

        // FullName ("MozaPlugin, Version=…") is cached by the runtime; GetName() isn't,
        // and the banner asks twice a second.
        private static bool IsLegacy(Assembly a)
        {
            try { return a.FullName?.StartsWith(AssemblyName + ",", StringComparison.OrdinalIgnoreCase) == true; }
            catch { return false; }
        }

        private static bool IsSuccessorAware(Assembly a)
        {
            try
            {
                return a.GetCustomAttributes(typeof(AssemblyMetadataAttribute), false)
                    .OfType<AssemblyMetadataAttribute>()
                    .Any(m => m.Key == SuccessorAwareKey && m.Value == "1");
            }
            catch { return false; }
        }

        // Dormant: a 1.x that doesn't know about 2.0 is enabled. selfEnabled: 2.0 is
        // in the plugin set. Until SimHub has built that set every loaded plugin is
        // assumed enabled, and the answer isn't cached.
        private static void Decide(out bool dormant, out bool selfEnabled)
        {
            PluginManager? pm;
            try { pm = PluginManager.GetInstance(); }
            catch { pm = null; }
            lock (s_lock)
            {
                if (pm != null && ReferenceEquals(pm, s_decidedFor))
                {
                    dormant = s_dormant;
                    selfEnabled = s_selfEnabled;
                    return;
                }
                var plugins = pm == null ? null : EnabledPlugins(pm);
                if (plugins == null)
                {
                    dormant = LoadedAssemblies().Any(a => !IsSuccessorAware(a));
                    selfEnabled = true;
                    return;
                }
                s_decidedFor = pm;
                s_dormant = plugins.Any(p => IsLegacy(p.GetType().Assembly) && !IsSuccessorAware(p.GetType().Assembly));
                s_selfEnabled = plugins.Any(p => p.GetType().Assembly == typeof(LegacyPlugin).Assembly);
                if (s_dormant)
                    MozaLog.Info("[AZOM] An AZOM 1.x without 2.0 support is enabled — this plugin stays dormant this session");
                else if (plugins.Any(p => IsLegacy(p.GetType().Assembly)))
                    MozaLog.Info("[AZOM] AZOM 1.x is enabled and steps aside for 2.0 this session");
                dormant = s_dormant;
                selfEnabled = s_selfEnabled;
            }
        }

        // Null while the plugin set isn't built yet (it always holds SimHub's core plugins).
        private static List<IPlugin>? EnabledPlugins(PluginManager pm)
        {
            try
            {
                var plugins = pm.GetPlugins<IPlugin>().Where(p => p != null).ToList();
                return plugins.Count == 0 ? null : plugins;
            }
            catch { return null; }
        }

        /// <summary>True while a 1.x that predates 1.7.8 is enabled: it owns the hardware.</summary>
        internal static bool IsDormant
        {
            get
            {
                Decide(out bool dormant, out _);
                return dormant;
            }
        }

        /// <summary>
        /// The extension filter yields nothing while a 1.x filter attaches its
        /// same-named extensions: before 1.7.8 it always does, from 1.7.8 on
        /// unless 2.0 is enabled. Two same-named extensions on one device make
        /// every device save throw.
        /// </summary>
        internal static bool WithholdExtensions
        {
            get
            {
                var loaded = LoadedAssemblies();
                if (loaded.Count == 0) return false;
                if (loaded.Any(a => !IsSuccessorAware(a))) return true;
                Decide(out _, out bool selfEnabled);
                return !selfEnabled;
            }
        }

        /// <summary>
        /// 1.x is loaded alongside this session. Only a restart unloads it (once
        /// MozaPlugin.dll is retired); until then devices, ShakeIt and Motion may
        /// still bind its types.
        /// </summary>
        internal static bool RestartRequired => LoadedAssemblies().Count > 0;

        /// <summary>Why the last retire attempt failed; null when it didn't.</summary>
        internal static string? RetireError => s_retireError;

        /// <summary>
        /// Renames a MozaPlugin.dll next to this DLL to .old, so SimHub stops loading
        /// it, and enables 2.0 for the next start. Run by every Init, active or
        /// dormant. Windows allows renaming a loaded DLL.
        /// </summary>
        internal static void RetireIfPresent()
        {
            string? path = DllPath;
            if (path == null) return;
            try
            {
                if (!File.Exists(path)) return;
                string old = path + ".old";
                if (File.Exists(old)) File.Delete(old);
                File.Move(path, old);
                s_retireError = null;
                MozaLog.Info($"[AZOM] Retired AZOM 1.x ({DllName} renamed to {DllName}.old) — restart SimHub to finish");
                RequestActivation();
            }
            catch (Exception ex)
            {
                s_retireError = ex.Message;
                MozaLog.Warn($"[AZOM] Could not retire {DllName}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// Enables 2.0 for the next start. Applied now, and again from End, since
        /// SimHub rewrites the file from its own list on exit before plugins end.
        /// </summary>
        private static void RequestActivation()
        {
            s_activationRequested = true;
            SeedActivationIfRequested();
        }

        /// <summary>Called from End. No-op unless MozaPlugin.dll was retired this process.</summary>
        internal static void SeedActivationIfRequested()
        {
            if (!s_activationRequested) return;
            try { SeedActivation(); }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not enable AZOM 2.0 in {ActivationPath}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // Adds or enables the 2.0 entry. The left-menu pin carries over from 1.x.
        // SimHub matches entries on the full class name or its last segment.
        private static void SeedActivation()
        {
            string path = Path.GetFullPath(ActivationPath);
            var list = ReadActivation(path);
            if (list == null || list.Count == 0)
            {
                // An empty file makes SimHub enable every plugin, 2.0 included.
                MozaLog.Warn($"[AZOM] {ActivationPath} is missing or unreadable — not seeding AZOM 2.0");
                return;
            }

            string self = typeof(AzomPlugin).FullName!;
            var legacy = FindEntry(list, ClassName);
            var entry = FindEntry(list, self);
            if (entry == null)
            {
                entry = new JObject { ["ClassName"] = self };
                list.Add(entry);
            }
            entry["IsEnabled"] = true;
            if (legacy != null)
            {
                foreach (var key in new[] { "ShowInMainMenu", "ShowInMainMenuPosition" })
                {
                    var v = legacy[key];
                    if (v != null) entry[key] = v.DeepClone();
                }
            }

            string json = list.ToString(Formatting.Indented);
            if (File.Exists(path) && File.ReadAllText(path) == json) return;
            WriteReplacing(path, json);
            MozaLog.Info($"[AZOM] Enabled AZOM 2.0 in {ActivationPath}");
        }

        private static JObject? FindEntry(JArray list, string className)
        {
            string last = LastSegment(className);
            foreach (var token in list)
            {
                if (token is not JObject o) continue;
                string? name = (string?)o["ClassName"];
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (name == className || LastSegment(name!) == last) return o;
            }
            return null;
        }

        private static string LastSegment(string className)
        {
            int dot = className.LastIndexOf('.');
            return dot < 0 ? className : className.Substring(dot + 1);
        }

        // Main file, then _Backups\PluginsActivation_b1..b5.json, the way SimHub reads it.
        private static JArray? ReadActivation(string path)
        {
            string dir = Path.GetDirectoryName(path) ?? "";
            string name = Path.GetFileNameWithoutExtension(path);
            string ext = Path.GetExtension(path);
            for (int i = 0; i <= ActivationBackups; i++)
            {
                string p = i == 0 ? path : Path.Combine(dir, "_Backups", $"{name}_b{i}{ext}");
                try
                {
                    if (!File.Exists(p)) continue;
                    if (JToken.Parse(File.ReadAllText(p)) is JArray a) return a;
                }
                catch (Exception ex)
                {
                    MozaLog.Debug($"[AZOM] {Path.GetFileName(p)} unreadable: {ex.Message}");
                }
            }
            return null;
        }

        // Write beside the target, then swap, so a crash never leaves a truncated file.
        private static void WriteReplacing(string path, string content)
        {
            string tmp = path + ".azom.tmp";
            string aside = path + ".azom.bak";
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            try
            {
                if (!File.Exists(path))
                {
                    File.Move(tmp, path);
                    return;
                }
                if (File.Exists(aside)) File.Delete(aside);
                File.Move(path, aside);
                try { File.Move(tmp, path); }
                catch
                {
                    if (!File.Exists(path)) File.Move(aside, path);
                    throw;
                }
                File.Delete(aside);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }
}
