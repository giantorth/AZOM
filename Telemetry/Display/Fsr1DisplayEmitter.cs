using System;
using MozaPlugin.Protocol;

namespace MozaPlugin.Telemetry.Display
{
    /// <summary>
    /// Builds the group-<c>0x42</c> fixed-schema display records for the FSR V1
    /// display wheel ("FSR1", firmware model-name <c>FSR</c>, hw <c>RS21-D03</c>),
    /// driven by <see cref="Fsr1DashboardCatalog"/>.
    ///
    /// This wheel does NOT use the standard tier-definition telemetry path. Instead
    /// the host pushes pre-computed display values as fixed-length records:
    /// <code>7E &lt;len&gt; 42 17 [type][b1][b2]&lt;fixed-layout data&gt; &lt;csum&gt;</code>
    /// Record types are enumerated once at startup with all-zero payloads
    /// ("declaration"); at runtime the live dashboards carry values at ~28 Hz.
    /// <c>b1:b2</c> is a big-endian invalid mask — bit N set makes the wheel draw "-"
    /// for the record's encoder input N (<see cref="Fsr1FieldDef.MaskBit"/>).
    /// See docs/protocol/devices/wheel-0x17.md § Group 0x42.
    ///
    /// Frame STRUCTURE (types, lengths, the type-02 byte layout, checksum) is proven
    /// against the captures; field semantics live in the catalog. Pure / static so it
    /// is unit-testable without a connection — <see cref="TelemetrySender"/> owns the
    /// timer, value resolution, and send cadence.
    /// </summary>
    internal static class Fsr1DisplayEmitter
    {
        private const byte Group = 0x42;
        private const byte Dev = MozaProtocol.DeviceWheel; // 0x17

        /// <summary>Engine-running anchor value (group-0x42 0x4B flag byte).</summary>
        internal const byte EngineFlagValue = 0x4B;

        /// <summary>
        /// Startup declaration sweep: one all-zero frame per catalog record type
        /// (b1=b2=0). Byte-identical to the first-seen frames in the captures.
        /// </summary>
        internal static readonly byte[][] DeclarationSweep = BuildDeclarationSweep();

        /// <summary>Group-0x43 1-byte keepalive poll (<c>7E 01 43 17 00 E6</c>), ~1 Hz.</summary>
        internal static readonly byte[] Keepalive43 =
            BuildRaw(new byte[] { 0x7E, 0x01, 0x43, Dev, 0x00 });

        /// <summary>Highest valid dashboard/page index (0..18 observed).</summary>
        internal const int MaxDashboardIndex = 18;

        /// <summary>
        /// Host-initiated dashboard-select command — group <c>0x32</c>, cmd <c>0x81</c>,
        /// big-endian u32 page index (<c>7E 05 32 17 81 00 00 00 &lt;index&gt;</c>). The
        /// wheel switches its displayed dashboard to <paramref name="index"/> and acks
        /// with <c>B2 71 81 00 00 00 &lt;index&gt;</c>. Verified against
        /// <c>usb-capture/fsr1/dashboard change through pithouse…</c> (7/7). See
        /// docs/protocol/devices/wheel-0x17.md § Group 0x42 "Dashboard switching".
        /// </summary>
        internal static byte[] BuildSelect(int index)
        {
            if (index < 0) index = 0;
            if (index > MaxDashboardIndex) index = MaxDashboardIndex;
            return BuildRaw(new byte[]
            {
                0x7E, 0x05, 0x32, Dev, 0x81,
                (byte)((index >> 24) & 0xFF), (byte)((index >> 16) & 0xFF),
                (byte)((index >> 8) & 0xFF), (byte)(index & 0xFF),
            });
        }

        /// <summary>
        /// Display brightness write + commit pair — group <c>0x32</c> cmd <c>0x00</c>
        /// then <c>0x80</c>, big-endian u32 percent 0–100 (PitHouse "brightness
        /// changes" capture; the wheel echoes "Table 7, Param 5 Written: N").
        /// The value is PERSISTED to wheel EEPROM — emit only on committed user
        /// intent (debounced slider release), never periodically and never as a
        /// connect-time re-apply (the wheel remembers it across power cycles).
        /// </summary>
        internal static byte[][] BuildBrightness(int percent)
        {
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;
            byte[] One(byte cmd) => BuildRaw(new byte[]
            {
                0x7E, 0x05, 0x32, Dev, cmd, 0x00, 0x00, 0x00, (byte)percent,
            });
            return new[] { One(0x00), One(0x80) };
        }

        private static byte[][] BuildDeclarationSweep()
        {
            var all = Fsr1DashboardCatalog.Dashboards;
            var sweep = new byte[all.Length][];
            for (int i = 0; i < all.Length; i++)
                sweep[i] = BuildZeroRecord(all[i].RecordType, all[i].PayloadLen);
            return sweep;
        }

        /// <summary>Build an all-zero declaration frame (b1=b2=0) for a record type.</summary>
        private static byte[] BuildZeroRecord(byte type, int payloadLen)
        {
            var frame = NewFrame(type, payloadLen, invalidMask: 0);
            Finish(frame);
            return frame;
        }

        /// <summary>All-zero declaration frame for one dashboard (sent on switch,
        /// mirroring PitHouse's re-declare-then-stream behaviour).</summary>
        internal static byte[] BuildDeclaration(Fsr1Dashboard dash) =>
            BuildZeroRecord(dash.RecordType, dash.PayloadLen);

        /// <summary>
        /// Diagnostic single-byte probe record: all data bytes are 0 except payload
        /// offset <paramref name="probeOffset"/>, set to <paramref name="value"/>
        /// (pass <c>probeOffset &lt; 5</c> for an all-zero anchored record). Streaming
        /// this while ramping <paramref name="value"/> and stepping the offset isolates
        /// one byte at a time: exactly one on-screen box animates, so the offset where
        /// the active box CHANGES is a field boundary and the run of consecutive offsets
        /// driving the SAME box is the field width. The invalid mask is clear so every
        /// box renders its byte; offsets 3–4 stay 0 (padding).
        /// </summary>
        internal static byte[] BuildProbeRecord(Fsr1Dashboard dash, int probeOffset, int value)
        {
            if (dash == null) throw new ArgumentNullException(nameof(dash));
            var frame = NewFrame(dash.RecordType, dash.PayloadLen, invalidMask: 0);
            if (probeOffset >= 5 && probeOffset < dash.PayloadLen)
                frame[4 + probeOffset] = (byte)(value & 0xFF);
            Finish(frame);
            return frame;
        }

        /// <summary>
        /// Pack a record from a resolved gapless partition (see
        /// <see cref="Fsr1DashboardCatalog.ResolvePartition"/>): each slot's value comes from
        /// <paramref name="valueFor"/> and is written at the slot's offsets/encoding. The
        /// partition guarantees every data byte is covered exactly once. A null value (no
        /// source) is written as 0 and sets the field's invalid-mask bit, so the wheel draws
        /// "-"; a bit shared by several fields is set only when none of them has a value.
        /// </summary>
        internal static byte[] BuildRecord(
            Fsr1Dashboard dash,
            System.Collections.Generic.IReadOnlyList<Fsr1Slot> partition,
            Func<Fsr1Slot, long?> valueFor)
        {
            if (dash == null) throw new ArgumentNullException(nameof(dash));
            var frame = NewFrame(dash.RecordType, dash.PayloadLen, invalidMask: 0);
            int missing = 0, present = 0;
            foreach (var slot in partition)
            {
                long? v = valueFor(slot);
                int bit = slot.Field.MaskBit;
                if (bit >= 0 && bit < 16)
                {
                    if (v.HasValue) present |= 1 << bit;
                    else missing |= 1 << bit;
                }
                if (slot.IsByteAligned) WriteField(frame, slot.Offsets, slot.Enc, v ?? 0);
                else WriteBits(frame, slot.BitOffset, slot.BitWidth, v ?? 0, slot.MsbFirst);
            }
            WriteInvalidMask(frame, missing & ~present);
            Finish(frame);
            return frame;
        }

        /// <summary>
        /// Diagnostic field-span probe record: all data bytes are 0 except the contiguous
        /// span <paramref name="startOff"/>..<paramref name="endOff"/> (inclusive), each set
        /// to <paramref name="value"/>. Lights exactly the on-screen box(es) the edited
        /// field's CURRENT span feeds, so the user watches the box move/grow as the boundary
        /// steppers change the span. The invalid mask is clear; offsets 3–4 stay 0 (padding).
        /// </summary>
        internal static byte[] BuildProbeSpanRecord(Fsr1Dashboard dash, int startOff, int endOff, int value)
        {
            if (dash == null) throw new ArgumentNullException(nameof(dash));
            var frame = NewFrame(dash.RecordType, dash.PayloadLen, invalidMask: 0);
            int max = dash.PayloadLen - 1;
            for (int o = startOff; o <= endOff; o++)
                if (o >= 5 && o <= max) frame[4 + o] = (byte)(value & 0xFF);
            Finish(frame);
            return frame;
        }

        /// <summary>
        /// Bit-packed field-span probe: pack the record with its REAL live values, then overlay the
        /// ramp onto ONLY the probed field's bits. Because a packed field shares a byte with its
        /// neighbour, zeroing the byte (as <see cref="BuildProbeSpanRecord"/> does) would blank the
        /// neighbour's box too — the overlay leaves every other field showing steady telemetry so
        /// exactly the probed box animates, which is what lets the user tell the two apart.
        /// The invalid mask is clear so the probed box renders even when its source has no value.
        /// </summary>
        internal static byte[] BuildBitProbeRecord(
            Fsr1Dashboard dash,
            System.Collections.Generic.IReadOnlyList<Fsr1Slot> partition,
            Func<Fsr1Slot, long?> valueFor,
            int bitOffset, int bitWidth, int probeValue, bool msbFirst)
        {
            if (dash == null) throw new ArgumentNullException(nameof(dash));
            var frame = NewFrame(dash.RecordType, dash.PayloadLen, invalidMask: 0);
            foreach (var slot in partition)
            {
                long v = valueFor(slot) ?? 0;
                if (slot.IsByteAligned) WriteField(frame, slot.Offsets, slot.Enc, v);
                else WriteBits(frame, slot.BitOffset, slot.BitWidth, v, slot.MsbFirst);
            }
            WriteBits(frame, bitOffset, bitWidth, probeValue, msbFirst);   // overlay AFTER live pack, BEFORE checksum
            Finish(frame);
            return frame;
        }

        // 7E | len | grp | dev | payload(payloadLen) | csum ; payload[0..2]=type,b1,b2
        private static byte[] NewFrame(byte type, int payloadLen, int invalidMask)
        {
            var frame = new byte[4 + payloadLen + 1];
            frame[0] = 0x7E;
            frame[1] = (byte)payloadLen;
            frame[2] = Group;
            frame[3] = Dev;
            frame[4] = type;
            WriteInvalidMask(frame, invalidMask);
            return frame;
        }

        // b1:b2 = invalid mask, big-endian.
        private static void WriteInvalidMask(byte[] frame, int mask)
        {
            frame[5] = (byte)((mask >> 8) & 0xFF);
            frame[6] = (byte)(mask & 0xFF);
        }

        private static void Finish(byte[] frame) =>
            frame[frame.Length - 1] = MozaProtocol.CalculateWireChecksum(frame, frame.Length - 1);

        // Pack value into the given contiguous payload offsets (payload offset N is at frame
        // index 4+N) with the given encoding; offsets MUST match the encoding's width.
        private static void WriteField(byte[] frame, int[] offsets, Fsr1Encoding enc, long value)
        {
            if (offsets == null || offsets.Length == 0) return;
            long v = value;
            if (v < 0) v = 0;
            long cap = Fsr1DashboardCatalog.OutputMaxFor(enc, 0);
            if (v > cap) v = cap;
            // Bounds-safe byte write (mirrors WriteBits): guard both the offsets array length
            // and the frame length, so a field whose resolved offsets are shorter than its
            // encoding needs (e.g. a U24 with <3 offsets after a bad override) writes what it
            // can and skips the rest — never throws and aborts the whole record/tick.
            void Put(int oi, byte b)
            {
                if (oi >= offsets.Length) return;
                int fi = 4 + offsets[oi];
                if (fi >= 0 && fi < frame.Length) frame[fi] = b;
            }
            switch (enc)
            {
                case Fsr1Encoding.U8:
                    Put(0, (byte)(v & 0xFF));
                    break;
                case Fsr1Encoding.U16_BE:
                    Put(0, (byte)((v >> 8) & 0xFF));
                    Put(1, (byte)(v & 0xFF));
                    break;
                case Fsr1Encoding.U16_LE:
                    Put(0, (byte)(v & 0xFF));
                    Put(1, (byte)((v >> 8) & 0xFF));
                    break;
                case Fsr1Encoding.U24_BE:
                    Put(0, (byte)((v >> 16) & 0xFF));
                    Put(1, (byte)((v >> 8) & 0xFF));
                    Put(2, (byte)(v & 0xFF));
                    break;
            }
        }

        // Pack a sub-byte / bit-packed value into [bitOffset, bitOffset+bitWidth) via read-modify-
        // write, so a shared byte's OTHER fields and any spare bits survive. LSB-FIRST — the FSR1
        // firmware wire order proven from PitHouse: the value's bit 0 (LSB) sits at the lowest bit
        // of the lowest byte. Payload bit b → frame[4 + (b>>3)], mask 1 << (b & 7). Value bit i →
        // bit (bitOffset + i). (msbFirst is accepted for signature compat but FSR1 is always LSB.)
        private static void WriteBits(byte[] frame, int bitOffset, int bitWidth, long value, bool msbFirst = false)
        {
            long max = Fsr1DashboardCatalog.BitOutputMax(bitWidth, 0);
            if (value < 0) value = 0; else if (value > max) value = max;
            for (int i = 0; i < bitWidth; i++)
            {
                int abs = bitOffset + i;                       // value LSB (i=0) at bitOffset
                int fi = 4 + (abs >> 3);
                if (fi < 0 || fi >= frame.Length) continue;    // defensive: clamp to frame
                int mask = 1 << (abs & 7);                     // LSB-first within the byte
                if (((value >> i) & 1) != 0) frame[fi] |= (byte)mask;
                else frame[fi] &= (byte)~mask;                 // clear-then-set: correct even if pre-set
            }
        }

        /// <summary>Append the wire checksum to a literal 7E…payload prefix.</summary>
        private static byte[] BuildRaw(byte[] prefix)
        {
            var frame = new byte[prefix.Length + 1];
            Array.Copy(prefix, frame, prefix.Length);
            frame[frame.Length - 1] = MozaProtocol.CalculateWireChecksum(frame, frame.Length - 1);
            return frame;
        }
    }
}
