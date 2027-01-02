using System;

namespace Azom.Devices.MBooster
{
    /// <summary>
    /// Brake Fade's temperature → calibration math, shared by
    /// <see cref="MBoosterEffectWorker"/> and the card's live readout. See
    /// docs/protocol/devices/mbooster.md "Brake Fade".
    /// </summary>
    public static class MBoosterBrakeFade
    {
        /// <summary>SimHub property the brake temperature comes from: the hottest of the four corners.</summary>
        public const string SourceProperty = "DataCorePlugin.GameData.BrakesTemperatureMax";

        /// <summary>
        /// Celsius from a value in SimHub's <c>TemperatureUnit</c>, the user's
        /// LocalTemperatureUnit name: <c>Celcius</c> (sic), <c>Fahrenheit</c> or
        /// <c>Kelvin</c>. Anything else is taken as Celsius.
        /// </summary>
        public static double ToCelsius(double value, string? unit) => UnitOf(unit) switch
        {
            'F' => (value - 32.0) * 5.0 / 9.0,
            'K' => value - 273.15,
            _ => value,
        };

        /// <summary>Inverse of <see cref="ToCelsius"/>.</summary>
        public static double FromCelsius(double celsius, string? unit) => UnitOf(unit) switch
        {
            'F' => celsius * 9.0 / 5.0 + 32.0,
            'K' => celsius + 273.15,
            _ => celsius,
        };

        /// <summary>Symbol of the unit <see cref="ToCelsius"/> converts from.</summary>
        public static string UnitSymbol(string? unit) => UnitOf(unit) switch
        {
            'F' => "°F",
            'K' => "K",
            _ => "°C",
        };

        private static char UnitOf(string? unit)
        {
            if (string.IsNullOrEmpty(unit)) return 'C';
            if (unit!.IndexOf("F", StringComparison.OrdinalIgnoreCase) >= 0) return 'F';
            if (unit.IndexOf("K", StringComparison.OrdinalIgnoreCase) >= 0) return 'K';
            return 'C';
        }

        /// <summary>
        /// The brake temperature (°C) Brake Fade reads: <paramref name="defaultC"/>
        /// (<see cref="SourceProperty"/>, already converted) unless
        /// <paramref name="bf"/> sets a source formula, which is evaluated and read
        /// in <paramref name="unit"/> like the default property.
        /// </summary>
        public static double SourceTempC(MBoosterEffectSettings? bf, double defaultC, string? unit, Func<string, double> evaluate)
        {
            string? formula = bf?.BrakeFadeSourceFormula;
            return string.IsNullOrWhiteSpace(formula) ? defaultC : ToCelsius(evaluate(formula!), unit);
        }

        /// <summary>Seconds between pedal write rounds, inside the Update Rate bounds (default when unset).</summary>
        public static int UpdateIntervalSec(MBoosterEffectSettings? bf)
        {
            int s = bf?.BrakeFadeUpdateSec ?? MBoosterUiConstants.BrakeFadeUpdateDefaultSec;
            return s < MBoosterUiConstants.BrakeFadeUpdateMinSec ? MBoosterUiConstants.BrakeFadeUpdateMinSec
                : s > MBoosterUiConstants.BrakeFadeUpdateMaxSec ? MBoosterUiConstants.BrakeFadeUpdateMaxSec : s;
        }

        /// <summary>Onset temperature, inside the slider bounds with room for full fade above it.</summary>
        public static double OnsetC(MBoosterEffectSettings bf) =>
            Clamp(bf.BrakeFadeOnsetC, MBoosterUiConstants.BrakeFadeTempMinC,
                MBoosterUiConstants.BrakeFadeTempMaxC - MBoosterUiConstants.BrakeFadeTempMinGapC);

        /// <summary>Full-fade temperature: the stored one, else Onset plus the legacy span; at least MinGap above Onset.</summary>
        public static double FullC(MBoosterEffectSettings bf)
        {
            double onset = OnsetC(bf);
            double full = bf.BrakeFadeFullC ?? onset + MBoosterUiConstants.BrakeFadeLegacySpanC;
            return Clamp(full, onset + MBoosterUiConstants.BrakeFadeTempMinGapC, MBoosterUiConstants.BrakeFadeTempMaxC);
        }

        /// <summary>0 at or below Onset, 1 at or above full fade, linear between.</summary>
        public static double Fade01(MBoosterEffectSettings bf, double tempC)
        {
            double onset = OnsetC(bf);
            double f = (tempC - onset) / (FullC(bf) - onset);
            if (!(f > 0)) return 0;
            return f >= 1 ? 1 : f;
        }

        /// <summary>
        /// End of Travel (screw mm, the wire's) at <paramref name="fade01"/>:
        /// <paramref name="baseMm"/> plus that share of <paramref name="addedArcMm"/>
        /// of pedal-face travel (<see cref="MBoosterTravelArc"/>, the unit the
        /// travel slider shows), capped at BrakeFadeMaxTravelEndMm and never
        /// below the base. An unset base (&lt; 0) comes back unchanged.
        /// </summary>
        public static float TravelEndMm(float baseMm, double fade01, double addedArcMm)
        {
            float cap = MBoosterUiConstants.BrakeFadeMaxTravelEndMm;
            if (baseMm < 0 || baseMm >= cap || !(fade01 > 0) || !(addedArcMm > 0)) return baseMm;
            double baseArc = MBoosterTravelArc.ArcMm(baseMm);
            if (double.IsNaN(baseArc)) return baseMm;
            double arc = Math.Min(baseArc + Math.Min(1, fade01) * addedArcMm, MBoosterTravelArc.ArcMm(cap));
            return (float)Clamp(MBoosterTravelArc.ScrewMm(arc), baseMm, cap);
        }

        /// <summary>
        /// Max Threshold (kg) at <paramref name="fade01"/>: <paramref name="baseKg"/>
        /// plus that share of <paramref name="addedPct"/>% of it, capped at
        /// BrakeFadeMaxThresholdKg and never below the base. An unset base
        /// (&lt; 0) comes back unchanged.
        /// </summary>
        public static float ThresholdKg(float baseKg, double fade01, int addedPct)
        {
            float cap = MBoosterUiConstants.BrakeFadeMaxThresholdKg;
            if (baseKg < 0 || baseKg >= cap || !(fade01 > 0) || addedPct <= 0) return baseKg;
            return (float)Math.Min(cap, baseKg * (1.0 + Math.Min(1, fade01) * addedPct / 100.0));
        }

        /// <summary>
        /// Top of Added Max Threshold for <paramref name="baseKg"/>: the whole %
        /// that reaches BrakeFadeMaxThresholdKg (0 at or past it), or
        /// BrakeFadeAddedThresholdUnknownMaxPct while the base is unknown.
        /// </summary>
        public static int AddedThresholdMaxPct(float baseKg) =>
            !(baseKg > 0) ? MBoosterUiConstants.BrakeFadeAddedThresholdUnknownMaxPct
            : (int)Math.Max(0, Math.Ceiling((MBoosterUiConstants.BrakeFadeMaxThresholdKg / baseKg - 1) * 100 - 1e-9));

        private static double Clamp(double v, double lo, double hi) => v < lo ? lo : v > hi ? hi : v;
    }

    /// <summary>
    /// A Brake Fade override a unit holds in its EEPROM: the value written and
    /// the one it replaced, per register (-1 pair = not overridden). Persisted
    /// (AzomPluginSettings.MBoosterBrakeFadeOverrides) from the write until the
    /// restore, so after a restart AZOM can tell a faded register from the
    /// pedal's own setting. Treated as immutable once built.
    /// </summary>
    public sealed class MBoosterBrakeFadeOverride
    {
        /// <summary>Config device id the override was written to (0x12/0x1d/0x1e USB, 0x19 routed).</summary>
        public int Device { get; set; }
        public float BaseTravelEndMm { get; set; } = -1;
        public float TravelEndMm { get; set; } = -1;
        public float BaseThresholdKg { get; set; } = -1;
        public float ThresholdKg { get; set; } = -1;
    }

    /// <summary>Brake Fade as a lane's effect worker last ran it, for the card's readout.</summary>
    public readonly struct MBoosterBrakeFadeStatus
    {
        /// <summary>A pedal on the lane holds the Brake role and its worker runs Brake Fade.</summary>
        public readonly bool Active;
        public readonly double Fade01;
        /// <summary>Configured End of Travel (screw mm; -1 = not set) and what the pedal holds now.</summary>
        public readonly float BaseTravelEndMm;
        public readonly float TravelEndMm;
        /// <summary>Configured Max Threshold (nominal kg; -1 = not set) and what the pedal holds now, without load-cell compensation.</summary>
        public readonly float BaseThresholdKg;
        public readonly float ThresholdKg;

        public MBoosterBrakeFadeStatus(double fade01, float baseTravelEndMm, float travelEndMm,
            float baseThresholdKg, float thresholdKg)
        {
            Active = true;
            Fade01 = fade01;
            BaseTravelEndMm = baseTravelEndMm;
            TravelEndMm = travelEndMm;
            BaseThresholdKg = baseThresholdKg;
            ThresholdKg = thresholdKg;
        }
    }
}
