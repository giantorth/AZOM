using System;
using System.Collections.Generic;
using System.Linq;
using Azom.Devices;
using Azom.Resources;
using Azom.Settings;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    internal sealed partial class McpCatalog
    {
        // ===== Pedals, handbrake: PeripheralSettingTable =====

        private McpSetting Field(string id, PeripheralSettings device, string command, Func<string> label, string meaning, McpValue value,
            Action<string, int> writeInt, Action<string, int> writeFloat)
        {
            var f = device.Fields.First(x => x.Command == command);
            return Int<MozaProfile>(id, () => Main, label, meaning, value, f.Get, f.Set, v =>
            {
                f.DataSet(_data, v);
                (f.Float ? writeFloat : writeInt)(command, v);
            });
        }

        private McpSetting Curve(string id, PeripheralSettings device, string prefix, Func<string> label, string meaning, Action<string, int> writeFloat)
        {
            var c = device.Curves.First(x => x.CommandPrefix == prefix);
            return Ints<MozaProfile>(id, () => Main, label, meaning,
                new McpList(new McpNumber(0, 100, "%"), () => PeripheralCurve.Points) { Entries = "output at 20, 40, 60, 80 and 100 % of the range" },
                c.Get, c.Set, values =>
                {
                    var data = c.Data(_data);
                    for (int i = 0; i < Math.Min(data.Length, values.Length); i++)
                    {
                        if (data[i] == values[i]) continue;
                        data[i] = values[i];
                        writeFloat(c.Command(i), values[i]);
                    }
                });
        }

        /// <summary>The start of a range has to stay below its end.</summary>
        private static Func<Func<string, JToken?>, Func<string, bool>, string?> Below(string lowId, string highId, double gap = 1) => (shown, _) =>
            shown(lowId) is JToken lo && shown(highId) is JToken hi && (double)hi - (double)lo < gap
                ? $"{lowId} has to be at least {gap:0.#} below {highId}; both can be changed in one call." : null;

        private void AddPedals()
        {
            int from = _all.Count;
            var t = PeripheralSettingTable.Pedals;
            foreach (var (name, label) in new (string, Func<string>)[]
            {
                ("throttle", () => Strings.Label_Throttle), ("brake", () => Strings.Label_Brake), ("clutch", () => Strings.Label_Clutch),
            })
            {
                string id = $"pedals.{name}_", cmd = $"pedals-{name}-";
                Field(id + "reverse", t, cmd + "dir", () => $"{label()}: {Strings.SliderLabel_ReverseDirection}",
                    "Turn the pedal's direction around, for a pedal that reads pressed when it is released.", new McpToggle(1, 0),
                    _hw.WriteIfPedalsDetected, _hw.WriteFloatIfPedalsDetected);
                Field(id + "start", t, cmd + "min", () => $"{label()}: {Strings.SliderLabel_Range}",
                    "How far the pedal travels before the game sees anything: a dead zone at the top. Raise it when a resting foot already presses it.",
                    new McpNumber(0, 99, "%"), _hw.WriteIfPedalsDetected, _hw.WriteFloatIfPedalsDetected).Conflict = Below(id + "start", id + "end");
                Field(id + "end", t, cmd + "max", () => $"{label()}: {Strings.SliderLabel_Range}",
                    "The travel at which the game sees 100 %. Lower it when full pressure is hard to reach.",
                    new McpNumber(1, 100, "%"), _hw.WriteIfPedalsDetected, _hw.WriteFloatIfPedalsDetected).Conflict = Below(id + "start", id + "end");
                Curve(id + "curve", t, cmd + "y", () => $"{label()}: {Strings.Section_OutputCurve}",
                    "What the game sees against how far the pedal is pressed; 20, 40, 60, 80, 100 is linear. Lower early points give finer control at light pressure.",
                    _hw.WriteFloatIfPedalsDetected);
            }
            Field("pedals.brake_load_cell_share", t, "pedals-brake-angle-ratio", () => Strings.SliderLabel_SensorRatio,
                "What the brake measures: 0 is only how far it moves, 100 only how hard it is pressed. Pressure is more repeatable for threshold braking.",
                new McpNumber(0, 100, "%"), _hw.WriteIfPedalsDetected, _hw.WriteFloatIfPedalsDetected);
            var gone = Needs(_plugin.IsPlainPedalsDetected, "a pedal set (mBooster pedals are in the mbooster area)");
            Each(from, s => s.Unavailable = gone);
        }

        private void AddHandbrake()
        {
            int from = _all.Count;
            var t = PeripheralSettingTable.Handbrake;
            McpSetting H(string id, string command, Func<string> label, string meaning, McpValue value)
                => Field("handbrake." + id, t, command, label, meaning, value, _hw.WriteIfHandbrakeDetected, _hw.WriteFloatIfHandbrakeDetected);
            H("mode", "handbrake-mode", () => Strings.SliderLabel_Mode, "An axis for a progressive handbrake, or a button for games that only know on and off.",
                new McpChoice(("axis", 0), ("button", 1))).Related = new[] { "handbrake.button_threshold" };
            H("button_threshold", "handbrake-button-threshold", () => Strings.SliderLabel_ButtonThreshold,
                "In button mode, how far to pull before it counts as pressed.", new McpNumber(0, 100, "%")).Related = new[] { "handbrake.mode" };
            H("reverse", "handbrake-direction", () => Strings.SliderLabel_ReverseDirection, "Turn its direction around.", new McpToggle(1, 0));
            H("start", "handbrake-min", () => Strings.SliderLabel_RangeStart, "How far to pull before the game sees anything.",
                new McpNumber(0, 99, "%")).Conflict = Below("handbrake.start", "handbrake.end");
            H("end", "handbrake-max", () => Strings.SliderLabel_RangeEnd, "The pull at which the game sees 100 %.",
                new McpNumber(1, 100, "%")).Conflict = Below("handbrake.start", "handbrake.end");
            Curve("handbrake.curve", t, "handbrake-y", () => Strings.Section_OutputCurve,
                "What the game sees against how far the handbrake is pulled; 20, 40, 60, 80, 100 is linear.", _hw.WriteFloatIfHandbrakeDetected);
            var gone = Needs(_plugin.IsHandbrakeDetected, "a handbrake");
            Each(from, s => s.Unavailable = gone);
        }

        // ===== Shifters =====

        private void AddShifters()
        {
            void Shifter(string id, string name, bool detected, Action<string, int> write,
                Func<MozaProfile, int> dir, Action<MozaProfile, int> setDir, Action<int> dataDir,
                Func<MozaProfile, int> sync, Action<MozaProfile, int> setSync, Action<int> dataSync)
            {
                int from = _all.Count;
                Int<MozaProfile>($"shifter.{id}_reverse", () => Main, () => $"{name}: {Strings.SliderLabel_ReverseDirection}",
                    "Swap the shifter's up and down (or front and back).", new McpToggle(1, 0), dir, setDir,
                    v => { dataDir(v); write("shifter-direction", v); });
                Int<MozaProfile>($"shifter.{id}_paddle_sync", () => Main, () => $"{name}: {Strings.SliderLabel_ShifterPaddleSync}",
                    "Send its shifts as the wheel's paddle presses, for games that take only one kind of shifter.", new McpToggle(2, 1), sync, setSync,
                    v => { dataSync(v); write("shifter-paddle-sync", v); });
                var gone = Needs(detected, $"an {name} shifter");
                Each(from, s => s.Unavailable = gone);
            }
            Shifter("hgp", "HGP", _plugin.IsHgpShifterDetected, _hw.WriteIfHgpDetected,
                p => p.HgpDirection, (p, v) => p.HgpDirection = v, v => _data.ShifterHgp.Direction = v,
                p => p.HgpPaddleSync, (p, v) => p.HgpPaddleSync = v, v => _data.ShifterHgp.PaddleSync = v);
            Shifter("sgp", "SGP", _plugin.IsSgpShifterDetected, _hw.WriteIfSgpDetected,
                p => p.SgpDirection, (p, v) => p.SgpDirection = v, v => _data.ShifterSgp.Direction = v,
                p => p.SgpPaddleSync, (p, v) => p.SgpPaddleSync = v, v => _data.ShifterSgp.PaddleSync = v);

            int lights = _all.Count;
            Int<MozaProfile>("shifter.sgp_brightness", () => Main, () => $"SGP: {Strings.SliderLabel_ShifterBrightness}", "Brightness of the SGP's lights.",
                new McpNumber(0, 10), p => p.SgpBrightness, (p, v) => p.SgpBrightness = v,
                v => { _data.ShifterSgp.Brightness = v; _hw.WriteIfSgpDetected("shifter-brightness", v); }).Clear = null;
            void Light(string id, Func<string> label, Func<MozaProfile, int> get, Action<MozaProfile, int> set, Action<int> data)
                => Int<MozaProfile>("shifter." + id, () => Main, label, "The colour of this light on the SGP.",
                    new McpChoice(("red", 0), ("orange", 1), ("yellow", 2), ("green", 3), ("cyan", 4), ("blue", 5), ("purple", 6), ("white", 7)),
                    get, set, v =>
                    {
                        data(v);
                        // One command carries both lights.
                        _hw.WriteArrayIfSgpDetected("shifter-colors", new[]
                        {
                            (byte)Math.Max(0, _data.ShifterSgp.Led1Index), (byte)Math.Max(0, _data.ShifterSgp.Led2Index),
                        });
                    });
            Light("sgp_light_1", () => Strings.Label_ShifterLed1, p => p.SgpLed1Index, (p, v) => p.SgpLed1Index = v, v => _data.ShifterSgp.Led1Index = v);
            Light("sgp_light_2", () => Strings.Label_ShifterLed2, p => p.SgpLed2Index, (p, v) => p.SgpLed2Index = v, v => _data.ShifterSgp.Led2Index = v);
            var noSgp = Needs(_plugin.IsSgpShifterDetected, "an SGP shifter");
            Each(lights, s => s.Unavailable = noSgp);
        }

        private void AddAb9()
        {
            int from = _all.Count;
            McpSetting A(string id, Func<string> label, string meaning, McpValue value, Func<Ab9Settings, int> get, Action<Ab9Settings, int> set, Action<int>? live = null)
            {
                var s = Int<MozaProfile>("ab9." + id, () => Main, label, meaning, value,
                    p => get(p.Ab9 ?? new Ab9Settings()), (p, v) => set(p.Ab9 ??= new Ab9Settings(), v), live, unset: int.MinValue);
                s.Clear = null;
                return s;
            }
            A("layout", () => Strings.Section_MechanicalLayout, "Which gear pattern the shifter forms. R+n puts reverse in front of first; L1 and L2 are the two places for reverse on the left.",
                new McpChoice(("5+R (L1)", 0), ("5+R (L2)", 1), ("R+5", 2), ("R+6", 3), ("6+R (L1)", 4), ("6+R (L2)", 5), ("7+R (L1)", 6), ("7+R (L2)", 7), ("R+8", 8), ("sequential", 9)),
                a => (int)a.Mode, (a, v) => a.Mode = (Ab9Mode)v, v => _plugin.Ab9Manager?.SendMode((Ab9Mode)v));
            A("input_mode", () => Strings.Section_Ab9InputMode, "Work as a shifter, or as a flight stick axis.",
                new McpChoice(("shifter", 1), ("flight sim", 0)), a => (int)a.InputMode, (a, v) => a.InputMode = (Ab9InputMode)v,
                v => _plugin.Ab9Manager?.SendInputMode((Ab9InputMode)v));
            void Feel(string id, Func<string> label, string meaning, Ab9Slider slider, Func<Ab9Settings, int> get, Action<Ab9Settings, int> set)
                => A(id, label, meaning, new McpNumber(0, 100, "%"), get, set, v => _plugin.Ab9Manager?.SendSlider(slider, v));
            Feel("resistance", () => Strings.SliderLabel_MechanicalResistance, "How hard the gate resists going into a gear.", Ab9Slider.MechanicalResistance,
                a => a.MechanicalResistance, (a, v) => a.MechanicalResistance = (byte)v);
            Feel("spring", () => Strings.SliderLabel_Spring, "How strongly the lever returns to the middle.", Ab9Slider.Spring, a => a.Spring, (a, v) => a.Spring = (byte)v);
            Feel("damping", () => Strings.SliderLabel_NaturalDamping, "Resistance that grows with the lever's speed.", Ab9Slider.NaturalDamping,
                a => a.NaturalDamping, (a, v) => a.NaturalDamping = (byte)v);
            Feel("friction", () => Strings.SliderLabel_NaturalFriction, "Constant drag on the lever.", Ab9Slider.NaturalFriction,
                a => a.NaturalFriction, (a, v) => a.NaturalFriction = (byte)v);
            Feel("torque_limit", () => Strings.SliderLabel_MaxOutputTorqueLimit, "The most force the shifter puts out.", Ab9Slider.MaxTorqueLimit,
                a => a.MaxTorqueLimit, (a, v) => a.MaxTorqueLimit = (byte)v);
            A("engine_vibration", () => $"{Strings.Section_EngineVibration}: {Strings.SliderLabel_VibrationIntensity}", "Engine vibration in the lever; 0 is off.",
                new McpNumber(0, 100, "%"), a => a.EngineVibrationIntensity, (a, v) => a.EngineVibrationIntensity = (byte)v);
            A("engine_vibration_frequency", () => $"{Strings.Section_EngineVibration}: {Strings.SliderLabel_Frequency}", "The pitch of the engine vibration.",
                new McpNumber(0, 200, " Hz"), a => a.EngineVibrationFrequency, (a, v) => a.EngineVibrationFrequency = (ushort)v);
            A("shift_vibration", () => $"{Strings.Section_GearShift}: {Strings.SliderLabel_VibrationIntensity}", "Kick on every gear change; 0 is off.",
                new McpNumber(0, 100, "%"), a => a.GearShiftVibrationIntensity, (a, v) => a.GearShiftVibrationIntensity = (byte)v,
                v => _plugin.Ab9Manager?.SendGearShiftVibrationIntensity((byte)v));
            A("shift_in_neutral", () => $"{Strings.Section_GearShift}: {Strings.SliderLabel_VibrateOnNeutral}", "Also kick when shifting into neutral.",
                new McpToggle(1, 0), a => a.GearShiftVibrateOnNeutral ? 1 : 0, (a, v) => a.GearShiftVibrateOnNeutral = v == 1);
            A("shift_debounce", () => $"{Strings.Section_GearShift}: {Strings.SliderLabel_ShiftDebounce}", "Gear changes closer together than this count as one kick.",
                new McpNumber(0, 1000, " ms", 50), a => a.GearShiftDebounceMs, (a, v) => a.GearShiftDebounceMs = v);
            var gone = Needs(_plugin.IsAb9Detected, "an AB9 or AB6 shifter");
            Each(from, s => s.Unavailable = gone);
        }
    }
}
