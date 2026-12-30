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
        /// <summary>The automatic bite point of an active clutch.</summary>
        private void AddAutoBite(MBoosterDeviceController c, int axis, string id, Func<Func<string>, Func<string>> label,
            Func<object, IMBoosterPedalConfig> peek, Func<object, IMBoosterPedalConfig> of, Action<IMBoosterPedalConfig> changed)
        {
            const int off = 0, on = 1, manual = 2;
            var mode = new McpChoice(("off", off), ("on", on), ("manual", manual));
            string auto = id + "auto_bite";
            Add(new McpSetting
            {
                Id = auto, HeldBy = () => MBoosterList, Label = label(() => Strings.Label_AutoBitePoint),
                Meaning = "Shape the clutch's feel with a peak at the bite point instead of feel_curve: on puts it at the calibrated bite point, manual at auto_bite_point. "
                    + "on needs a calibrated bite point, which the user does in AZOM; until then feel_curve stays. Sets load_cell_share to 0.",
                Related = new[] { id + "auto_bite_point", id + "auto_bite_width", id + "feel_curve" },
                // Raw is the mode, or [mode, load cell share, manual point] as they were.
                Value = new McpMapped(mode, raw => raw is JArray was ? was[0] : raw, one => one),
                Get = p =>
                {
                    var s = peek(p);
                    var a = s.AutoBiteFeel;
                    return new JArray(a?.Enabled != true ? off : a.Manual ? manual : on, s.SensorOutputRatioPct, a?.ManualBitePct ?? -1);
                },
                Set = (p, raw, live) =>
                {
                    var s = of(p);
                    var a = s.AutoBiteFeel ??= new MBoosterAutoBiteFeel();
                    var was = raw as JArray;
                    int next = (int)(was != null ? was[0] : raw);
                    if (was != null) a.ManualBitePct = (int)was[2];
                    else if (next == manual && a.ManualBitePct < 0)
                    {
                        // Manual starts where on puts the peak.
                        double calibrated = _plugin.ClutchBiteTravelPct(s, c, axis);
                        a.ManualBitePct = double.IsNaN(calibrated) ? MBoosterUiConstants.AutoBiteManualDefaultPct : MBoosterAutoBiteCurve.PeakX(calibrated);
                    }
                    a.Enabled = next != off;
                    a.Manual = next == manual;
                    if (was != null) s.SensorOutputRatioPct = (float)was[1];
                    else if (next != off) s.SensorOutputRatioPct = 0;
                    changed(s);
                    // The common apply leaves the automatic curve on the pedal when the profile stores none.
                    if (live && next == off && c.TryCalibDeviceForAxis(axis, out byte dev))
                        c.QueueCalibWrite(MBoosterDeviceController.FeelCurveWriteKey(dev), () => _plugin.PushResolvedFeelCurve(s, c, axis, dev, guard: MBoosterFeelPushGuard.IfSetOrSent));
                },
            });

            void Part(string name, Func<string> title, string meaning, McpNumber value, Func<MBoosterAutoBiteFeel, int> get, Action<MBoosterAutoBiteFeel, int> set, bool canClear = false)
            {
                var none = new MBoosterAutoBiteFeel();
                var s = Int<IMBoosterSettingsHolder>(id + name, () => MBoosterList, label(() => $"{Strings.Label_AutoBitePoint}, {title()}"), meaning, value,
                    p => get(peek(p).AutoBiteFeel ?? none), (p, v) => set(of(p).AutoBiteFeel ??= new MBoosterAutoBiteFeel(), v));
                s.Related = new[] { auto };
                if (!canClear) s.Clear = null;
            }
            Part("auto_bite_point", () => Strings.Section_BitePoint, "Where the peak is with auto_bite on manual, in pedal travel. The clutch effects trigger there too.",
                new McpNumber(MBoosterUiConstants.BitePointMinPct, MBoosterUiConstants.BitePointMaxPct, "%"), a => a.ManualBitePct, (a, v) => a.ManualBitePct = v, canClear: true);
            Part("auto_bite_width", () => Strings.Section_PedalFeel, "How far the peak reaches to each side, in pedal travel.",
                new McpNumber(MBoosterUiConstants.AutoBiteWidthMinPct, MBoosterUiConstants.AutoBiteWidthMaxPct, "%"), a => a.WidthPct, (a, v) => a.WidthPct = v);
            Part("auto_bite_before", () => Strings.Section_PedalFeel, "The force just before the peak, between deadzone and max_force. The peak itself is max_force.",
                new McpNumber(0, 100, "%"), a => a.BeforePct, (a, v) => a.BeforePct = v);
            Part("auto_bite_after", () => Strings.Section_PedalFeel, "The force just after the peak. The further below the peak, the clearer the clutch gives way.",
                new McpNumber(0, 100, "%"), a => a.AfterPct, (a, v) => a.AfterPct = v);
            Part("auto_bite_end", () => Strings.Section_PedalFeel, "The force at the end of the travel.",
                new McpNumber(0, 100, "%"), a => a.EndPct, (a, v) => a.EndPct = v);
        }

        private static readonly (MBoosterFeelSegment Segment, string Name, string Where, bool Auto)[] s_segments =
            Enumerable.Range(1, MBoosterSegmentFeel.LineCount)
                .Select(n => ((MBoosterFeelSegment)(n - 1), $"segment_{n}", $"line {n} of the {MBoosterSegmentFeel.LineCount} of feel_curve, counted from the resting position", false))
                .Concat(new[]
                {
                    (MBoosterFeelSegment.BiteRise, "bite_rise", "the rise up to the automatic bite point", true),
                    (MBoosterFeelSegment.BiteFall, "bite_fall", "the fall right after the automatic bite point", true),
                    (MBoosterFeelSegment.BiteApproach, "bite_approach", "the line below bite_rise", true),
                    (MBoosterFeelSegment.BiteApproach2, "bite_approach_2", "the 2nd line below bite_rise, if there is one", true),
                    (MBoosterFeelSegment.BiteApproach3, "bite_approach_3", "the 3rd line below bite_rise, if there is one", true),
                    (MBoosterFeelSegment.BiteApproach4, "bite_approach_4", "the 4th line below bite_rise, if there is one", true),
                    (MBoosterFeelSegment.BiteEnd, "bite_end", "the line above bite_fall", true),
                    (MBoosterFeelSegment.BiteEnd2, "bite_end_2", "the 2nd line above bite_fall, if there is one", true),
                    (MBoosterFeelSegment.BiteEnd3, "bite_end_3", "the 3rd line above bite_fall, if there is one", true),
                    (MBoosterFeelSegment.BiteEnd4, "bite_end_4", "the 4th line above bite_fall, if there is one", true),
                }).ToArray();

        private static readonly (string Name, McpValue Value, Func<MBoosterSegmentEffect, JToken> Get, Action<MBoosterSegmentEffect, JToken> Set)[] s_segmentFields =
        {
            ("enabled", McpToggle.Bool(), e => e.Enabled, (e, v) => e.Enabled = (bool)v),
            ("intensity", new McpNumber(0, 100, "%"), e => e.IntensityPct, (e, v) => e.IntensityPct = (int)v),
            ("build_up", new McpNumber(0, 100, "%"), e => e.BuildUpPct, (e, v) => e.BuildUpPct = (int)v),
            ("frequency_from", new McpChoice(("fixed", (int)MBoosterBitePointFrequencyMode.Fixed), ("engine", (int)MBoosterBitePointFrequencyMode.EngineRpm)),
                e => (int)e.FrequencyMode, (e, v) => e.FrequencyMode = (MBoosterBitePointFrequencyMode)(int)v),
            ("frequency", new McpNumber(MBoosterUiConstants.BitePointFreqMinHz, MBoosterUiConstants.BitePointFreqMaxHz, " Hz"), e => e.FrequencyHz, (e, v) => e.FrequencyHz = (int)v),
            ("engine_share", new McpNumber(MBoosterUiConstants.BitePointRpmFractionMinPct, MBoosterUiConstants.BitePointRpmFractionMaxPct, "%"), e => e.RpmFractionPct, (e, v) => e.RpmFractionPct = (int)v),
            ("judder_rate", new McpNumber(0, 20, " Hz"), e => e.JudderRateHz, (e, v) => e.JudderRateHz = (int)v),
            ("judder_depth", new McpNumber(0, 100, "%"), e => e.JudderDepthPct, (e, v) => e.JudderDepthPct = (int)v),
            ("roughness", new McpNumber(0, 100, "%"), e => e.RoughnessPct, (e, v) => e.RoughnessPct = (int)v),
            ("hold", new McpNumber(0, 100, "%"), e => e.HoldPct, (e, v) => e.HoldPct = (int)v),
            ("engine_load", new McpNumber(0, 100, "%"), e => e.EngineLoadPct, (e, v) => e.EngineLoadPct = (int)v),
        };

        /// <summary>Vibration on the lines of an active clutch's feel curve; the effect worker reads it each tick.</summary>
        private void AddSegmentEffects(string id, Func<Func<string>, Func<string>> label, Func<object, IMBoosterPedalConfig> peek, Func<object, IMBoosterPedalConfig> of)
        {
            // Two sets of lines, and most rigs use one: only what some profile's curve has.
            var used = new HashSet<bool>(MBoosterList.Profiles().Select(p => peek(p.Target).AutoBiteFeel?.Enabled == true));
            foreach (var (segment, name, where, auto) in s_segments.Where(s => used.Contains(s.Auto)))
                foreach (var kind in new[] { MBoosterSegmentEffectKind.Press, MBoosterSegmentEffectKind.Release })
                {
                    bool press = kind == MBoosterSegmentEffectKind.Press;
                    string key = id + name + (press ? "_press" : "_release");
                    Add(new McpSetting
                    {
                        Id = key, HeldBy = () => MBoosterList,
                        Label = label(() => $"{Strings.Section_PedalFeel}, {name}, {(press ? Strings.Option_BiteTriggerPress : Strings.Option_BiteTriggerRelease)}"),
                        Meaning = $"Vibration while the pedal is {(press ? "pressed" : "released")} through {where}. The pedals guide explains its fields.",
                        Value = new McpFields(s_segmentFields.Select(f => (f.Name, f.Value)).ToArray()),
                        Get = p => MBoosterSegmentEffect.Find(peek(p).SegmentEffects, segment, kind) is { } e
                            ? new JObject(s_segmentFields.Select(f => new JProperty(f.Name, f.Get(e)))) : null,
                        Set = (p, raw, _) =>
                        {
                            var s = of(p);
                            var found = MBoosterSegmentEffect.Find(s.SegmentEffects, segment, kind);
                            var e = found ?? MBoosterSegmentEffect.Create(segment, kind);
                            foreach (var f in s_segmentFields)
                                if (raw[f.Name] is JToken v) f.Set(e, v);
                            // The effect worker reads the list without a lock.
                            if (found == null) s.SegmentEffects = new List<MBoosterSegmentEffect>(s.SegmentEffects ?? new List<MBoosterSegmentEffect>()) { e };
                        },
                        Clear = (p, _) =>
                        {
                            var s = of(p);
                            s.SegmentEffects = s.SegmentEffects?.Where(e => e != null && !(e.Segment == segment && e.Kind == kind)).ToList();
                        },
                        Conflict = (shown, _) => ((string?)shown(id + "auto_bite") is "on" or "manual") == auto ? null
                            : $"{key}: this profile's feel curve doesn't have that line, because {id}auto_bite is {(auto ? "off" : "on")}.",
                    });
                }
        }

        /// <summary>Segmented damping: its own strength in three zones of the travel, for each direction.</summary>
        private void AddSegmentedDamping(string id, Func<Func<string>, Func<string>> label, Func<object, IMBoosterPedalConfig> peek, Func<object, IMBoosterPedalConfig> of)
        {
            string enabled = id + "segmented_damping";
            var none = new MBoosterSegmentedDampingSettings();
            Flag<IMBoosterSettingsHolder>(enabled, () => MBoosterList, label(() => Strings.Label_EnableSegmentedDamping),
                "On, damping is set per zone of the travel with segmented_press and segmented_release; off, damping_press and damping_release apply to all of it.",
                p => (peek(p).SegmentedDamping ?? none).DampingEnabled, (p, v) =>
                {
                    var s = of(p);
                    var d = s.SegmentedDamping ??= new MBoosterSegmentedDampingSettings();
                    d.DampingEnabled = v;
                    if (!v) return;
                    // Stored in full, so every later apply sends it: with nothing set none would,
                    // and the unit would stay on the plain damping.
                    foreach (var z in s_zones)
                    {
                        z.SetSplit(d, z.Split(d));
                        z.SetForce(d, z.Force(d));
                    }
                }).Related = new[] { id + "segmented_press", id + "segmented_release" };

            foreach (var zones in s_zones)
            {
                var z = zones;
                string name = z.Press ? "segmented_press" : "segmented_release", split = id + name + "_split";
                Func<string> title = label(() => z.Press ? Strings.Section_SegmentedDampingPressed : Strings.Section_SegmentedDampingReleased);
                void List(string setting, string meaning, McpList value, Func<MBoosterSegmentedDampingSettings, float[]> get, Func<MBoosterSegmentedDampingSettings, bool> isSet,
                    Action<MBoosterSegmentedDampingSettings, float[]> set, int count)
                {
                    var s = Add(new McpSetting
                    {
                        Id = setting, HeldBy = () => MBoosterList, Label = title, Meaning = meaning, Value = value, Related = new[] { enabled },
                        Get = p => peek(p).SegmentedDamping is { } d && isSet(d) ? new JArray(get(d)) : null,
                        Set = (p, raw, _) => set(of(p).SegmentedDamping ??= new MBoosterSegmentedDampingSettings(), raw.Select(v => (float)v).ToArray()),
                        Clear = (p, _) => { if (of(p).SegmentedDamping is { } d) set(d, Enumerable.Repeat(-1f, count).ToArray()); },
                    });
                    if (setting == split)
                        s.Conflict = (shown, _) => shown(split) is JArray a && a.Count == 2 && (double)a[1] - (double)a[0] < MBoosterUiConstants.SegDampDividerMinGapPct
                            ? $"{split}: the two have to be at least {MBoosterUiConstants.SegDampDividerMinGapPct:0} apart." : null;
                }
                List(id + name, $"Resistance while the pedal is {(z.Press ? "pressed" : "released")}, in each of the three zones of the travel.",
                    new McpList(new McpNumber(0, 100, "%") { WholeRaw = false }, () => 3) { Entries = "the zones from the resting position on" }, z.Force, z.ForceSet, z.SetForce, 3);
                List(split, "Where the first zone ends and the third begins, in pedal travel.",
                    new McpList(new McpNumber(MBoosterUiConstants.SegDampDivider1MinPct, MBoosterUiConstants.SegDampDivider2MaxPct, "%") { WholeRaw = false }, () => 2)
                    {
                        Ascending = true,
                        ItemAt = i => new McpNumber(i == 0 ? MBoosterUiConstants.SegDampDivider1MinPct : MBoosterUiConstants.SegDampDivider2MinPct,
                            i == 0 ? MBoosterUiConstants.SegDampDivider1MaxPct : MBoosterUiConstants.SegDampDivider2MaxPct, "%") { WholeRaw = false },
                    }, z.Split, z.SplitSet, z.SetSplit, 2);
            }
        }

        /// <summary>One direction's fields of the segmented damping; unset ones read as their defaults.</summary>
        private sealed class DampingZones
        {
            public bool Press;
            public Func<MBoosterSegmentedDampingSettings, float[]> Split = null!, Force = null!;
            public Func<MBoosterSegmentedDampingSettings, bool> SplitSet = null!, ForceSet = null!;
            public Action<MBoosterSegmentedDampingSettings, float[]> SetSplit = null!, SetForce = null!;
        }

        private static float Or(float stored, float unset) => stored >= 0 ? stored : unset;

        private static readonly DampingZones[] s_zones =
        {
            new DampingZones
            {
                Press = true,
                Split = d => new[] { Or(d.Divider1Pressed, MBoosterUiConstants.SegDampDivider1PressedDefaultPct), Or(d.Divider2Pressed, MBoosterUiConstants.SegDampDivider2PressedDefaultPct) },
                SplitSet = d => d.Divider1Pressed >= 0 || d.Divider2Pressed >= 0,
                SetSplit = (d, v) => { d.Divider1Pressed = v[0]; d.Divider2Pressed = v[1]; },
                Force = d => new[] { d.Seg1Pressed, d.Seg2Pressed, d.Seg3Pressed }.Select(v => Or(v, MBoosterUiConstants.SegDampSegDefaultPct)).ToArray(),
                ForceSet = d => d.Seg1Pressed >= 0 || d.Seg2Pressed >= 0 || d.Seg3Pressed >= 0,
                SetForce = (d, v) => { d.Seg1Pressed = v[0]; d.Seg2Pressed = v[1]; d.Seg3Pressed = v[2]; },
            },
            new DampingZones
            {
                Split = d => new[] { Or(d.Divider1Released, MBoosterUiConstants.SegDampDivider1ReleasedDefaultPct), Or(d.Divider2Released, MBoosterUiConstants.SegDampDivider2ReleasedDefaultPct) },
                SplitSet = d => d.Divider1Released >= 0 || d.Divider2Released >= 0,
                SetSplit = (d, v) => { d.Divider1Released = v[0]; d.Divider2Released = v[1]; },
                Force = d => new[] { d.Seg1Released, d.Seg2Released, d.Seg3Released }.Select(v => Or(v, MBoosterUiConstants.SegDampSegDefaultPct)).ToArray(),
                ForceSet = d => d.Seg1Released >= 0 || d.Seg2Released >= 0 || d.Seg3Released >= 0,
                SetForce = (d, v) => { d.Seg1Released = v[0]; d.Seg2Released = v[1]; d.Seg3Released = v[2]; },
            },
        };

        /// <summary>The unit's own sleep time, for all of its pedals and every profile.</summary>
        private void AddMBoosterSleep(MBoosterDeviceController c, string key, string id)
        {
            var unit = OneFor("this_mbooster", "every profile", () => c, Guid.Empty);
            Add(new McpSetting
            {
                Id = id, HeldBy = () => unit, Label = () => $"mBooster: {Strings.SliderLabel_SleepTimeout}", Scope = key,
                Meaning = "Time without use before the pedals go to sleep; 0 is never.", Value = new McpNumber(0, 300, " min"),
                Get = _ => _plugin.MBoosterSleepMinutes(c.Identity) is int saved && saved >= 0 ? new JValue((long)saved) : Raw(c.SleepMinutesReadback),
                Set = (_, raw, __) =>
                {
                    int v = (int)raw;
                    _plugin.SetMBoosterSleepMinutes(c.Identity, v);
                    byte dev = c.HostDeviceId;
                    c.QueueCalibWrite($"{dev:x2}:mbooster-sleep-minutes", () => c.SendIntWrite("mbooster-sleep-minutes", v, dev));
                },
            });
        }
    }
}
