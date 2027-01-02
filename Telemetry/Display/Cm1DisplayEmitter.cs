using System;
using System.Collections.Generic;
using Azom.Protocol;

namespace Azom.Telemetry.Display
{
    /// <summary>
    /// Builds the group-<c>0x35</c> keyed value-stream frames for the CM1 base-bridged
    /// dash (device id <c>0x14</c>). Unlike the FSR1's positional group-0x42 records, the
    /// CM1 stream is flat: each record is a 16-bit field key followed by a big-endian
    /// float32 or int32 value (per key, see <see cref="Cm1FieldDef.Integer"/>):
    /// <code>7E &lt;6N&gt; 35 14  [&lt;keyHi&gt;&lt;keyLo&gt;&lt;value BE32&gt;] * N  &lt;csum&gt;</code>
    /// (group <c>0x36</c> is a lower-rate secondary stream, same record shape.) Records are
    /// streamed round-robin, 10 per frame. Handshake/switch mirror the FSR1 family but
    /// address dev <c>0x14</c>. Frame structure + encoding are proven against
    /// <c>FSR1_CM1.pcapng</c> (see <see cref="Cm1DashboardCatalog"/>). Pure/static so it is
    /// unit-testable without a connection.
    /// </summary>
    internal static class Cm1DisplayEmitter
    {
        internal const byte GroupPrimary = 0x35;
        internal const byte GroupSecondary = 0x36;
        private const byte Dev = MozaProtocol.DeviceDash; // 0x14

        internal const int RecordsPerFrame = 10;

        /// <summary>Group-0x43 1-byte session ping (<c>7E 01 43 14 00</c>), ~1 Hz.</summary>
        internal static readonly byte[] SessionPing =
            MozaFrame.Build(0x43, Dev, 0x00);

        /// <summary>Group-0x00 presence probe (<c>7E 00 00 14</c>); dash acks 0x80.</summary>
        internal static readonly byte[] PresenceProbe =
            MozaFrame.Build(0x00, Dev);

        internal const int MinDashboardIndex = Cm1DashboardCatalog.MinDashboardIndex;
        internal const int MaxDashboardIndex = Cm1DashboardCatalog.MaxDashboardIndex;

        /// <summary>One field's wire value: a field key + its 32 value bits.</summary>
        internal readonly struct Record
        {
            public readonly byte[] Key;   // 2 bytes, wire order
            public readonly uint Bits;
            public Record(byte[] key, float value) { Key = key; Bits = FloatBits.ToUInt32(value); }
            public Record(byte[] key, int value) { Key = key; Bits = unchecked((uint)value); }
        }

        /// <summary>Encode <paramref name="value"/> the way <paramref name="field"/>'s channel
        /// is typed: a rounded int32 or a float32.</summary>
        internal static Record Encode(Cm1FieldDef field, double value)
        {
            if (!field.Integer) return new Record(field.Key, (float)value);
            if (double.IsNaN(value)) value = 0;
            double r = Math.Round(value, MidpointRounding.AwayFromZero);
            return new Record(field.Key, (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, r)));
        }

        /// <summary>
        /// Host-initiated dashboard-select — group <c>0x32</c>, cmd <c>0x81</c>, big-endian
        /// u32 page index (<c>7E 05 32 14 81 00 00 00 &lt;index&gt;</c>). The dash switches its
        /// displayed page and acks with <c>B2 41 81 00 00 00 &lt;index&gt;</c>, and reports the
        /// new page via the <c>Table 7, Param 6 Written: N</c> log (group 0x0e). Verified
        /// against <c>FSR1_CM1.pcapng</c>.
        /// </summary>
        internal static byte[] BuildSelect(int index)
        {
            if (index < MinDashboardIndex) index = MinDashboardIndex;
            if (index > MaxDashboardIndex) index = MaxDashboardIndex;
            return MozaFrame.Build(0x32, Dev, 0x81,
                (byte)((index >> 24) & 0xFF), (byte)((index >> 16) & 0xFF),
                (byte)((index >> 8) & 0xFF), (byte)(index & 0xFF));
        }

        /// <summary>
        /// Build a value frame for <paramref name="records"/> (≤ <see cref="RecordsPerFrame"/>)
        /// on <paramref name="group"/> (0x35 primary / 0x36 secondary). Each record is 6
        /// bytes: 2-byte key + big-endian 32-bit value.
        /// </summary>
        internal static byte[] BuildValueFrame(byte group, IReadOnlyList<Record> records)
        {
            if (records == null) throw new ArgumentNullException(nameof(records));
            int n = records.Count;
            var frame = MozaFrame.Create(group, Dev, n * 6);
            int o = MozaFrame.PayloadOffset;
            for (int i = 0; i < n; i++)
            {
                var rec = records[i];
                frame[o++] = rec.Key[0];
                frame[o++] = rec.Key[1];
                frame[o++] = (byte)(rec.Bits >> 24);
                frame[o++] = (byte)(rec.Bits >> 16);
                frame[o++] = (byte)(rec.Bits >> 8);
                frame[o++] = (byte)rec.Bits;
            }
            return MozaFrame.Seal(frame);
        }
    }
}
