using System;
using System.Collections.Generic;
using System.Linq;
using Azom.Devices;
using Azom.Devices.MBooster;
using Azom.Resources;
using Azom.Telemetry.Dashboard;
using Newtonsoft.Json.Linq;

namespace Azom.Settings.Catalog
{
    /// <summary>One device's list, and the profile being looked at: an mBooster's pedals and
    /// their lines depend on it.</summary>
    internal sealed class CatalogView
    {
        public readonly DeviceProfileKind Kind;
        public readonly Guid Page;
        public readonly object? Profile;
        /// <summary>One mBooster's settings key; null for every unit in the list.</summary>
        public readonly string? Unit;
        public CatalogView(DeviceProfileKind kind, Guid page, object? profile, string? unit = null) { Kind = kind; Page = page; Profile = profile; Unit = unit; }
    }

    internal sealed partial class SettingsCatalog
    {
        private const string SharedLeds = "wheel_leds_shared", OnTheUnit = "mbooster_unit";

        private readonly CatalogView? _view;
        private bool Viewing => _view != null;

        private Guid? WheelPage => _view?.Page ?? _plugin.GetCurrentWheelPageGuid();
        private WheelModelInfo? ViewedWheel => WheelDeviceRef.FromDeviceTypeId(_view?.Page.ToString()) is { IsModelSpecific: true } d
            ? WheelModelInfo.FromModelName(d.Prefix) : null;
        private bool TwoSticks => Viewing && _plugin.GetCurrentWheelPageGuid() != _view!.Page
            ? Holds<MozaWheelProfile>(WheelList, p => p.WheelStickMode > 1) : _data.WheelDualStickSupported;
        private bool Eq10 => Viewing && _plugin.DeviceProfiles?.CurrentBasePageGuid != _view!.Page
            ? Holds<IBaseTabFields>(BaseList, p => BaseSettingTable.Equalizer.Skip(6).Any(f => f.Get!(p) != f.Unset)) : _data.BaseSupportsEq10;

        private static bool Holds<T>(CatalogProfileList list, Func<T, bool> has) => list.Profiles().Any(p => has((T)p.Target));

        /// <summary>The list the view is of.</summary>
        internal CatalogProfileList Viewed { get; private set; } = new CatalogProfileList();

        private void AddViewed(CatalogView view)
        {
            switch (view.Kind)
            {
                case DeviceProfileKind.Base: Viewed = BaseList; AddBase(); AddLfe(); break;
                case DeviceProfileKind.Wheel:
                    Viewed = WheelList;
                    AddWheel();
                    AddWheelLeds();
                    AddOtherWheelColours();
                    AddScreenRotation();
                    AddDashboards<MozaWheelProfile>("wheel_screen", p => p.TelemetryDashboardKey, (p, v) => p.TelemetryDashboardKey = v,
                        p => p.TelemetryDashboardPage, (p, v) => p.TelemetryDashboardPage = v, p => p.ChannelMappings, (p, v) => p.ChannelMappings = v);
                    AddFieldMappings<MozaWheelProfile>("channels.fsr1", p => p.Fsr1Mappings, (p, v) => p.Fsr1Mappings = v);
                    break;
                case DeviceProfileKind.Dash:
                    Viewed = DashList;
                    AddDash();
                    AddColours<MozaDashProfile>("dash.rpm_colours", () => Strings.Section_RpmLedColors, 10, p => p.DashRpmColors, (p, v) => p.DashRpmColors = v);
                    AddColours<MozaDashProfile>("dash.rpm_blink_colours", () => Strings.Section_RpmBlinkColors, 10, p => p.DashRpmBlinkColors, (p, v) => p.DashRpmBlinkColors = v);
                    AddColours<MozaDashProfile>("dash.flag_colours", () => Strings.Section_FlagLedColors, 6, p => p.DashFlagColors, (p, v) => p.DashFlagColors = v);
                    if (view.Page == AzomPlugin.Cm1PageGuid)
                        AddFieldMappings<MozaDashProfile>("channels.cm1", p => p.Cm1Mappings is { Count: > 0 } m ? new Dictionary<string, Dictionary<string, Fsr1FieldMapping>> { [""] = m } : null,
                            (p, v) => p.Cm1Mappings = v.TryGetValue("", out var m) ? m : new Dictionary<string, Fsr1FieldMapping>());
                    else
                        AddDashboards<MozaDashProfile>("dash", p => p.TelemetryDashboardKey, (p, v) => p.TelemetryDashboardKey = v,
                            p => p.TelemetryDashboardPage, (p, v) => p.TelemetryDashboardPage = v, p => p.ChannelMappings, (p, v) => p.ChannelMappings = v);
                    break;
                case DeviceProfileKind.Fcs: Viewed = FcsList; AddFcs(); break;
                case DeviceProfileKind.MBooster: Viewed = MBoosterList; AddViewedMBooster(view); break;
                case DeviceProfileKind.Pedals: Viewed = Pedals; AddPedals(); break;
                case DeviceProfileKind.Handbrake: Viewed = Handbrake; AddHandbrake(); break;
                case DeviceProfileKind.Hgp: Viewed = Hgp; AddShifters(); break;
                case DeviceProfileKind.Sgp: Viewed = Sgp; AddShifters(); break;
                case DeviceProfileKind.Ab9: Viewed = Ab9; AddAb9(); break;
                case DeviceProfileKind.PedalHaptics: Viewed = PedalHaptics; AddPedalHaptics(); break;
                case DeviceProfileKind.Motion: Viewed = Motion; AddMotion(); break;
                case DeviceProfileKind.Stalks: Viewed = Stalks; AddStalks(); break;
            }

            // What the list holds, and the LED tabs laid over it. A change is stored and the
            // device's one apply sends it, if it is the attached one.
            _all.RemoveAll(s => (!ReferenceEquals(s.List, Viewed) && s.List.Id != SharedLeds && s.List.Id != OnTheUnit) || s.Unavailable() != null);
            Action apply = () => _plugin.DeviceProfiles?.ApplyDevice(view.Kind, view.Page);
            foreach (var s in _all)
            {
                var set = s.Set;
                var clear = s.Clear;
                s.Set = (p, raw, _) => set(p, raw, false);
                if (clear != null) s.Clear = (p, _) => clear(p, false);
                s.Applied = apply;
            }
        }

        // ===== Stored values with no setting of their own in the tools =====

        private void AddColours<T>(string id, Func<string> label, int count, Func<T, int[]?> get, Action<T, int[]?> set) where T : class
        {
            var list = Viewed;
            if (Holds<T>(list, p => get(p) != null))
                Ints(id, () => list, label, "", new ListValue(new ColorValue(), () => count) { Unset = -1 }, get, set);
        }

        private void AddOtherWheelColours()
        {
            int lights = ViewedWheel?.RpmLedCount is int n && n > 0 ? n : 10;
            AddColours<MozaWheelProfile>("wheel_leds.rpm_blink_colours", () => Strings.Section_RpmBlinkColors, lights, p => p.WheelRpmBlinkColors, (p, v) => p.WheelRpmBlinkColors = v);
            AddColours<MozaWheelProfile>("wheel_leds.flag_colours", () => Strings.Section_FlagLedColors, 6, p => p.WheelFlagColors, (p, v) => p.WheelFlagColors = v);
            AddColours<MozaWheelProfile>("wheel_leds.idle_colour", () => Strings.SliderLabel_KnobIdleColor, 1, p => p.WheelIdleColor, (p, v) => p.WheelIdleColor = v);
            if (Holds<MozaWheelProfile>(WheelList, p => p.WheelRpmDisplayMode >= 0))
                Int<MozaWheelProfile>("wheel_leds.rpm_style", () => WheelList, () => Strings.SliderLabel_RpmDisplayMode, "", new ChoiceValue(("mode 1", 0), ("mode 2", 1)),
                    p => p.WheelRpmDisplayMode, (p, v) => p.WheelRpmDisplayMode = v);
            if (Holds<MozaWheelProfile>(WheelList, p => p.WheelRpmIndicatorMode >= 0))
                AddColours<MozaWheelProfile>("wheel_leds.es_rpm_colours", () => Strings.Section_RpmLedColors, 10, p => p.WheelESRpmColors, (p, v) => p.WheelESRpmColors = v);
        }

        /// <summary>A dashboard key without what it is keyed by: "wheel:GT3", a file path and "file:GT3.mzdash:1a2b" all give a name.</summary>
        internal static string DashboardName(string key)
        {
            string name = key.Substring(key.LastIndexOfAny(new[] { '/', '\\' }) + 1);
            int colon = name.IndexOf(':');
            if (colon >= 0) name = name.Substring(colon + 1);
            int file = name.IndexOf(".mzdash", StringComparison.OrdinalIgnoreCase);
            return file > 0 ? name.Substring(0, file) : name;
        }

        /// <summary>The dashboard a profile opens, and each dashboard's own channel sources.</summary>
        private void AddDashboards<T>(string area, Func<T, string?> key, Action<T, string?> setKey, Func<T, int> page, Action<T, int> setPage,
            Func<T, Dictionary<string, Dictionary<string, string>>?> mappings, Action<T, Dictionary<string, Dictionary<string, string>>> setMappings) where T : class
        {
            var list = Viewed;
            Add(new CatalogSetting
            {
                Id = area + ".dashboard", HeldBy = () => list, Label = () => Strings.TabHeader_Dashboard,
                // Raw is [key, page].
                Value = new MappedValue(new TextValue(), raw => DashboardName((string?)raw[0] ?? ""), one => one),
                Get = p => key((T)p) is { Length: > 0 } k ? new JArray(k, page((T)p)) : null,
                Set = (p, raw, _) => { setKey((T)p, (string?)raw[0]); setPage((T)p, (int)raw[1]!); },
                Clear = (p, _) => { setKey((T)p, null); setPage((T)p, -1); },
            });
            foreach (var dashboard in list.Profiles().SelectMany(p => mappings((T)p.Target)?.Where(m => m.Value?.Count > 0).Select(m => m.Key) ?? Enumerable.Empty<string>())
                         .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(DashboardName, StringComparer.CurrentCultureIgnoreCase))
            {
                string k = dashboard;
                void Put(T p, Dictionary<string, string>? dash)
                {
                    var next = new Dictionary<string, Dictionary<string, string>>(mappings(p) ?? new Dictionary<string, Dictionary<string, string>>(), StringComparer.OrdinalIgnoreCase);
                    if (dash == null) next.Remove(k);
                    else next[k] = dash;
                    setMappings(p, next);
                }
                Add(new CatalogSetting
                {
                    Id = "channels.map." + k, HeldBy = () => list, Label = () => $"{Strings.Section_ChannelMappings}: {DashboardName(k)}",
                    Value = new TableValue(new TextValue(), raw => ((JObject)raw).Properties().Select(x => (ChannelName(x.Name), x.Value))),
                    Get = p => mappings((T)p)?.FirstOrDefault(m => string.Equals(m.Key, k, StringComparison.OrdinalIgnoreCase)).Value is { Count: > 0 } m ? JObject.FromObject(m) : null,
                    Set = (p, raw, _) => Put((T)p, new Dictionary<string, string>(raw.ToObject<Dictionary<string, string>>()!, StringComparer.OrdinalIgnoreCase)),
                    Clear = (p, _) => Put((T)p, null),
                });
            }
        }

        private static string ChannelName(string url) => url.Substring(url.LastIndexOf('/') + 1);

        /// <summary>The sources and scaling of a screen with fixed fields (FSR V1, CM1), per record.</summary>
        private void AddFieldMappings<T>(string id, Func<T, Dictionary<string, Dictionary<string, Fsr1FieldMapping>>?> get,
            Action<T, Dictionary<string, Dictionary<string, Fsr1FieldMapping>>> set) where T : class
        {
            var list = Viewed;
            var field = new FieldsValue(("source", new TextValue()), ("from", Any(3)), ("to", Any(3)), ("scale", Any(6)), ("offset", Any(3)));
            if (!Holds<T>(list, p => get(p)?.Any(r => r.Value?.Count > 0) == true)) return;
            Add(new CatalogSetting
            {
                Id = id, HeldBy = () => list, Label = () => Strings.Section_ChannelMappings,
                Value = new TableValue(field, raw => ((JObject)raw).Properties().SelectMany(r => ((JObject)r.Value).Properties().Select(f =>
                    (r.Name.Length > 0 ? $"{r.Name}, {f.Name}" : f.Name, (JToken)new JObject
                    {
                        ["source"] = f.Value["Property"], ["from"] = f.Value["InMin"], ["to"] = f.Value["InMax"], ["scale"] = f.Value["Scale"], ["offset"] = f.Value["Bias"],
                    })))),
                Get = p => get((T)p) is { } m && m.Any(r => r.Value?.Count > 0) ? JObject.FromObject(m) : null,
                Set = (p, raw, _) => set((T)p, raw.ToObject<Dictionary<string, Dictionary<string, Fsr1FieldMapping>>>()!),
                Clear = (p, _) => set((T)p, new Dictionary<string, Dictionary<string, Fsr1FieldMapping>>()),
            });
        }

        // ===== mBooster =====

        private void AddViewedMBooster(CatalogView view)
        {
            var shown = (view.Profile ?? MBoosterList.Profiles().FirstOrDefault(p => p.Active)?.Target) as IMBoosterSettingsHolder;
            var seen = new HashSet<string>();
            foreach (var (key, c) in _plugin.DeviceProfiles?.MBoosterUnits() ?? new List<(string, MBoosterDeviceController?)>())
            {
                if (view.Unit != null && !string.Equals(view.Unit, key, StringComparison.OrdinalIgnoreCase)) continue;
                // A connected unit as its own page has it, once its roles are read.
                bool live = c != null && (c.DeviceRolesKnown || Known(_plugin.Settings.MBoosterKnownAxes, key) == null);
                foreach (var pedal in live ? ConnectedPedals(c!, key) : StoredPedals(shown == null ? null : MBoosterUnit(shown, key, false), key))
                {
                    pedal.Controller = null;
                    if (c?.RolePrefixForAxis(pedal.Axis) is string prefix && c.TryCalibDeviceForAxis(pedal.Axis, out byte dev))
                        pedal.Reported = field => c.OutputRegisterValue(dev, $"mbooster-{prefix}-{field}");
                    pedal.RoleFromUnit |= c?.DeviceRolesKnown == true;
                    pedal.Feel = pedal.Motorized;
                    AddMBoosterPedal(pedal, seen, null);
                }
            }
        }

        private IEnumerable<PedalAt> StoredPedals(MBoosterDeviceSettings? unit, string key)
        {
            var known = Known(_plugin.Settings.MBoosterKnownPedals, key);
            // The flags and types are by channel, and the unit's own roles say which axis a channel is on.
            if (known != null && Known(_plugin.Settings.MBoosterKnownAxes, key) is int[] axisOf)
            {
                var types = Known(_plugin.Settings.MBoosterKnownPedalTypes, key);
                var there = Enumerable.Range(0, Math.Min(known.Length, axisOf.Length)).Where(ch => known[ch]).OrderBy(ch => axisOf[ch]).ToList();
                return there.Select(ch => new PedalAt
                {
                    Key = key, Axis = axisOf[ch], Sole = there.Count == 1 ? axisOf[ch] : -1, RoleFromUnit = true,
                    Role = axisOf[ch] == 0 ? MBoosterRole.Throttle : axisOf[ch] == 1 ? MBoosterRole.Brake : MBoosterRole.Clutch,
                    Motorized = types == null || ch >= types.Length || types[ch] != 2,
                });
            }
            // Roles never read: the axes with settings, and the flags for a lone pedal.
            var held = unit?.Pedals?.Keys ?? Enumerable.Empty<int>();
            bool lone = known?.Count(x => x) == 1 && !held.Any();
            var axes = lone ? new List<int> { Array.IndexOf(known!, true) } : new[] { 0 }.Concat(held).Distinct().OrderBy(a => a).ToList();
            int count = lone && unit?.Role is not (null or MBoosterRole.Disabled) ? 1 : Math.Max(known?.Length ?? 0, axes.Max() + 1);
            return axes.Where(a => a < MBoosterDeviceController.MaxAxes).Select(axis => new PedalAt
            {
                Key = key, Axis = axis, Role = MozaMBoosterRegistry.ResolveAxisRole(unit ?? new MBoosterDeviceSettings(), axis, count), Motorized = true, Sole = axes.Count == 1 ? axes[0] : -1,
            });
        }

        private static T? Known<T>(Dictionary<string, T>? cache, string key) where T : class =>
            cache?.FirstOrDefault(kv => string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

        /// <summary>Which pedal it is. A unit with roles of its own has the same in every profile.</summary>
        private void AddViewedRole(PedalAt pedal, string id, Func<Func<string>, Func<string>> label)
        {
            int count = Known(_plugin.Settings.MBoosterKnownPedals, pedal.Key)?.Length ?? pedal.Axis + 1;
            MBoosterRole Role(MBoosterDeviceSettings? s, int axis) => MozaMBoosterRegistry.ResolveAxisRole(s ?? new MBoosterDeviceSettings(), axis, count);
            var roles = new ChoiceValue(("none", (int)MBoosterRole.Disabled), ("throttle", (int)MBoosterRole.Throttle), ("brake", (int)MBoosterRole.Brake), ("clutch", (int)MBoosterRole.Clutch));
            var unit = OneFor(OnTheUnit, "mBooster", () => pedal, Guid.Empty);
            if (pedal.RoleFromUnit)
                Add(new CatalogSetting { Id = id + "role", HeldBy = () => unit, Label = label(() => Strings.SliderLabel_Role), Value = roles, Get = _ => new JValue((long)pedal.Role) });
            else Add(new CatalogSetting
            {
                Id = id + "role", HeldBy = () => MBoosterList, Label = label(() => Strings.SliderLabel_Role), Value = roles,
                Get = p => new JValue((long)Role(MBoosterUnit((IMBoosterSettingsHolder)p, pedal.Key, false), pedal.Axis)),
                Set = (p, raw, _) =>
                {
                    var s = MBoosterUnit((IMBoosterSettingsHolder)p, pedal.Key, true)!;
                    var next = Enumerable.Range(0, Math.Max(count, s.AxisRoles?.Length ?? 0)).Select(a => Role(s, a)).ToArray();
                    next[pedal.Axis] = (MBoosterRole)(int)raw;
                    s.AxisRoles = next;
                },
            });
        }

        /// <summary>The user's own effects, which the tools leave to AZOM's own page.</summary>
        private void AddViewedPedal(PedalAt pedal, string id, Func<Func<string>, Func<string>> label, Func<object, IMBoosterPedalConfig> peek, Func<object, IMBoosterPedalConfig> of)
        {
            if (!pedal.Motorized) return;
            var effect = new FieldsValue(("enabled", ToggleValue.Bool()), ("intensity", new NumberValue(0, 100, "%")),
                ("frequency", new NumberValue(MBoosterUiConstants.CustomEffectFreqMinHz, MBoosterUiConstants.CustomEffectFreqMaxHz, " Hz")), ("source", new TextValue()));
            Add(new CatalogSetting
            {
                Id = id + "custom_effects", HeldBy = () => MBoosterList, Label = label(() => Strings.Section_CustomEffects),
                Value = new TableValue(effect, raw => raw.Select(e => ((string?)e["Name"] ?? "", (JToken)new JObject
                {
                    ["enabled"] = e["Enabled"], ["intensity"] = e["IntensityPct"], ["frequency"] = e["FrequencyHz"], ["source"] = e["Formula"],
                }))),
                Get = p => peek(p).CustomEffects is { Count: > 0 } all ? JArray.FromObject(all) : null,
                Set = (p, raw, _) => of(p).CustomEffects = raw.ToObject<List<MBoosterCustomEffect>>()!,
                Clear = (p, _) => of(p).CustomEffects = new List<MBoosterCustomEffect>(),
            });
        }
    }
}
