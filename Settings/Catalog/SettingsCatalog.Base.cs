using System;
using System.Collections.Generic;
using System.Linq;
using Azom.Devices;
using Azom.Resources;
using Azom.Settings;
using Newtonsoft.Json.Linq;

namespace Azom.Settings.Catalog
{
    internal sealed partial class SettingsCatalog
    {
        private int BaseValue(BaseField f, IBaseTabFields p)
        {
            int v = f.Get!(p);
            // No value of its own: the base keeps what it holds, so that is what applies.
            return v == f.Unset && f.DataGet != null && !Viewing && ReferenceEquals(p, _plugin.BaseProfile) ? f.DataGet(_data) : v;
        }

        private void SetBaseValue(BaseField f, IBaseTabFields p, int raw, bool live)
        {
            f.Set!(p, raw);
            if (!live || raw == f.Unset) return;
            f.DataSet?.Invoke(_data, raw);
            if (f.WriteCommand != null) _hw.WriteIfBaseConnected(f.WriteCommand, raw);
        }

        private CatalogSetting BaseSetting(string id, Func<string> label, string meaning, CatalogValue value, BaseField[] fields,
            params string[] related) => Add(new CatalogSetting
        {
            Id = "base." + id, HeldBy = () => BaseList, Label = label, Meaning = meaning, Value = value,
            Related = related.Select(r => "base." + r).ToArray(),
            Get = p =>
            {
                var raw = fields.Select(f => BaseValue(f, (IBaseTabFields)p)).ToArray();
                if (raw.All(v => v < 0)) return null;
                return raw.Length == 1 ? new JValue((long)raw[0]) : (JToken)new JArray(raw.Select(v => (object)(long)v));
            },
            Set = (p, raw, live) =>
            {
                var values = raw is JArray a ? a.Select(v => (int)v).ToArray() : new[] { (int)raw };
                for (int i = 0; i < fields.Length; i++) SetBaseValue(fields[i], (IBaseTabFields)p, values[i], live);
            },
            Clear = (p, _) => { foreach (var f in fields) f.Set!((IBaseTabFields)p, f.Unset); },
        });

        private CatalogSetting BaseNumber(string id, string row, BaseField field, string meaning, params string[] related)
        {
            var r = BaseSettingCatalog.NumericNamed(row);
            return BaseSetting(id, r.Label, meaning, new NumberValue
            {
                Min = () => r.EffectiveMin(_data), Max = () => r.EffectiveMax(_data), Unit = r.Unit,
                ToShown = raw => r.ToDisplay((int)raw), ToRaw = shown => r.ToRaw((int)shown),
            }, new[] { field }, related);
        }

        private CatalogSetting BaseSwitch(string id, string row, BaseField field, string meaning)
        {
            var t = BaseSettingCatalog.Toggles.First(x => x.Name == row);
            return BaseSetting(id, t.Label, meaning, new ToggleValue(t.OnValue, t.OffValue), new[] { field });
        }

        private void AddBase()
        {
            int from = _all.Count;

            BaseNumber("ffb_strength", "FfbStrength", BaseSettingTable.FfbStrength,
                "How strongly the base plays the game's force feedback. Above 100 % small forces get stronger, but strong ones clip: they hit the torque limit and lose detail. The first thing to change when the wheel feels too heavy or too light in one game.",
                "torque_limit", "ffb_curve_output", "equalizer");
            BaseNumber("torque_limit", "Torque", BaseSettingTable.Torque,
                "The most torque the base puts out, as a share of its peak (get_status gives the peak in Nm). It caps every force; lowering it makes the wheel lighter and safer but also clips sooner. Raise it with care on strong bases.",
                "ffb_strength");
            BaseSetting("rotation", BaseSettingCatalog.NumericNamed("Rotation").Label,
                "The steering range lock to lock. Match it to the car or the game's setting: about 360-540 for formula and GT cars, 540-720 for touring, 900 for road cars, 900-1800 for trucks. Some games set it themselves.",
                new MappedValue(new NumberValue(60, 2700, "°", 2) { ToShown = r => r * 2, ToRaw = d => d / 2 },
                    both => both[0]!, one => new JArray(one, one.DeepClone())),
                new[] { BaseSettingTable.Limit, BaseSettingTable.MaxAngle }, "soft_limit_stiffness");
            BaseNumber("max_wheel_speed", "WheelSpeedLimit", BaseSettingTable.Speed,
                "How fast the motor may turn the wheel. Low values slow the wheel's return in a slide; high values let it self-steer quickly, which helps drifting.",
                "damper", "speed_damping");
            BaseNumber("interpolation", "Interpolation", BaseSettingTable.Interpolation,
                "Smooths the steps between the game's force updates. Higher is smoother but adds delay and rounds off detail; games with a slow force signal need more.",
                "equalizer", "road_sensitivity");
            BaseNumber("damper", "Damper", BaseSettingTable.Damper,
                "Resistance that grows with wheel speed, always on whatever the game sends. Calms oscillation on straights and adds weight; too much makes the wheel sluggish and hides detail.",
                "friction", "inertia", "speed_damping", "game_damper");
            BaseNumber("friction", "Friction", BaseSettingTable.Friction,
                "Constant drag, always on. Gives a mechanical, weighted feel and steadies the centre; too much feels sticky and masks small forces.",
                "damper", "game_friction");
            BaseNumber("inertia", "Inertia", BaseSettingTable.Inertia,
                "Simulated weight of the steering system: higher keeps the wheel moving once it moves. Makes a light rim feel heavier; too much overshoots and can oscillate.",
                "damper", "steering_wheel_inertia");
            BaseNumber("spring", "Spring", BaseSettingTable.Spring,
                "The base's own pull to centre, always on. For games without force feedback; leave it at 0 in games that have it, where it fights the real forces.",
                "game_spring");
            BaseNumber("game_damper", "GameDamper", BaseSettingTable.GameDamper,
                "How much of the damper effect the game itself sends is played. Only matters in games that send one.", "damper");
            BaseNumber("game_friction", "GameFriction", BaseSettingTable.GameFriction,
                "How much of the game's own friction effect is played.", "friction");
            BaseNumber("game_inertia", "GameInertia", BaseSettingTable.GameInertia,
                "How much of the game's own inertia effect is played.", "inertia");
            BaseNumber("game_spring", "GameSpring", BaseSettingTable.GameSpring,
                "How much of the game's own spring effect is played. Some games centre the wheel this way in menus or as their whole force feedback.", "spring");
            BaseNumber("speed_damping", "SpeedDamping", BaseSettingTable.SpeedDamping,
                "Extra damping that comes in above a car speed. Steadies the wheel on fast straights without weighing it down in slow corners.",
                "speed_damping_from", "damper");
            BaseNumber("speed_damping_from", "SpeedDampingPoint", BaseSettingTable.SpeedDampingPoint,
                "The car speed from which speed_damping works.", "speed_damping");
            BaseNumber("soft_limit_stiffness", "SoftLimitStiffness", BaseSettingTable.SoftLimitStiffness,
                "How abruptly the base stops the wheel at the end of its rotation: low is a cushion, high a wall.", "rotation", "soft_limit_strength");
            BaseSetting("soft_limit_strength", BaseSettingCatalog.NumericNamed("SoftLimitStrength").Label,
                "How much force the base uses at the end of the rotation: 50 soft, 75 middle, 100 hard.",
                new NumberValue(50, 100, "%", 25), new[] { BaseSettingTable.SoftLimitStrength }, "soft_limit_stiffness");
            BaseSwitch("soft_limit_keeps_ffb", "SoftLimitRetain", BaseSettingTable.SoftLimitRetain,
                "Keep playing the game's forces while the wheel is against the end of its rotation.");
            BaseSwitch("reverse_ffb", "FfbReverse", BaseSettingTable.FfbReverse,
                "Turns the force direction around. Only for games that send it the wrong way: with it wrong the wheel pulls away from centre by itself.");
            BaseSwitch("hands_off_protection", "Protection", BaseSettingTable.Protection,
                "The base cuts its force when it notices nobody holds the wheel. It judges by steering_wheel_inertia. Leave it on unless it cuts in while driving.").Related =
                new[] { "base.steering_wheel_inertia" };
            BaseSwitch("full_performance", "PerformanceOutput", BaseSettingTable.TempStrategy,
                "On: full output until the motor gets hot. Off: the base holds back earlier to stay cooler.");
            BaseSetting("ffb_style", BaseSettingCatalog.NumericNamed("FfbStyle").Label,
                "The base's overall force character, on newer firmware.",
                new ChoiceValue(("soft", 0), ("normal", 1), ("strong", 2)), new[] { BaseSettingTable.FfbStyle })
                .Unavailable = () => Viewing || _data.BaseSupportsFfbStyle ? null : "this base's firmware doesn't have it.";

            BaseNumber("gearshift_vibration", "GearshiftVibration", BaseSettingTable.GearshiftVibration,
                "Kick in the wheel on every gear change; 0 is off.", "gearshift_in_neutral", "gearshift_debounce");
            BaseSetting("gearshift_in_neutral", () => Strings.SliderLabel_VibrateOnNeutral,
                "Also kick when shifting into neutral. H-pattern shifters pass neutral on every shift, so off avoids a double kick.",
                new ToggleValue(1, 0), new[] { BaseSettingTable.GearshiftVibrateOnNeutral }, "gearshift_vibration");
            BaseSetting("gearshift_debounce", () => Strings.SliderLabel_ShiftDebounce,
                "Gear changes closer together than this count as one kick.",
                new NumberValue(0, 1000, " ms", 50), new[] { BaseSettingTable.GearshiftDebounceMs }, "gearshift_vibration");

            bool eq10 = Eq10;
            var order = eq10 ? BaseSettingCatalog.Eq10FreqOrderRegisters : new[] { 0, 1, 2, 3, 4, 5 };
            int BandMax(int register) => BaseSettingCatalog.NumericNamed("Equalizer" + (register + 1)).EffectiveMax(_data);
            var bands = order.Select(r => BaseSettingTable.Equalizer[r]).ToArray();
            BaseSetting("equalizer", () => Strings.Section_FfbEqualizer,
                "Strength of each frequency band of the force feedback, 100 = unchanged. Low bands (5-15 Hz) carry cornering weight and slides, middle ones (25-50 Hz) kerbs and bumps, high ones (60-100 Hz) road texture, engine buzz and noise. Cut a band to remove what bothers there; raising many bands at once clips.",
                new ListValue(new NumberValue(0, order.Max(BandMax), "%"), () => order.Length)
                {
                    Unset = BaseTabFields.EqUnset,
                    ItemAt = i => new NumberValue(0, BandMax(order[i]), "%"),
                    Entries = string.Join(", ", order.Select(r => $"{BaseSettingCatalog.EqRegisterFrequencies[r]} Hz (up to {BandMax(r)})")),
                }, bands, "road_sensitivity", "ffb_strength");

            var roadFields = new[] { BaseSettingTable.RoadSensitivity }.Concat(bands).ToArray();
            int[] Preset(int n) => eq10 ? BaseSettingCatalog.EqSensitivityPresets[n]
                : BaseSettingCatalog.Eq6FreqColumns.Select(c => BaseSettingCatalog.EqSensitivityPresets[n][c]).ToArray();
            BaseSetting("road_sensitivity", () => Strings.Label_EqSensitivity,
                "One control for how much road detail comes through, 0 smooth to 10 everything. It writes a matching equalizer, replacing the bands set by hand; it reads \"custom\" after those are changed.",
                new MappedValue(new NumberValue(BaseSettingCatalog.RoadSensitivityMinPreset, BaseSettingCatalog.RoadSensitivityMaxPreset),
                    all =>
                    {
                        for (int n = BaseSettingCatalog.RoadSensitivityMinPreset; n <= BaseSettingCatalog.RoadSensitivityMaxPreset; n++)
                            if ((int)all[0]! == BaseSettingCatalog.RoadSensitivityRawFromPreset(n)
                                && all.Skip(1).Select(v => (int)v).SequenceEqual(Preset(n))) return n;
                        return "custom";
                    },
                    n => new JArray(new[] { BaseSettingCatalog.RoadSensitivityRawFromPreset((int)n) }.Concat(Preset((int)n)).Select(v => (object)(long)v))),
                roadFields, "equalizer")
                .Conflict = (_, changed) => changed("base.equalizer")
                    ? "base.road_sensitivity writes the equalizer too: change one of the two in a call." : null;

            BaseSetting("ffb_curve_input", () => Strings.Section_FfbOutputCurve + " X",
                "Where the first four points of the output curve sit on the game's force; the fifth is at 100. Usually 20, 40, 60, 80.",
                new ListValue(new NumberValue(1, 99, "%"), () => 4) { Ascending = true, Unset = BaseTabFields.Unset }, BaseSettingTable.Curve.Take(4).ToArray(), "ffb_curve_output");
            BaseSetting("ffb_curve_output", () => Strings.Section_FfbOutputCurve + " Y",
                "How strong the base plays the force at each curve point. 20, 40, 60, 80, 100 is linear. Raising the first points makes small forces easier to feel without touching the peaks; lowering the last one caps the peaks.",
                new ListValue(new NumberValue(0, 100, "%"), () => 5) { Unset = BaseTabFields.Unset, Entries = "the points of ffb_curve_input, then the full force" },
                BaseSettingTable.Curve.Skip(4).ToArray(), "ffb_curve_input", "ffb_strength");

            Guid? page = _plugin.GetCurrentWheelPageGuid();
            var inertia = BaseSettingCatalog.NumericNamed("NaturalInertia");
            var wheelInertia = Add(new CatalogSetting
            {
                Id = "base.steering_wheel_inertia", HeldBy = () => ThisWheel, Label = inertia.Label,
                Meaning = "How heavy the attached rim is, for hands_off_protection. Kept per steering wheel, not per profile. Raise it when the protection cuts in while the wheel is held, lower it when it doesn't react.",
                Related = new[] { "base.hands_off_protection" },
                Value = new NumberValue(inertia.Min, inertia.Max),
                Get = _ => page is Guid g && _plugin.GetWheelNaturalInertia(g) is int v && v >= 0 ? new JValue((long)v) : Raw(_data.NaturalInertia),
                Set = (_, raw, __) =>
                {
                    int v = (int)raw;
                    inertia.SetRaw(_data, v);
                    foreach (var command in inertia.Commands) _hw.WriteIfBaseConnected(command, v);
                    if (page is Guid g) _plugin.SetWheelNaturalInertia(g, v);
                },
            });

            var gone = Needs(_plugin.IsBaseDetected, "the wheelbase");
            Each(from, s =>
            {
                var own = s.Unavailable;
                s.Unavailable = () => gone() ?? own();
            });
        }

        /// <summary>Settings kept per steering wheel and shared by its profiles.</summary>
        private CatalogProfileList ThisWheel => _thisWheel ??= OneFor("this_wheel", "every profile of this steering wheel",
            () => _plugin.GetCurrentWheelPageGuid().HasValue ? _plugin.Settings : null, _plugin.GetCurrentWheelPageGuid() ?? Guid.Empty);
        private CatalogProfileList? _thisWheel;

        private void AddBaseOptions()
        {
            int from = _all.Count;
            CatalogProfileList List() => Shared;

            Add(new CatalogSetting
            {
                Id = "base_options.auto_standby", HeldBy = List, Label = () => Strings.SliderLabel_AutoStandbyTimeout,
                Meaning = "Put the base to sleep after this long without a game; 0 is never.",
                Value = new ChoiceValue(new[] { 0, 1, 2, 3, 5, 10, 15, 20, 30, 45, 60 }.Select(m => (m == 0 ? "never" : m + " min", m)).ToArray()),
                Get = _ => new JValue((long)(_plugin.Settings.AutoStandbyWhenNoGame ? _plugin.Settings.AutoStandbyTimeoutMinutes : 0)),
                Set = (_, raw, __) =>
                {
                    int minutes = (int)raw;
                    _plugin.Settings.AutoStandbyWhenNoGame = minutes > 0;
                    if (minutes <= 0)
                    {
                        _plugin.Standby?.Cancel();
                        return;
                    }
                    _plugin.Settings.AutoStandbyTimeoutMinutes = minutes;
                    _plugin.Standby?.NotifyUserActivity();
                    _plugin.Standby?.Apply();
                },
            });

            CatalogSetting OnBase(string id, Func<string> label, string meaning, CatalogValue value, Func<int> get, Action<int> set, string command)
                => Add(new CatalogSetting
                {
                    Id = "base_options." + id, HeldBy = List, Label = label, Meaning = meaning, Value = value,
                    Get = _ => Raw(get()),
                    Set = (_, raw, __) =>
                    {
                        set((int)raw);
                        _hw.WriteIfBaseConnected(command, (int)raw);
                    },
                });

            foreach (var (id, row, meaning) in new[]
            {
                ("status_led", "BaseStatusLed", "The status light on the base."),
                ("bluetooth", "Bluetooth", "The base's Bluetooth radio, used by MOZA's phone app."),
            })
            {
                var t = BaseSettingCatalog.Toggles.First(x => x.Name == row);
                OnBase(id, t.Label, meaning, new ToggleValue(t.OnValue, t.OffValue), () => t.Get(_data), v => t.Set(_data, v), t.Command);
            }
            OnBase("forza_compatibility", () => Strings.SliderLabel_ForzaCompatMode,
                "The base's compatibility mode for Forza Horizon. For every game and profile at once; turn it off again for other games if they misbehave.",
                new ToggleValue(1, 0), () => _data.CompatMode, v => _data.CompatMode = v, "main-set-compat-mode");

            Func<string?> music = () => _data.BaseSupportsStartupMusic ? null : "this base has no startup music.";
            OnBase("startup_music", () => Strings.Section_StartupMusic, "Play a tune when the base starts.", new ToggleValue(1, 0),
                () => _data.BaseMusicEnabled, v => _data.BaseMusicEnabled = v, "base-music-enabled-set").Unavailable = music;
            OnBase("startup_music_track", () => Strings.SliderLabel_StartupMusicTrack, "Which tune.", new NumberValue(1, 10),
                () => _data.BaseMusicIndex, v => _data.BaseMusicIndex = v, "base-music-index-set").Unavailable = music;
            OnBase("startup_music_volume", () => Strings.SliderLabel_StartupMusicVolume, "How loud the tune is.",
                new NumberValue(0, 100, "%") { ToShown = r => r / 2.55, ToRaw = v => v * 2.55 },
                () => _data.BaseMusicVolume, v => _data.BaseMusicVolume = v, "base-music-volume-set").Unavailable = music;

            var gone = Needs(_plugin.IsBaseDetected, "the wheelbase");
            Each(from + 1, s =>
            {
                var own = s.Unavailable;
                s.Unavailable = () => gone() ?? own();
            });
        }

        private void AddBaseLights()
        {
            int from = _all.Count;
            var page = _plugin.DeviceProfiles?.CurrentBasePageGuid;
            var list = OneFor("base_shared", "every profile of this wheelbase", () => _plugin.ActiveBaseAmbient, page ?? Guid.Empty);
            CatalogProfileList List() => list;

            Int<BaseAmbientSettings>("base_lights.mode", List, () => Strings.SliderLabel_IndicatorState,
                "Off, always on, or driven by SimHub's LED effects.", new ChoiceValue(("off", 0), ("simhub", 1), ("on", 2)),
                a => a.IndicatorState, (a, v) => a.IndicatorState = v);
            Int<BaseAmbientSettings>("base_lights.idle_effect", List, () => Strings.SliderLabel_IdleAnimation,
                "What the lights show on their own.",
                new ChoiceValue(("off", 0), ("constant", 1), ("breath", 2), ("cycle", 3), ("rainbow", 4), ("flow", 5)),
                a => a.StandbyMode, (a, v) => a.StandbyMode = v);
            EffectSpeed<BaseAmbientSettings>("base_lights.idle_speed", List, "base_lights.idle_effect", new NumberValue(100, 10000, " ms"),
                a => a.StandbyMode, 6, a => a.StandbyIntervals, (a, v) => a.StandbyIntervals = v);
            Int<BaseAmbientSettings>("base_lights.sleep_effect", List, () => Strings.SliderLabel_SleepMode,
                "What the lights do once the base sleeps.", new ChoiceValue(("off", 0), ("breath", 1)), a => a.SleepMode, (a, v) => a.SleepMode = v);
            Int<BaseAmbientSettings>("base_lights.sleep_after", List, () => Strings.SliderLabel_SleepTimeout,
                "Minutes without use before the sleep effect.", new NumberValue(0, 300, " min"), a => a.SleepTimeout, (a, v) => a.SleepTimeout = v);
            Int<BaseAmbientSettings>("base_lights.sleep_speed", List, () => Strings.SliderLabel_SleepSpeedMs,
                "How long one breath of the sleep effect takes.", new NumberValue(100, 10000, " ms"),
                a => a.SleepBreathInterval, (a, v) => a.SleepBreathInterval = v);

            int leds = _data.ResolvedAmbientLedsPerStrip, stride = BaseModelInfo.MaxLedsPerStrip;
            void Palette(string id, Func<string> label, string meaning, Func<BaseAmbientSettings, int[]?> get, Action<BaseAmbientSettings, int[]?> set)
                => Add(new CatalogSetting
                {
                    Id = "base_lights." + id, HeldBy = List, Label = label, Meaning = meaning,
                    Value = new ListValue(new ColorValue(), () => leds * 2) { Unset = -1, Entries = $"the left strip's {leds} lights, then the right strip's" },
                    Get = a => get((BaseAmbientSettings)a) is int[] c
                        ? new JArray(Enumerable.Range(0, leds * 2).Select(i => Slot(i)).Select(i => (object)(long)(i < c.Length ? c[i] : -1))) : null,
                    Set = (a, raw, _) =>
                    {
                        var next = Enumerable.Repeat(-1, stride * 2).ToArray();
                        get((BaseAmbientSettings)a)?.Take(next.Length).ToArray().CopyTo(next, 0);
                        for (int i = 0; i < leds * 2; i++) next[Slot(i)] = (int)raw[i]!;
                        set((BaseAmbientSettings)a, next);
                    },
                    Clear = (a, _) => set((BaseAmbientSettings)a, null),
                });
            int Slot(int i) => i / leds * stride + i % leds;
            if (leds > 0)
            {
                Palette("constant_colours", () => Strings.Section_IdleEffect + " (" + Strings.Option_Constant + ")", "The colours of the constant idle effect.",
                    a => a.IdleColorsConstant, (a, v) => a.IdleColorsConstant = v);
                Palette("breath_colours", () => Strings.Section_IdleEffect + " (" + Strings.Option_Breath + ")", "The colours of the breath idle effect.",
                    a => a.IdleColorsBreath, (a, v) => a.IdleColorsBreath = v);
                Palette("sleep_colours", () => Strings.Section_Sleep, "The colours of the sleep effect.", a => a.SleepColors, (a, v) => a.SleepColors = v);
            }

            Action apply = _hw.ApplyBaseAmbientToHardware;
            Each(from, s =>
            {
                s.Applied = apply;
                s.OnlyStored = NotApplied;
                s.Unavailable = Needs(_plugin.DetectionState.BaseAmbientLedSupported, "a wheelbase with ambient lights");
            });
        }
    }
}
