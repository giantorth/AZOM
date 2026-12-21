using System;
using System.Collections.Generic;
using System.Linq;
using Azom.Devices.Haptics;

namespace Azom.Devices.MBooster
{
    /// <summary>
    /// Shared bounds for the Pedal Feel "Start/End of Travel (mm)" range
    /// slider — kept as named constants (rather than duplicated literals in
    /// both this file and the XAML control instance) since a mismatch
    /// between the two would let <see cref="MBoosterDeviceSettings"/>'s
    /// defaults land outside the slider's own allowed range.
    /// </summary>
    public static class MBoosterUiConstants
    {
        public const float TravelMinMm = 3.8f;
        public const float TravelMaxMm = 49.7f;
        public const float TravelMinGapMm = 3.8f;
        // Slider position shown while no Travel End is stored.
        public const float TravelDefaultEndMm = 35.9f;

        // Pedal Feel Max Force/Deadzone bounds follow the pedal's HARDWARE,
        // not the role assigned to it. Any mBooster pedal can be set to
        // throttle / brake / clutch, and an ACTIVE (motorized, load-cell)
        // pedal is the same hardware whichever role it holds — so scoping
        // these by role capped a real load cell at a light spring's ceiling
        // the moment it was assigned throttle or clutch. A passive pedal is
        // lighter hardware, so it keeps its own narrower pair — but one pair,
        // not one per role (Deadzone used to be 5kg throttle / 8kg clutch /
        // 37kg brake; the passive ceiling is now the wider 8kg for any role).
        // Resolve through <see cref="ForceRanges"/> so the slider bounds and
        // the stored-value clamp can never disagree.
        //
        // Active Max Force spans the wire's whole 0-200kg scale. Pit House's UI
        // floors it at 24kg (the low end of the max-force-24-75-128-166-200
        // .pcapng sweep) and the plugin mirrored that, which clamped every
        // lighter setting back up to 24 on load (bugs ARE6993X / QQS3MVDS /
        // 883ZQBFH) — a UI limit, not a hardware one. Deadzone tops out at
        // Pit House's 37kg.
        public const float ActiveMaxForceMinKg = 0f;
        public const float ActiveMaxForceMaxKg = 200f;
        public const float ActiveDeadzoneMinKg = 0f;
        public const float ActiveDeadzoneMaxKg = 37f;
        public const float PassiveMaxForceMinKg = 4f;
        public const float PassiveMaxForceMaxKg = 20f;
        public const float PassiveDeadzoneMinKg = 0f;
        public const float PassiveDeadzoneMaxKg = 8f;
        // Deadzone is kept to 0.01 kg (the wire steps 200/65536 ≈ 0.003 kg);
        // its box shows 0.1.
        public const int DeadzoneDecimals = 2;

        /// <summary>
        /// Max Force / Deadzone bounds for one pedal. Active/passive is the
        /// ONLY input: the role a pedal is assigned has no bearing on what its
        /// hardware can do. Callers that don't yet know the verdict pass true —
        /// the wider range never clamps a real value away.
        /// </summary>
        public static void ForceRanges(bool motorized,
            out float maxForceMin, out float maxForceMax,
            out float deadzoneMin, out float deadzoneMax)
        {
            maxForceMin = motorized ? ActiveMaxForceMinKg : PassiveMaxForceMinKg;
            maxForceMax = motorized ? ActiveMaxForceMaxKg : PassiveMaxForceMaxKg;
            deadzoneMin = motorized ? ActiveDeadzoneMinKg : PassiveDeadzoneMinKg;
            deadzoneMax = motorized ? ActiveDeadzoneMaxKg : PassiveDeadzoneMaxKg;
        }

        // Engine Vibration's hardware-safe frequency range. No longer a
        // user-facing slider bound — Engine's frequency is telemetry-derived
        // (see MBoosterEffectWorker.UpdateEngineRequest); these clamp the
        // computed value, and EngineFreqMaxHz doubles as the frequency
        // reached exactly at redline (MBoosterEffectWorker.EngineRedlineFreqHz).
        public const float EngineFreqMinHz = 60f;
        public const float EngineFreqMaxHz = 200f;

        // ABS's fixed frequency slider bounds — same field, different range.
        public const float AbsFreqMinHz = 5f;
        public const float AbsFreqMaxHz = 30f;

        // Traction Control's fixed frequency slider bounds — same field as
        // ABS's, wider range.
        public const float TractionControlFreqMinHz = 10f;
        public const float TractionControlFreqMaxHz = 100f;
        public const int TractionControlFreqDefaultHz = 22;
        // Ripple depth Traction Control plays at; it has no Smoothness slider.
        public const double TractionControlSmoothness01 = 1.0;

        // Wheel Spin's fixed frequency slider bounds — confirmed range,
        // narrower than Traction Control's/Gear Shift's.
        public const float WheelSpinFreqMinHz = 30f;
        public const float WheelSpinFreqMaxHz = 80f;

        // Gear Shift's fixed frequency slider bounds — confirmed range.
        public const float GearShiftFreqMinHz = 20f;
        public const float GearShiftFreqMaxHz = 100f;

        // Gear Shift's Debounce (ms) slider bounds — same range/step as the
        // wheelbase's own GearshiftDebounceSlider (UI\SettingsControl.xaml).
        public const float GearShiftDebounceMinMs = 0f;
        public const float GearShiftDebounceMaxMs = 1000f;

        // Lockup's fixed frequency slider bounds — same field, different range.
        public const float LockupFreqMinHz = 10f;
        public const float LockupFreqMaxHz = 100f;

        // Threshold's fixed frequency slider bounds — same field, different range.
        public const float ThresholdFreqMinHz = 5f;
        public const float ThresholdFreqMaxHz = 100f;

        // Threshold's Trigger Input Level slider bounds. See
        // MBoosterEffectSettings.TriggerLevelPct.
        public const float ThresholdTriggerMinPct = 50f;
        public const float ThresholdTriggerMaxPct = 100f;

        // Bite Point's (Clutch-only) fixed frequency slider bounds — wider/
        // lower than Threshold's, reaching down into a slower, more
        // distinct pulse range.
        public const float BitePointFreqMinHz = 2f;
        public const float BitePointFreqMaxHz = 100f;

        // Bite Point's Trigger Input Level slider bounds — full 0-100%
        // range, unlike Threshold's 50-100%: a clutch's bite point can sit
        // anywhere across the pedal's travel depending on the car. See
        // MBoosterEffectWorker.UpdateBitePointRequest.
        public const float BitePointTriggerMinPct = 0f;
        public const float BitePointTriggerMaxPct = 100f;

        // Bite Point's Width slider bounds: clutch travel (%) either side of
        // the bite point that triggers the pulse (MBoosterBitePointTrigger).
        public const int BitePointWidthMinPct = 1;
        public const int BitePointWidthMaxPct = 25;
        public const int BitePointWidthDefaultPct = 5;

        // Bite Point's pulse length bounds (MBoosterBitePointTrigger): at
        // least Min even when the clutch passes straight through the zone, at
        // most Max even when it rests there.
        public const int BitePointMinLengthMinMs = 0;
        public const int BitePointMinLengthMaxMs = 1000;
        public const int BitePointMinLengthDefaultMs = 100;
        public const int BitePointMaxLengthMinMs = 100;
        public const int BitePointMaxLengthMaxMs = 10000;
        public const int BitePointMaxLengthDefaultMs = 1500;

        // Bite Point's Pulse rate slider bounds: how fast the Smoothness ripple
        // throbs. 25 Hz is the most a 50 Hz motor stream can carry; 0 is steady.
        public const int BitePointPulseRateMinHz = 0;
        public const int BitePointPulseRateMaxHz = 25;
        public const int BitePointPulseRateDefaultHz = 10;

        // Automatic bite point (MBoosterAutoBiteCurve): the peak's half-width
        // in pedal travel (%), and the force before it, after it and at the end
        // of travel (% of the Deadzone→Max Force span).
        public const int AutoBiteWidthMinPct = 2;
        public const int AutoBiteWidthMaxPct = 25;
        public const int AutoBiteWidthDefaultPct = 8;
        public const int AutoBiteBeforeDefaultPct = 50;
        public const int AutoBiteAfterDefaultPct = 40;
        public const int AutoBiteEndDefaultPct = 40;
        // Manual's bite point (travel %) when picked with no calibrated one to start from.
        public const int AutoBiteManualDefaultPct = 50;

        /// <summary>
        /// The ripple rate a Bite Point with no Pulse rate set plays: before the
        /// setting existed the ripple ran at the tone frequency but was only
        /// sampled every 20 ms, so it played the beat against 50 Hz (40 Hz → -10).
        /// Signed, so untouched profiles reproduce that output exactly.
        /// </summary>
        public static double BitePointLegacyPulseRateHz(double toneHz) =>
            toneHz - 50.0 * Math.Round(toneHz / 50.0);

        // Top of Bite Point's Engine RPM tone: Engine's hardware-safe top on the same wire frame.
        public const float BitePointRpmFreqMaxHz = EngineFreqMaxHz;

        // Bite Point's RPM fraction bounds: the share (%) of the engine's
        // revolutions per second its Engine RPM tone plays.
        public const int BitePointRpmFractionMinPct = 1;
        public const int BitePointRpmFractionMaxPct = 100;
        public const int BitePointRpmFractionDefaultPct = 100;

        /// <summary>
        /// A Bite Point's tone, unclamped: with Engine RPM <paramref name="rpmFractionPct"/>
        /// of the engine's revolutions per second while it runs, else <paramref name="fixedHz"/>.
        /// </summary>
        public static double BitePointToneHz(MBoosterBitePointFrequencyMode mode, double fixedHz, double rpm, int rpmFractionPct)
        {
            if (mode != MBoosterBitePointFrequencyMode.EngineRpm || !(rpm >= EngineVibrationMath.EngineOffRpm)) return fixedHz;
            int pct = Math.Max(BitePointRpmFractionMinPct, Math.Min(BitePointRpmFractionMaxPct, rpmFractionPct));
            return EngineVibrationMath.RevolutionsPerSecond(rpm) * pct / 100.0;
        }

        // Brake Fade's Onset / Maximum Fade Temperature bounds, °C
        // (MBoosterTelemetrySnapshot.BrakeTempC's unit) — see
        // MBoosterEffectSettings.BrakeFadeOnsetC/BrakeFadeFullC. Fade
        // temperatures vary hugely by pad compound (road ~300C, race 600C+,
        // carbon past 1000C). The floor is ~450°F (446°F). The two keep at
        // least MinGap apart.
        public const float BrakeFadeTempMinC = 230f;
        public const float BrakeFadeTempMaxC = 1200f;
        public const float BrakeFadeTempMinGapC = 10f;
        // Onset → full fade span before Maximum Fade Temperature existed; a
        // profile that never set it keeps this span.
        public const float BrakeFadeLegacySpanC = 200f;

        // Brake Fade's Added Travel slider, arc mm added to End of Travel at
        // full fade. Max is the most the cap below leaves room for: the
        // shortest End of Travel (TravelMinMm + TravelMinGapMm) up to
        // BrakeFadeMaxTravelEndMm, floored to 0.1.
        public const float BrakeFadeAddedTravelMinMm = 0f;
        public static readonly double BrakeFadeAddedTravelMaxMm =
            Math.Floor((MBoosterTravelArc.ArcMm(BrakeFadeMaxTravelEndMm) - MBoosterTravelArc.ArcMm(TravelMinMm + TravelMinGapMm)) * 10) / 10;
        public const float BrakeFadeAddedTravelDefaultMm = 10f;

        // Brake Fade's Added Max Threshold, % of the pedal's Max Threshold
        // added at full fade. Its top is whatever reaches BrakeFadeMaxThresholdKg
        // (MBoosterBrakeFade.AddedThresholdMaxPct); this one while the base is unknown.
        public const int BrakeFadeAddedThresholdMinPct = 0;
        public const int BrakeFadeAddedThresholdUnknownMaxPct = 100;
        public const int BrakeFadeAddedThresholdDefaultPct = 50;

        // Brake Fade's Update Rate: seconds between its pedal write rounds
        // (both registers are EEPROM).
        public const int BrakeFadeUpdateMinSec = 10;
        public const int BrakeFadeUpdateMaxSec = 120;
        public const int BrakeFadeUpdateDefaultSec = 15;

        // Brake Fade's hard cap on the Travel End (screw mm) it's allowed to
        // push the pedal to — deliberately BELOW TravelMaxMm (49.7), per
        // explicit user instruction, not derived from any capture/spec. See
        // MBoosterBrakeFade.TravelEndMm.
        public const float BrakeFadeMaxTravelEndMm = 47.9f;

        // Brake Fade's hard cap on Max Threshold (kg) — the full scale of
        // MaxThresholdKg's wire encoding (EncodeThresholdKg's
        // "raw = kg * 65536 / 200"). See MBoosterBrakeFade.ThresholdKg.
        public const float BrakeFadeMaxThresholdKg = 200f;

        // Custom (NCalc) effects — user-defined vibration effects driven by
        // an arbitrary SimHub property/formula rather than a fixed protocol
        // telemetry mapping. Wire transport reuses the verified Engine
        // (effect type 4) frame shape/ParamK — see MBoosterEffectWorker
        // .ProcessCustomEffect — so the frequency range matches Engine's.
        public const float CustomEffectFreqMinHz = 5f;
        public const float CustomEffectFreqMaxHz = 200f;

        // G-Force (Inertial Pedal Feel) — Max Pedal Travel slider bounds,
        // matching Pit House's own "Max Pedal Travelment" control exactly
        // (0-15mm — reverse-engineered from capture, see
        // MozaMBoosterProtocol.BuildGForceFrame). This is also the wire
        // protocol's fixed full-scale denominator: the encoded travel
        // fraction is always relative to 15mm, not to some other range.
        public const float GForceMaxTravelMinMm = 0f;
        public const float GForceMaxTravelMaxMm = 15f;
        // The slider's top: the screw max as Pit House shows it, in pedal-face arc mm (19.4).
        public static readonly double GForceMaxTravelMaxArcMm = MBoosterTravelArc.ShownArcMm(GForceMaxTravelMaxMm);

        // G-Force's Response Speed slider bounds, matching Pit House's own
        // control exactly (0-100%). Sent to the firmware every frame — it's
        // not host-side smoothing, the device itself ramps toward the
        // commanded offset at this rate.
        public const float GForceResponseSpeedMinPct = 0f;
        public const float GForceResponseSpeedMaxPct = 100f;

        // Segmented Damping — divider bounds per Pit House's own UI (each
        // divider has its OWN independent min/max, unlike a plain dual-
        // thumb range): Divider1 stays within [10, 80], Divider2 within
        // [20, 90], and the two may never be adjusted within 10% of each
        // other. Shared by both "When Pressed" and "When Released" (each
        // has its own independent pair of dividers, same bounds). See
        // MozaControls.MozaSegmentedBarEditor and
        // docs/protocol/devices/mbooster.md "Segmented Damping".
        public const double SegDampDivider1MinPct = 10.0;
        public const double SegDampDivider1MaxPct = 80.0;
        public const double SegDampDivider2MinPct = 20.0;
        public const double SegDampDivider2MaxPct = 90.0;
        public const double SegDampDividerMinGapPct = 10.0;

        // Factory defaults, reverse-engineered from a recurring untouched
        // baseline across multiple independent captures (5+ sessions each
        // for Pressed and Released) — used as the fallback whenever a
        // MBoosterSegmentedDampingSettings field is still the -1 "not set"
        // sentinel, so a fresh profile displays a sensible starting layout
        // without writing anything until the user actually drags a control.
        public const float SegDampDivider1PressedDefaultPct = 33f;
        public const float SegDampDivider2PressedDefaultPct = 67f;
        public const float SegDampDivider1ReleasedDefaultPct = 20f;
        public const float SegDampDivider2ReleasedDefaultPct = 70f;
        public const float SegDampSegDefaultPct = 0f;

        // SimInputMappingNodeCount is the retired host-side output curve's
        // node count (CurveY/CurveX), kept for the migrations that read it;
        // the output curve is now HardwareCurveY. Pedal Feel (InputCurveY)
        // is a REAL hardware write, populating
        // mbooster-brake-feelcurve-1..6 (cmdId 0xAB selectors 0x08-0x0D) —
        // see MozaMBoosterRegistry.ComputeFeelCurveY and
        // MBoosterDeviceController.PushFeelCurveResync. See
        // docs/protocol/devices/mbooster.md "Sim Input Mapping" / "Pedal Feel".
        // Pedal Feel's 6 draggable nodes sit between the (0,0) Deadzone point
        // and the last point at X=100 (InputCurveEndY) — 8 points on the
        // graph, matching selectors 0x07-0x0E one for one.
        public const int SimInputMappingNodeCount = 6;
        public const int PedalFeelNodeCount = 6;

        // Decimal places Pedal Feel Y percentages (InputCurveY/EndY) are kept
        // to. Whole percents were 2kg steps on a 200kg span, so Shift's 5kg
        // snap couldn't land (145kg = 72.5%).
        public const int PedalFeelYDecimals = 2;

        // Least output-curve range (Max - Min), %: Pit House stopped the
        // start point at 90 against an end at 100, and the end at 10 against
        // a start at 0. MozaCurveEditor.MinEndpointGap's default matches.
        public const int OutputCurveMinRangePct = 10;

        // Output curve y1..y5 of Pit House's Linear preset.
        public static readonly float[] LinearOutputCurve = { 20, 40, 60, 80, 100 };
    }

    /// <summary>
    /// User-assigned role for a single mBooster's analog pedal axis. The HID
    /// reader routes the device's position into <c>MozaData.{Throttle,Brake,Clutch}Position</c>
    /// based on this setting. <see cref="Disabled"/> means the device's position
    /// is ignored entirely (motor effects can still fire).
    /// </summary>
    public enum MBoosterRole
    {
        Disabled = 0,
        Throttle = 1,
        Brake    = 2,
        Clutch   = 3,
    }

    /// <summary>
    /// The built-in sustained Test toggles an mBooster effect worker can run,
    /// one bit each so <see cref="MBoosterDeviceController.StopAllTests"/>
    /// clears every one at once. Custom effects' tests are keyed by effect id
    /// instead (unbounded count). Brake Fade is lane-wide — see
    /// <see cref="MBoosterDeviceController.SetTestActive"/>.
    /// </summary>
    [Flags]
    public enum MBoosterTestEffect
    {
        None            = 0,
        Engine          = 1 << 0,
        Abs             = 1 << 1,
        TractionControl = 1 << 2,
        WheelSpin       = 1 << 3,
        GearShift       = 1 << 4,
        RoadTexture     = 1 << 5,
        Lockup          = 1 << 6,
        Threshold       = 1 << 7,
        BitePoint       = 1 << 8,
        GForce          = 1 << 9,
        BrakeFade       = 1 << 10,
    }

    /// <summary>Where a Bite Point's tone comes from, on the plugin tab and in the ShakeIt effect.</summary>
    public enum MBoosterBitePointFrequencyMode
    {
        // The set Frequency.
        Fixed,
        // A share of the engine's revolutions per second while it runs, else the set Frequency.
        EngineRpm,
    }

    /// <summary>
    /// Per-effect knobs the user can tweak. Originally frequency was computed
    /// at runtime per protocol note § 4 telemetry pseudocode with only
    /// enable + intensity surfaced in the UI — ABS, Lockup, and Threshold
    /// have since been rebuilt with a fixed, user-set Frequency slider
    /// instead (see <see cref="FrequencyHz"/>). Engine went the other way:
    /// it briefly had a fixed slider too, but has been reverted to a
    /// telemetry-derived (RPM/redline) frequency to match AB9's parametric
    /// engine-vibration model — see MBoosterEffectWorker.UpdateEngineRequest;
    /// its FrequencyHz is unused. Each effect's user 0..100 % Intensity maps
    /// to scale 0..ScaleMax at apply time (protocol note § 4 suggested
    /// defaults: ABS / Threshold = 0.10, Lockup = 0.15, Engine = 0.10 —
    /// engine runs continuously and would dominate the others without this
    /// cap). The caps live on <c>MBoosterEffectWorker</c>.
    /// </summary>
    public sealed class MBoosterEffectSettings
    {
        public bool Enabled { get; set; } = false;
        public int IntensityPct { get; set; } = 50; // 0..100

        // Fixed vibration frequency, in Hz. Consumed by ABS (5-30Hz), Lockup
        // (10-100Hz), Threshold (5-100Hz), and Bite Point (2-100Hz) — see
        // MBoosterUiConstants for each effect's *FreqMinHz/MaxHz bounds. All
        // four used to derive their frequency from telemetry (Engine: RPM;
        // ABS: activation depth; Lockup/Threshold: brake position);
        // ABS/Lockup/Threshold's mappings were replaced with this user-set
        // fixed value as each was rebuilt; Bite Point (Clutch-only) was
        // built fixed-frequency from the start. Engine has since reverted
        // to its original RPM-derived model (see
        // MBoosterEffectWorker.UpdateEngineRequest) — this field is unused
        // for Engine, kept only so older saved profiles still deserialize.
        public float FrequencyHz { get; set; } = 100;

        // Pulse modulation depth, ABS and Bite Point (Clutch-only), 0..100.
        // Controls the depth of the sine ripple in
        // MBoosterEffectSynthesizer.SynthesizeAbs/SynthesizeBitePoint (same
        // formula, separate functions): 100 (default) reproduces the exact
        // original verified formula (0.9 + 0.1*sin, depth 0.1 — "do not
        // modify without verifying against the protocol document"); 0
        // widens it to a full 0..1 swing (0.5 + 0.5*sin, matching Engine's
        // shape) for a sharper, choppier pulse. Values between are a
        // host-side interpolation, not from the protocol note. Default 100
        // preserves pre-existing behavior for profiles that predate this
        // slider.
        public int SmoothnessPct { get; set; } = 100;

        // Road Texture-only, 0..100 — a second, purely host-side multiplier
        // on top of IntensityPct (see MBoosterEffectWorker
        // .ProcessRoadTextureEffect: effectiveIntensityPct is scaled by
        // GainPct/100 after the bump-envelope scaling). Added because users
        // found the bump/kerb pulse too strong even after turning
        // IntensityPct down, since Intensity alone only spans the same
        // 0..100 range the envelope already modulates. Default 100 (no
        // attenuation) preserves pre-existing behavior for profiles that
        // predate this slider.
        public int GainPct { get; set; } = 100;

        // Threshold: 50..100 (MBoosterUiConstants.ThresholdTriggerMinPct/
        // MaxPct) — the brake position (%) at which the rising-edge trigger
        // fires (fires as brake pressure INCREASES past this level), with a
        // fixed 30-point hysteresis gap before it re-arms. Default 60 exactly
        // reproduces Threshold's original verified trigger point. See
        // MBoosterEffectWorker.UpdateThresholdRequest.
        // Bite Point (Clutch-only): 0..100 (BitePointTriggerMinPct/MaxPct) —
        // the fallback bite point when no calibration is used; the pulse plays
        // within BitePointWidthPct of it (MBoosterBitePointTrigger).
        public int TriggerLevelPct { get; set; } = 60;

        // Bite Point-only: trigger at the current game's calibrated bite point
        // when one exists, else at TriggerLevelPct (the fallback).
        public bool UseCalibratedBitePoint { get; set; } = true;

        // Bite Point-only: clutch travel (%) either side of the bite point that
        // triggers the pulse (MBoosterUiConstants.BitePointWidthMinPct/MaxPct).
        public int BitePointWidthPct { get; set; } = MBoosterUiConstants.BitePointWidthDefaultPct;

        // Bite Point-only: shortest and longest pulse, ms
        // (MBoosterUiConstants.BitePointMin/MaxLength*; see MBoosterBitePointTrigger).
        public int BitePointMinLengthMs { get; set; } = MBoosterUiConstants.BitePointMinLengthDefaultMs;
        public int BitePointMaxLengthMs { get; set; } = MBoosterUiConstants.BitePointMaxLengthDefaultMs;

        // Bite Point-only: fire ahead of a fast clutch after a touch
        // (MBoosterBitePointTrigger).
        public bool BitePointPredict { get; set; }

        // Bite Point-only: Smoothness ripple rate, Hz (MBoosterUiConstants
        // .BitePointPulseRateMinHz/MaxHz). Null = never set: derived from
        // FrequencyHz the way the ripple always played
        // (MBoosterUiConstants.BitePointLegacyPulseRateHz).
        public float? BitePointPulseRateHz { get; set; }

        // Bite Point-only: fire passing the bite point pressing, releasing or
        // both (MBoosterBitePointTrigger).
        public MBoosterBitePointDirection BitePointDirection { get; set; } = MBoosterBitePointDirection.Both;

        // Bite Point-only: the tone is FrequencyHz, or follows the engine at
        // BitePointRpmFractionPct of its revolutions per second
        // (MBoosterUiConstants.BitePointToneHz).
        public MBoosterBitePointFrequencyMode BitePointFrequencyMode { get; set; }
        public int BitePointRpmFractionPct { get; set; } = MBoosterUiConstants.BitePointRpmFractionDefaultPct;

        // Threshold-only, 0..100 — how much the pulse fades after its
        // initial burst. Generalizes MBoosterEffectSynthesizer
        // .SynthesizeThreshold's fixed "20ms full + 120ms @ 80% + 60ms gap"
        // envelope: sustain level = 1 - decay/100, so 20 (default) exactly
        // reproduces the original verified 80% sustain; 0 sustains at full
        // strength for the whole 120ms (barely decays), 100 drops to
        // silence immediately after the burst (a short, sharp tick).
        public int DecayPct { get; set; } = 20;

        // Brake Fade-only, °C (MBoosterUiConstants.BrakeFadeTempMinC/MaxC):
        // fade starts at BrakeFadeOnsetC and is full at BrakeFadeFullC, against
        // MBoosterTelemetrySnapshot.BrakeTempC. Null BrakeFadeFullC = never set:
        // Onset + BrakeFadeLegacySpanC (MBoosterBrakeFade.FullC).
        public float BrakeFadeOnsetC { get; set; } = 550f;
        public float? BrakeFadeFullC { get; set; }

        // Brake Fade-only, at full fade: arc mm added to the pedal's End of
        // Travel, and % of its Max Threshold added (MBoosterUiConstants
        // .BrakeFadeAddedTravel*/BrakeFadeAddedThreshold*; MBoosterBrakeFade).
        public float BrakeFadeAddedTravelMm { get; set; } = MBoosterUiConstants.BrakeFadeAddedTravelDefaultMm;
        public int BrakeFadeAddedThresholdPct { get; set; } = MBoosterUiConstants.BrakeFadeAddedThresholdDefaultPct;

        // Brake Fade-only: the brake temperature's source, a SimHub property or
        // formula (bare path, NCalc or js:) read in SimHub's temperature unit;
        // null/empty = MBoosterBrakeFade.SourceProperty.
        public string? BrakeFadeSourceFormula { get; set; }

        // Brake Fade-only: seconds between its pedal write rounds
        // (MBoosterUiConstants.BrakeFadeUpdate*; MBoosterBrakeFade.UpdateIntervalSec).
        public int BrakeFadeUpdateSec { get; set; } = MBoosterUiConstants.BrakeFadeUpdateDefaultSec;

        // Gear Shift-only — whether a shift landing in Neutral still fires
        // the pulse. Off by default: an H-pattern shift produces two
        // transitions (e.g. "1"->"N"->"2"), and the engagement bump into
        // the new gear is normally what's wanted, not a buzz on the
        // intermediate neutral pass-through. Same default/rationale as the
        // wheelbase's own GearshiftVibrateOnNeutral profile setting. See
        // MBoosterEffectWorker.UpdateGearShiftRequest.
        public bool VibrateOnNeutral { get; set; } = false;

        // Gear Shift-only, milliseconds (MBoosterUiConstants
        // .GearShiftDebounceMinMs/MaxMs) — minimum time between fired
        // pulses, absorbing an H-pattern's double transition (gear->N->gear)
        // so that one physical shift doesn't fire twice. Default 500
        // matches the wheelbase's own GearshiftDebounceMs default.
        public int DebounceMs { get; set; } = 500;

        // G-Force-only, screw mm (MBoosterUiConstants.GForceMaxTravelMinMm/MaxMm)
        // — how far the pedal pushes at 100% commanded G; the slider shows it
        // in pedal-face arc mm, as Pit House does. Sent every frame as a
        // fraction of the wire's fixed 15mm full scale — see
        // MBoosterEffectWorker.ProcessGForceEffect and
        // MozaMBoosterProtocol.BuildGForceFrame.
        public float MaxTravelMm { get; set; } = 10f;

        // G-Force-only (Experimental), 0..100 (MBoosterUiConstants
        // .GForceResponseSpeedMinPct/MaxPct) — how fast the firmware ramps
        // the pedal toward the newly commanded offset, matching Pit House's
        // own "Response Speed" slider exactly. Unlike every other
        // Intensity/Frequency knob this isn't host-side shaping — the raw
        // percentage is sent straight to the device every frame.
        public int ResponseSpeedPct { get; set; } = 50;

        public MBoosterEffectSettings Clone() =>
            new MBoosterEffectSettings
            {
                Enabled = Enabled,
                IntensityPct = IntensityPct,
                FrequencyHz = FrequencyHz,
                SmoothnessPct = SmoothnessPct,
                GainPct = GainPct,
                TriggerLevelPct = TriggerLevelPct,
                UseCalibratedBitePoint = UseCalibratedBitePoint,
                BitePointWidthPct = BitePointWidthPct,
                BitePointMinLengthMs = BitePointMinLengthMs,
                BitePointMaxLengthMs = BitePointMaxLengthMs,
                BitePointPredict = BitePointPredict,
                BitePointPulseRateHz = BitePointPulseRateHz,
                BitePointDirection = BitePointDirection,
                BitePointFrequencyMode = BitePointFrequencyMode,
                BitePointRpmFractionPct = BitePointRpmFractionPct,
                DecayPct = DecayPct,
                BrakeFadeOnsetC = BrakeFadeOnsetC,
                BrakeFadeFullC = BrakeFadeFullC,
                BrakeFadeAddedTravelMm = BrakeFadeAddedTravelMm,
                BrakeFadeAddedThresholdPct = BrakeFadeAddedThresholdPct,
                BrakeFadeSourceFormula = BrakeFadeSourceFormula,
                BrakeFadeUpdateSec = BrakeFadeUpdateSec,
                VibrateOnNeutral = VibrateOnNeutral,
                DebounceMs = DebounceMs,
                MaxTravelMm = MaxTravelMm,
                ResponseSpeedPct = ResponseSpeedPct,
            };
    }

    /// <summary>
    /// Segmented Damping (Pedal Feel) — Pit House's "simulate a damping
    /// force independent of in-game output, dividing pedal travel into
    /// multiple segments with adjustable range and its own natural
    /// damping" feature. Reverse-engineered from real Pit House USB
    /// captures (see docs/protocol/devices/mbooster.md "Segmented
    /// Damping"): ONE wire command (cmdId 0xB7) carries the ENTIRE
    /// feature's state — both the "When Pressed" and "When Released"
    /// curves — as 10 fields in a fixed order, sent as a whole snapshot
    /// on every edit to any one of them (see
    /// MozaMBoosterProtocol.BuildSegmentedDampingFrame). Both "When
    /// Pressed" and "When Released" have their own UI plot; unset fields
    /// fall back to Pit House's own factory defaults (reverse-engineered
    /// from a recurring untouched baseline across multiple captures)
    /// until the user actually edits them.
    /// -1 = "not yet set / no override", same sentinel convention as
    /// EndstopFrontStiffness/NaturalFrictionPct — a fresh profile writes
    /// nothing until the user actually drags a divider or segment.
    /// </summary>
    public sealed class MBoosterSegmentedDampingSettings
    {
        // Two dividers split 0-100% pedal travel into 3 segments. Bounds
        // and the 10% minimum gap between them are Pit House's own
        // (MBoosterUiConstants.SegDampDivider1Min/Max etc.) — Divider1 and
        // Divider2 are independent from their *Released counterparts
        // below (confirmed from capture: dragging one pair's dividers
        // never changed the other pair's wire field).
        public float Divider1Pressed { get; set; } = -1;
        public float Divider2Pressed { get; set; } = -1;
        // Damping amount (0-100%) applied within each of the 3 segments
        // while the pedal is being pressed.
        public float Seg1Pressed { get; set; } = -1;
        public float Seg2Pressed { get; set; } = -1;
        public float Seg3Pressed { get; set; } = -1;

        // "When Released" — same shape, own UI plot (see class summary).
        public float Divider1Released { get; set; } = -1;
        public float Divider2Released { get; set; } = -1;
        public float Seg1Released { get; set; } = -1;
        public float Seg2Released { get; set; } = -1;
        public float Seg3Released { get; set; } = -1;

        // Master on/off for the whole feature. Off is a software-side
        // convention, not a separate wire command: it sends the same
        // BuildSegmentedDampingFrame with all six segment-damping fields
        // forced to 0% (dividers left as-is — they're inert once every
        // segment damps at 0%). Defaults true so untouched profiles match
        // Pit House's own factory-enabled state.
        public bool DampingEnabled { get; set; } = true;

        public MBoosterSegmentedDampingSettings Clone() =>
            new MBoosterSegmentedDampingSettings
            {
                Divider1Pressed = Divider1Pressed,
                Divider2Pressed = Divider2Pressed,
                Seg1Pressed = Seg1Pressed,
                Seg2Pressed = Seg2Pressed,
                Seg3Pressed = Seg3Pressed,
                Divider1Released = Divider1Released,
                Divider2Released = Divider2Released,
                Seg1Released = Seg1Released,
                Seg2Released = Seg2Released,
                Seg3Released = Seg3Released,
                DampingEnabled = DampingEnabled,
            };
    }

    /// <summary>
    /// One user-created, formula-driven vibration effect (Experimental —
    /// see docs/protocol/devices/mbooster.md "Custom Effects"). Unlike the
    /// five built-in effects, there is no protocol-verified wire effect
    /// type for arbitrary user content, so the worker transmits these using
    /// the already-verified Engine (effect type 4) frame shape — see
    /// MBoosterEffectWorker.ProcessCustomEffect. <see cref="Formula"/> is
    /// evaluated once per tick via the same SimHub NCalc engine the
    /// telemetry channel-mapper uses (Telemetry/NCalcExpressionEvaluator.cs)
    /// — either a bare SimHub property path (e.g. <c>SpeedKmh</c>) or a full
    /// <c>[prop]</c> NCalc formula.
    /// </summary>
    public sealed class MBoosterCustomEffect
    {
        // Stable identity for the worker's per-effect synthesis state and
        // for matching a UI row back to its model after a list edit —
        // independent of list order/Name so renaming or reordering never
        // loses in-progress vibration state.
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        public string Name { get; set; } = "Custom Effect";
        public bool Enabled { get; set; } = false;

        // A SimHub property path or NCalc formula — see
        // Telemetry/NCalcExpressionEvaluator.LooksLikeExpression.
        public string Formula { get; set; } = "";

        // Optional trigger gate: when true, the effect vibrates at a fixed
        // Intensity whenever Formula's value is >= Threshold (a pulse-style
        // trigger, like the built-in Threshold/Lockup effects). When false,
        // Formula's value (clamped 0..1) directly scales Intensity every
        // tick instead (a continuous, proportional effect, like Engine).
        // The user's formula is responsible for producing a sensible range
        // for whichever mode they pick.
        public bool ThresholdEnabled { get; set; } = false;
        public double Threshold { get; set; } = 50;

        public float FrequencyHz { get; set; } = 50;
        public int IntensityPct { get; set; } = 50; // 0..100

        public MBoosterCustomEffect Clone() =>
            new MBoosterCustomEffect
            {
                Id = Id,
                Name = Name,
                Enabled = Enabled,
                Formula = Formula,
                ThresholdEnabled = ThresholdEnabled,
                Threshold = Threshold,
                FrequencyHz = FrequencyHz,
                IntensityPct = IntensityPct,
            };
    }

    /// <summary>
    /// The per-pedal VIBRATION-motor effect settings the effect worker reads.
    /// Both <see cref="MBoosterDeviceSettings"/> (the master pedal / device 0x12)
    /// and <see cref="MBoosterPedalSettings"/> (each chained pedal at 0x1d/0x1e)
    /// implement this, so ONE effect worker per motor device can run the same
    /// effect code against whichever pedal it drives — configured effects are
    /// sent to the device id the pedal belongs to. Brake Fade is deliberately
    /// NOT here: it rewrites the brake's hardware calibration rather than driving
    /// a motor, so it stays per-lane on the primary worker.
    /// </summary>
    public interface IMBoosterEffects
    {
        MBoosterEffectSettings Abs { get; set; }
        MBoosterEffectSettings Lockup { get; set; }
        MBoosterEffectSettings Threshold { get; set; }
        MBoosterEffectSettings Engine { get; set; }
        MBoosterEffectSettings RoadTexture { get; set; }
        MBoosterEffectSettings TractionControl { get; set; }
        MBoosterEffectSettings WheelSpin { get; set; }
        MBoosterEffectSettings GearShift { get; set; }
        MBoosterEffectSettings GForce { get; set; }
        // Clutch-only — see MBoosterEffectWorker.UpdateBitePointRequest and
        // MBoosterUiConstants.BitePointTriggerMinPct/MaxPct/FreqMinHz/MaxHz.
        MBoosterEffectSettings BitePoint { get; set; }
        System.Collections.Generic.List<MBoosterCustomEffect> CustomEffects { get; set; }
    }

    /// <summary>
    /// ALL per-pedal config the settings UI edits — effects (via
    /// <see cref="IMBoosterEffects"/>) PLUS Calibration, Sim Input Mapping, and
    /// Pedal Feel. Both <see cref="MBoosterDeviceSettings"/> (the master pedal /
    /// device 0x12, using its flat fields) and <see cref="MBoosterPedalSettings"/>
    /// (each chained pedal) implement this, so the settings tab's one per-pedal
    /// selector can point every config section at whichever pedal is chosen.
    /// (Brake Fade stays on the device settings — it's per-lane, master only.)
    /// </summary>
    public interface IMBoosterPedalConfig : IMBoosterEffects
    {
        // Calibration
        int Direction { get; set; }
        int Min { get; set; }
        int Max { get; set; }
        // Retired host-side output curve, migrated into HardwareCurveY.
        float[]? CurveY { get; set; }
        float[]? CurveX { get; set; }
        // Output curve: y1..y5 evenly spaced over Min..Max, on the device.
        float[]? HardwareCurveY { get; set; }
        // Sim Input Mapping
        float SensorOutputRatioPct { get; set; }
        float MaxThresholdKg { get; set; }
        // Pedal Feel
        float[]? InputCurveY { get; set; }
        float[]? InputCurveX { get; set; }
        float InputCurveEndY { get; set; }
        float DeadzoneKg { get; set; }
        float MaxForceKg { get; set; }
        float TravelStartMm { get; set; }
        float TravelEndMm { get; set; }
        float EndstopFrontStiffness { get; set; }
        float EndstopEndStiffness { get; set; }
        float NaturalFrictionPct { get; set; }
        bool NaturalFrictionEnabled { get; set; }
        // Plain (non-segmented) virtual damping, cmdId 0xAD selectors 0/1 —
        // a register set separate from SegmentedDamping's own per-segment
        // fields, which Pit House writes in the same burst. -1 = not set.
        float DampingPressPct { get; set; }
        float DampingReleasePct { get; set; }
        MBoosterSegmentedDampingSettings SegmentedDamping { get; set; }
        // Automatic bite point Pedal Feel; null = never set.
        MBoosterAutoBiteFeel? AutoBiteFeel { get; set; }
        // Sim Input Mapping start follows the Pedal Feel Deadzone.
        bool AutoDeadzone { get; set; }
    }

    /// <summary>
    /// Settings for ONE hosted pedal on a chained mBooster lane: its output
    /// calibration (Direction / Min / Max / curve, written to that pedal's
    /// role-specific group-35/36 commands) AND its vibration effects (sent to
    /// the pedal's own motor device id 0x1d/0x1e — see IMBoosterEffects). Pedal 0
    /// (the master) keeps both in the flat fields on
    /// <see cref="MBoosterDeviceSettings"/> for UI backward-compat; the chained
    /// pedals store theirs here, keyed by axis index in
    /// <see cref="MBoosterDeviceSettings.Pedals"/>. -1 / null = "not set".
    /// </summary>
    public sealed class MBoosterPedalSettings : IMBoosterPedalConfig
    {
        // Calibration (same sentinels as the master's flat fields).
        public int Direction { get; set; } = -1;
        public int Min { get; set; } = -1;
        public int Max { get; set; } = -1;
        public float[]? CurveY { get; set; } = null;   // retired, see MBoosterDeviceSettings.CurveY
        public float[]? CurveX { get; set; } = null;
        public float[]? HardwareCurveY { get; set; } = null; // see MBoosterDeviceSettings.HardwareCurveY

        // Sim Input Mapping (see MBoosterDeviceSettings for the field semantics).
        public float SensorOutputRatioPct { get; set; } = -1;
        public float MaxThresholdKg { get; set; } = -1;

        // Pedal Feel — InputCurveY (6-point), Deadzone, and MaxForce are ALL
        // real brake-only wire calibration — see MBoosterDeviceSettings for
        // the field semantics.
        public float[]? InputCurveY { get; set; } = null;
        // X position (0-100% of the Deadzone-Max Force span) of each Pedal
        // Feel node — see MBoosterDeviceSettings.InputCurveX.
        public float[]? InputCurveX { get; set; } = null;
        // See MBoosterDeviceSettings.InputCurveEndY.
        public float InputCurveEndY { get; set; } = -1;
        public float DeadzoneKg { get; set; } = -1;
        public float MaxForceKg { get; set; } = -1;
        public float TravelStartMm { get; set; } = -1;
        public float TravelEndMm { get; set; } = -1;
        public float EndstopFrontStiffness { get; set; } = -1;
        public float EndstopEndStiffness { get; set; } = -1;
        public float NaturalFrictionPct { get; set; } = -1;
        // Master on/off — see MBoosterDeviceSettings.NaturalFrictionEnabled.
        public bool NaturalFrictionEnabled { get; set; } = true;
        // See MBoosterDeviceSettings.DampingPressPct.
        public float DampingPressPct { get; set; } = -1;
        public float DampingReleasePct { get; set; } = -1;
        public MBoosterSegmentedDampingSettings SegmentedDamping { get; set; } = new MBoosterSegmentedDampingSettings();
        // See MBoosterDeviceSettings.AutoBiteFeel.
        public MBoosterAutoBiteFeel? AutoBiteFeel { get; set; } = null;
        // See MBoosterDeviceSettings.AutoDeadzone.
        public bool AutoDeadzone { get; set; }

        // Per-pedal vibration effects (same defaults as the master's flat fields).
        public MBoosterEffectSettings Abs { get; set; } = new MBoosterEffectSettings { FrequencyHz = 22 };
        public MBoosterEffectSettings Lockup { get; set; } = new MBoosterEffectSettings { FrequencyHz = 55 };
        public MBoosterEffectSettings Threshold { get; set; } = new MBoosterEffectSettings { FrequencyHz = 70, TriggerLevelPct = 60, DecayPct = 20 };
        public MBoosterEffectSettings Engine { get; set; } = new MBoosterEffectSettings { IntensityPct = 50 };
        public MBoosterEffectSettings RoadTexture { get; set; } = new MBoosterEffectSettings { IntensityPct = 50, SmoothnessPct = 50 };
        public MBoosterEffectSettings TractionControl { get; set; } = new MBoosterEffectSettings { FrequencyHz = MBoosterUiConstants.TractionControlFreqDefaultHz };
        public MBoosterEffectSettings WheelSpin { get; set; } = new MBoosterEffectSettings { FrequencyHz = 30 };
        public MBoosterEffectSettings GearShift { get; set; } = new MBoosterEffectSettings { FrequencyHz = 22 };
        public MBoosterEffectSettings GForce { get; set; } = new MBoosterEffectSettings { MaxTravelMm = 10, ResponseSpeedPct = 50 };
        // Clutch-only — see MBoosterDeviceSettings.BitePoint for the field
        // rationale (same defaults).
        public MBoosterEffectSettings BitePoint { get; set; } = new MBoosterEffectSettings { FrequencyHz = 40, TriggerLevelPct = 50, SmoothnessPct = 100 };
        public List<MBoosterCustomEffect> CustomEffects { get; set; } = new List<MBoosterCustomEffect>();

        public MBoosterPedalSettings Clone() =>
            new MBoosterPedalSettings
            {
                Direction = Direction,
                Min = Min,
                Max = Max,
                CurveY = CurveY == null ? null : (float[])CurveY.Clone(),
                CurveX = CurveX == null ? null : (float[])CurveX.Clone(),
                HardwareCurveY = HardwareCurveY == null ? null : (float[])HardwareCurveY.Clone(),
                SensorOutputRatioPct = SensorOutputRatioPct,
                MaxThresholdKg = MaxThresholdKg,
                InputCurveY = InputCurveY == null ? null : (float[])InputCurveY.Clone(),
                InputCurveX = InputCurveX == null ? null : (float[])InputCurveX.Clone(),
                InputCurveEndY = InputCurveEndY,
                DeadzoneKg = DeadzoneKg,
                MaxForceKg = MaxForceKg,
                TravelStartMm = TravelStartMm,
                TravelEndMm = TravelEndMm,
                EndstopFrontStiffness = EndstopFrontStiffness,
                EndstopEndStiffness = EndstopEndStiffness,
                NaturalFrictionPct = NaturalFrictionPct,
                NaturalFrictionEnabled = NaturalFrictionEnabled,
                DampingPressPct = DampingPressPct,
                DampingReleasePct = DampingReleasePct,
                SegmentedDamping = SegmentedDamping?.Clone() ?? new MBoosterSegmentedDampingSettings(),
                AutoBiteFeel = AutoBiteFeel?.Clone(),
                AutoDeadzone = AutoDeadzone,
                Abs = Abs?.Clone() ?? new MBoosterEffectSettings(),
                Lockup = Lockup?.Clone() ?? new MBoosterEffectSettings(),
                Threshold = Threshold?.Clone() ?? new MBoosterEffectSettings(),
                Engine = Engine?.Clone() ?? new MBoosterEffectSettings(),
                RoadTexture = RoadTexture?.Clone() ?? new MBoosterEffectSettings(),
                TractionControl = TractionControl?.Clone() ?? new MBoosterEffectSettings(),
                WheelSpin = WheelSpin?.Clone() ?? new MBoosterEffectSettings(),
                GearShift = GearShift?.Clone() ?? new MBoosterEffectSettings(),
                GForce = GForce?.Clone() ?? new MBoosterEffectSettings(),
                BitePoint = BitePoint?.Clone() ?? new MBoosterEffectSettings(),
                CustomEffects = CustomEffects?.Select(c => c.Clone()).ToList() ?? new List<MBoosterCustomEffect>(),
            };
    }

    /// <summary>
    /// All settings for ONE mBooster device, keyed by stable identity (USB
    /// instance ID) in the profile's per-device dictionary. Each effect has
    /// its own enable + intensity. Calibration values (group 35/36 — marked
    /// "likely but unverified" in the protocol note) are stored separately.
    /// </summary>
    public sealed class MBoosterDeviceSettings : IMBoosterPedalConfig
    {
        public MBoosterRole Role { get; set; } = MBoosterRole.Disabled;

        // Per-axis role for a multi-pedal chain: the mBooster hosts up to 3
        // pedals on ONE lane, reported as HID axes in a deterministic order
        // (axis 0 = the master unit, axis 1 = 2nd chained device, axis 2 =
        // 3rd). null = use defaults — a single-axis device falls back to the
        // legacy Role above (exact backward compat); a multi-axis chain
        // defaults to [Brake, Throttle, Clutch] by axis order (a guess, since
        // the physical axis→pedal wiring isn't reported — the UI lets the user
        // remap). When the user edits any axis the UI writes the full array so
        // every axis becomes explicit. See MozaMBoosterRegistry.ResolveAxisRole.
        public MBoosterRole[]? AxisRoles { get; set; } = null;

        // FrequencyHz defaults to 22 — the exact value from the "known-good"
        // real Pit House capture (docs/protocol/devices/mbooster.md: "ABS on,
        // 22Hz, amp=0x08e8").
        public MBoosterEffectSettings Abs       { get; set; } = new MBoosterEffectSettings { FrequencyHz = 22 };
        // Traction Control — same oscillating-pulse implementation as ABS
        // (see MBoosterEffectWorker.UpdateTractionControlRequest and
        // MBoosterEffectSynthesizer.SynthesizeTractionControl), but there is
        // no real Pit House capture for it (unlike ABS's verified effect
        // type 1), so it rides on Engine's already-verified wire frame shape
        // (effect type 4 — see MBoosterEffectWorker.ProcessTractionControlEffect,
        // same reuse Custom Effects make). FrequencyHz defaults to 22 to
        // match ABS's feel, not because it's a verified reference value —
        // its slider's own range is wider than ABS's (10-100Hz, see
        // MBoosterUiConstants.TractionControlFreqMinHz/MaxHz), and unlike
        // ABS it has no Smoothness slider (SmoothnessPct goes unused).
        public MBoosterEffectSettings TractionControl { get; set; } = new MBoosterEffectSettings { FrequencyHz = MBoosterUiConstants.TractionControlFreqDefaultHz };
        // Wheel Spin — the acceleration-side counterpart to Lockup: a raw
        // wheel-slip physics heuristic (driven wheel speed vs vehicle speed
        // while accelerating, see MBoosterEffectWorker
        // .UpdateWheelSpinRequest) rather than a game-provided activation
        // flag like ABS/TC. Same slider config as Traction Control (no
        // Smoothness), same 10-100Hz range
        // (MBoosterUiConstants.WheelSpinFreqMinHz/MaxHz), and same
        // Engine-wire-slot reuse (no verified wire effect type of its own —
        // see MBoosterEffectWorker.ProcessWheelSpinEffect).
        public MBoosterEffectSettings WheelSpin { get; set; } = new MBoosterEffectSettings { FrequencyHz = 30 };
        // Gear Shift — a one-shot pulse fired on every detected gear change
        // (any->any, same pulse regardless of up/down), mirroring the
        // wheelbase's own gear-shift-vibration feature (AzomPlugin
        // .CheckGearshiftEvent): string-latch edge detection on SimHub's
        // Gear telemetry, warm-up guard, neutral-transition suppression
        // (VibrateOnNeutral) and a debounce window (DebounceMs) to absorb
        // an H-pattern's double transition (gear->N->gear). Unlike every
        // other mBooster effect, this one is a genuine self-terminating
        // pulse rather than a level-triggered continuous effect — see
        // MBoosterEffectWorker.UpdateGearShiftRequest/
        // GearShiftPulseDurationSec. Same Engine-wire-slot reuse as
        // Traction Control/Wheel Spin (no verified wire effect type of its
        // own — see MBoosterEffectWorker.ProcessGearShiftEffect).
        public MBoosterEffectSettings GearShift { get; set; } = new MBoosterEffectSettings { FrequencyHz = 22 };
        // G-Force (Inertial Pedal Feel) — Experimental. NOT a vibration
        // effect: a sustained, directional pedal travel offset scaled by
        // live longitudinal G (MBoosterTelemetrySnapshot.LongitudinalG),
        // reverse-engineered from real Pit House "Test" captures (see
        // docs/protocol/devices/mbooster.md "G-Force"). MaxTravelMm and
        // ResponseSpeedPct mirror Pit House's own two sliders exactly; see
        // MBoosterEffectWorker.UpdateGForceRequest/ProcessGForceEffect and
        // MozaMBoosterProtocol.BuildGForceFrame.
        public MBoosterEffectSettings GForce { get; set; } = new MBoosterEffectSettings { MaxTravelMm = 10, ResponseSpeedPct = 50 };
        // FrequencyHz defaults to 55 — the exact value from the "known-good"
        // real Pit House capture (docs/protocol/devices/mbooster.md:
        // "Lockup on, 55 Hz, start of ramp").
        public MBoosterEffectSettings Lockup    { get; set; } = new MBoosterEffectSettings { FrequencyHz = 55 };
        // FrequencyHz defaults to 70 — the exact value from the
        // "known-good" ComputeParam1 reference (docs/protocol/devices/
        // mbooster.md: "Threshold @ 70 Hz -> 44"). TriggerLevelPct/DecayPct
        // default to 60/20, exactly reproducing the original verified
        // 0.6-brake trigger and 80% sustain.
        public MBoosterEffectSettings Threshold { get; set; } = new MBoosterEffectSettings { FrequencyHz = 70, TriggerLevelPct = 60, DecayPct = 20 };
        // Clutch-only — TriggerLevelPct defaults to a rough mid-travel
        // guess (50), unlike Threshold's confirmed 60; a bite point varies
        // by car and the user is expected to tune it. See
        // MBoosterEffectWorker.UpdateBitePointRequest.
        public MBoosterEffectSettings BitePoint { get; set; } = new MBoosterEffectSettings { FrequencyHz = 40, TriggerLevelPct = 50, SmoothnessPct = 100 };
        public MBoosterEffectSettings Engine    { get; set; } = new MBoosterEffectSettings { IntensityPct = 50 };

        // Road Texture (effect type 9) reuses IntensityPct and SmoothnessPct
        // — both are sent to the device as raw percentages (see
        // MozaMBoosterProtocol.EncodeRoadTextureLevel); it has no
        // FrequencyHz of its own, unlike Abs (Engine's FrequencyHz is
        // likewise unused — see MBoosterEffectSettings.FrequencyHz).
        public MBoosterEffectSettings RoadTexture { get; set; } = new MBoosterEffectSettings { IntensityPct = 50, SmoothnessPct = 50 };

        // Brake Fade — NOT a vibration effect (no motor-frame wire type
        // involved at all). Between BrakeFadeOnsetC and BrakeFadeFullC,
        // MBoosterEffectWorker ramps TWO real hardware calibrations in
        // lockstep (MBoosterBrakeFade), each independently gated on already
        // having a known base value (>= 0) to restore to:
        // - UpdateBrakeFadeTravelEnd rewrites mbooster-brake-travel-end
        //   (TravelEndMm's own wire command) so the pedal needs more
        //   physical travel to reach 100% — up to BrakeFadeAddedTravelMm,
        //   capped at MBoosterUiConstants.BrakeFadeMaxTravelEndMm.
        // - UpdateBrakeFadeThreshold rewrites mbooster-brake-threshold
        //   (MaxThresholdKg's own wire command) so the pedal needs more
        //   load-cell force to reach 100% — up to BrakeFadeAddedThresholdPct,
        //   capped at MBoosterUiConstants.BrakeFadeMaxThresholdKg — this is
        //   what actually makes the pedal feel "softer" (more effort needed
        //   for the same signal). MaxForceKg is now also a real wire calibration
        //   (see docs/protocol/devices/mbooster.md "Pedal Feel"), but Brake
        //   Fade deliberately still ramps MaxThresholdKg, not MaxForceKg:
        //   Threshold rescales the sensor's own 0-100% span, while Max Force
        //   only lowers the effort needed below whatever that span already
        //   is — ramping it couldn't demand MORE force than Threshold
        //   already caps at, so it can't reproduce "harder to press."
        // Both restore to their configured values as brake temp cools. If
        // the user has never configured a given base value, that ONE
        // calibration stays fully inert (the other can still ramp
        // independently). Disabled by default given it writes real
        // hardware calibration, not merely a vibration amplitude.
        public MBoosterEffectSettings BrakeFade { get; set; } = new MBoosterEffectSettings { BrakeFadeOnsetC = 550 };

        // User-created NCalc-driven vibration effects (Experimental). See
        // MBoosterCustomEffect and MBoosterEffectWorker.ProcessCustomEffect.
        public List<MBoosterCustomEffect> CustomEffects { get; set; } = new List<MBoosterCustomEffect>();

        // Calibration (experimental per protocol note § 6). -1 = "not yet
        // read / no override"; the worker treats -1 as "do not write".
        // The user has been warned in-UI that these commands may not be
        // acknowledged by mBooster firmware.
        public int Direction { get; set; } = -1;
        public int Min { get; set; } = -1;
        public int Max { get; set; } = -1;

        // Retired host-side output curve: 6 node Y values (CurveY) at
        // draggable X (CurveX, null = 100/6 * k), applied to AZOM's own
        // telemetry only, never the device or the game. Read once by
        // AzomPlugin.MigrateMBoosterOutputCurveToDevice into HardwareCurveY/
        // Min/Max, then cleared.
        public float[]? CurveY { get; set; } = null;
        public float[]? CurveX { get; set; } = null;

        // The pedal's output curve, on the device: y1..y5 (0-100) at evenly
        // spaced points from range start (Min) to range end (Max), written to
        // mbooster-{role}-y1..y5 — Pit House's output curve. Edited on the
        // mBooster tab, or the Pedals tab for a passive pedal. Null = not set.
        public float[]? HardwareCurveY { get; set; } = null;

        // Per-pedal calibration for the ADDITIONAL pedals on a chained mBooster
        // (axes 1+), keyed by HID axis index. Axis 0 (the master) keeps its
        // calibration in the flat Direction/Min/Max/HardwareCurveY fields above
        // (unchanged for the existing UI). Absent key = that pedal uses no
        // calibration override. See AzomPlugin.ApplyMBoosterToHardware, which
        // writes each pedal's calibration to its role-specific command.
        public Dictionary<int, MBoosterPedalSettings> Pedals { get; set; }
            = new Dictionary<int, MBoosterPedalSettings>();

        // Sim Input Mapping (Pit House-style). -1 = "not yet set / no
        // override" — mirrors the Direction/Min/Max sentinel convention.
        // Blend between the mBooster's angle sensor (0%) and its load cell
        // (100%) — wire command mbooster-brake-angle-ratio (cmdId 26), the
        // same command the wheelbase's own Brake tab "Sensor Ratio" slider
        // uses via pedals-brake-angle-ratio.
        public float SensorOutputRatioPct { get; set; } = -1;

        // Pit House's "max threshold" — the load cell force (kg) at which
        // output reaches 100%. Reverse-engineered from a real capture (see
        // docs/protocol/devices/mbooster.md "Sim Input Mapping"): wire
        // command mbooster-brake-threshold (cmdId 0xB3) is a 4-byte
        // big-endian uint, NOT a float — raw = round(kg * 65535 / 200).
        // -1 = "not yet set / no override", same sentinel convention as
        // Direction/Min/Max, so a fresh profile never overwrites whatever
        // value is already on the device.
        public float MaxThresholdKg { get; set; } = -1;

        // Pedal Feel input curve (6-point, Pit House-style) — REAL hardware
        // calibration: its nodes (0-100% of the Deadzone-Max Force span)
        // populate mbooster-brake-feelcurve-1..6 directly (cmdId 0xAB
        // selectors 0x08-0x0D). Null = use the default Linear shape
        // (MozaMBoosterRegistry.FeelCurveFractions) — existing profiles are
        // unaffected until the user opens this section. See
        // MozaMBoosterRegistry.ComputeFeelCurveY,
        // MBoosterDeviceController.PushFeelCurveResync, and
        // docs/protocol/devices/mbooster.md "Pedal Feel".
        public float[]? InputCurveY { get; set; } = null;

        // X position of each Pedal Feel node, draggable in the curve editor
        // exactly like Sim Input Mapping's CurveX — ALSO real hardware
        // calibration though, unlike CurveX: reverse-engineered from
        // pedal-feel-node{2,5}-{x,y}-adjust.pcapng (four isolated
        // single-node-drag captures), which showed a second, previously-
        // undocumented cmdId 0xAB selector family (0x01-0x06, one per node,
        // distinct from feelcurve-1..6's 0x08-0x0D) always written alongside
        // the node's own feelcurve-N write — sent first. UNLIKE InputCurveY,
        // this is a percentage (0-100) of the fixed 0-200kg full scale, NOT
        // the Deadzone-Max Force span — confirmed by 4 throttle/clutch
        // Deadzone/Max Force sweeps that left this curve at its default and
        // saw the X selectors stay bit-for-bit constant throughout (see
        // MozaMBoosterRegistry.FeelCurveFractions for the capture list).
        // Null = default fixed breakpoints (MozaMBoosterRegistry
        // .FeelCurveFractions). See MozaMBoosterRegistry.ComputeFeelCurveX
        // and MBoosterDeviceController.PushFeelCurveResync.
        public float[]? InputCurveX { get; set; } = null;

        // The Pedal Feel graph's last point (selector 0x0E), 0-100% of the
        // Deadzone-Max Force span like InputCurveY; may sit below the nodes.
        // Max Force is the graph's top, so it scales this point too. -1 =
        // unset, i.e. 100% (the point at Max Force).
        public float InputCurveEndY { get; set; } = -1;

        // Deadzone at the start of pedal travel, in kg of force (0..37) —
        // REAL hardware calibration (wire command mbooster-brake-deadzone,
        // cmdId 0xAB selector 0x07), reverse-engineered from
        // deadzone-0-5-11-14.pcapng (bug bundle 5VR5AQ8Y). Same kg encoding
        // as MaxThresholdKg — see MozaMBoosterProtocol.EncodeThresholdKg and
        // MBoosterDeviceController.PushFeelCurveResync. -1 = "not yet set /
        // no override", same sentinel convention as every other real
        // calibration field, so a fresh profile never overwrites whatever
        // the device already has. Previously host-side-only (0 = off
        // default); see docs/protocol/devices/mbooster.md "Pedal Feel".
        public float DeadzoneKg { get; set; } = -1;

        // Force (kg, 0..200 on an active pedal) at the top of the Pedal Feel
        // graph — every point is a percentage of Deadzone..this. It only
        // bounds the graph; what reads 100% output is MaxThresholdKg, which
        // may sit below it. REAL hardware
        // calibration: selector 0x0E (mbooster-brake-maxforce) carries the
        // last point, which is this value while InputCurveEndY is 100%,
        // reverse-engineered from max-force-24-75-128-166-200.pcapng (bug
        // bundle 5VR5AQ8Y). Same kg encoding as MaxThresholdKg. Confirmed NOT
        // clamped to MaxThresholdKg on the wire (128/166kg sent while
        // Threshold read back 125kg) — it's an independent parameter, not
        // a rescale of Threshold's own ceiling. -1 = "not yet set / no
        // override". Previously host-side-only (200 = off default); see
        // docs/protocol/devices/mbooster.md "Pedal Feel".
        public float MaxForceKg { get; set; } = -1;

        // Start/End of pedal travel, in mm (Pit House's own calibration
        // control, not a host-side shim). Reverse-engineered from two real
        // Pit House USB captures (see docs/protocol/devices/mbooster.md
        // "Pedal Feel"): wire commands mbooster-brake-travel-start (cmdId
        // 0x84) and mbooster-brake-travel-end (cmdId 0x85), group 35 read /
        // 36 write, 2-byte int each — same shape as Min/Max. Encodes mm on
        // a fixed 0-53.5mm scale over the 0-65535 range (mirroring
        // MaxThresholdKg's "value * 65536 / fullscale" pattern): see
        // MozaMBoosterProtocol.EncodeTravelMm/DecodeTravelMm.
        // -1 = "not yet set / no override", same sentinel convention as
        // Direction/Min/Max/MaxThresholdKg, so a fresh profile never
        // overwrites whatever calibration is already on the device.
        public float TravelStartMm { get; set; } = -1;
        public float TravelEndMm { get; set; } = -1;

        // End Stop Stiffness (Front Limit / End Limit), 1-10 — Pit House's
        // own hardware calibration, reverse-engineered from two real Pit
        // House USB captures (see docs/protocol/devices/mbooster.md "Pedal
        // Feel"): both share wire command cmdId 0xB2 with a selector byte
        // (mbooster-brake-endstop-front / -end), 2-byte int, encoding on a
        // fixed 1-10 scale over 0-65535: see
        // MozaMBoosterProtocol.EncodeEndstopStiffness/DecodeEndstopStiffness.
        // -1 = "not yet set / no override", same sentinel convention as
        // TravelStartMm/TravelEndMm.
        public float EndstopFrontStiffness { get; set; } = -1;
        public float EndstopEndStiffness { get; set; } = -1;

        // Natural Friction (Pit House-style), 0-100%. Real hardware write
        // (like Deadzone/MaxForce above) — reverse-engineered from two
        // real Pit House USB captures (a toggle on/off, and a
        // 0/25/50/75/100% slider sweep): wire commands
        // mbooster-brake-friction-0/-1 (cmdId 0xAE with a selector byte,
        // always written together with the same value), 2-byte int, fixed
        // 0-100% scale over 0-65535 — see
        // MozaMBoosterProtocol.EncodeFrictionPct/DecodeFrictionPct and
        // docs/protocol/devices/mbooster.md "Pedal Feel". -1 = "not yet set
        // / no override", same sentinel convention as
        // TravelStartMm/EndstopFrontStiffness, so a fresh profile never
        // overwrites whatever value is already on the device.
        public float NaturalFrictionPct { get; set; } = -1;

        // Master on/off for Natural Friction. Not a separate wire concept —
        // Pit House's own toggle-off capture simply sent raw 0 (see the doc
        // comment above), so AZOM's toggle reproduces that in software: off
        // forces the pushed value to 0% regardless of NaturalFrictionPct,
        // same pattern as MBoosterSegmentedDampingSettings.DampingEnabled.
        // Defaults true so untouched profiles behave as before this toggle
        // existed.
        public bool NaturalFrictionEnabled { get; set; } = true;

        // Plain (non-segmented) Virtual Damping, 0-100% each for press and
        // release. Real hardware write on cmdId 0xAD with the same
        // "fixed 0x00 + selector" shape as Natural Friction above (selector
        // 0x00 = press, 0x01 = release), 2-byte int, raw = round(pct * 65535 /
        // 100) — MozaMBoosterProtocol.EncodeFrictionPct's encoding.
        //
        // This is a GENUINELY SEPARATE register set from Segmented Damping
        // (0xB7): the firmware's own log prints `virtual_damping_press` /
        // `virtual_damping_release` for these and
        // `virtual_damping_press1..3` / `_release1..3` for 0xB7's, out of the
        // same Pit House write burst. Its physical full scales are 12.0 press
        // and 10.0 release, so the captured 40%/25% decoded to 4.80000 and
        // 2.50003. Pit House pushes both selectors on every config apply, so
        // the plugin does too. -1 = "not yet set / no override", same sentinel
        // as every other Pedal Feel field. See
        // docs/protocol/devices/mbooster.md "Pedal Feel".
        public float DampingPressPct { get; set; } = -1;
        public float DampingReleasePct { get; set; } = -1;

        // Segmented Damping (Pit House-style) — see
        // MBoosterSegmentedDampingSettings and
        // docs/protocol/devices/mbooster.md "Segmented Damping".
        public MBoosterSegmentedDampingSettings SegmentedDamping { get; set; } = new MBoosterSegmentedDampingSettings();

        // Automatic bite point: while On or Manual, a clutch pedal's Pedal Feel
        // curve is MBoosterAutoBiteCurve's template peaking at the calibrated
        // (On) or the set (Manual) bite point instead of InputCurveY/X/EndY,
        // which stay as they are. Null = never set.
        public MBoosterAutoBiteFeel? AutoBiteFeel { get; set; } = null;

        // Automatic deadzone: while on, the UI keeps Min (the Sim Input
        // Mapping start) where the output leaves 0 as the pedal leaves the
        // Pedal Feel Deadzone — see MozaMBoosterRegistry.AutoDeadzoneStartPct.
        // Min itself stays the stored, written value.
        public bool AutoDeadzone { get; set; }

        // Auto-sleep timeout in minutes (0 = off, 1..300), register 0xB4 on
        // the host unit. -1 = no override.
        public int SleepMinutes { get; set; } = -1;

        public MBoosterDeviceSettings Clone()
        {
            return new MBoosterDeviceSettings
            {
                Role = Role,
                AxisRoles = AxisRoles == null ? null : (MBoosterRole[])AxisRoles.Clone(),
                Pedals = Pedals == null
                    ? new Dictionary<int, MBoosterPedalSettings>()
                    : Pedals.ToDictionary(kv => kv.Key, kv => kv.Value?.Clone() ?? new MBoosterPedalSettings()),
                Abs = Abs?.Clone() ?? new MBoosterEffectSettings(),
                TractionControl = TractionControl?.Clone() ?? new MBoosterEffectSettings(),
                WheelSpin = WheelSpin?.Clone() ?? new MBoosterEffectSettings(),
                GearShift = GearShift?.Clone() ?? new MBoosterEffectSettings(),
                GForce = GForce?.Clone() ?? new MBoosterEffectSettings(),
                Lockup = Lockup?.Clone() ?? new MBoosterEffectSettings(),
                Threshold = Threshold?.Clone() ?? new MBoosterEffectSettings(),
                BitePoint = BitePoint?.Clone() ?? new MBoosterEffectSettings(),
                Engine = Engine?.Clone() ?? new MBoosterEffectSettings(),
                RoadTexture = RoadTexture?.Clone() ?? new MBoosterEffectSettings(),
                BrakeFade = BrakeFade?.Clone() ?? new MBoosterEffectSettings(),
                CustomEffects = CustomEffects?.Select(c => c.Clone()).ToList() ?? new List<MBoosterCustomEffect>(),
                Direction = Direction,
                Min = Min,
                Max = Max,
                CurveY = CurveY == null ? null : (float[])CurveY.Clone(),
                CurveX = CurveX == null ? null : (float[])CurveX.Clone(),
                HardwareCurveY = HardwareCurveY == null ? null : (float[])HardwareCurveY.Clone(),
                SensorOutputRatioPct = SensorOutputRatioPct,
                MaxThresholdKg = MaxThresholdKg,
                InputCurveY = InputCurveY == null ? null : (float[])InputCurveY.Clone(),
                InputCurveX = InputCurveX == null ? null : (float[])InputCurveX.Clone(),
                InputCurveEndY = InputCurveEndY,
                DeadzoneKg = DeadzoneKg,
                MaxForceKg = MaxForceKg,
                TravelStartMm = TravelStartMm,
                TravelEndMm = TravelEndMm,
                EndstopFrontStiffness = EndstopFrontStiffness,
                EndstopEndStiffness = EndstopEndStiffness,
                NaturalFrictionPct = NaturalFrictionPct,
                NaturalFrictionEnabled = NaturalFrictionEnabled,
                DampingPressPct = DampingPressPct,
                DampingReleasePct = DampingReleasePct,
                SegmentedDamping = SegmentedDamping?.Clone() ?? new MBoosterSegmentedDampingSettings(),
                AutoBiteFeel = AutoBiteFeel?.Clone(),
                AutoDeadzone = AutoDeadzone,
                SleepMinutes = SleepMinutes,
            };
        }
    }

    /// <summary>
    /// Subset of game telemetry the mBooster effect worker reads each tick.
    /// Populated from SimHub's data in <c>AzomPlugin.DataUpdate</c> and
    /// published via <c>MozaMBoosterRegistry.OnDataUpdate</c>.
    /// All speed fields are in m/s for consistency (the protocol note's
    /// "unit gotcha" warns about mixing m/s and km/h — we normalise here).
    /// </summary>
    public readonly struct MBoosterTelemetrySnapshot
    {
        // SimHub's GameRunning, raw (stays true while paused or in a menu).
        public readonly bool   GameRunning;
        // Running and not paused / in a menu: gates every game-driven effect.
        public readonly bool   GameActive;
        public readonly double Rpm;
        // Car's redline RPM (SimHub's MaxRpm), 0 when the game doesn't report
        // it. Drives Engine's RPM→frequency coupling — see MBoosterEffectWorker
        // .UpdateEngineRequest, which falls back to a default redline when 0.
        public readonly double MaxRpm;
        public readonly double IdleRpm;
        public readonly double Brake;        // 0..1
        public readonly double Throttle;     // 0..1 — Wheel Spin's slip heuristic; also a Throttle-role pedal's own press
        public readonly bool   AbsActive;
        public readonly bool   TcActive;
        public readonly double VehicleSpeedMs;
        // Lockup / Wheel Spin amounts 0..1 (Haptics.WheelSlipDetector), 0 while
        // not locking / spinning or when the game gives no source.
        public readonly double WheelLock01;
        public readonly double WheelSpin01;
        // Vertical chassis acceleration, in G — SimHub's StatusDataBase.
        // AccelerationHeave (nullable; 0 when a game doesn't report it).
        // There's no generic suspension-travel telemetry in SimHub at all
        // (StatusDataBase has no Suspension*/Damper*/RideHeight fields);
        // this is a proxy for road-surface roughness used by Road Texture.
        // See docs/protocol/devices/mbooster.md "Road Texture".
        public readonly double SuspensionHeaveG;
        // Longitudinal chassis acceleration, in G — SimHub's
        // StatusDataBase.AccelerationSurge (m/s², braking positive) negated
        // and divided by 9.80665 (0 when a game doesn't report it).
        // Positive = accelerating, negative = braking. Drives
        // the G-Force (Inertial Pedal Feel) effect — see
        // MBoosterEffectWorker.UpdateGForceRequest and
        // docs/protocol/devices/mbooster.md "G-Force".
        public readonly double LongitudinalG;
        // Peak brake temperature across all 4 corners, in Celsius —
        // StatusDataBase.BrakesTemperatureMax (MBoosterBrakeFade.SourceProperty),
        // converted from BrakeTempUnit (SimHub's TemperatureUnit). A plain
        // double: 0 in the reported unit when a game doesn't fill in the
        // corners, which some titles don't. Used by Brake Fade. See
        // docs/protocol/devices/mbooster.md "Brake Fade".
        public readonly double BrakeTempC;
        public readonly string? BrakeTempUnit;
        // Monotonic gear-shift counter — incremented once in
        // AzomPlugin.DataUpdate each tick SimHub's Gear string differs from
        // the previous one (its own string latch, independent of the
        // wheelbase's/AB9's). A counter rather than a one-tick bool edge
        // because the Gear Shift effect worker samples this snapshot on its
        // own ~20ms timer: a transient edge would be dropped whenever
        // DataUpdate runs faster than the worker. Each worker remembers the
        // last value it acted on and fires when this differs (a jump of >1 —
        // several shifts between two samples — still reads as one new shift;
        // the effect's own DebounceMs dedupes rapid double transitions). See
        // MBoosterEffectWorker.UpdateGearShiftRequest.
        public readonly int GearShiftSeq;
        // Whether the CURRENT gear is Neutral ("N"/"0") — a level, not tied
        // to the shift edge, so the worker reads valid neutral-ness even when
        // it samples a tick or two after GearShiftSeq advanced.
        public readonly bool GearIsNeutral;
        // The current game's calibrated clutch bite point, 0..100; -1 when uncalibrated.
        public readonly int ClutchBitePointPct;
        // The Pedal Feel's Manual bite point in the clutch source's units,
        // 0..100; NaN when not set (AzomPlugin.ClutchBiteManualPct).
        public readonly double ClutchBiteManualPct;
        // Bite Point trigger input: true = the worker's own pedal position, else
        // BitePointClutch01 (0..1, NaN when the configured source has no value).
        public readonly bool BitePointUsesOwnPedal;
        public readonly double BitePointClutch01;
        // Live clutch reader (HID axis source), preferred over BitePointClutch01
        // so the motor tick doesn't wait for SimHub's frame. Null otherwise.
        public readonly Func<double>? BitePointLiveClutch01;

        public MBoosterTelemetrySnapshot(
            bool gameRunning, bool gameActive, double rpm, double maxRpm, double idleRpm, double brake, double throttle,
            bool absActive, bool tcActive,
            double vehicleSpeedMs, double wheelLock01, double wheelSpin01,
            double suspensionHeaveG, double longitudinalG,
            double brakeTempC, string? brakeTempUnit, int gearShiftSeq, bool gearIsNeutral, int clutchBitePointPct,
            double clutchBiteManualPct, bool bitePointUsesOwnPedal, double bitePointClutch01, Func<double>? bitePointLiveClutch01)
        {
            BitePointLiveClutch01 = bitePointLiveClutch01;
            ClutchBitePointPct = clutchBitePointPct;
            ClutchBiteManualPct = clutchBiteManualPct;
            BitePointUsesOwnPedal = bitePointUsesOwnPedal;
            BitePointClutch01 = bitePointClutch01;
            GameRunning = gameRunning;
            GameActive = gameActive;
            Rpm = rpm;
            MaxRpm = maxRpm;
            IdleRpm = idleRpm;
            Brake = brake;
            Throttle = throttle;
            AbsActive = absActive;
            TcActive = tcActive;
            VehicleSpeedMs = vehicleSpeedMs;
            WheelLock01 = wheelLock01;
            WheelSpin01 = wheelSpin01;
            SuspensionHeaveG = suspensionHeaveG;
            LongitudinalG = longitudinalG;
            BrakeTempC = brakeTempC;
            BrakeTempUnit = brakeTempUnit;
            GearShiftSeq = gearShiftSeq;
            GearIsNeutral = gearIsNeutral;
        }

        public static readonly MBoosterTelemetrySnapshot Empty =
            new MBoosterTelemetrySnapshot(false, false, 0, 0, 800, 0, 0, false, false, 0, 0, 0, 0, 0, 0, null, 0, false, -1, double.NaN, true, double.NaN, null);

        /// <summary>
        /// This snapshot with no active game: the game-driven signals zeroed.
        /// Brake temperature (Brake Fade), the shift counter and the bite-point
        /// inputs carry over.
        /// </summary>
        public MBoosterTelemetrySnapshot WithoutGame() =>
            new MBoosterTelemetrySnapshot(GameRunning, false, 0, 0, IdleRpm, 0, 0, false, false, 0, 0, 0, 0, 0,
                BrakeTempC, BrakeTempUnit, GearShiftSeq, GearIsNeutral, ClutchBitePointPct,
                ClutchBiteManualPct, BitePointUsesOwnPedal, BitePointClutch01, BitePointLiveClutch01);
    }
}
