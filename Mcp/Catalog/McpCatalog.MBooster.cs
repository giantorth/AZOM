using System;
using System.Collections.Generic;
using System.Linq;
using Azom.Devices.MBooster;
using Azom.Resources;
using Azom.Settings;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    internal sealed partial class McpCatalog
    {
        /// <summary>The settings key of a unit: what its entry in the current profile is under.</summary>
        private string? MBoosterKey(MBoosterDeviceController c)
        {
            var own = _plugin.GetOrCreateMBoosterSettings(c.Identity);
            lock (_plugin.MBoosterSettingsLock)
                return _plugin.MBoosterSettingsHome?.Profile?.MBoosterSettings.FirstOrDefault(kv => ReferenceEquals(kv.Value, own)).Key;
        }

        private MBoosterDeviceSettings? MBoosterUnit(IMBoosterSettingsHolder profile, string key, bool create)
        {
            lock (_plugin.MBoosterSettingsLock)
            {
                if (profile.MBoosterSettings.TryGetValue(key, out var s) && s != null) return s;
                if (!create) return null;
                s = new MBoosterDeviceSettings();
                profile.MBoosterSettings = new Dictionary<string, MBoosterDeviceSettings>(profile.MBoosterSettings, StringComparer.OrdinalIgnoreCase) { [key] = s };
                return s;
            }
        }

        private void AddMBooster()
        {
            var seen = new HashSet<string>();
            int units = 0;
            foreach (var c in _plugin.MBoosterRegistry?.Devices ?? (IReadOnlyList<MBoosterDeviceController>)Array.Empty<MBoosterDeviceController>())
            {
                if (!c.IsConnected || !(MBoosterKey(c) is string key)) continue;
                var connected = c.ConnectedAxes;
                Action apply = () => _hw.ApplyMBoosterToHardware(c, _plugin.GetOrCreateMBoosterSettings(c.Identity), userRequested: true);
                for (int axis = 0; axis < Math.Max(1, c.AxisSlotCount) && axis < MBoosterDeviceController.MaxAxes; axis++)
                {
                    if (connected != null && (axis >= connected.Length || !connected[axis])) continue;
                    var role = c.AxisRole(axis);
                    if (role == MBoosterRole.Disabled) continue;
                    string pedal = role.ToString().ToLowerInvariant(), name = pedal;
                    // Two pedals in one role: both stay reachable.
                    for (int n = 2; !seen.Add(name); n++) name = $"{pedal}_{n}";
                    AddMBoosterPedal(c, key, axis, role, name, apply);
                }
                AddMBoosterSleep(c, key, ++units == 1 ? "mbooster.sleep_after" : $"mbooster.sleep_after_{units}");
            }
        }

        private void AddMBoosterPedal(MBoosterDeviceController c, string key, int axis, MBoosterRole role, string name, Action apply)
        {
            int from = _all.Count;
            bool motorized = c.IsAxisMotorized(axis), feel = motorized && c.OwnsSingletonRegisters(axis);
            int sole = c.SoleConnectedAxis();
            var none = new MBoosterPedalSettings();
            IMBoosterPedalConfig Peek(object p) => MozaMBoosterRegistry.PeekPedalConfig(MBoosterUnit((IMBoosterSettingsHolder)p, key, false), axis, sole) ?? none;
            IMBoosterPedalConfig Of(object p) => MozaMBoosterRegistry.GetOrCreatePedalConfig(MBoosterUnit((IMBoosterSettingsHolder)p, key, true), axis, sole)!;
            string id = $"mbooster.{name}_";
            string Title() => role == MBoosterRole.Throttle ? Strings.Label_Throttle : role == MBoosterRole.Brake ? Strings.Label_Brake : Strings.Label_Clutch;
            Func<string> L(Func<string> part) => () => $"{Title()}: {part()}";

            // What the game sees moves with the feel settings while the automatic deadzone is on.
            void FollowDeadzone(IMBoosterPedalConfig s)
            {
                if (!s.AutoDeadzone || !feel) return;
                int start = MBoosterCurveMath.AutoDeadzoneStartPct(MBoosterCurveMath.EffectiveSensorRatioPct(s, role), s.DeadzoneKg, s.MaxThresholdKg);
                int end = s.Max >= 0 ? s.Max : 100;
                s.Min = Math.Max(0, Math.Min(start, end - MBoosterUiConstants.OutputCurveMinRangePct));
            }

            McpSetting Num(string part, Func<string> label, string meaning, McpNumber value, Func<IMBoosterPedalConfig, double> get, Action<IMBoosterPedalConfig, double> set)
            {
                value.WholeRaw = false;
                return Add(new McpSetting
                {
                    Id = id + part, HeldBy = () => MBoosterList, Label = L(label), Meaning = meaning, Value = value,
                    Get = p => get(Peek(p)) is double v && v >= 0 ? new JValue(v) : null,
                    Set = (p, raw, _) => { var s = Of(p); set(s, (double)raw); FollowDeadzone(s); },
                    Clear = (p, _) => set(Of(p), -1),
                });
            }
            McpSetting Switch(string part, Func<string> label, string meaning, Func<IMBoosterPedalConfig, bool> get, Action<IMBoosterPedalConfig, bool> set)
                => Flag<IMBoosterSettingsHolder>(id + part, () => MBoosterList, L(label), meaning, p => get(Peek(p)), (p, v) => { var s = Of(p); set(s, v); FollowDeadzone(s); });

            bool AutoBite(Func<string, JToken?> shown) => (string?)shown(id + "auto_bite") is "on" or "manual";

            // ----- What the game sees -----
            Int<IMBoosterSettingsHolder>(id + "reverse", () => MBoosterList, L(() => Strings.SliderLabel_ReverseDirection), "Turn the pedal's direction around.",
                new McpToggle(1, 0), p => Peek(p).Direction, (p, v) => Of(p).Direction = v);
            Num("start", () => Strings.SliderLabel_Range, "How far the output rises before the game sees anything. Set by the automatic deadzone while that is on.",
                new McpNumber(0, 90, "%"), s => s.Min, (s, v) => s.Min = (int)v).Conflict = Below(id + "start", id + "end", MBoosterUiConstants.OutputCurveMinRangePct);
            Num("end", () => Strings.SliderLabel_Range, "The output at which the game sees 100 %.",
                new McpNumber(10, 100, "%"), s => s.Max, (s, v) => s.Max = (int)v).Conflict = Below(id + "start", id + "end", MBoosterUiConstants.OutputCurveMinRangePct);
            Add(new McpSetting
            {
                Id = id + "curve", HeldBy = () => MBoosterList, Label = L(() => Strings.Section_SimInputMapping),
                Meaning = "What the game sees against how far or hard the pedal is pressed; 20, 40, 60, 80, 100 is linear.",
                Value = new McpList(new McpNumber(0, 100, "%") { WholeRaw = false }, () => 5) { Entries = "output at 20, 40, 60, 80 and 100 % of the range" },
                Get = p => Peek(p).HardwareCurveY is float[] y ? new JArray(y.Select(v => (object)v)) : null,
                Set = (p, raw, _) => Of(p).HardwareCurveY = raw.Select(v => (float)v).ToArray(),
                Clear = (p, _) => Of(p).HardwareCurveY = null,
            });

            if (feel)
            {
                MBoosterUiConstants.ForceRanges(true, out float forceMin, out float forceMax, out float deadMin, out float deadMax);
                Num("load_cell_share", () => Strings.SliderLabel_SensorRatio, "What the pedal measures: 0 is only how far it moves, 100 only how hard it is pressed.",
                    new McpNumber(0, 100, "%"), s => s.SensorOutputRatioPct, (s, v) => s.SensorOutputRatioPct = (float)v)
                    .Conflict = (shown, _) => AutoBite(shown) && shown(id + "load_cell_share") is JToken share && (double)share > 0
                        ? $"{id}load_cell_share has to be 0 while {id}auto_bite is on." : null;
                Num("full_output_force", () => Strings.SliderLabel_MaxThresholdKg, "The force at which the load cell gives 100 %. Lower it for less effort at full braking.",
                    new McpNumber(0, 200, " kg"), s => s.MaxThresholdKg, (s, v) => s.MaxThresholdKg = (float)v);

                // ----- Feel -----
                Num("deadzone", () => Strings.SliderLabel_DeadzoneKg, "The force before the pedal starts to move: like the preload of a real pedal.",
                    new McpNumber(deadMin, deadMax, " kg", 0.01), s => s.DeadzoneKg, (s, v) => s.DeadzoneKg = (float)v).Conflict = Below(id + "deadzone", id + "max_force", 0.01);
                Num("max_force", () => Strings.SliderLabel_MaxForceKg, "The force the pedal pushes back with at the end of its travel. The main setting for how heavy it is.",
                    new McpNumber(forceMin, forceMax, " kg"), s => s.MaxForceKg, (s, v) =>
                    {
                        s.MaxForceKg = (float)v;
                        if (v > MBoosterUiConstants.CappedMaxForceKg && role != MBoosterRole.Brake) s.MaxForceUncapped = true;
                    }).Conflict = Below(id + "deadzone", id + "max_force", 0.01);
                Switch("auto_deadzone", () => Strings.Label_AutoDeadzone, "Set the start of the output from the deadzone, so the game sees nothing until the pedal moves.",
                    s => s.AutoDeadzone, (s, v) => s.AutoDeadzone = v);
                Add(new McpSetting
                {
                    Id = id + "feel_curve", HeldBy = () => MBoosterList, Label = L(() => Strings.Section_PedalFeel),
                    Meaning = "How the force builds up over the travel, between deadzone and max_force. Low early values with a steep end feel like a stiff race brake; an even rise feels like a spring. Setting it puts the points back at even spacing.",
                    Value = new McpList(new McpNumber(0, 100, "%"), () => MBoosterUiConstants.PedalFeelNodeCount) { Entries = "force at evenly spaced points of the travel" },
                    Get = p => Peek(p).InputCurveY is float[] y ? new JArray(y.Select(v => (object)v)) : null,
                    Set = (p, raw, _) =>
                    {
                        var s = Of(p);
                        s.InputCurveY = raw.Select(v => (float)v).ToArray();
                        s.InputCurveX = null;
                        s.InputCurveEndY = -1;
                    },
                    Clear = (p, _) => { var s = Of(p); s.InputCurveY = null; s.InputCurveX = null; s.InputCurveEndY = -1; },
                    Conflict = (shown, _) => AutoBite(shown) ? $"{id}feel_curve isn't used while {id}auto_bite is on; turn that off, or use the auto_bite settings." : null,
                });
                if (role == MBoosterRole.Clutch) AddAutoBite(c, axis, id, L, Peek, Of, FollowDeadzone);
                Num("travel_start", () => Strings.SliderLabel_TravelRangeMm, "Where the pedal rests, along the unit's actuator.",
                    new McpNumber(MBoosterUiConstants.TravelMinMm, MBoosterUiConstants.TravelMaxMm, " mm", 0.1), s => s.TravelStartMm, (s, v) => s.TravelStartMm = (float)v)
                    .Conflict = Below(id + "travel_start", id + "travel_end", MBoosterUiConstants.TravelMinGapMm);
                Num("travel_end", () => Strings.SliderLabel_TravelRangeMm, "Where the pedal stops, along the unit's actuator. Closer to travel_start is a shorter, stiffer feeling pedal.",
                    new McpNumber(MBoosterUiConstants.TravelMinMm, MBoosterUiConstants.TravelMaxMm, " mm", 0.1), s => s.TravelEndMm, (s, v) => s.TravelEndMm = (float)v)
                    .Conflict = Below(id + "travel_start", id + "travel_end", MBoosterUiConstants.TravelMinGapMm);
                Num("front_stop", () => Strings.SliderLabel_EndstopFrontStiffness, "How hard the stop at the resting position is.",
                    new McpNumber(1, 10), s => s.EndstopFrontStiffness, (s, v) => s.EndstopFrontStiffness = (float)v);
                Num("end_stop", () => Strings.SliderLabel_EndstopEndStiffness, "How hard the stop at the end of the travel is.",
                    new McpNumber(1, 10), s => s.EndstopEndStiffness, (s, v) => s.EndstopEndStiffness = (float)v);
                Switch("friction_enabled", () => Strings.SliderLabel_NaturalFriction, "Use the friction setting.",
                    s => s.NaturalFrictionEnabled, (s, v) => s.NaturalFrictionEnabled = v);
                Num("friction", () => Strings.SliderLabel_NaturalFriction, "Constant drag in the pedal.",
                    new McpNumber(0, 100, "%"), s => s.NaturalFrictionPct, (s, v) => s.NaturalFrictionPct = (float)v).Related = new[] { id + "friction_enabled" };
                AddSegmentedDamping(id, L, Peek, Of);
                Func<Func<string, JToken?>, Func<string, bool>, string?> plain = (shown, _) => (bool?)shown(id + "segmented_damping") == true
                    ? $"{id}damping_press and {id}damping_release aren't used while {id}segmented_damping is on; turn that off, or use the segmented settings." : null;
                Num("damping_press", () => Strings.SliderLabel_DampingPress, "Resistance against pressing fast, with segmented_damping off.",
                    new McpNumber(0, 100, "%"), s => s.DampingPressPct, (s, v) => s.DampingPressPct = (float)v).Conflict = plain;
                Num("damping_release", () => Strings.SliderLabel_DampingRelease, "Resistance while the pedal comes back, with segmented_damping off.",
                    new McpNumber(0, 100, "%"), s => s.DampingReleasePct, (s, v) => s.DampingReleasePct = (float)v).Conflict = plain;
            }
            Each(from, s => s.Applied = apply);

            if (motorized) AddMBoosterEffects(id, role, L, Peek, Of, p => MBoosterUnit((IMBoosterSettingsHolder)p, key, false), p => MBoosterUnit((IMBoosterSettingsHolder)p, key, true)!);
            Each(from, s => s.Scope = $"{key}:{axis}");
        }

        // The effect worker reads the settings each tick, so storing a value is all it takes.
        private void AddMBoosterEffects(string id, MBoosterRole role, Func<Func<string>, Func<string>> label,
            Func<object, IMBoosterPedalConfig> peek, Func<object, IMBoosterPedalConfig> of,
            Func<object, MBoosterDeviceSettings?> peekUnit, Func<object, MBoosterDeviceSettings> ofUnit)
        {
            int from = _all.Count;
            McpProfileList List() => MBoosterList;

            void Effect(string part, Func<string> title, string about, Func<IMBoosterEffects, MBoosterEffectSettings?> get, Action<IMBoosterEffects, MBoosterEffectSettings> put,
                (float Min, float Max)? hz = null, bool intensity = true, bool smooth = false, bool gain = false, bool shift = false, bool trigger = false, bool gforce = false)
            {
                var none = new MBoosterEffectSettings();
                MBoosterEffectSettings Get(IMBoosterSettingsHolder p) => get(peek(p)) ?? none;
                MBoosterEffectSettings Of(IMBoosterSettingsHolder p)
                {
                    var c = of(p);
                    if (get(c) == null) put(c, new MBoosterEffectSettings());
                    return get(c)!;
                }
                string e = $"{id}{part}_";
                Func<string> T(Func<string> x) => label(() => $"{title()}, {x()}");

                Flag<IMBoosterSettingsHolder>(e + "enabled", List, T(() => Strings.Label_Enable), about, p => Get(p).Enabled, (p, v) => Of(p).Enabled = v);
                if (intensity)
                    Stored<IMBoosterSettingsHolder>(e + "intensity", List, T(() => Strings.SliderLabel_Intensity), "How strong it is.",
                        new McpNumber(0, 100, "%"), p => Get(p).IntensityPct, (p, v) => Of(p).IntensityPct = v);
                if (hz is (float lo, float hi))
                    Real<IMBoosterSettingsHolder>(e + "frequency", List, T(() => Strings.SliderLabel_FrequencyHz), "Its pitch: low is a thump, high a buzz.",
                        new McpNumber(lo, hi, " Hz"), p => Get(p).FrequencyHz, (p, v) => Of(p).FrequencyHz = (float)v);
                if (smooth)
                    Stored<IMBoosterSettingsHolder>(e + "smoothness", List, T(() => Strings.SliderLabel_Smoothness), "Higher is softer, lower is sharper.",
                        new McpNumber(0, 100, "%"), p => Get(p).SmoothnessPct, (p, v) => Of(p).SmoothnessPct = v);
                if (gain)
                    Stored<IMBoosterSettingsHolder>(e + "gain", List, T(() => Strings.SliderLabel_Gain), "How strongly small bumps count.",
                        new McpNumber(0, 100, "%"), p => Get(p).GainPct, (p, v) => Of(p).GainPct = v);
                if (shift)
                {
                    Flag<IMBoosterSettingsHolder>(e + "in_neutral", List, T(() => Strings.SliderLabel_VibrateOnNeutral), "Also fire when shifting into neutral.",
                        p => Get(p).VibrateOnNeutral, (p, v) => Of(p).VibrateOnNeutral = v);
                    Stored<IMBoosterSettingsHolder>(e + "debounce", List, T(() => Strings.SliderLabel_ShiftDebounce), "Gear changes closer together than this count as one.",
                        new McpNumber(0, 1000, " ms", 50), p => Get(p).DebounceMs, (p, v) => Of(p).DebounceMs = v);
                }
                if (trigger)
                {
                    Stored<IMBoosterSettingsHolder>(e + "level", List, T(() => Strings.SliderLabel_TriggerLevel), "The brake output that sets it off.",
                        new McpNumber(MBoosterUiConstants.ThresholdTriggerMinPct, MBoosterUiConstants.ThresholdTriggerMaxPct, "%"),
                        p => Get(p).TriggerLevelPct, (p, v) => Of(p).TriggerLevelPct = v);
                    Stored<IMBoosterSettingsHolder>(e + "decay", List, T(() => Strings.SliderLabel_VibrationDecay), "How quickly it fades after it fired.",
                        new McpNumber(0, 100, "%"), p => Get(p).DecayPct, (p, v) => Of(p).DecayPct = v);
                }
                if (gforce)
                {
                    Real<IMBoosterSettingsHolder>(e + "travel", List, T(() => Strings.SliderLabel_MaxTravelMm), "How far the pedal moves at most.",
                        new McpNumber(0, Math.Floor(MBoosterUiConstants.GForceMaxTravelMaxArcMm * 10) / 10, " mm", 0.1),
                        p => MBoosterTravelArc.ShownArcMm(Get(p).MaxTravelMm),
                        (p, v) =>
                        {
                            var s = Of(p);
                            s.MaxTravelMm = (float)MBoosterTravelArc.ScrewMmForEdit(v, s.MaxTravelMm, MBoosterUiConstants.GForceMaxTravelMinMm, MBoosterUiConstants.GForceMaxTravelMaxMm);
                        });
                    Stored<IMBoosterSettingsHolder>(e + "speed", List, T(() => Strings.SliderLabel_ResponseSpeedPct), "How quickly the pedal follows.",
                        new McpNumber(0, 100, "%"), p => Get(p).ResponseSpeedPct, (p, v) => Of(p).ResponseSpeedPct = v);
                }
            }

            Effect("engine", () => Strings.Section_EngineContinuous, "Engine vibration that follows the revs.", s => s.Engine, (s, v) => s.Engine = v);
            Effect("traction_control", () => Strings.Section_TractionControl, "Vibrates while traction control works.", s => s.TractionControl, (s, v) => s.TractionControl = v,
                (MBoosterUiConstants.TractionControlFreqMinHz, MBoosterUiConstants.TractionControlFreqMaxHz));
            Effect("wheel_spin", () => Strings.Section_WheelSpin, "Vibrates when the driven wheels spin.", s => s.WheelSpin, (s, v) => s.WheelSpin = v,
                (MBoosterUiConstants.WheelSpinFreqMinHz, MBoosterUiConstants.WheelSpinFreqMaxHz));
            Effect("gearshift", () => Strings.Section_MBoosterGearShift, "A kick on every gear change.", s => s.GearShift, (s, v) => s.GearShift = v,
                (MBoosterUiConstants.GearShiftFreqMinHz, MBoosterUiConstants.GearShiftFreqMaxHz), shift: true);
            Effect("road", () => Strings.Section_RoadTexture, "Bumps from the car's suspension.", s => s.RoadTexture, (s, v) => s.RoadTexture = v, smooth: true, gain: true);
            Effect("g_force", () => Strings.Section_GForce, "The pedal moves with braking and acceleration.", s => s.GForce, (s, v) => s.GForce = v, intensity: false, gforce: true);
            if (role == MBoosterRole.Brake)
            {
                Effect("abs", () => Strings.Section_Abs, "Pulses while ABS works.", s => s.Abs, (s, v) => s.Abs = v,
                    (MBoosterUiConstants.AbsFreqMinHz, MBoosterUiConstants.AbsFreqMaxHz), smooth: true);
                Effect("lockup", () => Strings.Section_Lockup, "Vibrates when a wheel locks.", s => s.Lockup, (s, v) => s.Lockup = v,
                    (MBoosterUiConstants.LockupFreqMinHz, MBoosterUiConstants.LockupFreqMaxHz));
                Effect("threshold", () => Strings.Section_Threshold, "A buzz when the brake passes a set output, as a marker for threshold braking.", s => s.Threshold, (s, v) => s.Threshold = v,
                    (MBoosterUiConstants.ThresholdFreqMinHz, MBoosterUiConstants.ThresholdFreqMaxHz), trigger: true);
                AddBrakeFade(id, label, peekUnit, ofUnit);
            }

            // Made in AZOM; what is there can be tuned.
            var customs = _plugin.MBoosterSettingsHome?.Profile is object current ? peek(current).CustomEffects : null;
            foreach (var custom in customs ?? new List<MBoosterCustomEffect>())
            {
                string key = custom.Id, e = $"{id}custom_{key.Substring(0, Math.Min(8, key.Length))}_";
                MBoosterCustomEffect? Find(object p) => peek(p).CustomEffects?.FirstOrDefault(x => x.Id == key);
                MBoosterCustomEffect Must(object p) => Find(p) ?? throw new InvalidOperationException("this profile doesn't have the custom effect");
                Func<string> T(Func<string> x) => label(() => $"{custom.Name}, {x()}");
                Flag<IMBoosterSettingsHolder>(e + "enabled", List, T(() => Strings.Label_Enable), "The user's own effect.", p => Find(p)?.Enabled ?? false, (p, v) => Must(p).Enabled = v);
                Stored<IMBoosterSettingsHolder>(e + "intensity", List, T(() => Strings.SliderLabel_Intensity), "How strong it is.", new McpNumber(0, 100, "%"),
                    p => Find(p)?.IntensityPct ?? 0, (p, v) => Must(p).IntensityPct = v);
                Real<IMBoosterSettingsHolder>(e + "frequency", List, T(() => Strings.SliderLabel_FrequencyHz), "Its pitch.",
                    new McpNumber(MBoosterUiConstants.CustomEffectFreqMinHz, MBoosterUiConstants.CustomEffectFreqMaxHz, " Hz"),
                    p => Find(p)?.FrequencyHz ?? 0, (p, v) => Must(p).FrequencyHz = (float)v);
                Formula<IMBoosterSettingsHolder>(e + "formula", List, T(() => Strings.SliderLabel_Trigger), "What drives it.", p => Find(p)?.Formula, (p, v) => Must(p).Formula = v);
            }

            if (role == MBoosterRole.Clutch) AddSegmentEffects(id, label, peek, of);

            Each(from, s => s.Unavailable = () => _plugin.MBoosterRoutedToPluginTab ? null
                : "the mBooster effects come from SimHub's ShakeIt on this rig; edit them there.");
        }

        private void AddBrakeFade(string id, Func<Func<string>, Func<string>> label, Func<object, MBoosterDeviceSettings?> peekUnit, Func<object, MBoosterDeviceSettings> ofUnit)
        {
            McpProfileList List() => MBoosterList;
            var none = new MBoosterEffectSettings();
            MBoosterEffectSettings Get(object p) => peekUnit(p)?.BrakeFade ?? none;
            MBoosterEffectSettings Of(object p) { var u = ofUnit(p); return u.BrakeFade ??= new MBoosterEffectSettings(); }
            Func<string> T(Func<string>? x = null) => label(() => x == null ? Strings.Section_BrakeFade : $"{Strings.Section_BrakeFade}, {x()}");
            string e = id + "fade_";
            const float gap = MBoosterUiConstants.BrakeFadeTempMinGapC;

            Flag<IMBoosterSettingsHolder>(e + "enabled", List, T(() => Strings.Label_Enable),
                "Lengthens the pedal and asks for more force as the game's brakes overheat.", p => Get(p).Enabled, (p, v) => Of(p).Enabled = v);
            Real<IMBoosterSettingsHolder>(e + "from", List, T(), "The brake temperature where fading starts.",
                new McpNumber(MBoosterUiConstants.BrakeFadeTempMinC, MBoosterUiConstants.BrakeFadeTempMaxC - gap, " °C"),
                p => MBoosterBrakeFade.OnsetC(Get(p)), (p, v) => Of(p).BrakeFadeOnsetC = (float)v).Conflict = Below(e + "from", e + "full", gap);
            Real<IMBoosterSettingsHolder>(e + "full", List, T(), "The brake temperature where it is at its worst.",
                new McpNumber(MBoosterUiConstants.BrakeFadeTempMinC + gap, MBoosterUiConstants.BrakeFadeTempMaxC, " °C"),
                p => MBoosterBrakeFade.FullC(Get(p)), (p, v) => Of(p).BrakeFadeFullC = (float)v).Conflict = Below(e + "from", e + "full", gap);
            Real<IMBoosterSettingsHolder>(e + "added_travel", List, T(), "How much longer the pedal gets.",
                new McpNumber(0, MBoosterUiConstants.BrakeFadeAddedTravelMaxMm, " mm", 0.1), p => Get(p).BrakeFadeAddedTravelMm, (p, v) => Of(p).BrakeFadeAddedTravelMm = (float)v);
            Stored<IMBoosterSettingsHolder>(e + "added_force", List, T(), "How much more force full braking takes.",
                new McpNumber(0, MBoosterUiConstants.BrakeFadeAddedThresholdUnknownMaxPct, "%"), p => Get(p).BrakeFadeAddedThresholdPct, (p, v) => Of(p).BrakeFadeAddedThresholdPct = v);
            Stored<IMBoosterSettingsHolder>(e + "update", List, T(() => Strings.SliderLabel_UpdateRateS), "How often the pedal is adjusted.",
                new McpNumber(MBoosterUiConstants.BrakeFadeUpdateMinSec, MBoosterUiConstants.BrakeFadeUpdateMaxSec, " s", 5), p => Get(p).BrakeFadeUpdateSec, (p, v) => Of(p).BrakeFadeUpdateSec = v);
            Formula<IMBoosterSettingsHolder>(e + "source", List, T(() => Strings.Label_DataSource), "Where the temperature comes from; empty is the game's own brake temperature.",
                p => Get(p).BrakeFadeSourceFormula, (p, v) => Of(p).BrakeFadeSourceFormula = v.Length == 0 ? null : v);
        }
    }
}
