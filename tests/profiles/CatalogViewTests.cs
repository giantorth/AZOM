using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Azom;
using Azom.Devices;
using Azom.Devices.MBooster;
using Azom.Settings;
using Azom.Settings.Catalog;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SimHub.Plugins.ProfilesCommon;

namespace ProfileTests
{
    /// <summary>The settings catalog's view of a device that isn't connected.</summary>
    public static class CatalogViewTests
    {
        internal static AzomPlugin Plugin(AzomPluginSettings settings)
        {
            var plugin = new AzomPlugin();
            void Put(string name, object value) => typeof(AzomPlugin).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(plugin, value);
            Put("_settings", settings);
            Put("_data", new MozaData());
            // Saves go nowhere: a debounce timer nothing listens to.
            var saves = new ProfileCoordinator(plugin);
            typeof(ProfileCoordinator).GetField("_saveDebounceTimer", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(saves, new System.Timers.Timer(500) { AutoReset = false });
            Put("_profileCoordinator", saves);
            Put("_deviceProfiles", new DeviceProfileCoordinator(plugin, saves));
            Put("_hardwareApplier", new Azom.Hardware.HardwareApplier(plugin, plugin.Data, null, null, new DeviceDetectionState(), null));
            Put("_wheelDeviceBindings", new WheelDeviceBindings(plugin, plugin.Data, new DeviceDetectionState()));
            Put("_baseFfbRescale", new BaseFfbRescale(plugin));
            return plugin;
        }

        /// <summary>SimHub's plugin manager with no game, which starting a profile list reads.</summary>
        internal static void WithoutAGame(Action run)
        {
            var instance = typeof(SimHub.Plugins.PluginManager).GetField("Instance", BindingFlags.Static | BindingFlags.NonPublic);
            var manager = typeof(SimHub.Plugins.PluginManager).GetField("_manager", BindingFlags.Instance | BindingFlags.NonPublic);
            var was = instance.GetValue(null);
            var stand = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(SimHub.Plugins.PluginManager));
            manager.SetValue(stand, new NoGame(manager.FieldType).GetTransparentProxy());
            instance.SetValue(null, stand);
            try { run(); }
            finally { instance.SetValue(null, was); }
        }

        private sealed class NoGame : System.Runtime.Remoting.Proxies.RealProxy
        {
            public NoGame(Type type) : base(type) { }

            public override System.Runtime.Remoting.Messaging.IMessage Invoke(System.Runtime.Remoting.Messaging.IMessage message)
            {
                var call = (System.Runtime.Remoting.Messaging.IMethodCallMessage)message;
                var type = ((MethodInfo)call.MethodBase).ReturnType;
                object result = type == typeof(string) ? "" : type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
                return new System.Runtime.Remoting.Messaging.ReturnMessage(result, null, 0, call.LogicalCallContext, call);
            }
        }

        private static Dictionary<string, string> Read(AzomPlugin plugin, DeviceProfileKind kind, Guid page, object profile) =>
            new SettingsCatalog(plugin, new CatalogView(kind, page, profile)).Settings
                .ToDictionary(s => s.Id, s => (s.Get(profile) is JToken raw && raw.Type != JTokenType.Null ? s.Value.Show(raw) + "|" + raw : "") + "|" + s.Label());

        private static object Other(Type t, object now)
        {
            t = Nullable.GetUnderlyingType(t) ?? t;
            if (t == typeof(int)) return (int)(now ?? 0) == 1 ? 2 : 1;
            if (t == typeof(byte)) return (byte)((byte)now == 1 ? 2 : 1);
            if (t == typeof(ushort)) return (ushort)((ushort)now == 1 ? 2 : 1);
            if (t == typeof(float)) return (float)(now ?? 0f) == 1f ? 2f : 1f;
            if (t == typeof(double)) return (double)(now ?? 0d) == 1d ? 2d : 1d;
            if (t == typeof(bool)) return !(bool)(now ?? false);
            if (t == typeof(string)) return "x" + now;
            if (t.IsEnum) return Enum.GetValues(t).Cast<object>().First(v => !v.Equals(now));
            if (t == typeof(int[])) return Enumerable.Repeat(1, 32).ToArray();
            if (t == typeof(float[])) return Enumerable.Repeat(1f, 12).ToArray();
            if (t == typeof(bool[])) return Enumerable.Repeat(true, 32).ToArray();
            return null;
        }

        /// <summary>Every stored value of a profile shows up in the view: change it, and some setting reads differently.</summary>
        private static List<string> Unseen(AzomPlugin plugin, DeviceProfileKind kind, Guid page, object profile, object owner, string path)
        {
            var missing = new List<string>();
            foreach (var prop in owner.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                         .Where(p => p.CanWrite && p.CanRead && p.GetIndexParameters().Length == 0 && p.GetCustomAttribute<JsonIgnoreAttribute>() == null))
            {
                var was = prop.GetValue(owner);
                var other = Other(prop.PropertyType, was);
                if (other == null)
                {
                    if (prop.PropertyType.IsClass && !typeof(IEnumerable).IsAssignableFrom(prop.PropertyType))
                    {
                        if (was == null) prop.SetValue(owner, Activator.CreateInstance(prop.PropertyType));
                        missing.AddRange(Unseen(plugin, kind, page, profile, prop.GetValue(owner), path + prop.Name + "."));
                        prop.SetValue(owner, was);
                    }
                    else missing.Add(path + prop.Name + "?");
                    continue;
                }
                var before = Read(plugin, kind, page, profile);
                prop.SetValue(owner, other);
                var after = Read(plugin, kind, page, profile);
                prop.SetValue(owner, was);
                if (before.Count == after.Count && before.All(kv => after.TryGetValue(kv.Key, out var v) && v == kv.Value)) missing.Add(path + prop.Name);
            }
            return missing;
        }

        /// <summary><paramref name="known"/>: what isn't a setting of the profile, by its name or its end.</summary>
        private static void Covered(DeviceProfileKind kind, Guid page, AzomPluginSettings settings, object profile, params string[] known) =>
            Covered(kind, page, settings, profile, profile, known);

        private static void Covered(DeviceProfileKind kind, Guid page, AzomPluginSettings settings, object profile, object owner, string[] known)
        {
            var missing = Unseen(Plugin(settings), kind, page, profile, owner, "").Where(m => !known.Any(k => m == k || m.EndsWith("." + k))).ToList();
            Check.Equal("", string.Join(", ", missing), kind + ": stored values the view doesn't show");
        }

        internal static AzomPluginSettings Settings(Action<DeviceProfileRegistry> fill)
        {
            var s = new AzomPluginSettings { DeviceProfilesSplit = true, MainProfilesSplit = true, DeviceProfiles = new DeviceProfileRegistry() };
            fill(s.DeviceProfiles);
            return s;
        }

        private static Guid Wheel(string prefix) => WheelDeviceRef.ForModel(prefix, 1).DefinitionGuid;

        public static void TestPedalsCovered() { var p = new MozaPedalsProfile(); var l = new MozaPedalsProfileStore(); l.Profiles.Add(p); Covered(DeviceProfileKind.Pedals, Guid.Empty, Settings(r => r.Pedals = l), p); }
        public static void TestHandbrakeCovered() { var p = new MozaHandbrakeProfile(); var l = new MozaHandbrakeProfileStore(); l.Profiles.Add(p); Covered(DeviceProfileKind.Handbrake, Guid.Empty, Settings(r => r.Handbrake = l), p); }
        public static void TestHgpCovered() { var p = new MozaHgpProfile(); var l = new MozaHgpProfileStore(); l.Profiles.Add(p); Covered(DeviceProfileKind.Hgp, Guid.Empty, Settings(r => r.Hgp = l), p, "HgpHidMode"); }
        public static void TestSgpCovered() { var p = new MozaSgpProfile(); var l = new MozaSgpProfileStore(); l.Profiles.Add(p); Covered(DeviceProfileKind.Sgp, Guid.Empty, Settings(r => r.Sgp = l), p, "SgpHidMode"); }
        public static void TestAb9Covered() { var p = new MozaAb9Profile(); var l = new MozaAb9ProfileStore(); l.Profiles.Add(p); Covered(DeviceProfileKind.Ab9, Guid.Empty, Settings(r => r.Ab9 = l), p); }
        public static void TestPedalHapticsCovered() { var p = new MozaPedalHapticsProfile(); var l = new MozaPedalHapticsProfileStore(); l.Profiles.Add(p); Covered(DeviceProfileKind.PedalHaptics, Guid.Empty, Settings(r => r.PedalHaptics = l), p,
            new[] { "TractionControl", "Abs", "Lockup", "BrakeThreshold", "Engine", "ClutchBite", "WheelSlip", "RoadTexture" }.SelectMany(e => new[] { e + ".VibrateOnNeutral", e + ".DebounceMs" }).ToArray()); }
        public static void TestMotionCovered() { var p = new MozaMotionProfile(); var l = new MozaMotionProfileStore(); l.Profiles.Add(p); Covered(DeviceProfileKind.Motion, Guid.Empty, Settings(r => r.Motion = l), p); }
        public static void TestStalksCovered() { var p = new MozaStalksProfile(); var l = new MozaStalksProfileStore(); l.Profiles.Add(p); Covered(DeviceProfileKind.Stalks, Guid.Empty, Settings(r => r.Stalks = l), p, "ButtonActions?", "KeyHoldMs", "KeyGapMs"); }

        public static void TestBaseCovered()
        {
            var p = new MozaBaseDeviceProfile();
            var l = new MozaBaseDeviceProfileStore();
            l.Profiles.Add(p);
            var page = Guid.Parse(MozaDeviceConstants.ResolveBaseGuid("R12"));
            Covered(DeviceProfileKind.Base, page, Settings(r => r.Bases = new Dictionary<Guid, MozaBaseDeviceProfileStore> { [page] = l }), p,
                typeof(MozaBaseDeviceProfile).GetProperties().Select(x => x.Name).Where(n => n.StartsWith("BaseAmbient")).ToArray());
        }

        // The screen's brightness and standby went to the wheel; a key brings its name, path and page along.
        private static readonly string[] s_notProfiled = { "DashDisplayBrightness", "DashDisplayStandbyMin", "TelemetryProfileName", "TelemetryMzdashPath", "TelemetryDashboardPage",
            "ChannelMappings?", "Fsr1Mappings?", "Cm1Mappings?" };

        public static void TestWheelCovered()
        {
            // Models with per-knob modes and a turning picture; no one wheel has them all.
            var missing = new[] { "W17", "FSR", "VGS", "ES" }.Select(prefix =>
            {
                var p = new MozaWheelProfile { WheelRpmIndicatorMode = 1 };
                var l = new MozaWheelProfileStore();
                l.Profiles.Add(p);
                var page = Wheel(prefix);
                return (IEnumerable<string>)Unseen(Plugin(Settings(r => r.Wheels = new Dictionary<Guid, MozaWheelProfileStore> { [page] = l })), DeviceProfileKind.Wheel, page, p, p, "");
            }).Aggregate((a, b) => a.Intersect(b)).Except(s_notProfiled).ToList();
            Check.Equal("", string.Join(", ", missing), "stored values no wheel's view shows");
        }

        public static void TestDashCovered()
        {
            foreach (var page in new[] { AzomPlugin.Cm1PageGuid, AzomPlugin.Cm2PageGuid })
            {
                var p = new MozaDashProfile();
                var l = new MozaDashProfileStore();
                l.Profiles.Add(p);
                Covered(DeviceProfileKind.Dash, page, Settings(r => r.Dashes = new Dictionary<Guid, MozaDashProfileStore> { [page] = l }), p,
                    page == AzomPlugin.Cm1PageGuid ? s_notProfiled.Concat(new[] { "TelemetryDashboardKey" }).ToArray() : s_notProfiled);
            }
        }

        public static void TestFcsCovered()
        {
            var p = new MozaFcsDeviceProfile();
            var l = new MozaFcsDeviceProfileStore();
            l.Profiles.Add(p);
            Covered(DeviceProfileKind.Fcs, DeviceProfileCoordinator.FcsPageGuid, Settings(r => r.Fcs = new Dictionary<Guid, MozaFcsDeviceProfileStore> { [DeviceProfileCoordinator.FcsPageGuid] = l }), p);
        }

        public static void TestMBoosterCovered()
        {
            foreach (var role in new[] { MBoosterRole.Brake, MBoosterRole.Clutch })
            {
                var unit = new MBoosterDeviceSettings { Role = role, MaxForceKg = 55 };
                var p = new MozaMBoosterDeviceProfile { MBoosterSettings = new Dictionary<string, MBoosterDeviceSettings> { ["mbooster:test"] = unit } };
                var l = new MozaMBoosterDeviceProfileStore();
                l.Profiles.Add(p);
                var page = DeviceProfileCoordinator.MBoosterPageGuid;
                var s = Settings(r => r.MBoosters = new Dictionary<Guid, MozaMBoosterDeviceProfileStore> { [page] = l });
                // Every effect has the members of all of them; the retired curve and sleep time are only migrated.
                var unused = new List<string> { "AxisRoles?", "CustomEffects?", "Pedals?", "SegmentEffects?", "CurveY", "CurveX", "LegacySleepMinutes", "MaxForceUncapped" };
                string[] fade = { "BrakeFadeOnsetC", "BrakeFadeFullC", "BrakeFadeAddedTravelMm", "BrakeFadeAddedThresholdPct", "BrakeFadeSourceFormula", "BrakeFadeUpdateSec" };
                string[] own = { "IntensityPct", "FrequencyHz", "SmoothnessPct", "GainPct", "TriggerLevelPct", "DecayPct", "VibrateOnNeutral", "DebounceMs", "MaxTravelMm", "ResponseSpeedPct" };
                var used = new Dictionary<string, string[]>
                {
                    ["Engine"] = new[] { "IntensityPct" }, ["TractionControl"] = new[] { "IntensityPct", "FrequencyHz" }, ["WheelSpin"] = new[] { "IntensityPct", "FrequencyHz" },
                    ["GearShift"] = new[] { "IntensityPct", "FrequencyHz", "VibrateOnNeutral", "DebounceMs" }, ["RoadTexture"] = new[] { "IntensityPct", "SmoothnessPct", "GainPct" },
                    ["GForce"] = new[] { "MaxTravelMm", "ResponseSpeedPct" }, ["Abs"] = new[] { "IntensityPct", "FrequencyHz", "SmoothnessPct" },
                    ["Lockup"] = new[] { "IntensityPct", "FrequencyHz" }, ["Threshold"] = new[] { "IntensityPct", "FrequencyHz", "TriggerLevelPct", "DecayPct" }, ["BrakeFade"] = fade,
                };
                var brakeOnly = new[] { "Abs", "Lockup", "Threshold", "BrakeFade" };
                foreach (var e in used)
                {
                    bool gone = role != MBoosterRole.Brake && brakeOnly.Contains(e.Key);
                    unused.AddRange(own.Concat(fade).Concat(new[] { "Enabled" }).Where(m => gone || (m != "Enabled" && !e.Value.Contains(m))).Select(m => e.Key + "." + m));
                }
                if (role != MBoosterRole.Clutch) unused.AddRange(typeof(MBoosterAutoBiteFeel).GetProperties().Select(x => "AutoBiteFeel." + x.Name));
                // Off, it doesn't matter where it would be.
                else unused.Add("AutoBiteFeel.Manual");
                Covered(DeviceProfileKind.MBooster, page, s, p, unit, unused.ToArray());
            }
        }

        private sealed class OpenPort : System.Runtime.Remoting.Proxies.RealProxy
        {
            public OpenPort(Type type) : base(type) { }

            public override System.Runtime.Remoting.Messaging.IMessage Invoke(System.Runtime.Remoting.Messaging.IMessage message)
            {
                var call = (System.Runtime.Remoting.Messaging.IMethodCallMessage)message;
                var type = ((MethodInfo)call.MethodBase).ReturnType;
                object result = type == typeof(bool) ? true : type == typeof(string) ? "" : type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
                return new System.Runtime.Remoting.Messaging.ReturnMessage(result, null, 0, call.LogicalCallContext, call);
            }
        }

        private static void Put(object o, string field, object value) => o.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(o, value);

        /// <summary>A connected unit: what its heartbeat says per channel, and its pedal-role map.</summary>
        internal static MBoosterDeviceController Unit(AzomPlugin plugin, string identity, bool[] connected, byte[] types, int[] axisOfChannel)
        {
            var c = new MBoosterDeviceController(identity, "COM9", () => plugin.GetOrCreateMBoosterSettings(identity), () => false);
            Put(c.Connection, "_port", new OpenPort(c.Connection.GetType().GetField("_port", BindingFlags.Instance | BindingFlags.NonPublic).FieldType).GetTransparentProxy());
            Put(c, "_slotConnected", connected);
            Put(c, "_slotTypes", types);
            Put(c, "_slotAxis", axisOfChannel);
            Put(c, "_deviceRoleMap", true);
            Put(c, "_axisTypeSeen", new[] { true, true, true });
            c.GetType().GetMethod("RederiveAxisViews", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(c, null);
            return c;
        }

        internal static void Attach(AzomPlugin plugin, MBoosterDeviceController unit)
        {
            var registry = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(MozaMBoosterRegistry));
            foreach (var type in new[] { typeof(MozaMBoosterRegistry), typeof(MozaMBoosterRegistry).BaseType })
                foreach (var f in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                             .Where(f => f.GetValue(registry) == null && f.FieldType.GetConstructor(Type.EmptyTypes) != null))
                    f.SetValue(registry, Activator.CreateInstance(f.FieldType));
            ((List<MBoosterDeviceController>)registry.GetType().BaseType.GetField("_order", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(registry)).Add(unit);
            Put(plugin, "_mboosterRegistry", registry);
        }

        /// <summary>Two units in one list: "mine", a passive throttle and a motor pedal set to clutch, and one left over.</summary>
        internal static (AzomPlugin Plugin, MozaMBoosterDeviceProfileStore List, MozaMBoosterDeviceProfile Profile) TwoMBoosters()
        {
            var p = new MozaMBoosterDeviceProfile { Name = "Default", MBoosterSettings = new Dictionary<string, MBoosterDeviceSettings>
            {
                ["a-other-1234"] = new MBoosterDeviceSettings { AxisRoles = new[] { MBoosterRole.Clutch, MBoosterRole.Brake, MBoosterRole.Throttle }, MaxForceKg = 60 },
                ["routedpedals:COM3"] = new MBoosterDeviceSettings { MaxForceKg = 200 },
                ["mine"] = new MBoosterDeviceSettings
                {
                    MaxForceKg = 20,
                    Pedals = new Dictionary<int, MBoosterPedalSettings>
                    {
                        [1] = new MBoosterPedalSettings { MaxForceKg = 30 },
                        [2] = new MBoosterPedalSettings { MaxForceKg = 10, InputCurveY = new[] { 1f, 2, 3, 4, 5, 6 }, AutoBiteFeel = new MBoosterAutoBiteFeel { Enabled = true } },
                    },
                },
            } };
            var l = new MozaMBoosterDeviceProfileStore();
            l.Profiles.Add(p);
            l.CurrentProfile = p;
            var s = Settings(r => r.MBoosters = new Dictionary<Guid, MozaMBoosterDeviceProfileStore> { [DeviceProfileCoordinator.MBoosterPageGuid] = l });
            s.MBoosterKnownPedals = new Dictionary<string, bool[]> { ["mine"] = new[] { true, true, false }, ["a-other-1234"] = new[] { true, true, true } };
            s.MBoosterKnownPedalTypes = new Dictionary<string, int[]> { ["mine"] = new[] { 2, 1, 0 } };
            s.MBoosterSleepMinutes = new Dictionary<string, int> { ["mine"] = 5, ["a-other-1234"] = 9 };
            return (Plugin(s), l, p);
        }

        // The motor pedal's channel is always B; its role puts it on the clutch axis.
        internal static void AttachMine(AzomPlugin plugin)
        {
            var unit = Unit(plugin, "mine", new[] { true, true, false }, new byte[] { 2, 1, 0 }, new[] { 0, 2, 1 });
            // What the passive throttle reports of itself.
            var held = (Dictionary<string, int>)unit.GetType().GetField("_outputRegs", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(unit);
            foreach (var (name, v) in new[] { ("dir", 0), ("min", 5), ("max", 95), ("y1", 10), ("y2", 20), ("y3", 30), ("y4", 40), ("y5", 100) })
                held[$"{unit.HostDeviceId:x2}:mbooster-throttle-{name}"] = v;
            Attach(plugin, unit);
        }

        public static void TestMBoosterPedalsAreTheUnits()
        {
            var (plugin, _, p) = TwoMBoosters();
            List<CatalogSetting> Of(string unit) => new SettingsCatalog(plugin, new CatalogView(DeviceProfileKind.MBooster, DeviceProfileCoordinator.MBoosterPageGuid, p, unit)).Settings.ToList();
            string Shown(string unit)
            {
                var all = Of(unit);
                return string.Join(" ", all.Where(x => x.Id.EndsWith("_role")).Select(x => x.Label().Split(':')[0].ToUpperInvariant() + "=" + x.Value.Show(x.Get(p)) + (x.List.IsProfiled ? "" : "!") + "/"
                    + all.FirstOrDefault(y => y.Id == x.Id.Replace("_role", "_max_force"))?.Get(p)));
            }
            string passive = " (" + Azom.Resources.Strings.DeviceName_PassivePedal.ToUpperInvariant() + ")";

            Check.Equal("CLUTCH=clutch/60", Shown("a-other-1234"), "the profile's role, where the unit's was never read");
            Check.Equal("THROTTLE=throttle/20 BRAKE=brake/30 CLUTCH=clutch/10", Shown("mine"), "never read: every axis with settings");
            plugin.Settings.MBoosterKnownAxes = new Dictionary<string, int[]> { ["mine"] = new[] { 0, 2, 1 } };
            string mine = "THROTTLE" + passive + "=throttle!/ CLUTCH=clutch!/10";
            Check.Equal(mine, Shown("mine"), "not connected: the pedals it had, with the unit's roles");
            plugin.Settings.MBoosterKnownAxes.Clear();
            AttachMine(plugin);
            Check.Equal(mine, Shown("mine"), "connected: the same from the unit itself");

            // Just connected: last time's types are there at once, the unit's own report takes up to a minute.
            var unit = plugin.MBoosterRegistry.Devices[0];
            void Rederive() => unit.GetType().GetMethod("RederiveAxisViews", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(unit, null);
            Put(unit, "_axisTypeSeen", new bool[3]);
            Put(unit, "_slotTypes", null);
            unit.SeedAxisTypes(new byte[] { 2, 1, 0 });
            Check.Equal(mine, Shown("mine"), "before the unit has reported its types");
            plugin.Settings.MBoosterKnownAxes = new Dictionary<string, int[]> { ["mine"] = new[] { 0, 2, 1 } };
            Put(unit, "_deviceRoleMap", false);
            Put(unit, "_slotAxis", new[] { 0, 1, 2 });
            Rederive();
            Check.Equal(mine, Shown("mine"), "and before its roles are read");

            Check.Equal("mine,a-other-1234", string.Join(",", plugin.DeviceProfiles.MBoosterUnits().Select(u => u.Key)), "the connected one first, no lanes of ordinary pedals");

            var clutch = Of("mine");
            JToken Value(string id) => clutch.First(x => x.Id == id) is var x && x.Get(p) is JToken raw ? x.Value.Show(raw) : null;
            Check.True(clutch.First(x => x.Id == "mbooster.clutch_feel_curve").Unused(Value) && !clutch.First(x => x.Id == "mbooster.clutch_auto_bite_width").Unused(Value), "the automatic bite point replaces the feel curve");
        }

        public static void TestTheUnitsRolesAreRemembered()
        {
            var (plugin, _, _) = TwoMBoosters();
            var unit = Unit(plugin, "mine", new[] { true, true, false }, new byte[] { 2, 1, 0 }, new[] { 0, 1, 2 });
            var heard = new List<string>();
            unit.ChannelAxesResolved += axes =>
            {
                heard.Add(string.Join(",", axes));
                typeof(AzomPlugin).GetMethod("OnMBoosterChannelAxesResolved", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(plugin, new object[] { "mine", axes });
            };
            void Roles(int t, int b, int c)
            {
                foreach (var (name, v) in new[] { ("mbooster-status-21", t), ("mbooster-status-22", b), ("mbooster-status-23", c) })
                    unit.GetType().GetMethod("StoreStatusRegister", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(unit, new object[] { unit.HostDeviceId, name, v });
                unit.GetType().GetMethod("RederiveAxisViews", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(unit, null);
            }
            Roles(1, 3, 2);
            Roles(1, 3, 2);
            Check.Equal("0,2,1", string.Join("|", heard), "the clutch's axis, once");
            Check.Equal("0,2,1", string.Join(",", plugin.Settings.MBoosterKnownAxes["mine"]), "saved");
            Roles(1, 2, 3);
            Check.Equal("0,1,2", string.Join(",", plugin.Settings.MBoosterKnownAxes["mine"]), "a role change on the unit follows");
        }

        private static (SettingsChanger Changer, CatalogProfile[] Profiles) Tools(AzomPlugin plugin, DeviceProfileKind kind, Guid page, object shown, SettingsChangeLog log)
        {
            var catalog = new SettingsCatalog(plugin, new CatalogView(kind, page, shown));
            return (new SettingsChanger(catalog.Settings, log, () => { }), catalog.Viewed.Profiles());
        }

        public static void TestCopyAndUndo()
        {
            var a = new MozaMBoosterDeviceProfile { Name = "A", MBoosterSettings = new Dictionary<string, MBoosterDeviceSettings>
            {
                ["mbooster:test"] = new MBoosterDeviceSettings
                {
                    Role = MBoosterRole.Clutch, MaxForceKg = 33, InputCurveY = new[] { 1f, 2, 3, 4, 5, 6 }, InputCurveX = new[] { 5f, 20, 30, 40, 50, 90 }, InputCurveEndY = 80,
                    CustomEffects = new List<MBoosterCustomEffect> { new MBoosterCustomEffect { Name = "Mine", Formula = "[Rpms]" } },
                    AutoBiteFeel = new MBoosterAutoBiteFeel { Enabled = true, Manual = true, ManualBitePct = 44 },
                },
            } };
            var b = new MozaMBoosterDeviceProfile { Name = "B" };
            var l = new MozaMBoosterDeviceProfileStore();
            l.Profiles.Add(a);
            l.Profiles.Add(b);
            var page = DeviceProfileCoordinator.MBoosterPageGuid;
            var plugin = Plugin(Settings(r => r.MBoosters = new Dictionary<Guid, MozaMBoosterDeviceProfileStore> { [page] = l }));
            var log = new SettingsChangeLog();
            var (changer, profiles) = Tools(plugin, DeviceProfileKind.MBooster, page, a, log);
            var before = Read(plugin, DeviceProfileKind.MBooster, page, a).Keys.ToDictionary(k => k, k => changer.Find(k).Get(b)?.ToString());
            var result = changer.Copy(changer.Settings, profiles[0], new[] { profiles[1] });
            Check.True(result["failed"] == null, "no write failed: " + result["failed"]);
            var from = Read(plugin, DeviceProfileKind.MBooster, page, a);
            foreach (var kv in from) Check.Equal(changer.Find(kv.Key).Get(a)?.ToString(), changer.Find(kv.Key).Get(b)?.ToString(), "copied " + kv.Key);
            Check.Equal("Mine", b.MBoosterSettings["mbooster:test"].CustomEffects[0].Name, "custom effect");
            b.MBoosterSettings["mbooster:test"].CustomEffects[0].Name = "Changed";
            Check.Equal("Mine", a.MBoosterSettings["mbooster:test"].CustomEffects[0].Name, "nothing is shared");
            b.MBoosterSettings["mbooster:test"].CustomEffects[0].Name = "Mine";

            var undone = changer.Undo((string)result["undo_id"]);
            Check.True(undone["not_undone"] == null, "all undone: " + undone["not_undone"]);
            foreach (var kv in before) Check.Equal(kv.Value ?? "", changer.Find(kv.Key).Get(b)?.ToString() ?? "", "undone " + kv.Key);
        }

        public static void TestMappingsShownAndCopied()
        {
            var map = new Dictionary<string, Dictionary<string, string>> { ["wheel:GT3"] = new Dictionary<string, string> { ["v1/gameData/Rpm"] = "DataCorePlugin.GameData.Rpms" } };
            var a = new MozaWheelProfile { ChannelMappings = map, TelemetryDashboardKey = "wheel:GT3", TelemetryDashboardPage = 2 };
            var b = new MozaWheelProfile();
            var l = new MozaWheelProfileStore();
            l.Profiles.Add(a);
            l.Profiles.Add(b);
            var page = Wheel("W17");
            var plugin = Plugin(Settings(r => r.Wheels = new Dictionary<Guid, MozaWheelProfileStore> { [page] = l }));
            var (changer, profiles) = Tools(plugin, DeviceProfileKind.Wheel, page, a, new SettingsChangeLog());
            Check.Equal("Rpm", (string)SettingsChanger.Shown(changer.Find("channels.map.wheel:GT3"), a)[0]["name"], "channel name");
            Check.Equal("GT3", (string)SettingsChanger.Shown(changer.Find("wheel_screen.dashboard"), a), "dashboard name");
            changer.Copy(changer.Settings.Where(s => s.Id == "channels.map.wheel:GT3" || s.Id == "wheel_screen.dashboard"), profiles[0], new[] { profiles[1] });
            Check.Equal("DataCorePlugin.GameData.Rpms", b.ChannelMappings["wheel:GT3"]["v1/gameData/Rpm"], "mapping");
            Check.Equal("wheel:GT3/2", b.TelemetryDashboardKey + "/" + b.TelemetryDashboardPage, "dashboard");
        }

        public static void TestProfileForAGame()
        {
            var any = new MozaPedalsProfile { Name = "any" };
            var ac = new MozaPedalsProfile { Name = "ac", GameCode = "AssettoCorsa" };
            var l = new MozaPedalsProfileStore();
            l.Profiles.Add(any);
            l.Profiles.Add(ac);
            var s = (IDeviceProfileStore)l;
            l.EnablePerGameProfile = true;
            foreach (ProfileSwitchingMode mode in Enum.GetValues(typeof(ProfileSwitchingMode)))
            {
                l.ProfileSwitchingMode = mode;
                if (mode == ProfileSwitchingMode.Last) continue;
                Check.Equal("ac", s.ForGame("AssettoCorsa")?.Name, mode + ": its own");
                Check.Equal("any", s.ForGame("IRacing")?.Name, mode + ": the one for every game");
            }
            l.ProfileSwitchingMode = ProfileSwitchingMode.LastPerGame;
            l.LastGameProfiles["iracing"] = ac.ProfileId;
            Check.Equal("ac", s.ForGame("IRacing")?.Name, "the last one picked there");
        }
    }
}
