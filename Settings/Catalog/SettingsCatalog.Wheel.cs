using System;
using System.Collections.Generic;
using System.Linq;
using Azom.Devices;
using Azom.Devices.Led;
using Azom.Resources;
using Azom.Settings;
using Newtonsoft.Json.Linq;

namespace Azom.Settings.Catalog
{
    internal sealed partial class SettingsCatalog
    {
        private WheelModelInfo? Model => Viewing ? ViewedWheel : _plugin.IsNewWheelDetected ? _plugin.WheelModelInfo : null;
        private string? NoWheel() => Viewing || _plugin.IsNewWheelDetected || _plugin.IsOldWheelDetected ? null : "no steering wheel is connected.";
        private Func<string?> OnWheel(bool has, string what) => () => NoWheel() ?? (has ? null : $"this steering wheel has no {what}.");

        private void AddWheel()
        {
            int from = _all.Count;
            var model = Model;
            bool isNew = Viewing ? model != null : _plugin.IsNewWheelDetected, twoSticks = TwoSticks;

            Int<MozaWheelProfile>("wheel.paddles", () => WheelList, () => Strings.SliderLabel_PaddlesMode,
                "What the lower paddles do: two buttons, one clutch axis from both together, or two separate axes.",
                new ChoiceValue(("buttons", 0), ("combined", 1), ("split", 2)), p => p.WheelPaddlesMode, (p, v) => p.WheelPaddlesMode = v,
                v => { _data.WheelPaddlesMode = v; _hw.WriteIfWheelDetected("wheel-paddles-mode", v + 1); }).Related = new[] { "wheel.clutch_point" };
            Int<MozaWheelProfile>("wheel.clutch_point", () => WheelList, () => Strings.SliderLabel_ClutchSplitPoint,
                "With combined paddles, how much clutch one fully pulled paddle gives: the bite point for launches.",
                new NumberValue(0, 100, "%"), p => p.WheelClutchPoint, (p, v) => p.WheelClutchPoint = v,
                v => { _data.WheelClutchPoint = v; _hw.WriteIfWheelDetected("wheel-clutch-point", v); }).Related = new[] { "wheel.paddles" };
            Each(from, s => s.Unavailable = OnWheel(isNew, "adjustable paddles"));

            int knobs = _all.Count;
            var buttonsOrKnob = new ChoiceValue(("buttons", 0), ("knob", 1));
            bool perKnob = model?.PerEncoderSignalMode == true && model.KnobEncoderCount > 0;
            Int<MozaWheelProfile>("wheel.knobs", () => WheelList, () => Strings.Label_SignalMode,
                "What turning the rotaries sends: a button press per click, or knob positions.", buttonsOrKnob,
                p => p.WheelKnobMode, (p, v) => p.WheelKnobMode = v,
                v => { _data.WheelKnobMode = v; _hw.WriteIfWheelDetected("wheel-knob-mode", v); })
                .Unavailable = OnWheel(isNew && !perKnob, perKnob ? "common setting for its knobs; see wheel.knob_signals" : "rotary setting");
            if (perKnob)
                Ints<MozaWheelProfile>("wheel.knob_signals", () => WheelList, () => Strings.Label_SignalMode,
                    "What turning each rotary sends: a button press per click, or knob positions.",
                    new ListValue(buttonsOrKnob, () => Math.Min(5, model!.KnobEncoderCount)) { Unset = -1, Entries = "the wheel's rotaries in AZOM's order" },
                    p => p.WheelKnobSignalModes, (p, v) => p.WheelKnobSignalModes = v, values =>
                    {
                        for (int i = 0; i < Math.Min(values.Length, _data.WheelKnobSignalModes.Length); i++)
                        {
                            if (values[i] < 0 || values[i] == _data.WheelKnobSignalModes[i]) continue;
                            _data.WheelKnobSignalModes[i] = values[i];
                            _hw.WriteIfWheelDetected($"wheel-knob-signal-mode{model!.SignalModeFirmwareIndex(i)}", values[i]);
                        }
                    }).Unavailable = NoWheel;

            Int<MozaWheelProfile>("wheel.joystick", () => WheelList, () => Strings.SliderLabel_JoystickAssignment,
                twoSticks ? "Which of the wheel's joysticks works as a direction pad." : "Whether the wheel's joystick sends buttons or a direction pad.",
                twoSticks ? new ChoiceValue(("none", 0), ("left", 1), ("right", 2)) : new ChoiceValue(("buttons", 0), ("d-pad", 1)),
                p => p.WheelStickMode, (p, v) => p.WheelStickMode = v, v =>
                {
                    _data.WheelStickMode = v;
                    if (_data.WheelDualStickSupported) _hw.WriteIfWheelDetected("wheel-stick-mode-new", v);
                    else _hw.WriteIfWheelDetected("wheel-stick-mode", v * 256);
                }).Unavailable = NoWheel;
        }

        private void AddWheelLeds()
        {
            int from = _all.Count;
            var model = Model;
            var page = WheelPage;
            var dp = _plugin.DeviceProfiles;
            Action apply = _hw.ApplyWheelToHardware;

            // A tab with "Global settings" on is shared by the wheel's profiles.
            Func<CatalogProfileList> Group(WheelLedGroup g)
            {
                if (dp?.IsWheelLedGlobal(page, g) != true) return () => WheelList;
                var list = OneFor(SharedLeds, "this steering wheel's global LED settings", () => Viewing ? dp.WheelGlobalLed(page) : dp.WheelLedTarget(g), page ?? Guid.Empty);
                return () => list;
            }
            var rpm = Group(WheelLedGroup.Rpm);
            var buttons = Group(WheelLedGroup.Buttons);
            var knobs = Group(WheelLedGroup.Knobs);
            var mode = new ChoiceValue(("off", 0), ("simhub", 1), ("static", 2));
            const string modes = "off, simhub (SimHub's LED effects drive them) or static (the colours stored here).";
            // Colours changed while SimHub had the lights reach the wheel on the way to static.
            Action<int> Repush(LedKind kind) => v => { if (v == 2) _hw.RepushStaticPalette(kind); };

            Int<IWheelLedFields>("wheel_leds.rpm_mode", rpm, () => Strings.SliderLabel_RpmLedMode, "The rev lights: " + modes, mode,
                p => p.WheelTelemetryMode, (p, v) => p.WheelTelemetryMode = v, Repush(LedKind.Rpm));
            Ints<IWheelLedFields>("wheel_leds.rpm_colours", rpm, () => Strings.Section_RpmLedColorsStatic, "The rev lights' static colours, left to right.",
                new ListValue(new ColorValue(), () => model?.RpmLedCount ?? 0) { Unset = -1 }, p => p.WheelRpmColors, (p, v) => p.WheelRpmColors = v);
            Each(from, s => s.Unavailable = OnWheel(model?.RpmLedCount > 0, "rev lights that can be set here"));

            int f = _all.Count;
            Int<IWheelLedFields>("wheel_leds.button_mode", buttons, () => Strings.SliderLabel_ButtonLedMode, "The button lights: " + modes, mode,
                p => p.WheelButtonsLedMode, (p, v) => p.WheelButtonsLedMode = v, Repush(LedKind.Button));
            Ints<IWheelLedFields>("wheel_leds.button_colours", buttons, () => Strings.Section_ButtonLedColors, "The button lights' static colours, in AZOM's order.",
                new ListValue(new ColorValue(), () => model?.ButtonLedCount ?? 0) { Unset = -1 }, p => p.WheelButtonColors, (p, v) => p.WheelButtonColors = v);
            Add(new CatalogSetting
            {
                Id = "wheel_leds.button_keep_static", HeldBy = buttons, Label = () => Strings.SliderLabel_KnobDefaultDuringTelemetry,
                Meaning = "Per button: show its static colour whenever SimHub's effects leave it dark.",
                Value = new ListValue(ToggleValue.Bool(), () => model?.ButtonLedCount ?? 0),
                Get = p => ((IWheelLedFields)p).WheelButtonDefaultDuringTelemetry is bool[] b ? new JArray(b.Select(v => (object)v)) : null,
                Set = (p, raw, _) =>
                {
                    var t = (IWheelLedFields)p;
                    var next = raw.Select(v => (bool)v).ToArray();
                    if (t.WheelButtonDefaultDuringTelemetry is bool[] old && old.Length > next.Length) next = next.Concat(old.Skip(next.Length)).ToArray();
                    t.WheelButtonDefaultDuringTelemetry = next;
                },
                Clear = (p, _) => ((IWheelLedFields)p).WheelButtonDefaultDuringTelemetry = null,
            });
            Each(f, s => s.Unavailable = OnWheel(model?.ButtonLedCount > 0, "button lights that can be set here"));

            f = _all.Count;
            Int<IWheelLedFields>("wheel_leds.knob_mode", knobs, () => Strings.SliderLabel_KnobLedMode, "The knob lights: " + modes, mode,
                p => p.WheelKnobLedMode, (p, v) => p.WheelKnobLedMode = v, Repush(LedKind.Knob));
            Ints<IWheelLedFields>("wheel_leds.knob_colours", knobs, () => Strings.Label_Colours, "Each knob's own colour.",
                new ListValue(new ColorValue(), () => Math.Min(model?.KnobCount ?? 0, MozaData.WheelKnobMax)) { Unset = -1 },
                p => p.WheelKnobPrimaryColors, (p, v) => p.WheelKnobPrimaryColors = v);
            Ints<IWheelLedFields>("wheel_leds.knob_ring_colours", knobs, () => Strings.Section_KnobSettings, "The static colours of every light in the knob rings, ring after ring.",
                new ListValue(new ColorValue(), () => model?.KnobRingLedTotal ?? 0) { Unset = -1 }, p => p.WheelKnobRingColors, (p, v) => p.WheelKnobRingColors = v)
                .Unavailable = OnWheel(model?.KnobRingLedTotal > 0, "knob rings");
            Add(new CatalogSetting
            {
                Id = "wheel_leds.knob_keep_static", HeldBy = knobs, Label = () => Strings.SliderLabel_KnobDefaultDuringTelemetry,
                Meaning = "Go back to the knobs' static colours whenever SimHub's effects leave them dark.", Value = ToggleValue.Bool(),
                Get = p => ((IWheelLedFields)p).WheelKnobDefaultDuringTelemetry is bool b ? new JValue(b) : null,
                Set = (p, raw, _) => ((IWheelLedFields)p).WheelKnobDefaultDuringTelemetry = (bool)raw,
                Clear = (p, _) => ((IWheelLedFields)p).WheelKnobDefaultDuringTelemetry = null,
            });
            Int<IWheelLedFields>("wheel_leds.knob_static_after", knobs, () => Strings.SliderLabel_KnobStaticTimeout, "How long they have to be dark before that.",
                new NumberValue(0, 30000, " ms", 100), p => p.WheelKnobStaticTimeoutMs, (p, v) => p.WheelKnobStaticTimeoutMs = v);
            Each(f, s => { if (s.Id != "wheel_leds.knob_ring_colours") s.Unavailable = OnWheel(model?.KnobCount > 0, "knob lights"); });

            f = _all.Count;
            Int<MozaWheelProfile>("wheel_leds.es_rpm_mode", () => WheelList, () => Strings.Section_EsWheelRpmIndicator,
                "The rev lights of an ES wheel: driven by SimHub, off, or always on.", new ChoiceValue(("simhub", 0), ("off", 1), ("on", 2)),
                p => p.WheelRpmIndicatorMode, (p, v) => p.WheelRpmIndicatorMode = v);
            Each(f, s => s.Unavailable = OnWheel(Viewing ? Holds<MozaWheelProfile>(WheelList, p => p.WheelRpmIndicatorMode >= 0) : _plugin.IsOldWheelDetected, "ES rev light setting"));

            if (Viewing) return;
            // Idle and sleep belong to the wheel, not to a profile.
            f = _all.Count;
            bool idleLeds = model?.HasSleepLight == true && !_plugin.IsFsr1DisplayWheel;
            CatalogSetting Own(string id, Func<string> label, string meaning, CatalogValue value, Func<int> get, Action<int> set)
                => Add(new CatalogSetting
                {
                    Id = "wheel_leds." + id, HeldBy = () => ThisWheel, Label = label, Meaning = meaning, Value = value,
                    Get = _ => Raw(get()), Set = (_, raw, __) => set((int)raw), Clear = (_, __) => set(-1),
                });
            WheelIdleSettings Idle() => _plugin.GetOrCreateActiveWheelIdle() ?? throw new InvalidOperationException("the steering wheel isn't identified yet");
            WheelSleepSettings Sleep() => _plugin.GetOrCreateActiveWheelSleep() ?? throw new InvalidOperationException("the steering wheel isn't identified yet");
            var effect = new ChoiceValue(("off", 0), ("constant", 1), ("breathing", 2), ("colour cycle", 3), ("rainbow", 4), ("flow", 5), ("pulse", 6));
            var speed = new NumberValue(200, 5000, " ms", 100);
            const string idleText = "What they show on their own while nothing drives them.", speedText = "How long one round of the idle effect takes.";
            Own("rpm_idle_effect", () => Strings.SliderLabel_RpmIdleEffect, idleText, effect, () => _plugin.ActiveWheelIdle?.TelemetryEffect ?? -1, v => Idle().TelemetryEffect = v);
            Own("rpm_idle_speed", () => Strings.SliderLabel_RpmIdleSpeed, speedText, speed, () => _plugin.ActiveWheelIdle?.TelemetrySpeedMs ?? -1, v => Idle().TelemetrySpeedMs = v);
            Own("button_idle_effect", () => Strings.SliderLabel_ButtonIdleEffect, idleText, effect, () => _plugin.ActiveWheelIdle?.ButtonsEffect ?? -1, v => Idle().ButtonsEffect = v);
            Own("button_idle_speed", () => Strings.SliderLabel_ButtonIdleSpeed, speedText, speed, () => _plugin.ActiveWheelIdle?.ButtonsSpeedMs ?? -1, v => Idle().ButtonsSpeedMs = v);
            Own("knob_idle_effect", () => Strings.SliderLabel_KnobIdleEffect, idleText, effect, () => _plugin.ActiveWheelIdle?.KnobEffect ?? -1, v => Idle().KnobEffect = v);
            Own("knob_idle_speed", () => Strings.SliderLabel_KnobIdleSpeed, speedText, speed, () => _plugin.ActiveWheelIdle?.KnobSpeedMs ?? -1, v => Idle().KnobSpeedMs = v);
            Own("sleep_effect", () => $"{Strings.Section_SleepLight}: {Strings.SliderLabel_Mode}", "What the wheel's lights do once it sleeps.", new ChoiceValue(("off", 0), ("breathing", 1)),
                () => _plugin.ActiveWheelSleep?.Mode ?? -1, v => Sleep().Mode = v);
            Own("sleep_after", () => $"{Strings.Section_SleepLight}: {Strings.SliderLabel_StandbyTime}", "Time without use before the wheel sleeps.",
                new ChoiceValue(new[] { 1, 2, 3, 4, 5, 10, 15, 20, 25, 30, 35, 40, 45, 60, 120, 180, 240, 300 }.Select(m => (m + " min", m)).ToArray()),
                () => _plugin.ActiveWheelSleep?.TimeoutMin ?? -1, v => Sleep().TimeoutMin = v);
            Own("sleep_speed", () => $"{Strings.Section_SleepLight}: {Strings.SliderLabel_Speed}", "How long one breath of the sleep effect takes.", speed,
                () => _plugin.ActiveWheelSleep?.SpeedMs ?? -1, v => Sleep().SpeedMs = v);
            Own("sleep_colour", () => $"{Strings.Section_SleepLight}: {Strings.SliderLabel_Color}", "The colour of the sleep effect.", new ColorValue(),
                () => _plugin.ActiveWheelSleep?.Color is int[] c && c.Length > 0 ? c[0] : -1, v => Sleep().Color = v < 0 ? null : new[] { v });
            Each(f, s => s.Unavailable = OnWheel(idleLeds, "idle and sleep effects"));

            Each(from, s =>
            {
                s.Applied = apply;
                s.OnlyStored = NotApplied;
            });

            // Switching puts the group in effect itself.
            foreach (var (name, title, g, count) in new (string, Func<string>, WheelLedGroup, int)[]
            {
                ("rpm", () => Strings.SliderLabel_RpmLedMode, WheelLedGroup.Rpm, model?.RpmLedCount ?? 0),
                ("button", () => Strings.SliderLabel_ButtonLedMode, WheelLedGroup.Buttons, model?.ButtonLedCount ?? 0),
                ("knob", () => Strings.SliderLabel_KnobLedMode, WheelLedGroup.Knobs, model?.KnobCount ?? 0),
            })
            {
                string id = $"wheel_leds.{name}_shared", group = $"wheel_leds.{name}_";
                Add(new CatalogSetting
                {
                    Id = id, HeldBy = () => ThisWheel, Label = () => $"{title()}: {Strings.Label_GlobalSettings}", Value = ToggleValue.Bool(),
                    Meaning = $"Use one set of {name} light settings for every profile of this wheel. Off, each profile has its own; the shared set is kept for the next time.",
                    Get = _ => new JValue(dp?.IsWheelLedGlobal(page, g) == true),
                    Set = (_, raw, __) =>
                    {
                        if (dp == null || !page.HasValue) throw new InvalidOperationException("the steering wheel isn't identified yet");
                        dp.SetWheelLedGlobal(page.Value, g, (bool)raw);
                    },
                    Unavailable = OnWheel(count > 0, $"{name} lights that can be set here"),
                    Conflict = (_, changes) => _all.Any(s => s.Id != id && s.Id.StartsWith(group, StringComparison.Ordinal)
                            && !s.Id.StartsWith(group + "idle_", StringComparison.Ordinal) && changes(s.Id))
                        ? $"{id} decides where the other {name} light settings are kept; change it in a call of its own first." : null,
                });
            }
        }

        // ===== Screens =====

        /// <summary>What only the profile in use can change: the device does it on the spot.</summary>
        private CatalogProfileList InUse(string id, Guid? page) => OneFor(id, "the profile in use", () => page.HasValue ? _plugin.Settings : null, page ?? Guid.Empty);

        private static CatalogValue DashboardChoice(IReadOnlyList<string> names) => new TextValue
        {
            Format = names.Count > 0 ? "one of: " + string.Join("; ", names) : "a dashboard name; the device hasn't listed its dashboards yet",
            Check = v => names.Any(n => string.Equals(n, v, StringComparison.OrdinalIgnoreCase)) ? null
                : names.Count > 0 ? $"is one of: {string.Join("; ", names)}" : "can't be set yet: the device hasn't listed its dashboards",
        };

        private static string[] Pages(int first, int last) => Enumerable.Range(first, last - first + 1).Select(i => "Dashboard " + i).ToArray();
        private static int IndexOf(IReadOnlyList<string> names, string? name)
        {
            for (int i = 0; i < names.Count; i++)
                if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        /// <summary>The settings every screen has. <paramref name="pages"/>: a fixed list, picked by position.</summary>
        private void AddScreen(string area, Guid? page, IReadOnlyList<string> names, bool pages, string scope,
            Func<string> current, Action<int, string> switchTo, Func<bool> enabled, Action<bool> enable)
        {
            var inUse = InUse(area + "_in_use", page);
            var shared = OneFor(area + "_shared", "every profile", () => page.HasValue ? _plugin.Settings : null, page ?? Guid.Empty);
            Add(new CatalogSetting
            {
                Id = area + ".dashboard", HeldBy = () => inUse, Label = () => Strings.TabHeader_Dashboard, Scope = scope,
                Meaning = "Which dashboard the screen shows, for the profile in use. Changing it takes a few seconds; while one change is under way another is refused.",
                Value = DashboardChoice(names),
                Get = _ => current() is string s && s.Length > 0 ? new JValue(s) : null,
                Set = (_, raw, __) =>
                {
                    int i = IndexOf(names, (string?)raw);
                    if (i < 0) throw new InvalidOperationException("the device doesn't have that dashboard any more");
                    switchTo(i, names[i]);
                },
            });
            Add(new CatalogSetting
            {
                Id = area + ".idle_dashboard", HeldBy = () => shared, Label = () => Strings.SliderLabel_IdleDashboard,
                Meaning = "The dashboard shown while no game runs, or \"off\" to leave the last one.",
                Value = DashboardChoice(new[] { "off" }.Concat(names).ToArray()),
                Get = _ => new JValue(page is Guid g && _plugin.IdleDashboards is { } idle
                    ? (pages ? names.ElementAtOrDefault(idle.IdleIndex(g) - FirstPage(area)) : idle.IdleName(g)) ?? "off" : "off"),
                Set = (_, raw, __) =>
                {
                    if (!(page is Guid g)) return;
                    int i = IndexOf(names, (string?)raw);
                    if (pages) _plugin.IdleDashboards?.SetIdleIndex(g, i < 0 ? -1 : i + FirstPage(area));
                    else _plugin.IdleDashboards?.SetIdleName(g, i < 0 ? null : names[i]);
                },
            });
            Add(new CatalogSetting
            {
                Id = area + ".idle_when_not_driving", HeldBy = () => shared, Label = () => Strings.SliderLabel_IdleWhenNotDriving,
                Meaning = "Also show idle_dashboard in a game while not driving.", Related = new[] { area + ".idle_dashboard" }, Value = ToggleValue.Bool(),
                Get = _ => new JValue(page is Guid g && _plugin.IdleDashboards?.WhenNotDriving(g) == true),
                Set = (_, raw, __) => { if (page is Guid g) _plugin.IdleDashboards?.SetWhenNotDriving(g, (bool)raw); },
            });
            if (!pages)
                Add(new CatalogSetting
                {
                    Id = area + ".save_on_device_changes", HeldBy = () => shared, Label = () => Strings.SliderLabel_SaveOnDeviceChanges,
                    Meaning = "Save a dashboard or page change made with the device's own buttons to the profile in use. Off keeps the profile's dashboard.",
                    Related = new[] { area + ".dashboard" }, Value = ToggleValue.Bool(),
                    Get = _ => new JValue(_plugin.DashboardBindingCoordinator.SavesOnDeviceChanges(page)),
                    Set = (_, raw, __) => { if (page is Guid g) _plugin.DashboardBindingCoordinator.SetSaveOnDeviceChanges(g, (bool)raw); },
                });
            Add(new CatalogSetting
            {
                Id = area + ".telemetry", HeldBy = () => shared, Label = () => Strings.Label_EnableDashboardTelemetry,
                Meaning = "Send live data to the screen. Off leaves the dashboards without values.", Value = ToggleValue.Bool(),
                Get = _ => new JValue(enabled()), Set = (_, raw, __) => enable((bool)raw),
            });
        }

        // CM1 counts its pages from 1, the FSR V1 from 0.
        private static int FirstPage(string area) => area == "dash" ? Telemetry.Display.Cm1DisplayEmitter.MinDashboardIndex : 0;

        private static readonly ChoiceValue s_screenStandby = new ChoiceValue(
            new[] { 1, 2, 3, 4, 5, 10, 15, 20, 25, 30, 35, 40, 45, 60, 120 }.Select(m => (m + " min", m)).ToArray());

        /// <summary>A screen's brightness and standby, kept per device.</summary>
        private void AddScreenSettings(string area, Func<CatalogProfileList> list, Guid? page, string screen, Action<int> sendBrightness, Action<int> sendStandby)
        {
            var dp = _plugin.DeviceProfiles;
            Add(new CatalogSetting
            {
                Id = area + ".brightness", HeldBy = list, Label = () => Strings.SliderLabel_Brightness,
                Meaning = $"Brightness of {screen}. Kept per device, not per profile.", Value = new NumberValue(0, 100, "%"),
                Get = _ => Raw(dp?.ScreenSettings(page)?.ScreenBrightness ?? -1),
                Set = (_, raw, __) => { dp?.SetScreenBrightness(page, (int)raw); sendBrightness((int)raw); },
            });
            Add(new CatalogSetting
            {
                Id = area + ".standby", HeldBy = list, Label = () => Strings.SliderLabel_StandbyTime,
                Meaning = "Time without use before the screen turns off. Kept per device, not per profile.", Value = s_screenStandby,
                Get = _ => Raw(dp?.ScreenSettings(page)?.ScreenStandbyMin ?? -1),
                Set = (_, raw, __) => { dp?.SetScreenStandby(page, (int)raw); sendStandby((int)raw); },
            });
        }

        private void AddWheelScreen()
        {
            int from = _all.Count;
            bool fsr1 = _plugin.IsFsr1DisplayWheel;
            var page = _plugin.GetCurrentWheelPageGuid();
            var names = fsr1 ? Pages(1, Telemetry.Display.Fsr1DisplayEmitter.MaxDashboardIndex + 1)
                : (IReadOnlyList<string>?)_plugin.WheelStateForDiagnostics?.ConfigJsonList ?? Array.Empty<string>();

            AddScreen("wheel_screen", page, names, fsr1, $"{_plugin.ActiveWheelProfile?.ProfileId}",
                () => fsr1 ? "Dashboard " + (_plugin.GetActiveFsr1Index() + 1) : _plugin.ActiveTelemetryProfileName,
                (i, name) =>
                {
                    if (fsr1) _plugin.SetActiveFsr1Index(i, sendToWheel: true);
                    else if (!_plugin.SwitchWheelDashboardTo((uint)i, name))
                        throw new InvalidOperationException("the wheel can't switch right now; try again in a few seconds");
                },
                () => _plugin.ActiveTelemetryEnabled, _plugin.SetTelemetryEnabled);
            AddScreenSettings("wheel_screen", () => ThisWheel, page, "the wheel's screen", v =>
            {
                if (fsr1) _plugin.SendFsr1DisplayBrightness(v);
                else _plugin.TelemetrySender?.SendDashDisplayBrightness(v, allowZero: true);
            }, v => _plugin.TelemetrySender?.SendDashDisplayStandbyMinutes(v));
            AddScreenRotation();
            Flag<AzomPluginSettings>("wheel_screen.sync_light", () => Shared, () => Strings.SliderLabel_SyncStatusLed,
                "Pulse the first rev light while AZOM and the wheel's screen agree on the dashboard's fields.",
                s => s.NegotiationLedEnabled, (s, v) => s.NegotiationLedEnabled = v);
            Stored<AzomPluginSettings>("wheel_screen.sync_light_colour", () => Shared, () => Strings.SliderLabel_SyncStatusLed, "The colour of sync_light.",
                new ColorValue(), s => s.NegotiationLedColor, (s, v) => s.NegotiationLedColor = v);
            Each(from, s =>
            {
                if (s.Id != "wheel_screen.rotation") s.Unavailable = OnWheel(_plugin.IsDisplayDetected || fsr1, "screen that AZOM has found");
            });
        }

        private void AddScreenRotation() =>
            Int<MozaWheelProfile>("wheel_screen.rotation", () => WheelList, () => Strings.SliderLabel_DisplayRotation,
                "Whether the picture stays upright while the wheel turns: off, smooth, or immediate.", new ChoiceValue(("off", 0), ("smooth", 1), ("immediate", 2)),
                p => p.DashDisplayRotation, (p, v) => p.DashDisplayRotation = v, v =>
                {
                    _data.DashDisplayRotation = v;
                    _plugin.TelemetrySender?.SendDashDisplayRotation(v);
                }).Unavailable = OnWheel((Viewing ? ViewedWheel : _plugin.WheelModelInfo)?.SupportsDisplayRotation == true, "screen that can turn its picture");

        private void AddDash()
        {
            int from = _all.Count;
            if (Viewing)
            {
                AddDashLights();
                return;
            }
            bool cm1 = _plugin.DashIsCm1;
            Guid page = cm1 ? AzomPlugin.Cm1PageGuid : AzomPlugin.Cm2PageGuid;
            var names = cm1 ? Pages(Telemetry.Display.Cm1DisplayEmitter.MinDashboardIndex, Telemetry.Display.Cm1DisplayEmitter.MaxDashboardIndex)
                : (IReadOnlyList<string>?)_plugin.ActiveCm2Sender?.WheelState?.ConfigJsonList ?? Array.Empty<string>();

            AddScreen("dash", page, names, cm1, $"{_plugin.ActiveDashProfile?.ProfileId}",
                () => cm1 ? "Dashboard " + _plugin.GetActiveCm1Index() : _plugin.ActiveCm2DashboardName,
                (i, name) =>
                {
                    if (cm1)
                    {
                        _plugin.SetActiveCm1Index(i + FirstPage("dash"), sendToWheel: true);
                        return;
                    }
                    _plugin.ActiveCm2DashboardName = name;
                    _plugin.OnCm2DashboardSwitched((uint)i);
                },
                () => _plugin.ActiveDashTelemetryEnabled, _plugin.SetDashTelemetryEnabled);

            AddDashLights();
            var thisDash = OneFor("this_dash", "every profile of this dash", () => _plugin.IsDashDetected ? _plugin.Settings : null, page);
            AddScreenSettings("dash", () => thisDash, page, "the dash's screen",
                v => _plugin.ActiveCm2Sender?.SendDashDisplayBrightness(v, allowZero: true),
                v => _plugin.ActiveCm2Sender?.SendDashDisplayStandbyMinutes(v));
            Each(from, s => s.Unavailable = Needs(_plugin.IsDashDetected, "a CM1 or CM2 dash"));
        }

        private void AddDashLights()
        {
            CatalogSetting D(string id, Func<string> label, string meaning, CatalogValue value, Func<MozaDashProfile, int> get, Action<MozaDashProfile, int> set, Action<int> data, string command)
                => Int<MozaDashProfile>("dash." + id, () => DashList, label, meaning, value, get, set, v => { data(v); _hw.WriteIfDashDetected(command, v); });
            var mode = new ChoiceValue(("off", 0), ("simhub", 1), ("on", 2));
            D("rpm_mode", () => Strings.SliderLabel_RpmIndicatorMode, "The rev lights: off, driven by SimHub, or always on.", mode,
                p => p.DashRpmIndicatorMode, (p, v) => p.DashRpmIndicatorMode = v, v => _data.DashRpmIndicatorMode = v, "dash-rpm-indicator-mode");
            D("rpm_style", () => Strings.SliderLabel_RpmDisplayMode, "How the rev lights fill up.", new ChoiceValue(("mode 1", 0), ("mode 2", 1)),
                p => p.DashRpmDisplayMode, (p, v) => p.DashRpmDisplayMode = v, v => _data.DashRpmDisplayMode = v, "dash-rpm-display-mode");
            D("flag_mode", () => Strings.SliderLabel_FlagsIndicatorMode, "The flag lights: off, driven by SimHub, or always on.", mode,
                p => p.DashFlagsIndicatorMode, (p, v) => p.DashFlagsIndicatorMode = v, v => _data.DashFlagsIndicatorMode = v, "dash-flags-indicator-mode");
            D("rpm_brightness", () => Strings.SliderLabel_RpmBrightness, "Brightness of the rev lights.", new NumberValue(0, 100, "%"),
                p => p.DashRpmBrightness, (p, v) => p.DashRpmBrightness = v, v => _data.DashRpmBrightness = v, "dash-rpm-brightness").Clear = null;
            D("flag_brightness", () => Strings.SliderLabel_FlagsBrightness, "Brightness of the flag lights.", new NumberValue(0, 100, "%"),
                p => p.DashFlagsBrightness, (p, v) => p.DashFlagsBrightness = v, v => _data.DashFlagsBrightness = v, "dash-flags-brightness").Clear = null;
        }
    }
}
