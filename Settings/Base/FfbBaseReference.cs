using System;

namespace Azom.Settings
{
    /// <summary>The wheelbase a profile list's Game FFB Strength values were set for.</summary>
    public sealed class FfbBaseReference
    {
        /// <summary>Catalog model token (<c>BaseModelInfo.ExtractPrefix</c>), e.g. "R16".</summary>
        public string Model { get; set; } = "";
        /// <summary>Tells variants that share a model name apart (R5 / R5 Pro); "" when unread.</summary>
        public string HardwareCode { get; set; } = "";
        /// <summary>Peak torque, including an unlocked torque boost.</summary>
        public double RatedNm { get; set; }

        /// <summary>Same model. An unread hardware code matches any: behind an ES rim the
        /// base's version strings are the rim's.</summary>
        internal bool IsSameModel(FfbBaseReference other)
            => string.Equals(Model, other.Model, StringComparison.OrdinalIgnoreCase)
               && (HardwareCode.Length == 0 || other.HardwareCode.Length == 0
                   || string.Equals(HardwareCode, other.HardwareCode, StringComparison.OrdinalIgnoreCase));

        internal bool HasSameTorque(FfbBaseReference other) => Math.Abs(RatedNm - other.RatedNm) < 0.05;

        /// <summary>What a strength set for this base is multiplied by to give the same Nm on <paramref name="to"/>.</summary>
        internal double MultiplierTo(FfbBaseReference to) => RatedNm / to.RatedNm;

        /// <summary>Whether <paramref name="attached"/> calls for a rescale of values set for this base.</summary>
        internal bool NeedsRescaleFor(FfbBaseReference attached)
            => RatedNm > 0 && attached.RatedNm > 0 && !IsSameModel(attached) && !HasSameTorque(attached);

        /// <summary>Whether this reference should become <paramref name="attached"/> without asking:
        /// another model of equal torque, or the same base now reporting more (torque boost, hardware code).</summary>
        internal bool ShouldFollow(FfbBaseReference attached)
        {
            if (NeedsRescaleFor(attached)) return false;
            if (!IsSameModel(attached)) return true;
            if (attached.HardwareCode.Length == 0 && HardwareCode.Length != 0) return false;
            return !HasSameTorque(attached)
                   || !string.Equals(HardwareCode, attached.HardwareCode, StringComparison.OrdinalIgnoreCase);
        }

        internal static int Rescale(int percent, double multiplier, int min, int max)
            => (int)Math.Max(min, Math.Min(max, Math.Round(percent * multiplier, MidpointRounding.AwayFromZero)));
    }
}
