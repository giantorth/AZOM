using Azom.Hardware;

namespace Azom.Sdk.Resources.Motor
{
    /// <summary>
    /// Wires every Motor resource handler into a
    /// <see cref="CoapResourceRegistry"/>. Called once at SDK-server startup
    /// from <see cref="ResourceBindings.RegisterAll"/>.
    /// </summary>
    /// <remarks>
    /// Resources fall into four buckets:
    /// <list type="bullet">
    ///   <item><description>Scalar properties (GET ASCII text, POST LE int32) — most of the table.</description></item>
    ///   <item><description>CBOR pair / map — <c>LimitAngle</c>, <c>EqualizerAmp</c>.</description></item>
    ///   <item><description>Vendor gaps — <c>motorMoveTo</c>, <c>motorStopMove</c>: GET 4.05 / POST 4.00.</description></item>
    ///   <item><description>Partner API one-shot probes — <c>Feedforward</c>, <c>HighFrequencyTorque</c>, <c>SetMotorRunState</c>: forwarded to base via CDC (group 0x2A / 0x2C writes; persists to EEPROM Tables 11/5).</description></item>
    /// </list>
    /// <see cref="Lifecycle.LifecycleBindings"/> already owns <c>SoftReboot</c>
    /// and <c>CenterWheel</c>; do not duplicate them here.
    /// </remarks>
    internal static class MotorBindings
    {
        // URI suffix constants — kept here (not in each resource file) so the
        // listener-side trace can grep one place when a property changes name.
        private const string BasePath = "/MOZARacing/ProductDevice/{id}/";

        public const string FfbStrengthUri              = BasePath + "FfbStrength";
        public const string RoadSensitivityUri          = BasePath + "RoadSensitivity";
        public const string LimitWheelSpeedUri          = BasePath + "LimitWheelSpeed";
        public const string SpringStrengthUri           = BasePath + "SpringStrength";
        public const string NaturalDamperUri            = BasePath + "NaturalDamper";
        public const string NaturalFrictionUri          = BasePath + "NaturalFriction";
        public const string SpeedDampingUri             = BasePath + "SpeedDamping";
        public const string NaturalInertiaUri           = BasePath + "NaturalInertia";
        public const string NaturalInertiaRatioUri      = BasePath + "NaturalInertiaRatio";
        public const string SpeedDampingStartPointUri   = BasePath + "SpeedDampingStartPoint";
        public const string HandsOffProtectionUri       = BasePath + "HandsOffProtection";
        public const string FfbReverseUri               = BasePath + "FfbReverse";
        public const string PeakTorqueUri               = BasePath + "PeakTorque";
        public const string LimitAngleUri               = BasePath + "LimitAngle";
        public const string EqualizerAmpUri             = BasePath + "EqualizerAmp";
        public const string MotorMoveToUri              = BasePath + "motorMoveTo";
        public const string MotorStopMoveUri            = BasePath + "motorStopMove";
        public const string FeedforwardUri              = BasePath + "Feedforward";
        public const string HighFrequencyTorqueUri      = BasePath + "HighFrequencyTorque";
        public const string SetMotorRunStateUri         = BasePath + "SetMotorRunState";

        /// <summary>
        /// Bind every Motor handler. Signature mirrors the other Phase 6
        /// bindings so the dispatcher in <see cref="ResourceBindings"/>
        /// stays uniform.
        /// </summary>
        public static void Register(CoapResourceRegistry r, MozaData data, HardwareApplier hw)
        {
            // Scalar properties.
            r.Bind(FfbStrengthUri,            Scalars.Motor(data, hw, "FfbStrength", d => d.FfbStrength, "base-ffb-strength"));
            r.Bind(RoadSensitivityUri,        Scalars.Motor(data, hw, "RoadSensitivity", d => d.RoadSensitivity, "base-road-sensitivity"));
            r.Bind(LimitWheelSpeedUri,        Scalars.Motor(data, hw, "LimitWheelSpeed", null, null));
            r.Bind(SpringStrengthUri,         Scalars.Motor(data, hw, "SpringStrength", d => d.Spring, "base-spring"));
            r.Bind(NaturalDamperUri,          Scalars.Motor(data, hw, "NaturalDamper", d => d.Damper, "base-damper"));
            r.Bind(NaturalFrictionUri,        Scalars.Motor(data, hw, "NaturalFriction", d => d.Friction, "base-friction"));
            r.Bind(SpeedDampingUri,           Scalars.Motor(data, hw, "SpeedDamping", d => d.SpeedDamping, "base-speed-damping"));
            r.Bind(NaturalInertiaUri,         Scalars.Motor(data, hw, "NaturalInertia", d => d.NaturalInertia, "base-natural-inertia"));
            r.Bind(NaturalInertiaRatioUri,    Scalars.Motor(data, hw, "NaturalInertiaRatio", null, null));
            r.Bind(SpeedDampingStartPointUri, Scalars.Motor(data, hw, "SpeedDampingStartPoint", d => d.SpeedDampingPoint, "base-speed-damping-point"));
            r.Bind(HandsOffProtectionUri,     Scalars.Motor(data, hw, "HandsOffProtection", d => d.Protection, "base-protection"));
            r.Bind(FfbReverseUri,             Scalars.Motor(data, hw, "FfbReverse", d => d.FfbReverse, "base-ffb-reverse"));
            r.Bind(PeakTorqueUri,             Scalars.Motor(data, hw, "PeakTorque", d => d.Torque, "base-torque"));

            // CBOR map properties.
            r.Bind(LimitAngleUri,             new MotorLimitAngleResource(data, hw));
            r.Bind(EqualizerAmpUri,           new MotorEqualizerAmpResource(data, hw));

            // Vendor gaps — explicit BadRequest on POST.
            r.Bind(MotorMoveToUri,            new MotorMoveToResource());
            r.Bind(MotorStopMoveUri,          new MotorStopMoveResource());

            // Partner-API channels — one-shot capability probes that PitHouse
            // forwards to wheelbase EEPROM. See class docs for CDC mapping.
            r.Bind(FeedforwardUri,            new MotorFeedforwardResource(hw));
            r.Bind(HighFrequencyTorqueUri,    new MotorHighFrequencyTorqueResource(hw));
            r.Bind(SetMotorRunStateUri,       new MotorSetMotorRunStateResource(hw));
        }
    }
}
