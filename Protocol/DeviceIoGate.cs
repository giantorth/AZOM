using System;
using System.Threading;

namespace Azom.Protocol
{
    /// <summary>Why the plugin is keeping off MOZA hardware. Holds combine.</summary>
    [Flags]
    internal enum DeviceIoHold
    {
        None = 0,
        /// <summary>The Connection toggle is off.</summary>
        ConnectionDisabled = 1,
        /// <summary>MOZA's firmware tool owns the devices (docs/firmware-update.md).</summary>
        FirmwareUpdate = 2,
    }

    /// <summary>
    /// Process-wide switch that refuses every open of a MOZA serial port or HID
    /// device while any hold is set. Checked at the open sites themselves
    /// (<see cref="MozaSerialConnection.Connect"/>, the HID readers), so no lane
    /// can reopen behind a release. Static: it outlives a plugin reload, like the
    /// port bookkeeping in <see cref="MozaSerialConnection"/>.
    /// </summary>
    internal static class DeviceIoGate
    {
        private static int s_holds;

        public static DeviceIoHold Holds => (DeviceIoHold)Volatile.Read(ref s_holds);

        public static bool IsHeld => Volatile.Read(ref s_holds) != 0;

        public static bool IsHeldFor(DeviceIoHold hold) => (Holds & hold) != 0;

        /// <summary>True when a device of <paramref name="vendorId"/> must not be opened.</summary>
        public static bool BlocksVendor(int vendorId) => IsHeld && vendorId == MozaPortDiscovery.MozaVid;

        /// <summary>Add <paramref name="hold"/>. True when the gate was open before.</summary>
        public static bool Hold(DeviceIoHold hold)
        {
            int prev, next;
            do
            {
                prev = Volatile.Read(ref s_holds);
                next = prev | (int)hold;
                if (next == prev) return false;
            } while (Interlocked.CompareExchange(ref s_holds, next, prev) != prev);
            MozaLog.Info($"[AZOM] Device I/O hold +{hold} → {(DeviceIoHold)next}");
            return prev == 0;
        }

        /// <summary>Drop <paramref name="hold"/>. True when that opened the gate.</summary>
        public static bool Release(DeviceIoHold hold)
        {
            int prev, next;
            do
            {
                prev = Volatile.Read(ref s_holds);
                next = prev & ~(int)hold;
                if (next == prev) return false;
            } while (Interlocked.CompareExchange(ref s_holds, next, prev) != prev);
            MozaLog.Info($"[AZOM] Device I/O hold -{hold} → {(DeviceIoHold)next}");
            return next == 0;
        }
    }
}
