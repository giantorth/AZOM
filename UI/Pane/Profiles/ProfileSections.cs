using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Azom.Resources;
using Azom.Settings.Catalog;
using Newtonsoft.Json.Linq;

namespace Azom.UI
{
    /// <summary>One line of the Profiles tab: a setting, or neighbours with one label (both
    /// ends of a range, a value and its formula).</summary>
    internal sealed class ProfileRow
    {
        public string Group = "";
        public string Label = "";
        public readonly List<CatalogSetting> Settings = new List<CatalogSetting>();
        /// <summary>The switch of the effect this row belongs to, or null.</summary>
        public CatalogSetting? Switch;
        public bool Shared => !Settings[0].List.IsProfiled;
    }

    /// <summary>A device's settings as the Profiles tab groups them.</summary>
    internal sealed class ProfileSection
    {
        public string Key = "";
        public string Title = "";
        public string Icon = "";
        public readonly List<ProfileRow> Rows = new List<ProfileRow>();
        public IEnumerable<CatalogSetting> Settings => Rows.SelectMany(r => r.Settings);

        private static readonly Regex s_pedal = new Regex(@"^mbooster\.((?:throttle|brake|clutch|disabled)(?:_\d+)?)_(.+)$", RegexOptions.CultureInvariant);
        private static readonly string[] s_effects =
        {
            "engine_", "traction_control_", "wheel_spin_", "gearshift_", "road_", "g_force_", "abs_", "lockup_", "threshold_", "fade_", "custom_effects", "segment_", "bite_",
        };

        internal static List<ProfileSection> Build(IEnumerable<CatalogSetting> settings)
        {
            var sections = new List<ProfileSection>();
            foreach (var s in settings)
            {
                string label = s.Label(), group = "";
                int colon = label.IndexOf(": ", StringComparison.Ordinal);
                if (colon > 0) (group, label) = (label.Substring(0, colon), label.Substring(colon + 2));

                var (key, title, icon) = Place(s.Id, ref group, ref label);
                var section = sections.FirstOrDefault(x => x.Key == key);
                if (section == null) sections.Add(section = new ProfileSection { Key = key, Title = title, Icon = icon });
                // A value and the formula for it may have others between them.
                var same = section.Rows.FirstOrDefault(r => r.Group == group && r.Label == Cased(label));
                if (same != null && Joins(same.Settings[0]) && Joins(s)) same.Settings.Add(s);
                else section.Rows.Add(new ProfileRow { Group = group, Label = Cased(label), Settings = { s } });
            }
            foreach (var section in sections)
                foreach (var g in section.Rows.GroupBy(r => r.Group).Where(g => g.Key.Length > 0))
                {
                    var on = g.SelectMany(r => r.Settings).FirstOrDefault(s => s.Id.EndsWith("_enabled", StringComparison.Ordinal));
                    if (on != null)
                        foreach (var r in g.Where(r => r.Settings[0] != on)) r.Switch = on;
                }
            return sections;
        }

        private static readonly HashSet<string> s_acronyms = new HashSet<string> { "RPM", "LED", "LEDS", "FFB", "ABS", "LFE", "CM1", "HID" };

        /// <summary>A label borrowed from a heading in capitals, written like the other rows.</summary>
        private static string Cased(string label) => string.Join(", ", label.Split(new[] { ", " }, StringSplitOptions.None)
            .Select(part => part.Any(char.IsLower) ? part
                : Regex.Replace(part, @"\p{Lu}[\p{Lu}\p{M}\d]+", m => s_acronyms.Contains(m.Value) ? m.Value : m.Value.Substring(0, 1) + m.Value.Substring(1).ToLower())));

        // Drawn values keep a row of their own.
        private static bool Joins(CatalogSetting s) => !(s.Value is ListValue || s.Value is TableValue || s.Value is FieldsValue);

        private static (string Key, string Title, string Icon) Place(string id, ref string group, ref string label)
        {
            int dot = id.IndexOf('.');
            string area = id.Substring(0, dot), name = id.Substring(dot + 1);
            bool Is(params string[] starts) => starts.Any(x => name.StartsWith(x, StringComparison.Ordinal));
            switch (area)
            {
                case "base":
                    if (Is("equalizer", "road_sensitivity")) return ("eq", Strings.Section_FfbEqualizer, "IconEq");
                    if (Is("ffb_curve")) return ("curve", Strings.Section_FfbOutputCurve, "IconCurve");
                    if (Is("game_")) return ("game", Strings.Section_GameEffects, "IconGame");
                    if (Is("speed_damping")) return ("speed", Strings.Section_HighSpeedDamping, "IconSpeed");
                    if (Is("soft_limit")) return ("limit", Strings.Section_SoftLimit, "IconLimit");
                    if (Is("gearshift")) return ("gearshift", Strings.Section_GearshiftVibration, "IconShift");
                    if (Is("damper", "friction", "inertia", "spring")) return ("effects", Strings.Section_WheelbaseEffects, "IconDamper");
                    if (Is("hands_off")) return ("protection", Strings.Section_Protection, "IconShield");
                    return ("core", Strings.Section_CoreSettings, "IconSteeringWheel");
                case "lfe": return ("lfe", Strings.TabHeader_WheelbaseLfe, "IconEngine");
                case "pedals":
                    group = "";
                    return Is("throttle") ? ("throttle", Strings.Label_Throttle, "IconPedals") : Is("brake") ? ("brake", Strings.Label_Brake, "IconPedals")
                        : ("clutch", Strings.Label_Clutch, "IconPedals");
                case "mbooster":
                    var m = s_pedal.Match(id);
                    string pedal = group, part = m.Groups[2].Value;
                    group = "";
                    if (!s_effects.Any(e => part.StartsWith(e, StringComparison.Ordinal))) return (m.Groups[1].Value, pedal, "IconPedals");
                    int comma = label.IndexOf(", ", StringComparison.Ordinal);
                    if (comma > 0) (group, label) = (label.Substring(0, comma), label.Substring(comma + 2));
                    else if (part.StartsWith("fade_", StringComparison.Ordinal)) group = label;
                    return (m.Groups[1].Value + "_effects", $"{pedal} · {Strings.Section_Effects}", "IconEngine");
                case "pedal_haptics":
                    string effect = group;
                    group = "";
                    return (effect, effect, "IconEngine");
                case "handbrake": return ("handbrake", Strings.Section_HandbrakeSettings, "IconHandbrake");
                case "shifter":
                    group = "";
                    return Is("sgp_light", "sgp_brightness") ? ("leds", Strings.Section_ShifterLeds, "IconLed") : ("shifter", Strings.Section_ShifterSettings, "IconShift");
                case "ab9":
                    group = "";
                    if (Is("engine")) return ("engine", Strings.Section_EngineVibration, "IconEngine");
                    if (Is("shift")) return ("shift", Strings.Section_GearShift, "IconGearShift");
                    return Is("layout", "input_mode") ? ("layout", Strings.Section_MechanicalLayout, "IconShift") : ("feel", Strings.Section_Feel, "IconDamper");
                case "motion": return ("motion", Strings.Motion_Panel_Effects, "IconGForce");
                case "stalks":
                    if (Is("button_"))
                    {
                        group = "";
                        return ("buttons", Strings.Section_StalksKeyMapping, "IconButtons");
                    }
                    return name.EndsWith("_key", StringComparison.Ordinal) ? ("keys", Strings.Section_StalksGameKeys, "IconGame") : ("mode", Strings.Section_StalkMode, "IconOptions");
                case "wheel": return ("inputs", Strings.TabHeader_Inputs, "IconPaddle");
                case "wheel_leds":
                    return Is("button") ? ("buttons", Strings.TabHeader_Buttons, "IconButtons") : Is("knob") ? ("knobs", Strings.TabHeader_Knobs, "IconKnob")
                        : ("rpm", Strings.TabHeader_Rpm, "IconLed");
                case "channels":
                    // The label of each dashboard's table is its name.
                    if (group.Length == 0) label = "";
                    group = "";
                    return ("channels", Strings.Section_ChannelMappings, "IconEqCustom");
                case "dash" when !Is("dashboard"):
                case "fcs": return ("leds", Strings.TabHeader_Leds, "IconLed");
                default: return ("screen", Strings.TabHeader_Dashboard, "IconScreen");
            }
        }
    }

    /// <summary>The catalog's values in the user's language.</summary>
    internal static class ProfileText
    {
        private static readonly Dictionary<string, Func<string>> s_choices = new Dictionary<string, Func<string>>
        {
            ["off"] = () => Strings.Option_Off, ["on"] = () => Strings.Option_On, ["none"] = () => Strings.Option_None,
            ["simhub"] = () => Strings.Option_SimHubMode, ["static"] = () => Strings.Option_Static,
            ["constant"] = () => Strings.Option_Constant, ["breath"] = () => Strings.Option_Breath, ["breathing"] = () => Strings.Option_Breathing,
            ["cycle"] = () => Strings.Option_Cycle, ["colour cycle"] = () => Strings.Option_ColorCycle, ["rainbow"] = () => Strings.Option_Rainbow,
            ["flow"] = () => Strings.Option_Flow, ["pulse"] = () => Strings.Option_RgbPulse,
            ["axis"] = () => Strings.Option_Axis, ["button"] = () => Strings.Option_Button, ["buttons"] = () => Strings.Option_Buttons, ["knob"] = () => Strings.Option_Knob,
            ["combined"] = () => Strings.Option_Combined, ["split"] = () => Strings.Option_Split, ["d-pad"] = () => Strings.Option_Dpad,
            ["left"] = () => Strings.Option_Left, ["right"] = () => Strings.Option_Right,
            ["soft"] = () => Strings.Option_FfbStyleSoft, ["normal"] = () => Strings.Option_FfbStyleNormal, ["strong"] = () => Strings.Option_FfbStyleStrong,
            ["level"] = () => Strings.TriggerMode_Level, ["change"] = () => Strings.TriggerMode_OnChange, ["manual"] = () => Strings.Option_BitePointManual,
            ["fixed"] = () => Strings.Option_FrequencyFixed, ["engine"] = () => Strings.Option_EngineFrequencyRpm,
            ["throttle"] = () => Strings.Option_Throttle, ["brake"] = () => Strings.Option_Brake, ["clutch"] = () => Strings.Option_Clutch,
            ["button box"] = () => Strings.Option_StalkButtonBox, ["truck sim"] = () => Strings.Option_StalkTruckSim,
            ["shifter"] = () => Strings.Option_Ab9Shifter, ["flight sim"] = () => Strings.Option_Ab9FlightSim, ["sequential"] = () => Strings.Option_Sequential,
            ["5+R (L1)"] = () => Strings.Option_Ab9Layout5R1, ["5+R (L2)"] = () => Strings.Option_Ab9Layout5R2, ["R+5"] = () => Strings.Option_Ab9LayoutR5,
            ["R+6"] = () => Strings.Option_Ab9LayoutR6, ["6+R (L1)"] = () => Strings.Option_Ab9Layout6R1, ["6+R (L2)"] = () => Strings.Option_Ab9Layout6R2,
            ["7+R (L1)"] = () => Strings.Option_Ab9Layout7R1, ["7+R (L2)"] = () => Strings.Option_Ab9Layout7R2, ["R+8"] = () => Strings.Option_Ab9LayoutR8,
            ["smooth"] = () => Strings.Option_RotationSmooth, ["immediate"] = () => Strings.Option_RotationImmediate,
            ["mode 1"] = () => Strings.Option_Mode1, ["mode 2"] = () => Strings.Option_Mode2,
            ["red"] = () => Strings.ShifterColor_Red, ["orange"] = () => Strings.ShifterColor_Orange, ["yellow"] = () => Strings.ShifterColor_Yellow,
            ["green"] = () => Strings.ShifterColor_Green, ["cyan"] = () => Strings.ShifterColor_Cyan, ["blue"] = () => Strings.ShifterColor_Blue,
            ["purple"] = () => Strings.ShifterColor_Purple, ["white"] = () => Strings.ShifterColor_White,
            ["custom"] = () => Strings.Label_DashFolderCustom,
        };

        private static readonly Dictionary<string, Func<string>> s_fields = new Dictionary<string, Func<string>>
        {
            ["enabled"] = () => Strings.Label_Enable, ["intensity"] = () => Strings.SliderLabel_Intensity, ["build_up"] = () => Strings.SliderLabel_BuildUp,
            ["frequency_from"] = () => Strings.SliderLabel_Frequency, ["frequency"] = () => Strings.SliderLabel_Frequency, ["engine_share"] = () => Strings.SliderLabel_RpmFraction,
            ["judder_rate"] = () => Strings.SliderLabel_JudderRateHz, ["judder_depth"] = () => Strings.SliderLabel_JudderDepth, ["roughness"] = () => Strings.SliderLabel_FrictionRoughness,
            ["hold"] = () => Strings.SliderLabel_HoldStrength, ["engine_load"] = () => Strings.SliderLabel_EngineLoad, ["source"] = () => Strings.Label_DataSource,
            ["scale"] = () => Strings.Edit_Scale, ["offset"] = () => Strings.Edit_Bias, ["from"] = () => "min", ["to"] = () => "max",
        };

        /// <summary>A choice as AZOM's own controls name it; null when this table lacks it.</summary>
        internal static string? Choice(string name) => s_choices.TryGetValue(name, out var text) ? text() : null;

        internal static string? Field(string name) => s_fields.TryGetValue(name, out var text) ? text() : null;

        private static readonly Dictionary<string, Func<string>> s_actions = new Dictionary<string, Func<string>>
        {
            ["none"] = () => Strings.StalkKind_None, ["tap"] = () => Strings.StalkKind_KeyTap, ["hold"] = () => Strings.StalkKind_HeldKey, ["latch"] = () => Strings.StalkKind_LatchKey,
            ["release latched"] = () => Strings.StalkKind_ReleaseHeld, ["indicator left"] = () => Strings.StalkKind_IndicatorLeft, ["indicator right"] = () => Strings.StalkKind_IndicatorRight,
            ["indicator cancel"] = () => Strings.StalkKind_IndicatorCancel, ["wiper swipe"] = () => Strings.StalkKind_WiperSwipe,
            ["wiper stage"] = () => Strings.StalkKind_WiperStage, ["light stage"] = () => Strings.StalkKind_LightStage,
        };

        internal static string? StalkAction(string name) => s_actions.TryGetValue(name, out var text) ? text() : null;

        /// <summary>A value as text; null when there is none.</summary>
        internal static string? Of(CatalogValue value, JToken? raw)
        {
            if (raw == null || raw.Type == JTokenType.Null) return null;
            switch (value)
            {
                case MappedValue m:
                    if (m.One(raw) is (CatalogValue inner, JToken one)) return Of(inner, one);
                    var shown = m.Show(raw);
                    return shown.Type == JTokenType.Null ? null : Choice((string)shown!) ?? (string)shown!;
                case ToggleValue t: return (bool)t.Show(raw) ? Strings.Option_On : Strings.Option_Off;
                case ChoiceValue c: string name = (string)c.Show(raw)!; return Choice(name) ?? name;
                case NumberValue n: return ((double)n.Show(raw)).ToString("0.######") + n.Unit;
                case ListValue l:
                    return string.Join("  ", ((raw as JArray) ?? new JArray()).Take(l.Length())
                        .Select(x => l.Unset is int u && x.Type == JTokenType.Integer && (long)x == u ? "–" : Of(l.Item, x) ?? "–"));
                case FieldsValue f:
                    if (raw["enabled"] is JValue { Type: JTokenType.Boolean } on && !(bool)on) return Strings.Option_Off;
                    return string.Join(" · ", f.Fields.Where(x => x.Name != "enabled").Select(x => (x.Name, Text: Of(x.Value, raw[x.Name])))
                        .Where(x => x.Text != null).Select(x => $"{Field(x.Name) ?? x.Name} {x.Text}"));
                case StalkActionValue s: return Action((string)s.Show(raw)!);
                case TextValue _:
                    string text = (string?)raw ?? "";
                    // A converted dashboard's script: the channel it fills.
                    if (s_script.Match(text) is { Success: true } script) return script.Groups[1].Value;
                    const string changed = " (changed)";
                    return text.EndsWith(changed, StringComparison.Ordinal) ? string.Format(Strings.Label_ChangedFmt, text.Substring(0, text.Length - changed.Length)) : text;
                default: return value.Show(raw).ToString();
            }
        }

        private static readonly Regex s_script = new Regex("^" + Regex.Escape(DjsonImport.DashboardCarrier.ScriptPrefix) + "[^*]*\\*/return azom\\.channel\\(\"([^\"]+)\"", RegexOptions.CultureInvariant);

        private static string Action(string shown)
        {
            foreach (var kind in s_actions.Keys.OrderByDescending(k => k.Length))
            {
                if (shown == kind) return StalkAction(kind)!;
                if (!shown.StartsWith(kind + " ", StringComparison.Ordinal)) continue;
                string rest = shown.Substring(kind.Length + 1), text = StalkAction(kind)!;
                return text.Contains("{0}") ? string.Format(text, rest) : rest.StartsWith("(", StringComparison.Ordinal) ? text : $"{text} {rest}";
            }
            return shown;
        }

        /// <summary>A row's value: both ends of a range as one, a value with the formula that drives it.</summary>
        internal static string? Of(ProfileRow row, object profile) => Of(row, s => s.Get(profile));

        /// <summary>The same of what the connected device reports.</summary>
        internal static string? OnDevice(ProfileRow row) => Of(row, s => s.OnDevice?.Invoke());

        private static string? Of(ProfileRow row, Func<CatalogSetting, JToken?> get)
        {
            var parts = new List<(CatalogSetting S, string Text)>();
            foreach (var s in row.Settings)
                if (Of(s.Value, get(s)) is string t && (t.Length > 0 || row.Settings.Count == 1)) parts.Add((s, t));
            if (parts.Count == 0) return null;
            string text = parts[0].Text;
            for (int i = 1; i < parts.Count; i++)
                text += (IsRange(parts[i - 1].S.Id, parts[i].S.Id) ? " – " : " · ") + parts[i].Text;
            return text.Length == 0 ? "–" : text;
        }

        private static readonly (string Low, string High)[] s_ranges = { ("start", "end"), ("_min", "_max"), ("_from", "_full") };
        private static bool IsRange(string a, string b) => s_ranges.Any(r => a.EndsWith(r.Low, StringComparison.Ordinal) && b.EndsWith(r.High, StringComparison.Ordinal));
    }
}
