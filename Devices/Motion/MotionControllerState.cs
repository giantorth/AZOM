using System;
using System.Collections.Generic;
using MozaPlugin.Protocol;

namespace MozaPlugin.Devices.Motion
{
    /// <summary>Where the motion lane is in its connect / engage lifecycle.</summary>
    public enum MotionLanePhase
    {
        Disconnected,
        Enrolling,
        Ready,
        SelfChecking,
        EnteringGame,
        Game,
        Disengaging,
        PortSelfTest,
        Faulted,
        /// <summary>Manual mode (Motion Manager's Manual Motion Test): controller mode 2, following <c>0x1E/07</c> setpoints.</summary>
        ManualTest,
    }

    /// <summary>
    /// Full control mode: the pose the lane last drove the controller to, as actuator travel (what the
    /// controller is expected to move after its own soft limits), with the half spacings it was computed from.
    /// </summary>
    public readonly struct MotionDrivenPose
    {
        public MotionDrivenPose(double pitchTravelMm, double rollTravelMm, double heaveMm,
            double controllerHalfLengthMm, double controllerHalfWidthMm)
        {
            PitchTravelMm = pitchTravelMm;
            RollTravelMm = rollTravelMm;
            HeaveMm = heaveMm;
            ControllerHalfLengthMm = controllerHalfLengthMm;
            ControllerHalfWidthMm = controllerHalfWidthMm;
        }

        /// <summary>Travel at an actuator from pitch and from roll (mm), sign of the frame's f0 / f1.</summary>
        public double PitchTravelMm { get; }
        public double RollTravelMm { get; }
        /// <summary>Heave the controller is expected to hold (mm, + up).</summary>
        public double HeaveMm { get; }
        /// <summary>Half the actuator spacing the controller computes with (its stored dimensions, or the lane's default).</summary>
        public double ControllerHalfLengthMm { get; }
        public double ControllerHalfWidthMm { get; }
    }

    /// <summary>Engage parameters. The effect sliders live on the controller and are not touched.</summary>
    public sealed class MotionEngageConfig
    {
        public int FrameIntervalMs = 30;
    }

    /// <summary>One Motion Effects slider pair as the controller holds it (0..1 each).</summary>
    public readonly struct MotionEffect
    {
        public readonly float Intensity;
        public readonly float Smoothness;

        public MotionEffect(float intensity, float smoothness)
        {
            Intensity = intensity;
            Smoothness = smoothness;
        }
    }

    public enum MotionConfigIssueKind
    {
        NotConnected,
        Enrolling,
        PortUnassigned,
        PortDuplicate,
        ActuatorsMissing,
        PortConfigPending,
    }

    /// <summary>A problem that blocks an engage. <see cref="Value"/> is the port, or the actuator count.</summary>
    public readonly struct MotionConfigIssue
    {
        public readonly MotionConfigIssueKind Kind;
        public readonly int Value;
        public readonly int Expected;
        public readonly MotionCorner Corner;

        public MotionConfigIssue(MotionConfigIssueKind kind, int value = 0, MotionCorner corner = MotionCorner.None, int expected = 0)
        {
            Kind = kind;
            Value = value;
            Corner = corner;
            Expected = expected;
        }

        public override string ToString() => Kind switch
        {
            MotionConfigIssueKind.PortUnassigned => $"port {MozaMotionProtocol.SocketNumber(Value)} has no corner",
            MotionConfigIssueKind.PortDuplicate => $"port {MozaMotionProtocol.SocketNumber(Value)} duplicates {Corner}",
            MotionConfigIssueKind.ActuatorsMissing => $"{Value} of {Expected} actuators",
            _ => Kind.ToString(),
        };
    }

    public sealed class MotionPortSnapshot
    {
        public int Port;
        public bool? Present;
        public byte Slave;
        public MotionCorner? Role;
        public uint StatusWord;
    }

    /// <summary>Point-in-time copy of the lane state for UI, diagnostics and properties.</summary>
    public sealed class MotionControllerSnapshot
    {
        public bool Present;
        public bool Connected;
        public string? PortName;
        public MotionLanePhase Phase;
        public string? FaultReason;

        public string ModelName = string.Empty;
        public string HardwareId = string.Empty;
        public string HardwareRevision = string.Empty;
        public string FirmwareVersion = string.Empty;
        public string HardwareVersion = string.Empty;
        public string Uid = string.Empty;

        public int SupportedActuators;
        public int PortCount;

        public int ModeTarget = -1;
        public int ModeCurrent = -1;
        public byte Flags;
        public int RunState = -1;
        public int ActuatorsPresent;
        public int ActuatorsEnrolled;
        public bool SelfCheckPassed;
        public IReadOnlyList<int> ActiveErrorCodes = Array.Empty<int>();

        public float? MaxStroke;
        public float? HapticIntensity;
        public float? RigLengthMm;
        public float? RigWidthMm;

        /// <summary>Per <see cref="MozaMotionProtocol.EffectSlots"/> entry; null until read.</summary>
        public MotionEffect?[] Effects = Array.Empty<MotionEffect?>();
        public MotionEffect? RoadDetail;

        public MotionPortSnapshot[] Ports = Array.Empty<MotionPortSnapshot>();
        public long FramesSent;
        public IReadOnlyList<string> RecentLog = Array.Empty<string>();
    }
}
