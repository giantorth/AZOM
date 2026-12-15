using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using SimHub.Plugins.Motion.Contracts;
using SimHub.Plugins.Motion.Core;
using SimHub.Plugins.Motion.Geometry;
using SimHub.Plugins.Motion.Geometry.Composites;
using SimHub.Plugins.Motion.Geometry.G6Bypass;
using SimHub.Plugins.Motion.Models;

namespace MozaPlugin.Integration.Motion
{
    /// <summary>
    /// The HMA150's SimHub Motion platform: <see cref="MozaHma150BypassGeometry"/> with SimHub's add-on
    /// axes. Only ever in place at run time: <see cref="MotionIntegration.MigrateGeometry"/> swaps it in for
    /// the stock 6DOFs Bypass each session, and SimHub saves it as that stock bypass
    /// (<see cref="StockBypassJsonWriter"/>).
    /// </summary>
    [JsonConverter(typeof(StockBypassJsonWriter))]
    public class MozaHma150Geometry : GenericCompositeGeometry<MozaHma150BypassGeometry>
    {
        public MozaHma150Geometry() : base(new MozaHma150BypassGeometry()) { }
    }

    /// <summary>
    /// SimHub's 6DOFs Bypass with what it cannot know about the HMA150. It runs on SimHub's motion thread
    /// ahead of the outputs and VR motion compensation, so both read what it writes:
    /// <list type="bullet">
    /// <item>pitch, roll and heave only. Yaw, surge and sway are no input axes, so SimHub offers no effect
    /// for them, as for its own 3 DOF geometries, and are reset in the pose as those reset them.</item>
    /// <item>capacities start at the platform's limits (<see cref="ApplyLimits"/>); pitch, roll and heave
    /// axis limits are set once per setup at its reach (<see cref="MotionIntegration.PresetAxisLimits"/>).</item>
    /// <item>the MC pivot (<see cref="Hma150MotionCompensation"/>) in place of the bypass's (0, 0, 0) at
    /// the seat.</item>
    /// <item>in manual mode, the pitch and roll the platform is expected to be at as SimHub's platform
    /// sensor input (<see cref="HasHardwareMCReport"/>), so the MC waits for the slow ramp.</item>
    /// </list>
    /// See docs/simhub.md § Motion compensation with the HMA150.
    /// </summary>
    [JsonConverter(typeof(StockBypassJsonWriter))]
    public class MozaHma150BypassGeometry : Geometry6DOFsBypass
    {
        /// <summary>
        /// MOZA's limits for the HMA150 (pitch ±8.53°, roll ±14.04°, heave ±75 mm), the angles rounded
        /// down so SimHub's capacity stays inside them.
        /// </summary>
        public const double PitchLimitDegrees = 8.0, RollLimitDegrees = 14.0, HeaveLimitMm = 75.0;

        // Motion thread only.
        private RotationCenter? _pivot;

        public MozaHma150BypassGeometry() => ApplyLimits(Settings, keepSmaller: false);

        /// <summary>
        /// Capacities at the platform's limits, yaw, surge and sway at 0. With <paramref name="keepSmaller"/>
        /// a pitch, roll or heave capacity already set below its limit stays.
        /// </summary>
        internal static void ApplyLimits(Geometry6DOFsBypassSettings settings, bool keepSmaller)
        {
            settings.PitchCapacity = Limit(settings.PitchCapacity, PitchLimitDegrees, keepSmaller);
            settings.RollCapacity = Limit(settings.RollCapacity, RollLimitDegrees, keepSmaller);
            settings.HeaveCapacity = Limit(settings.HeaveCapacity, HeaveLimitMm, keepSmaller);
            settings.YawCapacity = 0.0;
            settings.SurgeCapacity = 0.0;
            settings.SwayCapacity = 0.0;
        }

        private static double Limit(double value, double limit, bool keepSmaller)
            => keepSmaller && value > 0.0 && value < limit ? value : limit;

        /// <summary>
        /// Turn on each pitch, roll and heave axis limit that is off, at these values (both directions);
        /// one already on is kept. Returns how many were turned on.
        /// </summary>
        internal static int ApplyAxisLimits(Geometry6DOFsBypassSettings settings, double pitchDegrees, double rollDegrees, double heaveMm)
        {
            int turnedOn = 0;
            foreach (var entry in settings.AxisLimitingSettings.Limits)
            {
                double value;
                switch (entry.MotionAxis)
                {
                    case MotionAxis.PitchDegrees: value = pitchDegrees; break;
                    case MotionAxis.RollDegrees: value = rollDegrees; break;
                    case MotionAxis.HeaveMm: value = heaveMm; break;
                    default: continue;
                }
                if (entry.Enabled) continue;
                entry.Limit = value;
                entry.Enabled = true;
                turnedOn++;
            }
            return turnedOn;
        }

        private static bool IsPlatformAxis(MotionAxis axis)
            => axis != MotionAxis.YawDegrees && axis != MotionAxis.SurgeMm && axis != MotionAxis.SwayMm;

        /// <summary>Shows the MC filters' platform sensor settings and the MC monitor's platform readout.</summary>
        public override bool HasHardwareMCReport => true;

        public override IEnumerable<MotionAxis> GetInputMotionAxis(bool includeConversions = true, bool includeDirects = true)
        {
            foreach (var axis in base.GetInputMotionAxis(includeConversions, includeDirects))
                if (IsPlatformAxis(axis)) yield return axis;
        }

        public override GeometryResult Update(ITimeData timeData, IMotionState state, Geometry6DOFsBypassSettings currentSettings,
            IMotionInputData currentMotionInputData, MotionStateContext motionStateContext)
        {
            var result = base.Update(timeData, state, currentSettings, currentMotionInputData, motionStateContext);
            Reset(result.MotionState as MotionState);
            Reset(result.FinalMotionState as MotionState);
            _pivot = Hma150MotionCompensation.Pivot(_pivot);
            if (_pivot != null) result.MotionCompensationRotationCenter = _pivot;
            if (Hma150MotionCompensation.TryPlatformTilt(out double pitch, out double roll))
            {
                result.MotionCompensationExternalPitch = pitch;
                result.MotionCompensationExternalRoll = roll;
            }
            return result;
        }

        private static void Reset(MotionState? state)
        {
            if (state == null) return;
            state.YawDegrees = 0.0;
            state.SurgeMm = 0.0;
            state.SwayMm = 0.0;
        }
    }

    /// <summary>
    /// Writes the HMA150 geometry as SimHub's stock 6DOFs Bypass: the same JSON, with the stock
    /// <c>TypeName</c>s. SimHub's geometry converter throws on a type it cannot resolve, and that loses its
    /// whole Motion settings file, so the file must never name a type from this assembly in case AZOM is
    /// missing. Reading is Newtonsoft's own: a clone to the exact type (SimHub's <c>JsonClone</c>) fills
    /// the HMA150 types from their constructors.
    /// </summary>
    public sealed class StockBypassJsonWriter : JsonConverter
    {
        private static readonly JsonSerializer s_plain =
            JsonSerializer.CreateDefault(new JsonSerializerSettings { ContractResolver = new WithoutWriter() });

        public override bool CanRead => false;

        public override bool CanConvert(Type objectType)
            => objectType == typeof(MozaHma150Geometry) || objectType == typeof(MozaHma150BypassGeometry);

        public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer)
            => throw new NotSupportedException();

        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
        {
            if (value == null) { writer.WriteNull(); return; }
            var json = JObject.FromObject(value, s_plain);
            if (value is MozaHma150Geometry)
            {
                json["TypeName"] = nameof(GenericGeometry6DOFsBypass);
                if (json["BaseGeometry"] is JObject bypass) bypass["TypeName"] = nameof(Geometry6DOFsBypass);
            }
            else json["TypeName"] = nameof(Geometry6DOFsBypass);
            json.WriteTo(writer);
        }

        // Newtonsoft's default contracts, without this writer.
        private sealed class WithoutWriter : DefaultContractResolver
        {
            protected override JsonContract CreateContract(Type objectType)
            {
                var contract = base.CreateContract(objectType);
                if (objectType == typeof(MozaHma150Geometry) || objectType == typeof(MozaHma150BypassGeometry))
                    contract.Converter = null;
                return contract;
            }
        }
    }
}
