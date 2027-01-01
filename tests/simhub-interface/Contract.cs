using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace SimHubInterfaceTest
{
    /// <summary>
    /// Every SimHub member the plugin reaches by name, checked against the loaded host
    /// with the same binding flags the plugin uses. Each check lists the plugin literals
    /// it covers; <see cref="Reconcile"/> then compares those against every reflection
    /// literal actually in the plugin's IL, so adding, renaming or dropping a lookup in
    /// the plugin without touching this file fails the run.
    ///
    /// Where the plugin keeps the lookup in a reusable helper or constant, the check calls
    /// that helper or reads that constant instead of restating it.
    /// </summary>
    internal sealed class Contract
    {
        private const BindingFlags NonPublicInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        private const BindingFlags PublicInstance = BindingFlags.Public | BindingFlags.Instance;
        private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        /// <summary>
        /// Reflection literals in the plugin that deliberately target no SimHub type
        /// (the plugin's own members, BCL types), with the reason.
        /// </summary>
        private static readonly Dictionary<string, string> NotSimHub = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["_CreateDelegate"] = "XAML compiler's GeneratedInternalTypeHelper, on System.Delegate",
        };

        /// <summary>GUID-keyed dictionaries on AzomPluginSettings not keyed by device page, with the reason.</summary>
        private static readonly Dictionary<string, string> NotPerPage = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["FfbStrengthBases"] = "keyed by the profile list holding the Base tab's settings, Guid.Empty = the main profiles",
        };

        private readonly Assembly _plugin;
        private readonly Type[] _types;
        private readonly Result _r;
        private readonly HashSet<string> _covered = new HashSet<string>(StringComparer.Ordinal);

        public Contract(Assembly plugin, Type[] types, Result result)
        {
            _plugin = plugin;
            _types = types;
            _r = result;
        }

        public void Run()
        {
            ControlMapper();
            Leds();
            Haptics();
            TrackMap();
            AcRawData();
            PropertyNames();
            Logging();
            Frozen();
            WheelPages();
            Reconcile();
        }

        // ── Integration/ControlMapper/ControlMapperBridge.cs ────────────────────────────────────
        private void ControlMapper()
        {
            const string A = "ControlMapper";
            var bridge = PluginType("Azom.Integration.ControlMapperBridge");
            var provider = PluginType("Azom.Integration.MozaVariantProvider");
            string cmName = Const(bridge, "ControlMapperPluginTypeName");

            var pm = HostType("SimHub.Plugins.PluginManager", "SimHub.Plugins");
            var cm = cmName == null ? null : pm?.Assembly.GetType(cmName, false);
            Check(A, cm != null, $"{cmName} exists in SimHub.Plugins", null, cmName);

            var getPlugin = Try(() => pm?.GetMethod("GetPlugin", PublicInstance, null, Type.EmptyTypes, null));
            Check(A, getPlugin != null && getPlugin.IsGenericMethodDefinition
                     && getPlugin.GetGenericArguments().Length == 1
                     && cm != null && Try(() => getPlugin.MakeGenericMethod(cm)) != null,
                "PluginManager.GetPlugin<T>() exists and accepts ControlMapperPlugin", null, "GetPlugin");

            var rw = Try(() => cm?.GetField("remapperWorker", NonPublicInstance));
            Check(A, rw != null, "ControlMapperPlugin.remapperWorker (non-public instance field)", null, "remapperWorker");

            var vh = Try(() => rw?.FieldType.GetField("variantHelper", NonPublicInstance));
            Check(A, vh != null, "RemapperWorker.variantHelper (non-public instance field)", null, "variantHelper");

            var vp = Try(() => vh?.FieldType.GetField("VariantProviders", NonPublicInstance));
            Check(A, vp != null, "VariantHelper.VariantProviders (non-public instance field)", null, "VariantProviders");
            if (vp != null)
            {
                var element = ElementOf(vp.FieldType);
                Check(A, typeof(IList).IsAssignableFrom(vp.FieldType) && provider != null
                         && element != null && element.IsAssignableFrom(provider),
                    "VariantHelper.VariantProviders is an IList that accepts MozaVariantProvider",
                    $"declared {vp.FieldType}", "VariantProviders");
            }

            // The bridge mutates the list under lock(variantHelper.GetType()), on the
            // assumption that SimHub's own Start/Stop take that same lock.
            var vhType = vh?.FieldType;
            var start = Try(() => vhType?.GetMethod("Start", PublicInstance, null, Type.EmptyTypes, null));
            var stop = Try(() => vhType?.GetMethod("Stop", PublicInstance, null, Type.EmptyTypes, null));
            Check(A, start != null && stop != null && Il.LocksOnOwnType(start) && Il.LocksOnOwnType(stop),
                "VariantHelper.Start()/Stop() lock on the VariantHelper type, the lock the bridge shares");

            var settingsField = Try(() => cm?.GetField("controlMapperPluginSettings", AnyInstance));
            Check(A, settingsField != null, "ControlMapperPlugin.controlMapperPluginSettings (instance field)",
                null, "controlMapperPluginSettings");
            var st = settingsField?.FieldType;

            var mappings = Prop(st, "ControllerMappings", PublicInstance, out string err);
            Check(A, mappings?.GetMethod != null && typeof(IList).IsAssignableFrom(mappings.PropertyType),
                "ControlMapperPluginSettings.ControllerMappings is a readable IList", err, "ControllerMappings");

            var mappingsType = mappings?.PropertyType;
            var collChanged = Try(() => mappingsType?.GetEvent("CollectionChanged", AnyInstance))
                              ?? mappingsType?.GetInterfaces().Select(i => Try(() => i.GetEvent("CollectionChanged")))
                                  .FirstOrDefault(e => e != null);
            var handler = Try(() => bridge?.GetMethod("OnControllerMappingsChanged", NonPublicInstance));
            Check(A, collChanged != null && handler != null && DelegateCompatible(collChanged.EventHandlerType, handler),
                "ControllerMappings.CollectionChanged binds ControlMapperBridge.OnControllerMappingsChanged",
                collChanged == null ? "event not found" : handler == null ? "bridge handler not found" : $"event type {collChanged.EventHandlerType}",
                "CollectionChanged", "OnControllerMappingsChanged");

            var recognize = Prop(st, "RecognizeIndiviualWheels", PublicInstance, out err);
            Check(A, recognize?.GetMethod != null && recognize.PropertyType == typeof(bool),
                "ControlMapperPluginSettings.RecognizeIndiviualWheels is a readable bool", err, "RecognizeIndiviualWheels");

            var update = Try(() => st?.GetMethod("UpdateControllerList", PublicInstance, null, Type.EmptyTypes, null));
            Check(A, update != null, "ControlMapperPluginSettings.UpdateControllerList() (public, no parameters)",
                null, "UpdateControllerList");

            const string Models = "SimHub.Plugins.OutputPlugins.ControlRemapper.Models.";
            var csm = st?.Assembly.GetType(Models + "ControllerSourceMapping", false);
            var desc = st?.Assembly.GetType(Models + "ControllerDescription", false);
            var state = st?.Assembly.GetType(Models + "ControllerState", false);
            Check(A, csm != null, $"{Models}ControllerSourceMapping exists", null, Models + "ControllerSourceMapping");
            Check(A, desc != null, $"{Models}ControllerDescription exists", null, Models + "ControllerDescription");
            Check(A, state != null, $"{Models}ControllerState exists", null, Models + "ControllerState");

            var csmDesc = Prop(csm, "ControllerDescription", null, out err);
            Check(A, csmDesc?.GetMethod != null && csmDesc.GetSetMethod(true) != null && desc != null
                     && csmDesc.PropertyType.IsAssignableFrom(desc),
                "ControllerSourceMapping.ControllerDescription is read/write and takes a ControllerDescription", err,
                "ControllerDescription");
            var csmState = Prop(csm, "ControllerState", null, out err);
            Check(A, csmState?.GetMethod != null && state != null && state.IsAssignableFrom(csmState.PropertyType),
                "ControllerSourceMapping.ControllerState is a readable ControllerState", err, "ControllerState");
            var csmEnabled = Prop(csm, "IsEnabled", null, out err);
            Check(A, csmEnabled?.GetMethod != null && csmEnabled.PropertyType == typeof(bool),
                "ControllerSourceMapping.IsEnabled is a readable bool", err, "IsEnabled");

            var id = Prop(desc, "ControllerID", null, out err);
            Check(A, id?.GetMethod != null, "ControllerDescription.ControllerID is readable", err, "ControllerID");
            foreach (var n in new[] { "VendorID", "ProductId" })
            {
                var p = Prop(desc, n, null, out err);
                Check(A, p?.GetMethod != null && typeof(IConvertible).IsAssignableFrom(p.PropertyType),
                    $"ControllerDescription.{n} is a readable number", err ?? (p == null ? null : $"declared {p.PropertyType}"), n);
            }
            var variant = Prop(desc, "Variant", null, out err);
            Check(A, variant?.GetMethod != null && variant.GetSetMethod(true) != null && variant.PropertyType == typeof(string),
                "ControllerDescription.Variant is a read/write string", err, "Variant");
            MethodInfo copyFrom = null;
            err = null;
            try { copyFrom = desc?.GetMethod("CopyFrom"); }
            catch (AmbiguousMatchException) { err = "ambiguous: more than one CopyFrom overload"; }
            Check(A, copyFrom != null && copyFrom.GetParameters().Length == 1
                     && copyFrom.GetParameters()[0].ParameterType.IsAssignableFrom(desc),
                "ControllerDescription.CopyFrom(ControllerDescription) is the single CopyFrom", err, "CopyFrom");
            Check(A, desc != null && !desc.IsAbstract && desc.GetConstructor(Type.EmptyTypes) != null,
                "ControllerDescription has a public parameterless constructor (cloned via Activator)");

            var available = Prop(state, "Available", null, out err);
            Check(A, available?.GetMethod != null && available.PropertyType == typeof(bool),
                "ControllerState.Available is a readable bool", err, "Available");
            var status = Prop(state, "ControllerStatus", null, out err);
            Check(A, status?.GetMethod != null, "ControllerState.ControllerStatus is readable", err, "ControllerStatus");
        }

        // ── Devices/Led ──────────────────────────────────────────────────────────
        private void Leds()
        {
            const string A = "LEDs";

            // LedDriverInjection resolves the DeviceDriver setter in its static
            // initialiser; read its verdict rather than repeating the lookup.
            var injection = PluginType("Azom.Devices.Led.LedDriverInjection");
            object canInject = null;
            string err = null;
            try { canInject = injection?.GetProperty("CanInject", AnyStatic)?.GetValue(null); }
            catch (Exception e) { err = Runner.Describe(e); }
            Check(A, canInject is bool b && b, "LedDriverInjection.CanInject: LedModuleSettings.DeviceDriver has a setter",
                err, "DeviceDriver");

            string backing = Const(injection, "ManagerBackingField");
            var connection = HostType("SimHub.Plugins.OutputPlugins.CommonDevices.Devices.StandardProtocolConnectionDevice", "SimHub.Plugins");
            var ourManager = PluginType("Azom.Devices.Haptics.MozaHapticsConnectionManager");
            var managerField = backing == null ? null : Try(() => connection?.GetField(backing, NonPublicInstance));
            Check(A, managerField != null && ourManager != null && managerField.FieldType.IsAssignableFrom(ourManager),
                $"StandardProtocolConnectionDevice.{backing} exists and takes MozaHapticsConnectionManager",
                managerField == null ? null : $"declared {managerField.FieldType}", backing);

            var settings = HostType("SimHub.Plugins.OutputPlugins.GraphicalDash.LedModules.LedModuleSettings", "SimHub.Plugins");
            var encoders = Prop(settings, "EncodersCount", AnyInstance, out err);
            Check(A, encoders?.GetSetMethod(true) != null && encoders.PropertyType == typeof(int),
                "LedModuleSettings.EncodersCount is a writable int", err, "EncodersCount");

            // SimHubLedCompat binds LedDeviceState's widest constructor by parameter name
            // in its static constructor. Run it, then read back what it bound.
            var compat = PluginType("Azom.Devices.Led.SimHubLedCompat");
            if (compat == null) return;
            try
            {
                RuntimeHelpers.RunClassConstructor(compat.TypeHandle);
                var ctor = (ConstructorInfo)compat.GetField("s_ctor", AnyStatic)?.GetValue(null);
                var map = (int[])compat.GetField("s_argMap", AnyStatic)?.GetValue(null);
                var ours = (string[])compat.GetField("OurArgNames", AnyStatic)?.GetValue(null);
                if (ctor == null || map == null || ours == null)
                {
                    HarnessStale(A, "SimHubLedCompat.s_ctor / s_argMap / OurArgNames");
                    return;
                }
                var pars = ctor.GetParameters();
                Check(A, true, $"SimHubLedCompat bound LedDeviceState({pars.Length} parameters)");
                for (int i = 0; i < pars.Length; i++)
                    if (map[i] < 0)
                        _r.Add("WARN", A, $"LedDeviceState parameter '{pars[i].Name}' ({pars[i].ParameterType.Name}) " +
                                          "is not one SimHubLedCompat fills — that LED channel stays at its default");
                foreach (var name in ours.Where(n => pars.All(p => p.Name != n)))
                    _r.Add("WARN", A, $"LedDeviceState no longer takes '{name}' — the plugin's {name} channel is dropped");
            }
            catch (Exception e)
            {
                Check(A, false, "SimHubLedCompat binds LedDeviceState's constructor", Runner.Describe(e));
            }
        }

        // ── Devices/Haptics/MozaBaseHapticsBridge.cs, MozaLfeEffectDefaults.cs ─────
        private void Haptics()
        {
            const string A = "Haptics";
            var bridge = PluginType("Azom.Devices.Haptics.MozaBaseHapticsBridge");
            var descriptor = HostType("SimHub.Plugins.Devices.DeviceDescriptor", "SimHub.Plugins");

            const string MotorsName = "SimHub.Plugins.DataPlugins.ShakeItV3.Device.StandardProtocolMotorsDeviceExtension";
            const string ConnectionName = "SimHub.Plugins.OutputPlugins.CommonDevices.Devices.StandardProtocolConnectionDevice";
            var motors = descriptor?.Assembly.GetType(MotorsName, false);
            Check(A, motors != null, $"{MotorsName} exists (IsSupported)", null, MotorsName);
            Check(A, descriptor?.Assembly.GetType(ConnectionName, false) != null, $"{ConnectionName} exists (IsSupported)",
                null, ConnectionName);

            string hostedName = Const(bridge, "HostedPluginField");
            var hosted = hostedName == null ? null : Try(() => motors?.GetField(hostedName, NonPublicInstance));
            Check(A, hosted != null, $"StandardProtocolMotorsDeviceExtension.{hostedName} (non-public instance field)",
                null, hostedName);

            // Walk the hosted ShakeIt object graph with the bridge's own GetProp resolver.
            var find = Try(() => bridge?.GetMethod("FindPublicMember", AnyStatic, null, new[] { typeof(Type), typeof(string) }, null));
            if (find == null)
            {
                HarnessStale(A, "MozaBaseHapticsBridge.FindPublicMember(Type, string)");
                return;
            }
            Type Member(Type on, string name, out string why)
            {
                why = null;
                if (on == null) { why = "owner unresolved"; return null; }
                MemberInfo m;
                try { m = (MemberInfo)find.Invoke(null, new object[] { on, name }); }
                catch (Exception e) { why = Runner.Describe(e); return null; }
                if (m == null) { why = $"not found on {on}"; return null; }
                return m is PropertyInfo p ? p.PropertyType : ((FieldInfo)m).FieldType;
            }
            Type CheckMember(Type on, string name, string what)
            {
                var t = Member(on, name, out string why);
                Check(A, t != null, what, why, name);
                return t;
            }

            var settings = CheckMember(hosted?.FieldType, "Settings", "hosted ShakeIt plugin exposes Settings");
            var profilesList = CheckMember(settings, "Profiles", "ShakeIt settings expose Profiles");
            var profile = ElementOf(profilesList);
            Check(A, profile != null, "Profiles is a typed collection", profilesList == null ? null : $"declared {profilesList}", "Profiles");
            var current = CheckMember(settings, "CurrentProfile", "ShakeIt settings expose CurrentProfile");
            CheckMember(settings, "OutputManager", "ShakeIt settings expose OutputManager");
            CheckMember(settings, "CurrentOutputManager", "ShakeIt settings expose CurrentOutputManager");

            Type container = null;
            foreach (var p in new[] { profile, current }.Where(t => t != null).Distinct())
            {
                var list = CheckMember(p, "EffectsContainers", $"{p.Name} exposes EffectsContainers");
                container ??= ElementOf(list);
                CheckMember(p, "OutputManager", $"{p.Name} exposes OutputManager");
            }
            Check(A, container != null, "EffectsContainers is a typed collection", null, "EffectsContainers");

            var containerType = Member(container, "ContainerType", out string why);
            Check(A, containerType == typeof(string), "effect containers expose ContainerType (string)", why, "ContainerType");
            var enabled = Member(container, "IsEnabled", out why);
            Check(A, enabled == typeof(bool), "effect containers expose IsEnabled (bool)", why, "IsEnabled");

            var concrete = container == null
                ? new List<Type>()
                : Types(container.Assembly).Where(t => container.IsAssignableFrom(t) && !t.IsAbstract && !t.ContainsGenericParameters).ToList();
            Check(A, concrete.Any(g => Member(g, "EffectsContainers", out _) != null),
                "a group effect container exposes EffectsContainers (nested walk)", null, "EffectsContainers");

            // MozaLfeEffectDefaults: container.GetType().GetProperty("SettingsStore") on every
            // concrete container, then `is AbstractSettingsStore`.
            var store = HostType("SimHub.Plugins.DataPlugins.ShakeItV3.Settings.AbstractSettingsStore", "SimHub.Plugins");
            var broken = new List<string>();
            foreach (var t in concrete)
            {
                var p = Prop(t, "SettingsStore", null, out string e);
                if (p?.GetMethod == null || store == null || !store.IsAssignableFrom(p.PropertyType))
                    broken.Add($"{t.Name}{(e == null ? "" : $" ({e})")}");
            }
            Check(A, concrete.Count > 0 && broken.Count == 0,
                $"SettingsStore resolves to an AbstractSettingsStore on all {concrete.Count} concrete effect containers",
                broken.Count == 0 ? null : string.Join(", ", broken), "SettingsStore");

            // Install(): `outputManager is MotorsOutputManagerBase`.
            var motorsBase = HostType("SimHub.Plugins.DataPlugins.ShakeItV3.Device.MotorsOutputManagerBase", "SimHub.Plugins");
            Check(A, motorsBase != null && hosted != null && GenericArgumentsDeep(hosted.FieldType).Any(motorsBase.IsAssignableFrom),
                "the motors sub-device's output manager is a MotorsOutputManagerBase (channels provider swap)",
                hosted == null ? null : $"hosted {hosted.FieldType}");
        }

        // ── Telemetry/Frames/GameDataSnapshot.cs: recorded track map ───────────────
        private void TrackMap()
        {
            const string A = "TrackMap";
            const string Tracker = "SimHub.Plugins.DataPlugins.PersistantTracker.PersistantTrackerPlugin, SimHub.Plugins";
            var tracker = Type.GetType(Tracker, false);
            Check(A, tracker != null, $"Type.GetType(\"{Tracker}\") resolves", null, Tracker);

            var getMap = Try(() => tracker?.GetMethod("GetMap", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null));
            var record = HostType("GameReaderCommon.DataRecordBase", "GameReaderCommon");
            Check(A, getMap != null && record != null && record.IsAssignableFrom(getMap.ReturnType),
                "PersistantTrackerPlugin.GetMap() (public static, no parameters) returns a DataRecordBase",
                getMap == null ? null : $"returns {getMap.ReturnType}", "GetMap");
        }

        // ── Telemetry/Frames/GameDataSnapshot.cs: AC raw data ──────────────────────
        // GetRawDataObject() returns TRaw of the game's GameManagerBase<TRaw, ...>; the
        // plugin reads it only when it is the type named by GameDataSnapshot.AcRawDataType.
        private void AcRawData()
        {
            const string A = "AC raw";
            string rawName = Const(PluginType("Azom.Telemetry.Frames.GameDataSnapshot"), "AcRawDataType");
            Assembly ac = null;
            string err = null;
            try { ac = Assembly.Load("ACSharedMemory"); }
            catch (Exception e) { err = Runner.Describe(e); }
            var raw = rawName == null ? null : ac?.GetType(rawName, false);
            var managers = raw == null
                ? new List<string>()
                : Types(ac).Where(t => !t.IsAbstract && RawDataType(t) == raw).Select(t => t.Name).ToList();
            Check(A, managers.Count > 0, $"{rawName} is the raw data type of a SimHub AC game manager",
                err ?? (raw == null ? "type not found in ACSharedMemory" : "no GameManagerBase<TRaw> uses it"));
            if (managers.Count > 0) _r.Add("INFO", A, $"{raw.Name} feeds {string.Join(", ", managers)}");

            FieldInfo Field(Type owner, string name, Type type, string what)
            {
                var f = Try(() => owner?.GetField(name));
                Check(A, f != null && (type == null || f.FieldType == type), what,
                    owner == null ? "owner unresolved" : f == null ? Nearest(owner, name) : $"declared {f.FieldType}", name);
                return f;
            }

            var graphics = Field(raw, "Graphics", null, $"{raw?.Name}.Graphics (public field)");
            Field(graphics?.FieldType, "CarCoordinates", typeof(float[]), "Graphics.CarCoordinates (float[] field)");
            var info = Field(raw, "StaticInfo", null, $"{raw?.Name}.StaticInfo (public field)");
            Field(info?.FieldType, "Track", typeof(string), "StaticInfo.Track (string field)");
            Field(info?.FieldType, "TrackConfiguration", typeof(string), "StaticInfo.TrackConfiguration (string field)");
        }

        // ── Telemetry/Properties/SimHubPropertyResolver.cs ─────────────────────────────────────
        private void PropertyNames()
        {
            const string A = "Properties";
            var pm = HostType("SimHub.Plugins.PluginManager", "SimHub.Plugins");
            MethodInfo m = null;
            string err = null;
            try { m = pm?.GetMethod("GetAllPropertiesNames", AnyInstance); }
            catch (AmbiguousMatchException) { err = "ambiguous: more than one overload"; }
            Check(A, m != null && m.GetParameters().Length == 0 && ElementOf(m.ReturnType) == typeof(string),
                "PluginManager.GetAllPropertiesNames() takes no parameters and returns strings",
                err ?? (m == null ? null : $"returns {m.ReturnType}"), "GetAllPropertiesNames");
        }

        // ── Diagnostics/MozaLog.cs: SimHub's log4net ILog, bound by name ──────────
        private void Logging()
        {
            const string A = "Logging";
            var current = Try(() => HostType("SimHub.Logging", "SimHub.Logging")
                ?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static));
            Check(A, current?.GetGetMethod() != null, "SimHub.Logging.Current (public static, readable)", null, "Current");

            var ilog = current?.PropertyType;
            foreach (var (level, m) in new[]
            {
                ("Info", Try(() => ilog?.GetMethod("Info", new[] { typeof(object) }))),
                ("Debug", Try(() => ilog?.GetMethod("Debug", new[] { typeof(object) }))),
                ("Warn", Try(() => ilog?.GetMethod("Warn", new[] { typeof(object) }))),
                ("Error", Try(() => ilog?.GetMethod("Error", new[] { typeof(object) }))),
            })
                Check(A, m != null && m.ReturnType == typeof(void),
                    $"{ilog?.FullName ?? "Current's type"}.{level}(object) returns void",
                    ilog == null ? "Current unresolved" : m == null ? Nearest(ilog, level) : $"returns {m.ReturnType}", level);
        }

        // ── Frozen identifiers (docs/azom-2.0-migration.md) ──────────────────────
        // Names SimHub, AZOM 1.x or users' files persist. Changing one orphans saved
        // ShakeIt / Motion / device data, profiles or a live PitHouse registry
        // redirect, so each is pinned here rather than left to a future rename.
        private void Frozen()
        {
            const string A = "Frozen";

            // Short type names: ShakeIt ContainerType / OutputType, Motion TypeName,
            // device ExtensionSettings keys.
            foreach (var name in new[]
            {
                "MozaClutchBitePointContainer", "MozaClutchEngineContainer", "MozaTractionControlContainer",
                "MozaFiringToneOutput", "MozaHma150Output",
                "MozaWheelDeviceExtension", "MozaDashDeviceExtension", "MozaBaseDeviceExtension",
                "MozaFcsDeviceExtension", "MozaMBoosterDeviceExtension", "MozaPedalHapticsDeviceExtension",
            })
            {
                int n = _types.Count(t => t.Name == name);
                Check(A, n == 1, $"one type named {name}", n == 0 ? "not found" : $"{n} types share the name");
            }

            // Device extension properties <extension>.<device>_Moza*Active.
            foreach (var (type, name) in new[]
            {
                ("Azom.Devices.Extensions.MozaWheelDeviceExtension", "_MozaWheelActive"),
                ("Azom.Devices.Extensions.MozaDashDeviceExtension", "_MozaDashActive"),
                ("Azom.Devices.Extensions.MozaFcsDeviceExtension", "_MozaFcsActive"),
                ("Azom.Devices.Extensions.MozaBaseDeviceExtension", "_MozaBaseAmbientActive"),
            })
                Check(A, Literals(PluginType(type)).Contains(name), $"{type.Substring(type.LastIndexOf('.') + 1)} publishes <device>{name}");

            // ShakeIt EffectsDefaults\<key>\ folders.
            ConstIs(A, "Azom.Devices.Haptics.MozaLfeEffectDefaults", "SettingsKey", "MozaWheelbaseLfe");
            foreach (var (type, key) in new[]
            {
                ("Azom.Integration.MozaWheelbaseLfeChannelsProvider", "MozaWheelbaseLfe"),
                ("Azom.Integration.MozaMBoosterChannelsProvider", "MozaMBooster"),
                ("Azom.Integration.MozaPedalHapticsChannelsProvider", "MozaPedalHaptics"),
                ("Azom.Integration.MozaPedalHapticsCombinedChannelsProvider", "MozaPedalHapticsCombined"),
            })
            {
                var getter = Try(() => PluginType(type)?.GetProperty("DefaultSettingsKey", AnyInstance)?.GetMethod);
                Check(A, Il.StringLiterals(getter).Contains(key), $"{type.Substring(type.LastIndexOf('.') + 1)}.DefaultSettingsKey is \"{key}\"");
            }

            // DeviceTypeIDs of the shipped and generated device definitions.
            foreach (var (name, value) in new[]
            {
                ("DashCm2Guid", "6a2d9b0f-8b1e-4d32-9c18-1f5ec8a81025"),
                ("DashCm1Guid", "86f772c3-0cab-4f1b-baa8-39eb178420f9"),
                ("WheelGenericGuid", "ed153fcb-774d-4cea-97db-5f7096cd1099"),
                ("WheelOldProtoGuid", "5e70f006-ba71-4987-9e88-840d650b12ef"),
                ("BaseAmbientGuid", "b8361c60-1bbd-4497-8cb4-af5df7db7251"),
                ("PedalHapticsThrottleGuid", "554167b0-3c2f-41d8-8e8e-6c3716b9459f"),
                ("PedalHapticsBrakeGuid", "5a050757-d2bb-498d-8077-22604ce8fff2"),
                ("PedalHapticsClutchGuid", "779ea51c-b3b3-4977-a4c0-fd8df610cd41"),
                ("PedalHapticsCombinedGuid", "ceec288f-d739-4891-b0a3-aadc0dbd4ef1"),
                ("MBoosterShakeItGuid", "5badc96c-de60-4fdf-8070-bba8088ff3dc"),
                ("FcsGuid", "ef182ec0-0a1b-4435-a533-e4eadd7b323d"),
            })
                ConstIs(A, "Azom.Devices.MozaDeviceConstants", name, value);

            // Wheel devices 2, 3, … of one model: their GUIDs are derived, not listed.
            object numbered = null;
            string numberedErr = null;
            try
            {
                numbered = PluginType("Azom.Devices.MozaDeviceConstants")?.GetMethod("NumberedWheelGuid", AnyStatic)
                    ?.Invoke(null, new object[] { "W17", 2 });
            }
            catch (Exception e) { numberedErr = Runner.Describe(e); }
            Check(A, numbered as string == "ed8bcf2b-be66-5ccc-82c3-363e4b02326c",
                "MozaDeviceConstants.NumberedWheelGuid(\"W17\", 2) is ed8bcf2b-be66-5ccc-82c3-363e4b02326c",
                numberedErr ?? (numbered == null ? "method not found" : $"is \"{numbered}\""));

            // Exported profile file types.
            foreach (var (type, ext) in new[]
            {
                ("Azom.Settings.MozaProfileStore", "shmozaprofile"),
                ("Azom.Settings.MozaChannelDefaultsStore", "shmozachannels"),
                ("Azom.Settings.MozaWheelProfileStore", "shmozawheel"),
                ("Azom.Settings.MozaDashProfileStore", "shmozadash"),
                ("Azom.Settings.MozaBaseDeviceProfileStore", "shmozabase"),
                ("Azom.Settings.MozaFcsDeviceProfileStore", "shmozafcs"),
            })
            {
                var getter = Try(() => PluginType(type)?.GetProperty("FileFilter", AnyInstance)?.GetMethod);
                Check(A, Il.StringLiterals(getter).Any(l => l.EndsWith("|*." + ext, StringComparison.Ordinal)),
                    $"{type.Substring(type.LastIndexOf('.') + 1)} files are *.{ext}");
            }

            // On-disk locations.
            ConstIs(A, "Azom.Sdk.CoapStubManager", "StubFolder", @"SimHub\MozaPlugin\CoapStub");
            ConstIs(A, "Azom.AzomPlugin", "LocalDataFolder", "MozaSimHubPlugin");

            // 1.x names the upgrade reads, and the 2.0 names it writes.
            ConstIs(A, "Azom.Integration.SimHubRegistrar", "LegacyPrefix", "MozaPlugin.AZOM.");
            ConstIs(A, "Azom.Integration.LegacyPlugin", "SuccessorAwareKey", "AzomSuccessorAware");
            ConstIs(A, "Azom.Settings.LegacySettingsMigration", "LegacyFileName", "MozaPlugin.MozaPluginSettings.json");
            ConstIs(A, "Azom.AzomPlugin", "SettingsKey", "Settings");
            var marker = PluginType("Azom.Legacy.MozaPlugin");
            Check(A, marker != null && marker.Name == "MozaPlugin"
                     && marker.GetCustomAttributesData().Any(a => a.AttributeType.FullName == "SimHub.Plugins.PluginNameAttribute"
                                                                 && a.ConstructorArguments.Count == 1
                                                                 && (a.ConstructorArguments[0].Value as string) == "AZOM"),
                "the 1.x action names register under a type named MozaPlugin, [PluginName(\"AZOM\")]");
        }

        // ── Settings/Wheel/WheelPageData.cs ────────────────────────────────────────────
        // Not a SimHub contract: a new wheel device starts as a copy of the model's
        // page (docs/multi-wheel-same-model.md), so a per-page setting WheelPageData
        // doesn't list would silently start empty on it. Per-page settings live on
        // DevicePageSettings; a GUID-keyed dictionary anywhere else on the settings
        // would bypass it, unless its keys aren't device pages (NotPerPage).
        private void WheelPages()
        {
            const string A = "WheelPages";
            var settings = PluginType("Azom.Settings.AzomPluginSettings");
            var page = PluginType("Azom.Settings.DevicePageSettings");
            var data = PluginType("Azom.Settings.WheelPageData");
            if (settings == null || page == null || data == null) return;
            var listed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in new[] { "ClonedNames", "ExcludedNames" })
            {
                IEnumerable<string> names = null;
                string err = null;
                try { names = data.GetProperty(member, AnyStatic)?.GetValue(null) as IEnumerable<string>; }
                catch (Exception e) { err = Runner.Describe(e); }
                if (names == null)
                {
                    _r.Add("FAIL", A, $"WheelPageData.{member} unreadable" + (err != null ? $" — {err}" : ""));
                    return;
                }
                listed.UnionWith(names);
            }
            foreach (var p in settings.GetProperties(PublicInstance))
            {
                var t = p.PropertyType;
                if (!t.IsGenericType || t.GetGenericTypeDefinition() != typeof(Dictionary<,>)
                    || t.GetGenericArguments()[0] != typeof(Guid))
                    continue;
                if (NotPerPage.ContainsKey(p.Name)) continue;
                Check(A, p.Name == "DevicePages",
                    $"AzomPluginSettings.{p.Name} is DevicePages: per-page settings belong on DevicePageSettings");
            }
            foreach (var name in NotPerPage.Keys)
                Check(A, settings.GetProperty(name, PublicInstance) != null,
                    $"NotPerPage lists AzomPluginSettings.{name}, which exists");
            foreach (var p in page.GetProperties(PublicInstance))
                Check(A, listed.Contains(p.Name),
                    $"DevicePageSettings.{p.Name} is copied into a new wheel device or excluded (WheelPageData)");
            foreach (var name in listed)
                Check(A, page.GetProperty(name, PublicInstance) != null,
                    $"WheelPageData lists DevicePageSettings.{name}, which exists");
        }

        private void ConstIs(string area, string type, string name, string expected)
        {
            string actual = Const(PluginType(type), name);
            Check(area, actual == expected, $"{type.Substring(type.LastIndexOf('.') + 1)}.{name} is \"{expected}\"",
                actual == null ? null : $"is \"{actual}\"");
        }

        // String literals in every method a type declares.
        private static HashSet<string> Literals(Type t)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (t == null) return set;
            const BindingFlags All = AnyInstance | AnyStatic | BindingFlags.DeclaredOnly;
            foreach (var m in t.GetMethods(All).Cast<MethodBase>().Concat(t.GetConstructors(All)))
                foreach (var l in Il.StringLiterals(m)) set.Add(l);
            return set;
        }

        // ── Coverage ─────────────────────────────────────────────────────────────
        private void Reconcile()
        {
            const string A = "Coverage";
            foreach (var (type, method) in ReflectionLiterals.PluginSinks)
                if (PluginType(type)?.GetMethods(AnyStatic | AnyInstance).Any(m => m.Name == method) != true)
                    HarnessStale(A, $"IL scan helper {type}.{method} (ReflectionLiterals.PluginSinks)");

            var used = ReflectionLiterals.Collect(_types);
            foreach (var kv in used.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (_covered.Contains(kv.Key) || NotSimHub.ContainsKey(kv.Key)) continue;
                _r.Add("FAIL", A, $"\"{kv.Key}\" is looked up by reflection in {string.Join(", ", kv.Value)} " +
                                  "but no contract check covers it — add one to Contract.cs (or NotSimHub if it is not a SimHub member)");
            }
            foreach (var lit in _covered.Where(l => !used.ContainsKey(l)).OrderBy(l => l, StringComparer.Ordinal))
                _r.Add("FAIL", A, $"Contract.cs checks \"{lit}\" but the plugin no longer looks it up — update or drop the check");
            foreach (var lit in NotSimHub.Keys.Where(l => !used.ContainsKey(l)))
                _r.Add("FAIL", A, $"NotSimHub lists \"{lit}\" but the plugin no longer looks it up — drop the entry");
            _r.Add("INFO", A, $"{used.Count} reflection literals in the plugin, {_covered.Count} covered by checks, {NotSimHub.Count} exempt");
        }

        // ── helpers ──────────────────────────────────────────────────────────────
        private void Check(string area, bool ok, string what, string why = null, params string[] literals)
        {
            _r.ContractChecks++;
            foreach (var l in literals.Where(l => l != null)) _covered.Add(l);
            _r.Add(ok ? "PASS" : "FAIL", area, ok || why == null ? what : $"{what} — {why}");
        }

        private void HarnessStale(string area, string what)
            => _r.Add("FAIL", area, $"{what} not found in the plugin — tests/simhub-interface is out of date");

        private Type PluginType(string name)
        {
            var t = _plugin.GetType(name, false);
            if (t == null) HarnessStale("Harness", $"type {name}");
            return t;
        }

        private string Const(Type owner, string name)
        {
            if (owner == null) return null;
            var value = owner.GetField(name, AnyStatic)?.GetRawConstantValue() as string;
            if (value == null) HarnessStale("Harness", $"constant {owner.Name}.{name}");
            return value;
        }

        private static Type HostType(string fullName, string assembly) => Try(() => Type.GetType(fullName + ", " + assembly, false));

        private static PropertyInfo Prop(Type t, string name, BindingFlags? flags, out string error)
        {
            error = null;
            if (t == null) { error = "owner unresolved"; return null; }
            try { return flags.HasValue ? t.GetProperty(name, flags.Value) : t.GetProperty(name); }
            catch (AmbiguousMatchException) { error = "ambiguous: declared more than once"; return null; }
        }

        private static T Try<T>(Func<T> f) where T : class
        {
            try { return f(); } catch { return null; }
        }

        private static Type ElementOf(Type t)
        {
            if (t == null) return null;
            if (t.IsArray) return t.GetElementType();
            var e = t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                ? t
                : t.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
            return e?.GetGenericArguments()[0];
        }

        private static IEnumerable<Type> GenericArgumentsDeep(Type t)
        {
            if (t == null || !t.IsGenericType) yield break;
            foreach (var a in t.GetGenericArguments())
            {
                yield return a;
                foreach (var inner in GenericArgumentsDeep(a)) yield return inner;
            }
        }

        private static IEnumerable<Type> Types(Assembly a)
        {
            try { return a.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null); }
        }

        // TRaw of GameReaderCommon.GameManagerBase<TRaw, ...>.
        private static Type RawDataType(Type manager)
        {
            for (var b = manager?.BaseType; b != null; b = b.BaseType)
                if (b.IsGenericType && b.GetGenericTypeDefinition().FullName?.StartsWith("GameReaderCommon.GameManagerBase`") == true)
                    return b.GetGenericArguments()[0];
            return null;
        }

        private static bool DelegateCompatible(Type delegateType, MethodInfo method)
        {
            var invoke = delegateType?.GetMethod("Invoke");
            if (invoke == null || invoke.ReturnType != method.ReturnType) return false;
            var want = invoke.GetParameters();
            var have = method.GetParameters();
            return want.Length == have.Length
                   && want.Zip(have, (w, h) => h.ParameterType.IsAssignableFrom(w.ParameterType)).All(x => x);
        }

        // What the owner declares instead, to make a failure self-explaining.
        private static string Nearest(Type owner, string name)
        {
            if (owner == null) return "owner unresolved";
            var near = owner.GetMembers(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => (m is FieldInfo || m is PropertyInfo)
                            && (m.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                                || name.StartsWith(m.Name, StringComparison.OrdinalIgnoreCase)))
                .Select(m => $"{m.Name} ({(m is FieldInfo ? "field" : "property")})")
                .ToList();
            return near.Count == 0 ? $"not on {owner}" : $"{owner.Name} has {string.Join(", ", near)}";
        }
    }
}
