using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using Azom.Devices;
using Azom.Resources;
using Azom.Settings;

namespace Azom.UI.Import
{
    /// <summary>
    /// Maps a PitHouse Motor preset's <c>deviceParams</c> onto the profile holding
    /// the Base tab's settings (LFE effects onto the active <see cref="MozaProfile"/>
    /// while the plugin renders them). Field set + transforms ported from
    /// <c>foxblat/foxblat/pithouse_converter.py</c> (GPL-3.0). Plugin-specific
    /// transforms (Limit stored as degrees/2; Equalizer identity) verified
    /// against <c>Hardware/HardwareApplier.cs</c> and <c>MozaData.cs</c>.
    /// </summary>
    public static class PitHouseMotorMapper
    {
        /// <param name="lfeProfile">The active main profile, for the LFE effects; null
        /// while Wheelbase LFE is set to Device (SimHub renders them), which skips them.</param>
        /// <param name="baseTab">The profile holding the Base tab's settings
        /// (<see cref="AzomPlugin.BaseTabProfile"/>): the main profile, or the
        /// attached wheelbase's while those live on its device page.</param>
        /// <param name="baseProfile">The attached wheelbase's ambient-LED profile (its
        /// own device store); null skips the ambient fields.</param>
        public static ImportPlan BuildPlan(PitHousePreset preset, MozaProfile? lfeProfile,
            IBaseTabFields baseTab, MozaBaseDeviceProfile? baseProfile)
        {
            var plan = new ImportPlan();
            if (preset == null || baseTab == null) { plan.FatalError = "internal: null preset or profile"; return plan; }

            var dp = preset.DeviceParams;

            // ----- Scalar mappings (all sentinel-aware via FieldDiff closure) -----

            AddBoolToInt(plan, dp, "gameForceFeedbackReversal", "FFB Reverse",
                         () => baseTab.FfbReverse, v => baseTab.FfbReverse = v);

            AddScaledInt(plan, dp, "gameForceFeedbackStrength", "FFB Strength", "%", 10,
                         () => baseTab.FfbStrength, v => baseTab.FfbStrength = v);

            // Rotation lock. PitHouse stores maximumSteeringAngle in HALF-degree
            // units (raw) — exactly like MozaProfile.Limit and the wheelbase wire
            // value (450 = 900°). So the stored value maps 1:1 with no scaling
            // (foxblat does the same: `max-angle = maximumSteeringAngle`, no
            // divide). The value is shown to the user doubled (full degrees),
            // matching every other rotation surface (SettingsControl.xaml.cs:361
            // `_data.Limit * 2.0`, Plugin/AzomPlugin.cs:2140, RSF SteerLockReadHandler).
            AddHalfDegrees(plan, dp, "maximumSteeringAngle", "Max Steering Angle",
                   () => baseTab.Limit, v => baseTab.Limit = v);

            // The base's other rotation register (base-max-angle) — in-game
            // full lock, same half-degree units as maximumSteeringAngle.
            AddHalfDegrees(plan, dp, "maximumGameSteeringAngle", "In-Game Max Angle",
                   () => baseTab.MaxAngle, v => baseTab.MaxAngle = v);

            AddBoolToInt(plan, dp, "safeDrivingEnabled", "Protection",
                         () => baseTab.Protection, v => baseTab.Protection = v);

            // safeDrivingMode has no profile field — MozaData carries it
            // read-only. Surface as Not Imported.
            if (dp["safeDrivingMode"] != null)
                plan.NotImported.Add("safeDrivingMode (no profile field)");

            AddInt(plan, dp, "softLimitGameForceStrength", "Soft Limit Retain", "",
                   v => v, v => v,
                   () => baseTab.SoftLimitRetain, v => baseTab.SoftLimitRetain = v);

            AddInt(plan, dp, "softLimitStiffness", "Soft Limit Stiffness", "",
                   v => v, v => v,
                   () => baseTab.SoftLimitStiffness, v => baseTab.SoftLimitStiffness = v);

            // Raw % of max, same as the wire value: Soft 50 / Middle 75 / Hard 100.
            AddInt(plan, dp, "softLimitStrength", "Soft Limit Strength", "%",
                   v => v, v => v,
                   () => baseTab.SoftLimitStrength, v => baseTab.SoftLimitStrength = v);

            AddInt(plan, dp, "speedDependentDamping", "Speed Damping", "",
                   v => v, v => v,
                   () => baseTab.SpeedDamping, v => baseTab.SpeedDamping = v);

            AddInt(plan, dp, "initialSpeedDependentDamping", "Speed Damping Point", "",
                   v => v, v => v,
                   () => baseTab.SpeedDampingPoint, v => baseTab.SpeedDampingPoint = v);

            // Equalizer bands — PitHouse uses 0..100, plugin stores 0..400 with
            // 100=flat; both have 100 as the flat reference so a 1:1 mapping
            // preserves the user's intent. Plugin sentinel is -1000.
            AddEqualizer(plan, dp, "equalizerGain1", "FFB Equalizer 1", () => baseTab.Equalizer1, v => baseTab.Equalizer1 = v);
            AddEqualizer(plan, dp, "equalizerGain2", "FFB Equalizer 2", () => baseTab.Equalizer2, v => baseTab.Equalizer2 = v);
            AddEqualizer(plan, dp, "equalizerGain3", "FFB Equalizer 3", () => baseTab.Equalizer3, v => baseTab.Equalizer3 = v);
            AddEqualizer(plan, dp, "equalizerGain4", "FFB Equalizer 4", () => baseTab.Equalizer4, v => baseTab.Equalizer4 = v);
            AddEqualizer(plan, dp, "equalizerGain5", "FFB Equalizer 5", () => baseTab.Equalizer5, v => baseTab.Equalizer5 = v);
            AddEqualizer(plan, dp, "equalizerGain6", "FFB Equalizer 6", () => baseTab.Equalizer6, v => baseTab.Equalizer6 = v);

            AddScaledInt(plan, dp, "mechanicalDamper", "Damper", "%", 10,
                         () => baseTab.Damper, v => baseTab.Damper = v);
            AddScaledInt(plan, dp, "mechanicalFriction", "Friction", "%", 10,
                         () => baseTab.Friction, v => baseTab.Friction = v);
            AddScaledInt(plan, dp, "naturalInertiaV2", "Inertia", "%", 10,
                         () => baseTab.Inertia, v => baseTab.Inertia = v);
            AddScaledInt(plan, dp, "mechanicalSpringStrength", "Spring", "%", 10,
                         () => baseTab.Spring, v => baseTab.Spring = v);
            AddScaledInt(plan, dp, "maximumSteeringSpeed", "Max Steering Speed", "%", 10,
                         () => baseTab.Speed, v => baseTab.Speed = v);

            AddInt(plan, dp, "maximumTorque", "Max Torque", "%",
                   v => v, v => v,
                   () => baseTab.Torque, v => baseTab.Torque = v);

            // Game-effect gains: PitHouse 0..100 → plugin 0..255 via ×2.55.
            AddGameGain(plan, dp, "setGameDampingValue", "Game Damper Gain",
                        () => baseTab.GameDamper, v => baseTab.GameDamper = v);
            AddGameGain(plan, dp, "setGameFrictionValue", "Game Friction Gain",
                        () => baseTab.GameFriction, v => baseTab.GameFriction = v);
            AddGameGain(plan, dp, "setGameInertiaValue", "Game Inertia Gain",
                        () => baseTab.GameInertia, v => baseTab.GameInertia = v);
            AddGameGain(plan, dp, "setGameSpringValue", "Game Spring Gain",
                        () => baseTab.GameSpring, v => baseTab.GameSpring = v);

            // constForceExtraMode is the RAW wire value (0-100), same scale as
            // MozaProfile.Interpolation — PitHouse stores it raw (like
            // maximumSteeringAngle), NOT as its 0-10 slider value. Import 1:1;
            // display divided by 10 to match the plugin's interpolation slider.
            AddInterpolation(plan, dp, "constForceExtraMode", "Interpolation",
                             () => baseTab.Interpolation, v => baseTab.Interpolation = v);

            AddSkipped(plan, dp, "gameForceFeedbackFilter", "no profile field");
            AddSkipped(plan, dp, "gearJoltLevel", "no profile field");

            // ----- Wheelbase LFE effects (base fw >= 1.2.10.10) -----
            // Engine / ABS / complex-gearshift vibration — each a switch + freq
            // (Hz) + amp (%). Maps onto BaseLfeSettings; frequencies are clamped
            // to the plugin's per-effect slider range on import.
            var profile = lfeProfile;
            if (profile != null)
            {
                AddLfeSwitch(plan, dp, "engineVibrationSwitch", "Engine Vibration", profile, e => e.Engine);
                AddLfeInt(plan, dp, "engineVibrationFreq", "Engine Vib Frequency", " Hz", 60, 100, profile, e => e.Engine, isFreq: true);
                AddLfeInt(plan, dp, "engineVibrationAmp",  "Engine Vib Intensity", "%",  0, 100, profile, e => e.Engine, isFreq: false);

                AddLfeSwitch(plan, dp, "absVibrationSwitch", "ABS Vibration", profile, e => e.Abs);
                AddLfeInt(plan, dp, "absVibrationFreq", "ABS Vib Frequency", " Hz", 5, 30, profile, e => e.Abs, isFreq: true);
                AddLfeInt(plan, dp, "absVibrationAmp",  "ABS Vib Intensity", "%",  0, 100, profile, e => e.Abs, isFreq: false);

                AddLfeSwitch(plan, dp, "gearShiftVibrationSwitch", "Gearshift Vibration (complex)", profile, e => e.Gearshift);
                AddLfeInt(plan, dp, "gearShiftVibrationFreq", "Gearshift Vib Frequency", " Hz", 20, 100, profile, e => e.Gearshift, isFreq: true);
                AddLfeInt(plan, dp, "gearShiftVibrationAmp",  "Gearshift Vib Intensity", "%",  0, 100, profile, e => e.Gearshift, isFreq: false);
            }
            else
            {
                foreach (var k in new[] {
                    "engineVibrationSwitch", "engineVibrationFreq", "engineVibrationAmp",
                    "absVibrationSwitch", "absVibrationFreq", "absVibrationAmp",
                    "gearShiftVibrationSwitch", "gearShiftVibrationFreq", "gearShiftVibrationAmp" })
                    AddSkipped(plan, dp, k, "Wheelbase LFE is set to Device");
            }

            // ----- Wheelbase ambient LED ring -----
            // Newer Motor presets bundle the wheelbase ambient-light ring config
            // (the LEDs on the front face of the base, distinct from the wheel's
            // own RPM LEDs). PitHouse uses the prefix "indicator*" / "*LedEffect"
            // for these — they land on the attached wheelbase's own profile store.
            var bp = baseProfile;
            if (bp != null)
            {
                AddInt(plan, dp, "indicatorGroupBrightness", "Ambient Brightness", "",
                       v => v, v => v,
                       () => bp.BaseAmbientBrightness, v => bp.BaseAmbientBrightness = v);

                AddInt(plan, dp, "indicatorGroupStandbyMode", "Ambient Standby Mode", "",
                       v => v, v => v,
                       () => bp.BaseAmbientStandbyMode, v => bp.BaseAmbientStandbyMode = v);

                AddInt(plan, dp, "indicatorGroupState", "Ambient Indicator State", "",
                       v => v, v => v,
                       () => bp.BaseAmbientIndicatorState, v => bp.BaseAmbientIndicatorState = v);

                AddInt(plan, dp, "indicatorSleepMode", "Ambient Sleep Mode", "",
                       v => v, v => v,
                       () => bp.BaseAmbientSleepMode, v => bp.BaseAmbientSleepMode = v);

                AddInt(plan, dp, "indicatorSleepModeTime", "Ambient Sleep Timeout", " min",
                       v => v, v => v,
                       () => bp.BaseAmbientSleepTimeout, v => bp.BaseAmbientSleepTimeout = v);

                AddHexColor(plan, dp, "bootLedEffectColor", "Ambient Startup Color",
                            () => bp.BaseAmbientStartupColor, v => bp.BaseAmbientStartupColor = v);

                AddHexColor(plan, dp, "shutDownLedEffectColor", "Ambient Shutdown Color",
                            () => bp.BaseAmbientShutdownColor, v => bp.BaseAmbientShutdownColor = v);
            }
            else
            {
                foreach (var k in new[] {
                    "indicatorGroupBrightness", "indicatorGroupStandbyMode", "indicatorGroupState",
                    "indicatorSleepMode", "indicatorSleepModeTime", "bootLedEffectColor", "shutDownLedEffectColor" })
                    AddSkipped(plan, dp, k, "no wheelbase identified");
            }

            // Standby breath/colored/quicksand/rainbow timing intervals exist in
            // PitHouse but MozaProfile only tracks the mode, not the timings —
            // surface them as Not Imported so the user knows they were skipped.
            AddSkipped(plan, dp, "indicatorSleepInterval", "no profile field");
            AddSkipped(plan, dp, "indicatorGroupStandbyBreathInterval",    "no profile field");
            AddSkipped(plan, dp, "indicatorGroupStandbyColoredInterval",   "no profile field");
            AddSkipped(plan, dp, "indicatorGroupStandbyQuicksandInterval", "no profile field");
            AddSkipped(plan, dp, "indicatorGroupStandbyRainbowInterval",   "no profile field");

            // Wheel-side LED arrays bundled into the Motor preset have no
            // wheelbase counterpart — those configure the wheel head, not the
            // base. List them once as Not Imported rather than per-color.
            foreach (var k in new[] {
                "indicatorLedEffects", "buttonLedEffects", "atmosphereLedEffects", "knobLedEffects",
            })
            {
                plan.ConsideredKeys.Add(k);
                if (dp[k] is JArray arr && arr.Count > 0)
                    plan.NotImported.Add($"{k} = [{arr.Count} entries]    (wheel-head LEDs, base import skips)");
            }
            var palette = dp.Properties().Where(p =>
                p.Name.StartsWith("standbyBreathModeLeftIndicatorColor", StringComparison.Ordinal)
             || p.Name.StartsWith("standbyBreathModeRightIndicatorColor", StringComparison.Ordinal)
             || p.Name.StartsWith("standbyLightOnModeLeftIndicatorColor", StringComparison.Ordinal)
             || p.Name.StartsWith("standbyLightOnModeRightIndicatorColor", StringComparison.Ordinal)).ToList();
            foreach (var p in palette) plan.ConsideredKeys.Add(p.Name);
            if (palette.Count > 0)
                plan.NotImported.Add($"standby*IndicatorColor* = [{palette.Count} per-LED entries]    (no profile field for ambient palette)");

            // FFB curve — packed in a 12-char string per foxblat decode.
            AddFfbCurve(plan, dp, baseTab);

            // Meta key that's part of every PitHouse preset envelope but isn't
            // a setting the user can change — mark it considered so the
            // catch-all sweep below doesn't surface it.
            plan.ConsideredKeys.Add("version");

            // Catch-all: any deviceParams key the mapper hasn't touched gets
            // surfaced in Not Imported with its value, so a new PitHouse field
            // can't silently disappear during import.
            SweepUnhandled(plan, dp);

            return plan;
        }

        /// <summary>
        /// Add every key in <paramref name="dp"/> not yet in
        /// <see cref="ImportPlan.ConsideredKeys"/> to <see cref="ImportPlan.NotImported"/>
        /// with its formatted value. Lets the user see PitHouse settings that
        /// the import couldn't carry, instead of dropping them silently.
        /// </summary>
        internal static void SweepUnhandled(ImportPlan plan, JObject dp)
        {
            var leftovers = dp.Properties()
                              .Where(p => !plan.ConsideredKeys.Contains(p.Name))
                              .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var p in leftovers)
            {
                plan.NotImported.Add($"{p.Name} = {FormatJTokenValue(p.Value)}    (no plugin equivalent)");
            }
        }

        /// <summary>
        /// Append a "key = value (reason)" line to plan.NotImported when the
        /// PitHouse key is present. Lets the user see the value they configured
        /// in PitHouse that we couldn't carry over, not just the field name.
        /// </summary>
        internal static void AddSkipped(ImportPlan plan, JObject dp, string key, string reason)
        {
            plan.ConsideredKeys.Add(key);
            var t = dp[key];
            if (t == null || t.Type == JTokenType.Null) return;
            plan.NotImported.Add($"{key} = {FormatJTokenValue(t)}    ({reason})");
        }

        internal static string FormatJTokenValue(JToken t)
        {
            switch (t.Type)
            {
                case JTokenType.Boolean: return ((bool)t) ? "true" : "false";
                case JTokenType.Integer: return ((long)t).ToString(System.Globalization.CultureInfo.InvariantCulture);
                case JTokenType.Float:   return ((double)t).ToString(System.Globalization.CultureInfo.InvariantCulture);
                case JTokenType.String:  return $"\"{(string?)t}\"";
                case JTokenType.Array:
                {
                    var arr = (JArray)t;
                    return $"[{arr.Count} entries]";
                }
                case JTokenType.Object:
                {
                    var obj = (JObject)t;
                    return $"{{{obj.Count} keys}}";
                }
                case JTokenType.Null: return "null";
                default: return t.ToString(Newtonsoft.Json.Formatting.None);
            }
        }

        /// <summary>
        /// Parse a "#rrggbb" string and return the packed-RGB int
        /// (R&lt;&lt;16 | G&lt;&lt;8 | B) used by MozaProfile color fields.
        /// </summary>
        private static int? ParseHexColor(string? hex)
        {
            if (string.IsNullOrEmpty(hex)) return null;
            var s = hex!.TrimStart('#');
            if (s.Length == 3)  // #rgb shorthand
                s = $"{s[0]}{s[0]}{s[1]}{s[1]}{s[2]}{s[2]}";
            if (s.Length != 6) return null;
            if (!int.TryParse(s, System.Globalization.NumberStyles.HexNumber,
                              System.Globalization.CultureInfo.InvariantCulture, out int rgb))
                return null;
            return rgb & 0xFFFFFF;
        }

        private static string FormatHexColor(int packed)
        {
            return $"#{(packed & 0xFFFFFF):x6}";
        }

        private static void AddHexColor(
            ImportPlan plan, JObject dp, string pithouseKey, string label,
            Func<int> getProfile, Action<int> setProfile)
        {
            plan.ConsideredKeys.Add(pithouseKey);
            var t = dp[pithouseKey];
            if (t == null || t.Type == JTokenType.Null) return;
            var hex = (string?)t;
            var parsed = ParseHexColor(hex);
            if (parsed == null) return;

            int newVal = parsed.Value;
            int oldRaw = getProfile();
            string oldDisplay = oldRaw < 0 ? "(unset)" : FormatHexColor(oldRaw);
            string newDisplay = FormatHexColor(newVal);
            plan.Diffs.Add(new FieldDiff(label, oldDisplay, newDisplay, oldRaw != newVal, () => setProfile(newVal)));
        }

        // ----- Helpers -----

        private static int? IntOrNull(JObject dp, string key)
        {
            var t = dp[key];
            if (t == null || t.Type == JTokenType.Null) return null;
            try { return Convert.ToInt32((double)t); } catch { return null; }
        }

        private static bool? BoolOrNull(JObject dp, string key)
        {
            var t = dp[key];
            if (t == null || t.Type == JTokenType.Null) return null;
            try { return (bool)t; } catch { return null; }
        }

        private static void AddInt(
            ImportPlan plan, JObject dp, string pithouseKey,
            string label, string unit,
            Func<int, int> presetToProfile,
            Func<int, int> profileToPreset,
            Func<int> getProfile, Action<int> setProfile)
        {
            plan.ConsideredKeys.Add(pithouseKey);
            var pithouse = IntOrNull(dp, pithouseKey);
            if (pithouse == null) return;

            int newVal = presetToProfile(pithouse.Value);
            int oldRaw = getProfile();
            string oldDisplay = oldRaw < 0
                ? "(unset)"
                : profileToPreset(oldRaw).ToString() + unit;
            string newDisplay = pithouse.Value.ToString() + unit;

            plan.Diffs.Add(new FieldDiff(label, oldDisplay, newDisplay, oldRaw != newVal, () => setProfile(newVal)));
        }

        /// <summary>
        /// Map a PitHouse half-degree rotation field (e.g. maximumSteeringAngle)
        /// onto a MozaProfile field that also stores half-degrees. The stored
        /// value is identical — both sides use raw half-degree units, so there
        /// is NO scaling on the way in (a divide here double-halves the lock,
        /// the bug this replaces). The diff is displayed to the user in full
        /// degrees (× 2), matching every other rotation surface in the plugin.
        /// </summary>
        private static void AddHalfDegrees(
            ImportPlan plan, JObject dp, string pithouseKey, string label,
            Func<int> getProfile, Action<int> setProfile)
        {
            plan.ConsideredKeys.Add(pithouseKey);
            var pithouse = IntOrNull(dp, pithouseKey);
            if (pithouse == null) return;

            int newRaw = pithouse.Value;               // identity — both store half-degrees
            int oldRaw = getProfile();
            string oldDisplay = oldRaw < 0 ? "(unset)" : (oldRaw * 2).ToString() + "°";
            string newDisplay = (newRaw * 2).ToString() + "°";
            plan.Diffs.Add(new FieldDiff(label, oldDisplay, newDisplay, oldRaw != newRaw, () => setProfile(newRaw)));
        }

        private static void AddScaledInt(
            ImportPlan plan, JObject dp, string pithouseKey,
            string label, string unit, int scale,
            Func<int> getProfile, Action<int> setProfile)
        {
            AddInt(plan, dp, pithouseKey, label, unit,
                   v => v * scale, v => v / scale,
                   getProfile, setProfile);
        }

        /// <summary>
        /// Map PitHouse constForceExtraMode (raw 0-100 wire value) onto
        /// MozaProfile.Interpolation with NO scaling — both store the raw wire
        /// value. Shown to the user divided by 10 (0-10), matching the
        /// interpolation slider (SettingsControl.xaml.cs). PitHouse stores this
        /// raw like maximumSteeringAngle, not as its 0-10 display value, so a
        /// ×10 here over-scales it 10× (the bug this replaces).
        /// </summary>
        private static void AddInterpolation(
            ImportPlan plan, JObject dp, string pithouseKey, string label,
            Func<int> getProfile, Action<int> setProfile)
        {
            plan.ConsideredKeys.Add(pithouseKey);
            var pithouse = IntOrNull(dp, pithouseKey);
            if (pithouse == null) return;

            int newRaw = pithouse.Value;                 // identity — both store raw 0-100
            int oldRaw = getProfile();
            string Disp(int raw) => ((int)Math.Round(raw / 10.0)).ToString();
            string oldDisplay = oldRaw < 0 ? "(unset)" : Disp(oldRaw);
            string newDisplay = Disp(newRaw);
            plan.Diffs.Add(new FieldDiff(label, oldDisplay, newDisplay, oldRaw != newRaw, () => setProfile(newRaw)));
        }

        private static void AddBoolToInt(
            ImportPlan plan, JObject dp, string pithouseKey,
            string label,
            Func<int> getProfile, Action<int> setProfile)
        {
            plan.ConsideredKeys.Add(pithouseKey);
            var b = BoolOrNull(dp, pithouseKey);
            if (b == null) return;

            int newVal = b.Value ? 1 : 0;
            int oldRaw = getProfile();
            string oldDisplay = oldRaw < 0 ? "(unset)" : (oldRaw != 0 ? "On" : "Off");
            string newDisplay = newVal != 0 ? "On" : "Off";
            // Any non-zero stored value is On, so compare the state, not the raw int.
            bool changed = oldRaw < 0 || (oldRaw != 0) != (newVal != 0);
            plan.Diffs.Add(new FieldDiff(label, oldDisplay, newDisplay, changed, () => setProfile(newVal)));
        }

        // ----- Wheelbase LFE helpers -----
        // A get does NOT create BaseLfe (so the "old" display reads "(unset)" when
        // the profile has never carried LFE settings); only the apply closure
        // lazily creates it, matching the profile-tier host-rendered convention.

        private static void AddLfeSwitch(
            ImportPlan plan, JObject dp, string key, string label,
            MozaProfile profile, Func<BaseLfeSettings, BaseLfeChannel> pick)
        {
            plan.ConsideredKeys.Add(key);
            var b = BoolOrNull(dp, key);
            if (b == null) return;
            bool newVal = b.Value;
            var cur = profile.BaseLfe != null ? pick(profile.BaseLfe) : null;
            string oldDisplay = cur == null ? "(unset)" : (cur.Enabled ? "On" : "Off");
            string newDisplay = newVal ? "On" : "Off";
            plan.Diffs.Add(new FieldDiff(label, oldDisplay, newDisplay, cur == null || cur.Enabled != newVal,
                () => pick(profile.BaseLfe ??= new BaseLfeSettings()).Enabled = newVal));
        }

        // Sets the channel's slider value. (Formulas are left at their defaults,
        // so on Engine the RPM-tracking frequency formula still wins over the
        // imported slider — the slider is the constant fallback.)
        private static void AddLfeInt(
            ImportPlan plan, JObject dp, string key, string label, string unit,
            int lo, int hi, MozaProfile profile,
            Func<BaseLfeSettings, BaseLfeChannel> pick, bool isFreq)
        {
            plan.ConsideredKeys.Add(key);
            var pithouse = IntOrNull(dp, key);
            if (pithouse == null) return;
            int clamped = Math.Max(lo, Math.Min(hi, pithouse.Value));
            var cur = profile.BaseLfe != null ? pick(profile.BaseLfe) : null;
            string oldDisplay = cur == null ? "(unset)"
                : ((isFreq ? (int)cur.Frequency : cur.Intensity).ToString() + unit);
            string newDisplay = clamped.ToString() + unit;
            bool changed = cur == null || (isFreq ? cur.Frequency != clamped : cur.Intensity != clamped);
            plan.Diffs.Add(new FieldDiff(label, oldDisplay, newDisplay, changed,
                () =>
                {
                    var e = pick(profile.BaseLfe ??= new BaseLfeSettings());
                    if (isFreq) e.Frequency = clamped; else e.Intensity = clamped;
                }));
        }

        private static void AddEqualizer(
            ImportPlan plan, JObject dp, string pithouseKey, string label,
            Func<int> getProfile, Action<int> setProfile)
        {
            plan.ConsideredKeys.Add(pithouseKey);
            var pithouse = IntOrNull(dp, pithouseKey);
            if (pithouse == null) return;

            int newVal = pithouse.Value;          // identity
            int oldRaw = getProfile();
            string oldDisplay = oldRaw <= -1000 ? "(unset)" : oldRaw.ToString();
            string newDisplay = newVal.ToString();
            plan.Diffs.Add(new FieldDiff(label, oldDisplay, newDisplay, oldRaw != newVal, () => setProfile(newVal)));
        }

        private static void AddGameGain(
            ImportPlan plan, JObject dp, string pithouseKey, string label,
            Func<int> getProfile, Action<int> setProfile)
        {
            plan.ConsideredKeys.Add(pithouseKey);
            var pithouse = IntOrNull(dp, pithouseKey);
            if (pithouse == null) return;

            int newVal = Math.Min(255, (int)Math.Round(2.55 * pithouse.Value));
            int oldRaw = getProfile();
            string oldDisplay = oldRaw < 0 ? "(unset)" : oldRaw.ToString();
            string newDisplay = newVal.ToString();
            plan.Diffs.Add(new FieldDiff(label, oldDisplay, newDisplay, oldRaw != newVal, () => setProfile(newVal)));
        }

        /// <summary>
        /// Decode the 12-char <c>forceFeedbackMaping</c> string, which is six
        /// interleaved (X,Y) pairs: index [0,1] is the origin, then points 1-5
        /// at [2,3]…[10,11]. We import the four adjustable X positions
        /// (x1..x4 at offsets [2,4,6,8]) and the five Y outputs (offsets
        /// [3,5,7,9,11]); point 5's X is fixed at input=100 (no x5 command).
        /// One combined diff row + apply closure writes all nine fields.
        /// </summary>
        private static void AddFfbCurve(ImportPlan plan, JObject dp, IBaseTabFields profile)
        {
            plan.ConsideredKeys.Add("forceFeedbackMaping");
            var t = dp["forceFeedbackMaping"];
            if (t == null || t.Type == JTokenType.Null) return;
            var s = (string?)t ?? "";
            if (s.Length < 12)
            {
                plan.NotImported.Add("forceFeedbackMaping (string too short to decode)");
                return;
            }

            int x1 = s[2], x2 = s[4], x3 = s[6], x4 = s[8];
            int y1 = s[3], y2 = s[5], y3 = s[7], y4 = s[9], y5 = s[11];

            string Old(int v) => v < 0 ? "?" : v.ToString();
            string oldDisplay =
                $"X {Old(profile.FfbCurveX1)}/{Old(profile.FfbCurveX2)}/{Old(profile.FfbCurveX3)}/{Old(profile.FfbCurveX4)}  " +
                $"Y {Old(profile.FfbCurveY1)}/{Old(profile.FfbCurveY2)}/{Old(profile.FfbCurveY3)}/{Old(profile.FfbCurveY4)}/{Old(profile.FfbCurveY5)}";
            string newDisplay = $"X {x1}/{x2}/{x3}/{x4}  Y {y1}/{y2}/{y3}/{y4}/{y5}";
            bool changed =
                profile.FfbCurveX1 != x1 || profile.FfbCurveX2 != x2 || profile.FfbCurveX3 != x3 || profile.FfbCurveX4 != x4 ||
                profile.FfbCurveY1 != y1 || profile.FfbCurveY2 != y2 || profile.FfbCurveY3 != y3 ||
                profile.FfbCurveY4 != y4 || profile.FfbCurveY5 != y5;

            plan.Diffs.Add(new FieldDiff("FFB Curve (X + Y points)",
                oldDisplay, newDisplay, changed,
                () =>
                {
                    profile.FfbCurveX1 = x1;
                    profile.FfbCurveX2 = x2;
                    profile.FfbCurveX3 = x3;
                    profile.FfbCurveX4 = x4;
                    profile.FfbCurveY1 = y1;
                    profile.FfbCurveY2 = y2;
                    profile.FfbCurveY3 = y3;
                    profile.FfbCurveY4 = y4;
                    profile.FfbCurveY5 = y5;
                }));
        }
    }
}
