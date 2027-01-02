using System;
using Azom.Resources;
using Azom.Settings;
using Newtonsoft.Json.Linq;

namespace Azom.Settings.Catalog
{
    internal sealed partial class SettingsCatalog
    {
        private void AddFcs()
        {
            int from = _all.Count;
            var fcs = _data.Fcs;

            Int<MozaFcsDeviceProfile>("fcs.light_mode", () => FcsList, () => Strings.SliderLabel_ButtonLightMode,
                "The button lights: off, on (the colours stored here) or driven by SimHub's LED effects.",
                new ChoiceValue(("off", 0), ("on", 1), ("simhub", 2)), p => p.LightMode, (p, v) => p.LightMode = v);
            Int<MozaFcsDeviceProfile>("fcs.brightness", () => FcsList, () => Strings.SliderLabel_Brightness, "Brightness of the button lights.",
                new NumberValue(0, 100, "%"), p => p.Brightness, (p, v) => p.Brightness = v).Clear = null;
            Ints<MozaFcsDeviceProfile>("fcs.colours", () => FcsList, () => Strings.Label_LedColors, "The button lights' own colours, in AZOM's order.",
                new ListValue(new ColorValue(), () => MozaData.FcsState.LedCount) { Unset = -1 }, p => p.Colors, (p, v) => p.Colors = v);
            Int<MozaFcsDeviceProfile>("fcs.idle_effect", () => FcsList, () => Strings.SliderLabel_IdleAnimation, "What the lights show while nothing drives them.",
                new ChoiceValue(("off", 0), ("constant", 1), ("breath", 2), ("cycle", 3), ("rainbow", 4), ("flow", 5), ("pulse", 6)),
                p => p.StandbyMode, (p, v) => p.StandbyMode = v).Conflict = (shown, _) => (string?)shown("fcs.idle_effect") == "pulse" && !fcs.FwAtLeast(1, 2, 7, 0)
                    ? "fcs.idle_effect: \"pulse\" needs FCS firmware 1.2.7.0 or later." : null;
            EffectSpeed<MozaFcsDeviceProfile>("fcs.idle_speed", () => FcsList, "fcs.idle_effect", new NumberValue(125, 5000, " ms"),
                p => p.StandbyMode, 7, p => p.StandbyIntervals, (p, v) => p.StandbyIntervals = v);
            Action apply = _hw.ApplyFcsToHardware;
            Each(from, s =>
            {
                s.Applied = apply;
                s.OnlyStored = NotApplied;
            });

            if (Viewing) return;
            // The FCS keeps these itself, for every profile.
            int own = _all.Count;
            var device = OneFor("this_fcs", "every profile", () => _plugin.IsFcsDetected ? fcs : null, DeviceProfileCoordinator.FcsPageGuid);
            foreach (var (name, label, index, joystick) in new (string, Func<string>, int, bool)[]
            {
                ("joystick", () => Strings.Label_FcsJoystickXy, 1, true),
                ("twist", () => Strings.Label_FcsJoystickTwist, 2, true),
                ("thumbstick", () => Strings.Label_FcsThumbstick, 0, false),
            })
            {
                int pair = _all.Count;
                string id = $"fcs.{name}_";
                Int<MozaData.FcsState>(id + "mode", () => device, () => $"{Strings.Section_JoystickModes}: {label()}", $"Whether the {name} sends an axis or button presses.",
                    new ChoiceValue(("axis", 0), ("button", 1)), s => s.AxisMode[index], (s, v) =>
                    {
                        s.AxisMode[index] = v;
                        _hw.WriteIfFcsDetected($"fcs-axis-mode{index}", v);
                    }).Clear = null;
                Int<MozaData.FcsState>(id + "threshold", () => device, () => $"{label()}: {Strings.SliderLabel_ButtonThreshold}",
                    "As a button: how far it has to be moved to count as a press.",
                    new NumberValue(1, 100, "%") { ToShown = raw => Math.Max(1, raw * 100 / 65535), ToRaw = v => v * 65535 / 100 },
                    s => s.AxisThreshold[index], (s, v) =>
                    {
                        s.AxisThreshold[index] = v;
                        _hw.WriteIfFcsDetected($"fcs-axis-threshold{index}", v);
                    }).Clear = null;
                if (joystick)
                    Each(pair, s => s.Unavailable = () => fcs.RightRodType >= 2 ? "another stick is mounted in place of the FCS's own joystick." : null);
            }

            var gone = Needs(_plugin.IsFcsDetected, "the FCS panel");
            Each(from, s =>
            {
                var why = s.Unavailable;
                s.Unavailable = () => gone() ?? why();
            });
        }

        /// <summary>The speed of the idle effect in use; each effect keeps its own. Raw is the
        /// new speed, or [effect, every effect's speed] as it was, so an undo puts all back.</summary>
        private CatalogSetting EffectSpeed<T>(string id, Func<CatalogProfileList> list, string effectId, NumberValue value,
            Func<T, int> effect, int effects, Func<T, int[]?> get, Action<T, int[]?> set) where T : class
            => Add(new CatalogSetting
            {
                Id = id, HeldBy = list, Label = () => Strings.SliderLabel_StandbySpeedMs,
                Meaning = $"How long one round of the idle effect takes. Kept per effect: this is the one of the effect in {effectId}.",
                Related = new[] { effectId },
                Value = new MappedValue(value, raw => !(raw is JArray was) ? raw
                    : was[1] is JArray all && (int)was[0] is int e && e >= 2 && e < all.Count && (int)all[e] >= 0 ? all[e] : JValue.CreateNull(), one => one),
                Get = p => new JArray(effect((T)p), get((T)p) is int[] all ? new JArray(all) : (JToken)JValue.CreateNull()),
                Set = (p, raw, _) =>
                {
                    if (raw is JArray was) set((T)p, was[1] is JArray all ? all.ToObject<int[]>() : null);
                    else if (effect((T)p) is int e && e >= 2) set((T)p, MozaProfile.WithSlot(get((T)p), effects, e, (int)raw));
                    else throw new InvalidOperationException("the idle effect in use has no speed");
                },
                Conflict = (shown, _) => shown(effectId) is JToken now && (string?)now is not ("off" or "constant") ? null
                    : $"{id}: the idle effect in use has no speed.",
            });
    }
}
