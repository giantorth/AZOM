using System;
using System.Collections.Generic;
using System.Text;

namespace Azom.Telemetry.Sessions
{
    /// <summary>
    /// Session-0x01 host→wheel property push records (ff-tagged format):
    /// <c>ff &lt;size:u32 LE&gt; &lt;inner_crc32:u32 LE&gt; &lt;kind:u32 LE&gt; &lt;value LE&gt;</c>.
    /// See docs/protocol/findings/2026-04-29-session-01-property-push.md.
    /// </summary>
    public static class SessionPropertyPushBuilder
    {
        /// <summary>
        /// Property `kind` for dashboard display brightness (u32 0–100).
        /// </summary>
        public const uint KindDashBrightness = 1;

        /// <summary>
        /// Property `kind` for display standby timeout (u64 milliseconds).
        /// </summary>
        public const uint KindDashStandbyMs = 10;

        /// <summary>
        /// Property `kind` for the VGS display-rotation mode (single-byte value:
        /// 0=off, 1=smooth, 2=immediate). The wheel senses its own rotation with
        /// an internal IMU and counter-rotates the dashboard to keep it upright;
        /// this push only selects <i>how</i> it counter-rotates. Reverse-engineered
        /// from VGS PitHouse captures — see
        /// docs/protocol/sessions/session-0x02-ff-init.md § Runtime property pushes.
        /// Unlike brightness (u32) / standby (u64) this carries a 1-byte value
        /// (wire size=5); build with <see cref="BuildU8Body"/>.
        /// </summary>
        public const uint KindDashDisplayRotation = 5;

        /// <summary>
        /// Property `kind` for the device display-log pull request (u32 = the
        /// maximum number of log lines wanted; PitHouse always asks for 100).
        /// The device answers with a record of the SAME kind carrying a zlib'd
        /// UTF-16BE line list — so kind=14 is bidirectional and the directions
        /// are told apart by value size (4 bytes = request, larger = payload).
        /// See docs/protocol/sessions/session-0x02-ff-init.md § Device log pull.
        /// </summary>
        public const uint KindDeviceLogRequest = 14;

        /// <summary>
        /// Property `kind` for the device display-log receipt (u32 = how many
        /// lines the host consumed). The device CLEARS that many lines from its
        /// own buffer, so this is what advances the read cursor.
        /// </summary>
        public const uint KindDeviceLogReceipt = 15;

        /// <summary>
        /// Field1 constant for the dashboard-switch FF-record. Verified
        /// in capture <c>automobilista-switch-dashboard-many-ends-on-grids-1.2.6.17.pcapng</c>
        /// and <c>wireshark/csp/startup, change knob colors, ...pcapng</c>.
        /// </summary>
        public const uint DashSwitchField1 = 4;

        /// <summary>
        /// Build the net-data body for a u32-valued property (e.g. brightness).
        /// </summary>
        public static byte[] BuildU32Body(uint kind, uint value)
        {
            // size = kind(4) + value(4) = 8
            var kv = new byte[8];
            WriteU32LE(kv, 0, kind);
            WriteU32LE(kv, 4, value);
            return WrapFfRecord(kv);
        }

        /// <summary>
        /// Build the net-data body for a single-byte-valued property (e.g. the
        /// VGS display-rotation mode). Wire size = kind(4) + value(1) = 5.
        /// </summary>
        public static byte[] BuildU8Body(uint kind, byte value)
        {
            // size = kind(4) + value(1) = 5
            var kv = new byte[5];
            WriteU32LE(kv, 0, kind);
            kv[4] = value;
            return WrapFfRecord(kv);
        }

        /// <summary>
        /// Build the net-data body for a u64-valued property (e.g. standby ms).
        /// </summary>
        public static byte[] BuildU64Body(uint kind, ulong value)
        {
            // size = kind(4) + value(8) = 12
            var kv = new byte[12];
            WriteU32LE(kv, 0, kind);
            WriteU64LE(kv, 4, value);
            return WrapFfRecord(kv);
        }

        /// <summary>Dashboard-switch FF record. <paramref name="slotIndex"/> = 0-based configJsonList
        /// index, <paramref name="pageIndex"/> = 0-based page within that dashboard.</summary>
        public static byte[] BuildDashboardSwitchBody(uint slotIndex, uint pageIndex)
        {
            var kv = new byte[12];
            WriteU32LE(kv, 0, DashSwitchField1);  // field1 = 4
            WriteU32LE(kv, 4, slotIndex);          // field2 = 0-based configJsonList index
            WriteU32LE(kv, 8, pageIndex);          // field3 = 0-based page
            return WrapFfRecord(kv);
        }

        /// <summary>
        /// Session-init record #1 (kind=2) on sess=0x02: sets the display's clock.
        /// Body: <c>[unix_seconds:u32 LE | 00 00 00 00 | utc_offset_seconds:i32 LE]</c>.
        /// Required so the wheel echoes dashboard-switch FF records.
        /// </summary>
        public static byte[] BuildSessionInitField2Body()
        {
            var kv = new byte[16];
            WriteU32LE(kv, 0, 2u);
            var now = DateTimeOffset.Now;
            WriteU32LE(kv, 4, (uint)now.ToUnixTimeSeconds());
            // bytes 8-11 stay zero
            WriteU32LE(kv, 12, unchecked((uint)(int)now.Offset.TotalSeconds));
            return WrapFfRecord(kv);
        }

        /// <summary>
        /// Session-init record #2 (kind=7, `init_enum`). Value is the CONSTANT
        /// <c>[3][0]</c> — not a dashboard slot index, which is what this used
        /// to emit.
        ///
        /// Verified 2026-08-07 against <c>bridge-20260731-064830.jsonl</c>: all
        /// 34 kind=7 records in the capture are byte-identical
        /// (<c>ff 0c 00 00 00 | 03 28 c2 81 | 07 00 00 00 | 03 00 00 00 00 00 00 00</c>)
        /// across several reconnects and a dashboard switch, so the field cannot
        /// be slot-dependent. Matches the decode already recorded in
        /// docs/protocol/findings/2026-05-04-init-sequence.md ("always val=3").
        /// Emitting 0 here left the wheel's FF-record layer dormant — it never
        /// answered with kind=9/10/16.
        /// </summary>
        public static byte[] BuildSessionInitField7Body()
        {
            var kv = new byte[12];
            WriteU32LE(kv, 0, 7u);
            WriteU32LE(kv, 4, InitEnumValue);
            WriteU32LE(kv, 8, 0u);
            return WrapFfRecord(kv);
        }

        /// <summary>The display's storage, sent b2h about every 10 s: free and total bytes, u64 LE each.</summary>
        public const uint KindStorage = 16;

        public static bool TryParseStorage(byte[] value, out long free, out long total)
        {
            free = total = 0;
            if (value.Length != 16) return false;
            free = BitConverter.ToInt64(value, 0);
            total = BitConverter.ToInt64(value, 8);
            return total > 0 && free >= 0 && free <= total;
        }

        /// <summary>Multi-mode dial label table (wheel stores it; sent b2h at session init).</summary>
        public const uint MultiDialLabelsKind = 18;

        /// <summary>
        /// kind=18 multi-mode dial labels: the whole table, per position
        /// <c>[idx:u32 BE] [len:u32 BE][left UTF-16BE] [len:u32 BE][right UTF-16BE]</c>.
        /// Lengths and text are big-endian, unlike the LE envelope.
        /// </summary>
        public static byte[] BuildMultiDialLabelsBody(IReadOnlyList<(string Left, string Right)> labels)
        {
            var enc = Encoding.BigEndianUnicode;
            var kv = new List<byte>(4 + labels.Count * 12);
            kv.Add((byte)MultiDialLabelsKind); kv.Add(0); kv.Add(0); kv.Add(0);
            for (int i = 0; i < labels.Count; i++)
            {
                AddU32BE(kv, (uint)i);
                foreach (var text in new[] { labels[i].Left, labels[i].Right })
                {
                    byte[] b = enc.GetBytes(text ?? "");
                    AddU32BE(kv, (uint)b.Length);
                    kv.AddRange(b);
                }
            }
            return WrapFfRecord(kv.ToArray());
        }

        /// <summary>Parse a kind=18 value (bytes after the kind) back into its label table.</summary>
        public static bool TryParseMultiDialLabels(byte[] value, out List<(string Left, string Right)> labels)
        {
            labels = new List<(string, string)>();
            var enc = Encoding.BigEndianUnicode;
            int p = 0;
            while (p < value.Length)
            {
                if (p + 4 > value.Length) return false;
                p += 4; // index
                var pair = new string[2];
                for (int f = 0; f < 2; f++)
                {
                    if (p + 4 > value.Length) return false;
                    uint len = ReadU32BE(value, p);
                    p += 4;
                    if (len > (uint)(value.Length - p) || (len & 1) != 0) return false;
                    pair[f] = enc.GetString(value, p, (int)len);
                    p += (int)len;
                }
                labels.Add((pair[0], pair[1]));
            }
            return true;
        }

        private static void AddU32BE(List<byte> buf, uint value)
        {
            buf.Add((byte)(value >> 24));
            buf.Add((byte)(value >> 16));
            buf.Add((byte)(value >> 8));
            buf.Add((byte)value);
        }

        private static uint ReadU32BE(byte[] buf, int offset)
            => (uint)(buf[offset] << 24 | buf[offset + 1] << 16 | buf[offset + 2] << 8 | buf[offset + 3]);

        /// <summary>Constant carried by the kind=7 init record.</summary>
        private const uint InitEnumValue = 3;

        internal static byte[] WrapFfRecord(byte[] kindAndValue)
        {
            int size = kindAndValue.Length;                 // 4 + sizeof(value)
            uint innerCrc = global::Azom.Telemetry.Frames.TierDefinitionBuilder
                .Crc32(kindAndValue, 0, size);

            var body = new byte[1 + 4 + 4 + size];
            body[0] = 0xFF;
            WriteU32LE(body, 1, (uint)size);
            WriteU32LE(body, 5, innerCrc);
            Array.Copy(kindAndValue, 0, body, 9, size);
            return body;
        }

        private static void WriteU32LE(byte[] buf, int offset, uint value)
        {
            buf[offset]     = (byte)(value & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
            buf[offset + 2] = (byte)((value >> 16) & 0xFF);
            buf[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static void WriteU64LE(byte[] buf, int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
                buf[offset + i] = (byte)((value >> (8 * i)) & 0xFF);
        }
    }
}
