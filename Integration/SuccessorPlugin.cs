using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SimHub.Plugins;

namespace MozaPlugin.Integration
{
    /// <summary>
    /// Coexistence with AZOM 2.0 (AzomPlugin.dll, plugin class Azom.AzomPlugin).
    /// Only one of the two may be active in a session: both would attach
    /// same-named device extensions, open the same ports and deploy the same
    /// files. While 2.0 is enabled this plugin stays dormant; 2.0 then retires
    /// MozaPlugin.dll. See docs/azom-2.0-migration.md.
    /// </summary>
    internal static class SuccessorPlugin
    {
        internal const string DllName = "AzomPlugin.dll";
        private const string AssemblyName = "AzomPlugin";
        private const string ClassName = "Azom.AzomPlugin";

        // The relative path SimHubWPF itself reads and writes (PluginsData\PluginsActivation.json).
        private static readonly string ActivationPath = Path.Combine("PluginsData", "PluginsActivation.json");
        // FromJsonFileWithVersionning's default fallback depth.
        private const int ActivationBackups = 5;

        private static readonly object s_lock = new object();
        // SimHub builds a new PluginManager, and a new plugin set, on every plugin
        // reload (game switch, plugin enable/disable), so the decision is per manager.
        private static PluginManager? s_decidedFor;
        private static bool s_dormant;
        // -1 = the extension filter hasn't attached anything yet, 0 = attached
        // while active, 1 = withheld while dormant. Fixed for the process.
        private static int s_filterDecision = -1;
        private static volatile bool s_activationRequested;
        private static volatile bool s_restartRequired;

        internal static string? DllPath
        {
            get
            {
                try
                {
                    string? dir = Path.GetDirectoryName(typeof(SuccessorPlugin).Assembly.Location);
                    return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, DllName);
                }
                catch { return null; }
            }
        }

        internal static bool IsInstalled
        {
            get
            {
                string? path = DllPath;
                try { return path != null && File.Exists(path); }
                catch { return false; }
            }
        }

        /// <summary>
        /// True while AZOM 2.0 is enabled in the current plugin set. Until SimHub
        /// has built that set the answer falls back to the DLL being present, and
        /// isn't cached.
        /// </summary>
        internal static bool IsDormant
        {
            get
            {
                PluginManager? pm;
                try { pm = PluginManager.GetInstance(); }
                catch { pm = null; }
                lock (s_lock)
                {
                    if (pm != null && ReferenceEquals(pm, s_decidedFor)) return s_dormant;
                    bool? enabled = pm == null ? null : IsEnabledIn(pm);
                    if (enabled == null) return IsInstalled;
                    s_decidedFor = pm;
                    s_dormant = enabled.Value;
                    if (s_dormant)
                        MozaLog.Info("[AZOM] AZOM 2.0 is enabled — this plugin stays dormant this session");
                    else if (IsInstalled)
                        MozaLog.Info($"[AZOM] {DllName} is installed but not enabled — staying active");
                    return s_dormant;
                }
            }
        }

        // Null while the plugin set isn't built yet (it always holds SimHub's core plugins).
        private static bool? IsEnabledIn(PluginManager pm)
        {
            try
            {
                var plugins = pm.GetPlugins<IPlugin>().ToList();
                if (plugins.Count == 0) return null;
                return plugins.Any(p => p != null && string.Equals(
                    p.GetType().Assembly.GetName().Name, AssemblyName, StringComparison.OrdinalIgnoreCase));
            }
            catch { return null; }
        }

        /// <summary>Records the mode the extension filter attached (or withheld) extensions in.</summary>
        internal static void NoteFilterDecision(bool dormant)
            => Interlocked.CompareExchange(ref s_filterDecision, dormant ? 1 : 0, -1);

        /// <summary>
        /// A restart is needed: a switch or removal was requested, or the plugin set
        /// changed mid-process and devices still carry the other mode's extensions
        /// (SimHub attaches them once per process).
        /// </summary>
        internal static bool RestartRequired
        {
            get
            {
                if (s_restartRequired) return true;
                int filter = Volatile.Read(ref s_filterDecision);
                return filter >= 0 && (filter == 1) != IsDormant;
            }
        }

        internal static void MarkRestartRequired() => s_restartRequired = true;

        /// <summary>AZOM 2.0 is set to start with the next SimHub launch.</summary>
        internal static bool ActivationRequested => s_activationRequested;

        /// <summary>
        /// Enables AZOM 2.0 for the next start. Applied now, and again from End,
        /// since SimHub rewrites the file from its own list on exit before plugins end.
        /// </summary>
        internal static void RequestActivation()
        {
            s_activationRequested = true;
            SeedActivationIfRequested();
        }

        /// <summary>Called from End. No-op unless <see cref="RequestActivation"/> ran this process.</summary>
        internal static void SeedActivationIfRequested()
        {
            if (!s_activationRequested) return;
            try { SeedActivation(); }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not enable AZOM 2.0 in {ActivationPath}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>Renames AzomPlugin.dll to .old so SimHub stops loading it.</summary>
        internal static bool Remove()
        {
            string? path = DllPath;
            if (path == null) return false;
            try
            {
                if (!File.Exists(path)) return true;
                string old = path + ".old";
                if (File.Exists(old)) File.Delete(old);
                File.Move(path, old);
                s_restartRequired = true;
                MozaLog.Info($"[AZOM] Removed {DllName} (renamed to {DllName}.old)");
                return true;
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Could not remove {DllName}: {ex.GetType().Name}: {ex.Message}");
                return false;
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

            var legacy = FindEntry(list, typeof(MozaPlugin).FullName!);
            var entry = FindEntry(list, ClassName);
            if (entry == null)
            {
                entry = new JObject { ["ClassName"] = ClassName };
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
