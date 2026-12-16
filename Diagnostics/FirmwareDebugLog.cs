using System;
using System.Collections.Generic;
using System.Text;
using MozaPlugin.Protocol;

namespace MozaPlugin.Diagnostics
{
    /// <summary>
    /// Ring buffer of recent firmware-debug log lines (raw wire group 0x0E,
    /// subtype 0x05) from the wheel-bus devices (main bridge, base, wheel,
    /// pedals, handbrake, dash). The firmware emits unsolicited ASCII status /
    /// log lines on this group during operation — e.g.
    /// <c>[INFO]param_manage.c:344 Table 10, Param 11 Written: 1114636288</c>.
    /// A line longer than one frame arrives in chunks (~60 bytes on a 0x71 rim,
    /// 24 on the CS behind the R21's NRF quick release) and ends with '\n';
    /// chunks are joined per source before anything matches on them.
    /// Subtype-0x03 error-code reports are counted per code alongside.
    ///
    /// Thread safety: a single shared lock guards all mutations. Writers run
    /// on the serial-read threads (one call per inbound 0x0E frame); the UI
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

        // Partial line per source, until its '\n' chunk arrives.
        private sealed class PendingLine
        {
            public readonly StringBuilder Text = new StringBuilder();
            public DateTime StartUtc;
        }
        private readonly Dictionary<(string Source, byte Dev), PendingLine> _pending =
            new Dictionary<(string Source, byte Dev), PendingLine>();
        // Bounds a line whose '\n' chunk was lost and no level tag follows.
        private const int MaxLineLength = 512;
        private static readonly string[] NoLines = new string[0];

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
        /// Record an inbound group-0x0E frame (dispatch layout, framing stripped):
        /// a <c>[0x0E][dev][0x05][ascii…]</c> log chunk, or a
        /// <c>[0x0E][dev][0x03][code hi][code lo]…</c> error-code report, counted per
        /// code. Returns the log lines this frame completed — usually none or one.
        /// <paramref name="sourceName"/> overrides the label derived from the device
        /// byte (a standalone device's 0x21 isn't the base).
        /// </summary>
        public IReadOnlyList<string> RecordFrame(byte[] data, string? sourceName = null)
        {
            if (data == null || data.Length < 4 || data[0] != 0x0E)
                return NoLines;
            byte dev = data[1];
            string source = sourceName ?? SourceNameFor(dev);
            if (data[2] == 0x03)
            {
                if (data.Length >= 5)
                    RecordErrorCode(source, (data[3] << 8) | data[4]);
                return NoLines;
            }
            if (data[2] != 0x05)
                return NoLines;
            // Non-printables decode as '?'.
            string chunk = Encoding.ASCII.GetString(data, 3, data.Length - 3).Replace("\0", string.Empty);
            var now = DateTime.UtcNow;
            List<string>? lines = null;
            lock (_gate)
            {
                _totalReceived++;
                var key = (source, dev);
                if (!_pending.TryGetValue(key, out var p))
                    _pending[key] = p = new PendingLine();
                // A chunk opening with a level tag starts a new line even when the
                // previous one never got its '\n' (dropped chunk, or firmware that
                // omits it).
                if (p.Text.Length > 0 && StartsWithLevelTag(chunk))
                    CompleteLine(p, source, dev, ref lines);
                int start = 0;
                while (true)
                {
                    int nl = chunk.IndexOf('\n', start);
                    int end = nl < 0 ? chunk.Length : nl;
                    if (end > start)
                    {
                        if (p.Text.Length == 0) p.StartUtc = now;
                        p.Text.Append(chunk, start, end - start);
                    }
                    if (nl < 0) break;
                    CompleteLine(p, source, dev, ref lines);
                    start = nl + 1;
                }
                if (p.Text.Length >= MaxLineLength)
                    CompleteLine(p, source, dev, ref lines);
            }
            return (IReadOnlyList<string>?)lines ?? NoLines;
        }

        private static bool StartsWithLevelTag(string s) =>
            s.Length >= 6 && s[0] == '[' && s[5] == ']'
            && char.IsUpper(s[1]) && char.IsUpper(s[2]) && char.IsUpper(s[3]) && char.IsUpper(s[4]);

        // Caller holds _gate.
        private void CompleteLine(PendingLine p, string source, byte dev, ref List<string>? lines)
        {
            string line = p.Text.ToString().TrimEnd('\r');
            p.Text.Clear();
            if (line.Length == 0) return;
            var entry = new Entry(p.StartUtc, source, line);
            _entries.AddLast(entry);
            while (_entries.Count > MaxEntries)
                _entries.RemoveFirst();
            (lines ??= new List<string>(1)).Add(line);

            // Wheel param-store failures. Read-fail and "Written" lines never carry
            // "ParamAddr"; write-fail lines ("Table Id N, ParamAddr M: Failed to
            // Write") always do.
            if (!IsWheelSource(dev)) return;
            bool w = line.Contains("ParamAddr");
            bool r = !w && line.Contains("Failed to Read Parameter");
            if (!w && !r) return;
            if (w) _paramWriteFails++; else _paramReadFails++;
            _recentParamFails.Enqueue(entry.TimestampUtc);
            TrimStormWindow(entry.TimestampUtc);
            if (_firstParamFailUtc == default) _firstParamFailUtc = entry.TimestampUtc;
            _lastParamFailUtc = entry.TimestampUtc;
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

        // Error 30: the legacy CS's Table 8 overwrite fault, re-reported every
        // ~1.6 s for as long as it lasts (wheel-0x17.md § Legacy "CS").
        private const int WheelParamOverwriteError = 30;

        /// <summary>True while the wheel's parameter store is failing: a live
        /// failure storm (<see cref="ParamStormActive"/>), or error 30 still being
        /// re-reported. HardwareApplier holds flash-backed profile writes meanwhile.</summary>
        public bool WheelParamStoreFaulted
        {
            get
            {
                var now = DateTime.UtcNow;
                lock (_gate)
                {
                    TrimStormWindow(now);
                    if (_recentParamFails.Count >= StormThreshold) return true;
                    return _errorCodes.TryGetValue((WheelSourceName, WheelParamOverwriteError), out var r)
                        && now - r.LastUtc <= StormWindow;
                }
            }
        }

        // Caller must hold _gate.
        private void TrimStormWindow(DateTime nowUtc)
        {
            while (_recentParamFails.Count > 0 && nowUtc - _recentParamFails.Peek() > StormWindow)
                _recentParamFails.Dequeue();
        }

        /// <summary>Total number of log frames (chunks) received across the
        /// connection lifetime, including lines that fell out of the ring.
        /// Diagnostics displays this so the user can see firmware-chatter rate.</summary>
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
                _pending.Clear();
            }
        }

        // Either wheel id's log channel. Only one rim is attached at a time, so
        // a fault from either is the wheel's.
        private static bool IsWheelSource(byte rawDeviceId)
            => rawDeviceId == MozaProtocol.WheelDeviceIdSwapped
            || rawDeviceId == MozaProtocol.Wheel15DeviceIdSwapped;

        internal const string WheelSourceName = "wheel";

        /// <summary>Map the raw (nibble-swapped) wire device byte to a
        /// human-readable source label for diagnostics. Unknown devices fall
        /// back to a hex display so unmapped firmware sources are still
        /// distinguishable in the log.</summary>
        internal static string SourceNameFor(byte rawDeviceId)
        {
            // Wire device byte = swap(actual device id).
            switch (rawDeviceId)
            {
                case 0x21: return "main";                              // 0x12 main bridge
                case 0x31: return "base";                              // 0x13 base / motor
                case MozaProtocol.DashDeviceIdSwapped: return "dash";  // 0x14
                case MozaProtocol.WheelDeviceIdSwapped:                // 0x17
                case MozaProtocol.Wheel15DeviceIdSwapped:              // 0x15
                    return WheelSourceName;
                case 0x91: return "pedals";                            // 0x19
                case 0xB1: return "handbrake";                         // 0x1B
                default:   return $"dev=0x{rawDeviceId:X2}";
            }
        }
    }
}
