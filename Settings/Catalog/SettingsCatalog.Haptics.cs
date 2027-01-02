using System;
using System.Collections.Generic;
using System.Linq;
using Azom.Protocol;
using Azom.Resources;
using Azom.Settings;
using Newtonsoft.Json.Linq;

namespace Azom.Settings.Catalog
{
    internal sealed partial class SettingsCatalog
    {
        private static readonly ChoiceValue s_trigger = new ChoiceValue(("level", 0), ("change", 1));
        private const string TriggerModeMeaning = "level: runs while the trigger isn't 0. change: one burst each time the trigger's value changes.";

        // The effect workers read the profile each tick, so storing a value is all it takes.
        private CatalogSetting Stored<T>(string id, Func<CatalogProfileList> list, Func<string> label, string meaning, CatalogValue value, Func<T, int> get, Action<T, int> set)
            where T : class
        {
            var s = Int(id, list, label, meaning, value, get, set, unset: int.MinValue);
            s.Clear = null;
            return s;
        }

        private void AddLfe()
        {
            int from = _all.Count;
            AddLfePreset();
            foreach (var (name, title, about, of) in new (string, Func<string>, string, Func<BaseLfeSettings, BaseLfeChannel>)[]
            {
                ("engine", () => Strings.Section_EngineVibration, "engine vibration", l => l.Engine),
                ("abs", () => Strings.Section_Abs, "ABS vibration", l => l.Abs),
                ("gearshift", () => Strings.Section_GearShift, "gear shift kick", l => l.Gearshift),
            })
            {
                BaseLfeChannel Of(MozaBaseDeviceProfile p) => of(p.BaseLfe ??= new BaseLfeSettings());
                BaseLfeChannel Peek(MozaBaseDeviceProfile p) => of(p.BaseLfe ?? new BaseLfeSettings());
                string id = $"lfe.{name}_";
                Func<string> L(Func<string> part) => () => $"{title()}: {part()}";

                Flag<MozaBaseDeviceProfile>(id + "enabled", () => BaseList, L(() => Strings.Label_Enable), $"The {about} through the wheelbase.",
                    p => Peek(p).Enabled, (p, v) => Of(p).Enabled = v);
                Stored<MozaBaseDeviceProfile>(id + "intensity", () => BaseList, L(() => Strings.SliderLabel_Intensity), "How strong it is. Used while the intensity formula is empty.",
                    new NumberValue(0, 100, "%"), p => Peek(p).Intensity, (p, v) => Of(p).Intensity = v);
                Real<MozaBaseDeviceProfile>(id + "frequency", () => BaseList, L(() => Strings.SliderLabel_FrequencyHz), "Its pitch: low is a thump, high a buzz. Used while the frequency formula is empty.",
                    new NumberValue(0, 200, " Hz"), p => Peek(p).Frequency, (p, v) => Of(p).Frequency = (float)v);
                Stored<MozaBaseDeviceProfile>(id + "smoothness", () => BaseList, L(() => Strings.SliderLabel_Smoothness), "100 is a smooth hum; lower values pulse it.",
                    new NumberValue(0, 100, "%"), p => Peek(p).Smoothness, (p, v) => Of(p).Smoothness = v);
                Formula<MozaBaseDeviceProfile>(id + "trigger", () => BaseList, L(() => Strings.SliderLabel_Trigger), "What starts it.",
                    p => Peek(p).TriggerFormula, (p, v) => Of(p).TriggerFormula = v).Related = new[] { id + "trigger_mode" };
                Stored<MozaBaseDeviceProfile>(id + "trigger_mode", () => BaseList, L(() => Strings.SliderLabel_Trigger), TriggerModeMeaning, s_trigger,
                    p => (int)Peek(p).TriggerMode, (p, v) => Of(p).TriggerMode = (BaseLfeTriggerMode)v);
                Formula<MozaBaseDeviceProfile>(id + "frequency_formula", () => BaseList, L(() => Strings.SliderLabel_FrequencyHz),
                    "Drives the pitch from telemetry: its 0-200 output is spread over frequency_min to frequency_max.",
                    p => Peek(p).FrequencyFormula, (p, v) => Of(p).FrequencyFormula = v).Related = new[] { id + "frequency_min", id + "frequency_max" };
                Real<MozaBaseDeviceProfile>(id + "frequency_min", () => BaseList, L(() => Strings.Label_FormulaLimitsHz), "Lowest pitch the frequency formula gives.",
                    new NumberValue(0, 200, " Hz"), p => Peek(p).FrequencyMin, (p, v) => Of(p).FrequencyMin = (float)v);
                Real<MozaBaseDeviceProfile>(id + "frequency_max", () => BaseList, L(() => Strings.Label_FormulaLimitsHz), "Highest pitch the frequency formula gives.",
                    new NumberValue(0, 200, " Hz"), p => Peek(p).FrequencyMax, (p, v) => Of(p).FrequencyMax = (float)v);
                Formula<MozaBaseDeviceProfile>(id + "intensity_formula", () => BaseList, L(() => Strings.SliderLabel_Intensity), "Drives the strength from telemetry, 0-100.",
                    p => Peek(p).IntensityFormula, (p, v) => Of(p).IntensityFormula = v);
                Formula<MozaBaseDeviceProfile>(id + "smoothness_formula", () => BaseList, L(() => Strings.SliderLabel_Smoothness), "Drives the smoothness from telemetry, 0-100.",
                    p => Peek(p).SmoothnessFormula, (p, v) => Of(p).SmoothnessFormula = v);
                Flag<MozaBaseDeviceProfile>(id + "in_neutral", () => BaseList, L(() => Strings.SliderLabel_VibrateOnNeutral), "With a gear trigger, also fire when shifting into neutral.",
                    p => Peek(p).VibrateOnNeutral, (p, v) => Of(p).VibrateOnNeutral = v);
                Stored<MozaBaseDeviceProfile>(id + "debounce", () => BaseList, L(() => Strings.SliderLabel_ShiftDebounce), "Bursts closer together than this count as one.",
                    new NumberValue(0, 1000, " ms", 50), p => Peek(p).DebounceMs, (p, v) => Of(p).DebounceMs = v);
            }
            Each(from, s => s.Unavailable = () => Viewing ? null : !_plugin.IsBaseDetected ? "the wheelbase isn't connected."
                : !_data.BaseSupportsLfe ? "this wheelbase's firmware has no low-frequency effects."
                : _plugin.WheelbaseLfeRoutedToShakeIt ? "the wheelbase effects come from SimHub's ShakeIt on this rig; edit them there." : null);
        }

        /// <summary>Raw is the preset's name, or what the profile had: its name, whether it was
        /// still as picked, and the effects themselves, so an undo puts them back.</summary>
        private void AddLfePreset()
        {
            if (!Viewing && _plugin.IsBaseDetected && BaseLfePresetLibrary.Seed(_plugin.Settings)) _plugin.SaveSettings();
            var presets = (IReadOnlyList<BaseLfePreset>?)_plugin.Settings?.BaseLfePresets ?? Array.Empty<BaseLfePreset>();
            BaseLfePreset? Find(string? name) => presets.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            JToken Effects(BaseLfeSettings? s) => JToken.FromObject(s ?? new BaseLfeSettings());
            string names = string.Join("; ", presets.Select(x => x.Name));
            Add(new CatalogSetting
            {
                Id = "lfe.preset", HeldBy = () => BaseList, Label = () => Strings.Section_EnginePresets,
                Meaning = "Picking a preset replaces all three effects of the profile. \"(changed)\" means they were edited since it was picked.",
                Value = new MappedValue(new TextValue
                {
                    Format = "one of: " + names, Check = v => Find(v) != null ? null : "is one of: " + names,
                }, raw => raw is JObject was ? was["shown"]! : raw, one => one),
                Get = p =>
                {
                    var profile = (MozaBaseDeviceProfile)p;
                    string name = profile.BaseLfePresetName ?? "";
                    var now = Effects(profile.BaseLfe);
                    var preset = Find(name);
                    return new JObject
                    {
                        ["shown"] = name.Length == 0 ? "none" : preset != null && JToken.DeepEquals(Effects(preset.Settings), now) ? preset.Name : name + " (changed)",
                        ["name"] = name, ["effects"] = profile.BaseLfe == null ? null : now,
                    };
                },
                Set = (p, raw, _) =>
                {
                    var profile = (MozaBaseDeviceProfile)p;
                    if (raw is JObject was)
                    {
                        profile.BaseLfe = (was["effects"] as JObject)?.ToObject<BaseLfeSettings>() ?? new BaseLfeSettings();
                        profile.BaseLfePresetName = (string?)was["name"] ?? "";
                        return;
                    }
                    var preset = Find((string?)raw) ?? throw new InvalidOperationException("that preset is gone");
                    profile.BaseLfe = preset.Settings?.Clone() ?? new BaseLfeSettings();
                    profile.BaseLfePresetName = preset.Name;
                },
                Conflict = (_, changes) => _all.Any(s => s.Area == "lfe" && s.Id != "lfe.preset" && changes(s.Id))
                    ? "lfe.preset replaces every lfe setting; pick it in a call of its own, then change the others." : null,
            });
        }

        private void AddPedalHaptics()
        {
            int from = _all.Count;
            foreach (var (name, title, about, slot) in new (string, Func<string>, string, PedalHapticsEffectSlot)[]
            {
                ("traction_control", () => Strings.Section_TractionControl, "Vibrates while traction control works.", PedalHapticsEffectSlot.TractionControl),
                ("abs", () => Strings.Section_Abs, "Vibrates while ABS works.", PedalHapticsEffectSlot.Abs),
                ("lockup", () => Strings.Section_Lockup, "Vibrates when a wheel locks.", PedalHapticsEffectSlot.Lockup),
                ("brake_threshold", () => Strings.Section_Threshold, "A pulse when the brake passes a set pressure.", PedalHapticsEffectSlot.BrakeThreshold),
                ("engine", () => Strings.Section_EngineContinuous, "Engine vibration that follows the revs.", PedalHapticsEffectSlot.EngineVibration),
                ("clutch_bite", () => Strings.Section_BitePoint, "Vibrates while the clutch is around its bite point.", PedalHapticsEffectSlot.ClutchBitePoint),
                ("gearshift", () => Strings.Section_GearShift, "A pulse on every gear change.", PedalHapticsEffectSlot.GearShift),
                ("wheel_slip", () => Strings.Section_WheelSpin, "Vibrates when the driven wheels spin.", PedalHapticsEffectSlot.WheelSlip),
                ("road", () => Strings.Section_RoadTexture, "Road texture that follows the car's speed.", PedalHapticsEffectSlot.RoadTexture),
            })
            {
                PedalHapticsEffect Of(MozaPedalHapticsProfile p) => (p.PedalHaptics ??= new PedalHapticsSettings()).For(slot);
                PedalHapticsEffect Peek(MozaPedalHapticsProfile p) => (p.PedalHaptics ?? new PedalHapticsSettings()).Get(slot);
                string id = $"pedal_haptics.{name}_";
                Func<string> L(Func<string> part) => () => $"{title()}: {part()}";

                Flag<MozaPedalHapticsProfile>(id + "enabled", () => PedalHaptics, L(() => Strings.Label_Enable), about, p => Peek(p).Enabled, (p, v) => Of(p).Enabled = v);
                Flag<MozaPedalHapticsProfile>(id + "on_throttle", () => PedalHaptics, L(() => Strings.Label_Throttle), "Play it on the throttle's unit.", p => Peek(p).Throttle, (p, v) => Of(p).Throttle = v);
                Flag<MozaPedalHapticsProfile>(id + "on_brake", () => PedalHaptics, L(() => Strings.Label_Brake), "Play it on the brake's unit.", p => Peek(p).Brake, (p, v) => Of(p).Brake = v);
                Flag<MozaPedalHapticsProfile>(id + "on_clutch", () => PedalHaptics, L(() => Strings.Label_Clutch), "Play it on the clutch's unit.", p => Peek(p).Clutch, (p, v) => Of(p).Clutch = v);
                Stored<MozaPedalHapticsProfile>(id + "intensity", () => PedalHaptics, L(() => Strings.SliderLabel_Intensity), "How strong it is. Used while the intensity formula is empty.",
                    new NumberValue(0, 100, "%"), p => Peek(p).Intensity, (p, v) => Of(p).Intensity = v);
                Real<MozaPedalHapticsProfile>(id + "frequency", () => PedalHaptics, L(() => Strings.SliderLabel_FrequencyHz), "Its pitch. Used while the frequency formula is empty.",
                    new NumberValue(10, 100, " Hz"), p => Peek(p).Frequency, (p, v) => Of(p).Frequency = (float)v);
                Formula<MozaPedalHapticsProfile>(id + "trigger", () => PedalHaptics, L(() => Strings.SliderLabel_Trigger), "What starts it.",
                    p => Peek(p).TriggerFormula, (p, v) => Of(p).TriggerFormula = v).Related = new[] { id + "trigger_mode" };
                Stored<MozaPedalHapticsProfile>(id + "trigger_mode", () => PedalHaptics, L(() => Strings.SliderLabel_Trigger), TriggerModeMeaning, s_trigger,
                    p => (int)Peek(p).TriggerMode, (p, v) => Of(p).TriggerMode = (BaseLfeTriggerMode)v);
                Formula<MozaPedalHapticsProfile>(id + "frequency_formula", () => PedalHaptics, L(() => Strings.SliderLabel_FrequencyHz),
                    "Drives the pitch from telemetry: its 0-100 output is spread over frequency_min to frequency_max.",
                    p => Peek(p).FrequencyFormula, (p, v) => Of(p).FrequencyFormula = v).Related = new[] { id + "frequency_min", id + "frequency_max" };
                Real<MozaPedalHapticsProfile>(id + "frequency_min", () => PedalHaptics, L(() => Strings.Label_FormulaLimitsHz), "Lowest pitch the frequency formula gives.",
                    new NumberValue(0, 100, " Hz"), p => Peek(p).FrequencyMin, (p, v) => Of(p).FrequencyMin = (float)v);
                Real<MozaPedalHapticsProfile>(id + "frequency_max", () => PedalHaptics, L(() => Strings.Label_FormulaLimitsHz), "Highest pitch the frequency formula gives.",
                    new NumberValue(0, 100, " Hz"), p => Peek(p).FrequencyMax, (p, v) => Of(p).FrequencyMax = (float)v);
                Formula<MozaPedalHapticsProfile>(id + "intensity_formula", () => PedalHaptics, L(() => Strings.SliderLabel_Intensity), "Drives the strength from telemetry, 0-100.",
                    p => Peek(p).IntensityFormula, (p, v) => Of(p).IntensityFormula = v);
                Stored<MozaPedalHapticsProfile>(id + "pulse", () => PedalHaptics, L(() => Strings.SliderLabel_PulseLength), "How long one burst lasts, with a trigger on change.",
                    new NumberValue(20, 1000, " ms", 10), p => Peek(p).PulseMs, (p, v) => Of(p).PulseMs = v);
                if (slot != PedalHapticsEffectSlot.GearShift) continue;
                Flag<MozaPedalHapticsProfile>(id + "in_neutral", () => PedalHaptics, L(() => Strings.SliderLabel_VibrateOnNeutral), "Also fire when shifting into neutral.",
                    p => Peek(p).VibrateOnNeutral, (p, v) => Of(p).VibrateOnNeutral = v);
                Stored<MozaPedalHapticsProfile>(id + "debounce", () => PedalHaptics, L(() => Strings.SliderLabel_ShiftDebounce), "Gear changes closer together than this count as one.",
                    new NumberValue(0, 1000, " ms", 50), p => Peek(p).DebounceMs, (p, v) => Of(p).DebounceMs = v);
            }
            Each(from, s => s.Unavailable = () => Viewing ? null : _plugin.PedalHapticsRegistry?.AnyDetected != true ? "no S12 vibration units are connected."
                : !_plugin.PedalHapticsRoutedToPluginTab ? "the S12 effects come from SimHub's ShakeIt on this rig; edit them there." : null);
        }

        private void AddMotion()
        {
            int from = _all.Count;
            Action push = () => AzomPlugin.PushMotionEffects(_plugin.MotionController, _plugin.DeviceProfiles?.MotionProfile?.MotionEffects);
            CatalogSetting M(string id, Func<string> label, string meaning, Func<MotionEffectsSettings, int> get, Action<MotionEffectsSettings, int> set)
                => Int<MozaMotionProfile>("motion." + id, () => Motion, label, meaning, new NumberValue(0, 100, "%"),
                    p => p.MotionEffects == null ? -1 : get(p.MotionEffects), (p, v) => set(p.MotionEffects ??= new MotionEffectsSettings(), v));

            int i = 0;
            foreach (var (name, label, about) in new (string, Func<string>, string)[]
            {
                ("pitch", () => Strings.Motion_Effect_Pitch, "the car's nose going up and down"),
                ("roll", () => Strings.Motion_Effect_Roll, "the car leaning sideways"),
                ("heave", () => Strings.Motion_Effect_Heave, "the car moving up and down"),
                ("acceleration_pitch", () => Strings.Motion_Effect_AccelPitch, "a tilt that stands in for braking and accelerating"),
                ("acceleration_roll", () => Strings.Motion_Effect_AccelRoll, "a tilt that stands in for cornering"),
                ("road_detail", () => Strings.Motion_Effect_RoadDetail, "bumps and kerbs"),
            })
            {
                int index = i++;
                M(name, label, $"How strongly the platform plays {about}.", e => e.Get(index).Intensity, (e, v) => e.Set(index, v, e.Get(index).Smoothness));
                M(name + "_smoothness", () => $"{label()}: {Strings.SliderLabel_Smoothness}", "Higher softens the movement and rounds off sharp detail.",
                    e => e.Get(index).Smoothness, (e, v) => e.Set(index, e.Get(index).Intensity, v));
            }
            M("engine_vibration", () => Strings.Motion_Effect_EngineVibration, "Engine vibration through the platform.",
                e => e.EngineVibrationStrength, (e, v) => e.EngineVibrationStrength = v);
            M("tactile", () => Strings.Motion_Effect_TactileFeedback, "Strength of the platform's tactile feedback.", e => e.TactileIntensity, (e, v) => e.TactileIntensity = v);
            Each(from, s =>
            {
                s.Applied = push;
                s.Unavailable = Needs(_plugin.IsMotionPresent, "an HMA150 motion platform");
            });
        }
    }
}
