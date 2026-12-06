using System;
using System.Collections.Generic;
using MozaPlugin.Protocol;

namespace MozaPlugin.Diagnostics
{
    /// <summary>
    /// Ring buffer of recent firmware-debug frames (raw wire group 0x0E,
    /// subtype 0x05) received from any of the wheel-bus devices (main bridge,
    /// wheel, display). The wheel firmware emits unsolicited ASCII status /
    /// log lines on this group during operation — e.g.
    /// <c>[INFO]param_manage.c:344 Table 10, Param 11 Written: 1114636288</c>.
    /// They are not part of the request/response protocol and the rest of the
    /// plugin ignores them, but they carry useful firmware-side visibility
    /// (parameter writes, init traces, occasional warnings) so we capture the
    /// most recent into a small ring buffer for the Diagnostics tab and bundle
    /// export. Subtype-0x03 error-code reports are counted per code alongside.
    ///
    /// Thread safety: a single shared lock guards all mutations. Writers run
    /// on the serial-read thread (one append per inbound 0x0E frame); the UI
    /// thread reads via <see cref="Snapshot"/>.
    /// </summary>
    public sealed class FirmwareDebugLog
    {
        /// <summary>Per-entry record exposed to readers.</summary>
        public readonly struct Entry
        {
            public readonly DateTime TimestampUtc;
            public readonly string SourceName;
            public readonly string Text;

            public Entry(DateTime timestampUtc, string sourceName, string text)
            {
                TimestampUtc = timestampUtc;
                SourceName = sourceName;
                Text = text;
            }
        }

        // Cap covers a few minutes of dense init chatter (observed ~4/s during
        // active dashboard switches, lower at idle). Older entries drop
        // silently. Each entry is small (timestamp + ~60 char string), so the
        // total memory footprint at full capacity is < 32 kB.
        private const int MaxEntries = 256;

        private readonly LinkedList<Entry> _entries = new LinkedList<Entry>();
        private readonly object _gate = new object();
        private long _totalReceived;

        // ── Wheel param-store fault tracking ────────────────────────────────
        // A wedged wheel parameter subsystem logs "Table Id N, ParamAddr M:
        // Failed to Write" (retried ~1 Hz by the firmware, forever) and
        // wholesale "Table N: Failed to Read Parameter M" sweeps. The display's
        // config lives in those tables, so this state = dark display until the
        // wheel is power-cycled (2026-08-06 FSR1 crash bundles). Count both so
        // diagnostics can name the fault instead of showing a mystery.
        private long _paramWriteFails;
        private long _paramReadFails;
        private DateTime _firstParamFailUtc;
        private DateTime _lastParamFailUtc;

        /// <summary>One error code a device keeps reporting (subtype-0x03 frames).</summary>
        public readonly struct ErrorCodeReport
        {
            public readonly string SourceName;
            public readonly int Code;
            public readonly long Count;
            public readonly DateTime FirstUtc;
            public readonly DateTime LastUtc;

            public ErrorCodeReport(string sourceName, int code, long count, DateTime firstUtc, DateTime lastUtc)
            {
                SourceName = sourceName;
                Code = code;
                Count = count;
                FirstUtc = firstUtc;
                LastUtc = lastUtc;
            }
        }

        // Kept apart from the ring: an active error is re-sent about once a second
        // per code, which would push the log lines out.
        private readonly Dictionary<(string Source, int Code), ErrorCodeReport> _errorCodes =
            new Dictionary<(string Source, int Code), ErrorCodeReport>();

        /// <summary>
        /// Record a firmware-debug frame. <paramref name="rawDeviceId"/> is the
        /// nibble-swapped device byte from the wire (0x21 main bridge,
        /// 0x71 / 0x51 wheel, 0xB1 display) — passed in raw form so the source label
        /// can be derived locally and the caller doesn't need to know the swap.
        /// Empty text is recorded too (continuation frames split mid-string)
        /// so the ordering between adjacent fragments is preserved.
        /// </summary>
        public void Record(byte rawDeviceId, string text, string? sourceName = null)
        {
            var entry = new Entry(
                DateTime.UtcNow,
                sourceName ?? SourceNameFor(rawDeviceId),
                text ?? string.Empty);
            lock (_gate)
            {
                _entries.AddLast(entry);
                while (_entries.Count > MaxEntries)
                    _entries.RemoveFirst();
                _totalReceived++;
                // Wheel param-store failures. The write-fail line is split
                // across two frames at a point that moves with the digit count
                // ("…Failed to Wri" + "te", "…Failed to Wr" + "ite"), so match its
                // "Table Id N, ParamAddr M:" prefix — read-fail and "Written" lines
                // never carry "ParamAddr".
                if (IsWheelSource(rawDeviceId) && text != null)
                {
                    bool w = text.Contains("ParamAddr");
                    bool r = !w && text.Contains("Failed to Read Parameter");
                    if (w || r)
                    {
                        if (w) _paramWriteFails++; else _paramReadFails++;
                        _recentParamFails.Enqueue(entry.TimestampUtc);
                        TrimStormWindow(entry.TimestampUtc);
                        if (_firstParamFailUtc == default) _firstParamFailUtc = entry.TimestampUtc;
                        _lastParamFailUtc = entry.TimestampUtc;
                    }
                }
            }
        }

        /// <summary>
        /// Record an inbound group-0x0E frame (dispatch layout, framing stripped):
        /// a <c>[0x0E][dev][0x05][ascii…]</c> log line, whose text is returned, or a
        /// <c>[0x0E][dev][0x03][code hi][code lo]…</c> error-code report, counted per
        /// code. Returns null for anything but a log line. <paramref name="sourceName"/>
        /// overrides the label derived from the device byte (a standalone device's
        /// 0x21 isn't the base).
        /// </summary>
        public string? RecordFrame(byte[] data, string? sourceName = null)
        {
            if (data == null || data.Length < 4 || data[0] != 0x0E)
                return null;
            if (data[2] == 0x03)
            {
                if (data.Length >= 5)
                    RecordErrorCode(sourceName ?? SourceNameFor(data[1]), (data[3] << 8) | data[4]);
                return null;
            }
            if (data[2] != 0x05)
                return null;
            string text;
            try
            {
                // Trim newline / null padding; non-printables decode as '?'.
                text = System.Text.Encoding.ASCII
                    .GetString(data, 3, data.Length - 3)
                    .TrimEnd('\n', '\r', '\0');
            }
            catch
            {
                text = $"<{data.Length - 3} bytes>";
            }
            Record(data[1], text, sourceName);
            return text;
        }

        private void RecordErrorCode(string source, int code)
        {
            var now = DateTime.UtcNow;
            lock (_gate)
            {
                var key = (source, code);
                _errorCodes[key] = _errorCodes.TryGetValue(key, out var prev)
                    ? new ErrorCodeReport(source, code, prev.Count + 1, prev.FirstUtc, now)
                    : new ErrorCodeReport(source, code, 1, now, now);
            }
        }

        /// <summary>Error codes reported since the connection opened, one entry per
        /// (source, code), in first-seen order.</summary>
        public ErrorCodeReport[] ErrorCodeSnapshot()
        {
            lock (_gate)
            {
                var arr = new ErrorCodeReport[_errorCodes.Count];
                _errorCodes.Values.CopyTo(arr, 0);
                Array.Sort(arr, (a, b) => a.FirstUtc.CompareTo(b.FirstUtc));
                return arr;
            }
        }

        /// <summary>Wheel param-store fault summary: (write-fail count, read-fail
        /// count, first seen, last seen). Counts are connection-lifetime (cleared
        /// with <see cref="Clear"/>). Zero counts = no fault observed.</summary>
        public (long writeFails, long readFails, DateTime firstUtc, DateTime lastUtc) ParamFaultSnapshot()
        {
            lock (_gate)
                return (_paramWriteFails, _paramReadFails, _firstParamFailUtc, _lastParamFailUtc);
        }

        // A storm is live traffic, not history: ≥StormThreshold failures inside the
        // trailing window. Used to suspend host reads the wheel evidently can't
        // service (see MozaPlugin.PollStatusCore / DeviceProber) so we stop feeding
        // the param manager while it is already failing.
        private const int StormThreshold = 3;
        private static readonly TimeSpan StormWindow = TimeSpan.FromSeconds(10);
        private readonly Queue<DateTime> _recentParamFails = new Queue<DateTime>();

        /// <summary>True while the wheel is actively failing param reads/writes
        /// (≥3 in the trailing 10 s). A healthy wheel never sets this.</summary>
        public bool ParamStormActive
        {
            get
            {
                lock (_gate)
                {
                    TrimStormWindow(DateTime.UtcNow);
                    return _recentParamFails.Count >= StormThreshold;
                }
            }
        }

        // Caller must hold _gate.
        private void TrimStormWindow(DateTime nowUtc)
        {
            while (_recentParamFails.Count > 0 && nowUtc - _recentParamFails.Peek() > StormWindow)
                _recentParamFails.Dequeue();
        }

        /// <summary>Total number of frames recorded across the connection
        /// lifetime (including ones that fell out of the ring). Diagnostics
        /// displays this so the user can see firmware-chatter rate.</summary>
        public long TotalReceived
        {
            get { lock (_gate) return _totalReceived; }
        }

        /// <summary>Snapshot the ring buffer as an immutable array. Returns
        /// entries oldest-first. Safe to call from the UI thread; the array
        /// is independent of the internal list.</summary>
        public Entry[] Snapshot()
        {
            lock (_gate)
            {
                var arr = new Entry[_entries.Count];
                int i = 0;
                foreach (var e in _entries) arr[i++] = e;
                return arr;
            }
        }

        /// <summary>Clear all recorded entries. Called on connection
        /// open/close to drop chatter from a prior session.</summary>
        public void Clear()
        {
            lock (_gate)
            {
                _entries.Clear();
                _totalReceived = 0;
                _paramWriteFails = 0;
                _paramReadFails = 0;
                _firstParamFailUtc = default;
                _lastParamFailUtc = default;
                _recentParamFails.Clear();
                _errorCodes.Clear();
            }
        }

        // Either wheel id's log channel. Only one rim is attached at a time, so
        // a fault from either is the wheel's.
        private static bool IsWheelSource(byte rawDeviceId)
            => rawDeviceId == MozaProtocol.WheelDeviceIdSwapped
            || rawDeviceId == MozaProtocol.Wheel15DeviceIdSwapped;

        /// <summary>Map the raw (nibble-swapped) wire device byte to a
        /// human-readable source label for diagnostics. Unknown devices fall
        /// back to a hex display so unmapped firmware sources are still
        /// distinguishable in the log.</summary>
        internal static string SourceNameFor(byte rawDeviceId)
        {
            // Wire device byte = swap(actual device id).
            // 0x21 ↔ 0x12 = main bridge
            // 0x71 ↔ 0x17, 0x51 ↔ 0x15 = wheel
            // 0xB1 ↔ 0x1B = display sub-device
            switch (rawDeviceId)
            {
                case 0x21: return "main";
                case MozaProtocol.WheelDeviceIdSwapped:
                case MozaProtocol.Wheel15DeviceIdSwapped:
                    return "wheel";
                case 0xB1: return "display";
                default:   return $"dev=0x{rawDeviceId:X2}";
            }
        }
    }
}
