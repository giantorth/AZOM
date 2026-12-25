using System;
using System.Collections.Generic;
using System.Linq;
using Azom.Devices.StalksTruckSim;
using Azom.Resources;
using Azom.Settings;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    internal sealed partial class McpCatalog
    {
        private const int StalkButtons = 28;

        private void AddStalks()
        {
            int from = _all.Count;
            // A profile without its own takes the plugin-wide ones until its first edit.
            StalkTruckSimSettings Peek(MozaProfile p) => p.StalksTruckSim ?? _plugin.Settings?.StalksTruckSim ?? new StalkTruckSimSettings();
            // Replaced, not edited: the controller reads it on other threads, and the tab
            // reloads when it sees another object.
            void Edit(MozaProfile p, Action<StalkTruckSimSettings> edit)
            {
                var next = Peek(p).Clone();
                edit(next);
                p.StalksTruckSim = next;
            }
            McpSetting Number(string name, Func<string> label, string meaning, McpNumber value, Func<StalkTruckSimSettings, int> get, Action<StalkTruckSimSettings, int> set)
                => Stored<MozaProfile>("stalks." + name, () => Main, label, meaning, value, p => get(Peek(p)), (p, v) => Edit(p, s => set(s, v)));

            Stored<MozaProfile>("stalks.mode", () => Main, () => Strings.Section_StalkMode,
                "button box: the stalks are plain controller buttons, to bind in the game. truck sim: AZOM presses keyboard keys for them, for ETS2 and ATS. The other stalk settings only matter in truck sim.",
                new McpChoice(("button box", (int)StalkMode.ButtonBox), ("truck sim", (int)StalkMode.TruckSim)),
                p => (int)(p.StalksMode ?? _plugin.Settings?.StalksMode ?? StalkMode.ButtonBox), (p, v) => p.StalksMode = (StalkMode)v);
            Number("debounce", () => Strings.SliderLabel_StalkDebounce, "After a press, that position is ignored for this long, so a worn contact can't press twice.",
                new McpNumber(0, 150, " ms", 5), s => s.DebounceMs, (s, v) => s.DebounceMs = v);
            Number("wiper_stages", () => Strings.SliderLabel_WiperStageCount, "How many wiper settings the game has, off included.",
                new McpNumber(2, 8), s => s.WiperStageCount, (s, v) => s.WiperStageCount = v);
            Flag<MozaProfile>("stalks.wiper_key_wraps", () => Main, () => Strings.Label_WiperForwardWraps,
                "On when the game's wiper key goes from the fastest setting back to off.", p => Peek(p).WiperForwardWraps, (p, v) => Edit(p, s => s.WiperForwardWraps = v));
            Number("light_stages", () => Strings.SliderLabel_LightStageCount, "How many light settings the game has, off included.",
                new McpNumber(2, 6), s => s.LightStageCount, (s, v) => s.LightStageCount = v);
            Number("indicator_minimum", () => Strings.SliderLabel_IndicatorMinBlink, "How long an indicator keeps blinking at least, also after a short flick of the stalk.",
                new McpNumber(0, 10, " s"), s => s.IndicatorMinBlinkSeconds, (s, v) => s.IndicatorMinBlinkSeconds = v);

            foreach (var (name, label, about, get, set) in new (string, Func<string>, string, Func<StalkTruckSimSettings, string>, Action<StalkTruckSimSettings, string>)[]
            {
                ("wiper_forward_key", () => Strings.Label_WiperForwardKey, "sets the wipers one step faster", s => s.WiperForwardKey, (s, v) => s.WiperForwardKey = v),
                ("wiper_back_key", () => Strings.Label_WiperBackKey, "sets the wipers one step slower", s => s.WiperBackKey, (s, v) => s.WiperBackKey = v),
                ("light_key", () => Strings.Label_LightCycleKey, "goes to the next light setting", s => s.LightCycleKey, (s, v) => s.LightCycleKey = v),
                ("indicator_left_key", () => Strings.Label_IndicatorLeftKey, "switches the left indicator", s => s.IndicatorLeftKey, (s, v) => s.IndicatorLeftKey = v),
                ("indicator_right_key", () => Strings.Label_IndicatorRightKey, "switches the right indicator", s => s.IndicatorRightKey, (s, v) => s.IndicatorRightKey = v),
            })
                Add(new McpSetting
                {
                    Id = "stalks." + name, HeldBy = () => Main, Label = label,
                    Meaning = $"The key that {about} in the game. It has to match the game's own key binding.", Value = new McpKey(),
                    Get = p => new JValue(get(Peek((MozaProfile)p)) ?? ""), Set = (p, raw, _) => Edit((MozaProfile)p, s => set(s, (string)raw!)),
                });

            for (int i = 0; i < Math.Min(MozaData.MaxStalksButtons, StalkButtons); i++)
            {
                int button = i;
                string id = "stalks.button_" + (button + 1);
                Add(new McpSetting
                {
                    Id = id, HeldBy = () => Main, Label = () => $"{Strings.Section_StalksKeyMapping}: Btn {button + 1}",
                    Meaning = "What this stalk position does in truck sim mode. tap: one key press. hold: the key is down while the position is held. latch: the key stays down until a position with \"release latched\". Stage 0 is off. The Stalks tab shows which button was pressed last.",
                    Value = new McpStalkAction(),
                    Get = p => McpStalkAction.Raw(Peek((MozaProfile)p).ButtonActions.TryGetValue(button, out var a) ? a : null),
                    Set = (p, raw, _) => Edit((MozaProfile)p, s =>
                    {
                        if (McpStalkAction.Action(raw) is StalkAction a) s.ButtonActions[button] = a;
                        else s.ButtonActions.Remove(button);
                    }),
                    Conflict = (shown, _) =>
                    {
                        string action = (string?)shown(id) ?? "";
                        foreach (var (kind, count) in new[] { ("wiper stage ", "stalks.wiper_stages"), ("light stage ", "stalks.light_stages") })
                            if (action.StartsWith(kind, StringComparison.Ordinal) && int.Parse(action.Substring(kind.Length)) is int stage
                                && shown(count) is JToken n && stage >= (int)n)
                                return $"{id}: with {count} at {n} the stages go from 0 to {(int)n - 1}.";
                        return null;
                    },
                });
            }

            Action apply = _plugin.ApplyStalksSettings;
            Each(from, s =>
            {
                s.Unavailable = () => _data.IsStalksConnected ? null : "the stalks aren't connected.";
                s.Applied = apply;
            });
        }
    }
}
