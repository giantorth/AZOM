using System;
using System.Threading;
using SimHub.Plugins.Motion.Geometry;

namespace MozaPlugin.Integration.Motion
{
    /// <summary>
    /// The pivot SimHub's VR motion compensation needs for the HMA150, which <see cref="MozaHma150BypassGeometry"/>
    /// writes into every result in place of the bypass's (0, 0, 0) at the seat. From the controller's
    /// front-to-rear actuator spacing and the seat measurements in the output settings, in the convention
    /// of SimHub's own "3 DOFs / 4 corners" geometry (<c>Geometry3Dof4Linear</c>): surge = seat-from-front
    /// actuators − length / 2, sway 0, heave = seat height above the floor with the actuators fully
    /// retracted + the rise to the centre position. The MC places it at (sway, surge,
    /// −(<c>SeatToPivotHeightMm</c> + heave)) from the seat; the bypass's <c>SeatToPivotHeightMm</c> stays 0.
    /// The running output publishes its measurements (<see cref="Publish"/>); the geometry reads them on
    /// SimHub's motion thread, with the platform's expected tilt in manual mode (<see cref="TryPlatformTilt"/>).
    /// See docs/simhub.md § Motion compensation with the HMA150.
    /// </summary>
    internal static class Hma150MotionCompensation
    {
        /// <summary>
        /// Rise of the platform from parked to the centre (ready) position: the controller logs every
        /// actuator at −80 mm in standby and 0 at the ready position (docs/protocol/motion/firmware-log-0x0E.md).
        /// SimHub's 4-corner geometry uses stroke / 2 here.
        /// </summary>
        public const double ParkToCentreMm = 80.0;

        private sealed class Seat
        {
            public Seat(object owner, double fromFrontMm, double heightMm)
            {
                Owner = owner;
                FromFrontMm = fromFrontMm;
                HeightMm = heightMm;
            }

            public readonly object Owner;
            public readonly double FromFrontMm, HeightMm;
        }

        private static Seat? s_seat;

        /// <summary>
        /// The pivot relative to the seat, as <c>MotionCompensationRotationCenter</c> takes it (mm);
        /// false until the controller's spacing has been read and both seat measurements are set.
        /// </summary>
        public static bool TryPivot(double? rigLengthMm, double seatFromFrontMm, double seatHeightMm,
            out double surge, out double heave)
        {
            surge = heave = 0.0;
            if (rigLengthMm == null || seatFromFrontMm <= 0 || seatHeightMm <= 0) return false;
            surge = seatFromFrontMm - rigLengthMm.Value / 2.0;
            heave = seatHeightMm + ParkToCentreMm;
            return true;
        }

        /// <summary>A running HMA150 output's seat measurements, for the pivot. Called on every update.</summary>
        public static void Publish(object owner, MozaHma150OutputSettings settings)
        {
            var seat = Volatile.Read(ref s_seat);
            if (seat != null && ReferenceEquals(seat.Owner, owner)
                && seat.FromFrontMm == settings.McSeatFromFrontMm && seat.HeightMm == settings.McSeatHeightMm)
                return;
            Volatile.Write(ref s_seat, new Seat(owner, settings.McSeatFromFrontMm, settings.McSeatHeightMm));
        }

        /// <summary>Stop using <paramref name="owner"/>'s measurements (output stopped or disposed).</summary>
        public static void Withdraw(object owner)
        {
            var seat = Volatile.Read(ref s_seat);
            if (seat != null && ReferenceEquals(seat.Owner, owner)) Interlocked.CompareExchange(ref s_seat, null, seat);
        }

        /// <summary>
        /// Motion thread: the pivot from the published measurements, <paramref name="last"/> again while
        /// it is unchanged; null while there is none.
        /// </summary>
        public static RotationCenter? Pivot(RotationCenter? last)
        {
            var seat = Volatile.Read(ref s_seat);
            if (seat == null || !TryPivot(MozaPlugin.SharedMotionController?.RigLengthReadMm, seat.FromFrontMm,
                    seat.HeightMm, out double surge, out double heave))
                return null;
            return last != null && last.Surge == surge && last.Sway == 0.0 && last.Heave == heave
                ? last
                : new RotationCenter { Surge = surge, Sway = 0.0, Heave = heave };
        }

        /// <summary>
        /// Motion thread: in manual mode, pitch and roll (SimHub's pose signs, degrees) the platform is
        /// expected to be at now; false otherwise.
        /// </summary>
        public static bool TryPlatformTilt(out double pitchDegrees, out double rollDegrees)
        {
            pitchDegrees = rollDegrees = 0.0;
            var lane = MozaPlugin.SharedMotionController;
            if (lane == null || !lane.TryManualPlatformTilt(out double pitch, out double roll)) return false;
            // SimHub's +pitch lowers the front; manual mode's raises it.
            pitchDegrees = -pitch * 180.0 / Math.PI;
            rollDegrees = roll * 180.0 / Math.PI;
            return true;
        }
    }
}
