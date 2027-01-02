using System;
using System.Text;
using Azom.Protocol;

namespace Azom.Devices
{
    /// <summary>What one screen's display MCU answered to the 0x43-wrapped identity probe.
    /// The wheel's screen and a dash each have their own.</summary>
    public sealed class DisplayIdentity
    {
        public volatile string ModelName = "";
        public volatile string HwVersion = "";
        public volatile string SwVersion = "";
        public volatile string SerialNumber = "";
        public volatile int SubDeviceCount;
        public volatile int DevicePresence;
        /// <summary>12-byte MCU UID; PitHouse names its synced dashboard folder after it.</summary>
        public volatile byte[] McuUid = Array.Empty<byte>();
        public volatile byte[] DeviceType = Array.Empty<byte>();
        public volatile byte[] Capabilities = Array.Empty<byte>();
        public volatile byte[] Identity11 = Array.Empty<byte>();

        /// <summary>Any identifying field arrived. Some displays (W17) leave the model name empty.</summary>
        public bool Answered =>
            ModelName.Length > 0 || HwVersion.Length > 0 || SwVersion.Length > 0 || McuUid.Length > 0;

        /// <summary>True when a display reply comes from a dash (bridged 0x14, or 0x12 on a
        /// CM2's own USB) rather than the wheel. Accepts the raw nibble-swapped id too.</summary>
        public static bool IsDash(byte deviceId) =>
            deviceId == MozaProtocol.DeviceDash || deviceId == MozaProtocol.DashDeviceIdSwapped
            || deviceId == MozaProtocol.DeviceMain || deviceId == MozaProtocol.SwapNibbles(MozaProtocol.DeviceMain);

        /// <summary>Store a "display-*" reply; false when the name isn't one.</summary>
        public bool TryUpdate(string name, byte[] data)
        {
            switch (name)
            {
                case "display-model-name": ModelName = Text(data); return true;
                case "display-hw-version": HwVersion = Text(data); return true;
                case "display-sw-version": SwVersion = Text(data); return true;
                case "display-serial": SerialNumber = Text(data); return true;
                case "display-presence": if (data.Length >= 1) SubDeviceCount = data[0]; return true;
                case "display-device-presence": if (data.Length >= 1) DevicePresence = data[0]; return true;
                case "display-mcu-uid": McuUid = (byte[])data.Clone(); return true;
                case "display-device-type": DeviceType = (byte[])data.Clone(); return true;
                case "display-capabilities": Capabilities = (byte[])data.Clone(); return true;
                case "display-identity-11": Identity11 = (byte[])data.Clone(); return true;
                default: return false;
            }
        }

        public void Clear()
        {
            ModelName = HwVersion = SwVersion = SerialNumber = "";
            SubDeviceCount = DevicePresence = 0;
            McuUid = DeviceType = Capabilities = Identity11 = Array.Empty<byte>();
        }

        private static string Text(byte[] data)
        {
            int end = Array.IndexOf(data, (byte)0);
            return Encoding.ASCII.GetString(data, 0, end < 0 ? data.Length : end).Trim();
        }
    }
}
