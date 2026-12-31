using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Azom.Telemetry.Frames
{
    /// <summary>
    /// Buffers inbound 7c:00 session-data chunk bytes from the wheel and parses out
    /// the channel-URL catalog the wheel advertises during preamble (and after dash
    /// switches). The catalog is the canonical "channel idx → URL" mapping the
    /// firmware uses for tier-def lookups; without it, tier-def channels resolve to
    /// idx=0 and the wheel cannot bind them to display elements.
    ///
    /// Bytes are kept in per-session buffers because the wheel may advertise on
    /// session 0x01 (V0 URL-subscription firmware) AND we ALSO collect from the
    /// telemetry session (FlagByte / 0x02) for V2-compact firmware that ships
    /// URLs there. In CS Pro V2-type02 firmware the telemetry session sometimes
    /// carries non-catalog control bytes; merging the two streams into a single
    /// buffer let those control bytes land inside catalog records that span
    /// chunk boundaries and corrupt them. Per-session buffers keep the two
    /// streams independent and the parser runs over each buffer separately,
    /// merging successfully-parsed records into the shared <see cref="Catalog"/>.
    ///
    /// Iteration over sessions during parse is in **wire-arrival order**
    /// (tracked via <see cref="_sessionOrder"/>) so the merge step's
    /// last-write-wins on <c>idx</c> collisions stays deterministic and matches
    /// the byte-arrival ordering the old single-buffer parser saw.
    ///
    /// The parser is intricate because the wire format encodes URLs in three
    /// different forms (full text, prefix-compressed via 0x01, abbreviation-
    /// compressed via 0x5C 0x31) plus back-references (zero-length records that
    /// refer to a prior URL by idx). Dash switches re-index URLs without
    /// re-announcing all of them, so back-refs are heavy at switch time and the
    /// merge step preserves prior idx→URL bindings unless the wheel overrides them.
    ///
    /// Locking: <c>_bufferLock</c> guards the per-session buffers and reassembly
    /// state (the read thread appends under it). <c>_parseLock</c> serialises
    /// <see cref="TryParse"/>, <see cref="ClearBuffer"/>,
    /// <see cref="BeginCatalogEpoch"/> and <see cref="Reset"/>, which own the
    /// generation state (pending/committed markers, live set, epoch flags); it is
    /// never taken on the read thread and is always acquired before
    /// <c>_bufferLock</c>. The parsed catalogs are published via volatile fields
    /// so readers need no lock.
    /// </summary>
    internal sealed class ChannelCatalogParser
    {
        private readonly object _bufferLock = new object();
        private readonly object _parseLock = new object();
        // Per-session byte buffers. Session 0x01 (mgmt) and FlagByte/0x02
        // (telemetry) can both carry catalog chunks depending on firmware.
        // Keeping them split prevents cross-session corruption when one
        // session's payload bytes happen to land mid-record in the other.
        private readonly Dictionary<byte, List<byte>> _buffersBySession = new();
        // First-arrival order of session IDs. Walked by TryParse so iteration
        // matches the order in which the wheel started using each session —
        // makes the merge step's last-write-wins on idx collisions match what
        // the pre-split single-buffer parser produced byte-wise. .NET 4.8's
        // Dictionary explicitly does not guarantee enumeration order; relying
        // on it would let two runs against the same wire bytes produce
        // different catalog content.
        private readonly List<byte> _sessionOrder = new();
        // Per-session highest seq we've already absorbed. The wheel retransmits
        // each catalog chunk multiple times before our ack reaches it (verified
        // 2026-05-09 trace: seqs 5-14 received 3× each). Without dedup, every
        // retransmit gets re-appended, doubling/tripling the buffer for early
        // seqs and corrupting the size-prefixed TLV walk — symptom: tire URLs
        // at indexes 10/11/13/14 parsed as garbage even though the wire bytes
        // were clean per CRC + per-record validation.
        // Seqs actually appended to the linear buffer, per session. A SET, not a
        // high-water mark: the mark conflated "already absorbed" with "at or
        // below the highest seq seen", so one stray high-seq chunk permanently
        // locked out every lower seq for the life of the session. Bundle
        // 7H89M4JA (W17/CS-Pro, 2026-08-21) is the proof — a lone seq=0x0C
        // landed 2.6 s before the catalog burst, so the burst's real chunks
        // 0x05..0x0B were rejected on first delivery AND on all 91 of the
        // wheel's retransmits, leaving catalog indices 1-5 permanently empty
        // ("dropped gear channel"). Pruned to SeqHistoryWindow below the
        // contiguous head so it stays bounded.
        private readonly Dictionary<byte, HashSet<int>> _appendedSeqs = new();
        // Next seq each session's linear buffer wants. Bytes are concatenated in
        // SEQ order, never arrival order — an out-of-order chunk spliced in
        // where it happened to land corrupts the size-prefixed TLV walk just as
        // badly as a hole does.
        private readonly Dictionary<byte, int> _nextExpectedSeq = new();
        // Chunks received above the contiguous head, held until the hole ahead
        // of them fills. Mirrors the ack-side out-of-order set in
        // SessionLifecycle.GapAwareCatalogAckSeq — same problem, other layer.
        private readonly Dictionary<byte, SortedDictionary<int, byte[]>> _pendingChunks = new();
        private const int MaxPendingChunksPerSession = 256;
        // How far below the contiguous head individual seqs are still
        // remembered. Below this a chunk can only be an ancient retransmit,
        // never evidence that our base was wrong, so it is dropped rather than
        // triggering a re-base.
        private const int SeqHistoryWindow = 512;
        // A hole that never fills would wedge the session forever. If the head
        // has not advanced this long while chunks are queued behind it, skip the
        // hole and take the loss (the pre-fix behaviour) rather than stall.
        private const int PendingStallEscapeMs = 5_000;
        private readonly Dictionary<byte, int> _headBlockedSinceTickMs = new();
        // Per-session Environment.TickCount of last successful append. Used by
        // the stale-garbage cleanup in TryParse: when a session has buffered
        // bytes but ZERO valid catalog records (sFull+sPrefix+sAbbr+sBackref==0)
        // AND no new bytes have arrived for StaleGarbageThresholdMs, the
        // buffer is non-catalog noise that the wheel sent on a catalog session
        // and the parser has held onto forever waiting for an END marker that
        // will never come. Observed on the issue-#43 user's bundle: 51 bytes
        // of W13-display identity-like content landed on sess=0x02 (FlagByte)
        // pre-capture, parser correctly rejected every record (sizeReject=3
        // backrefFail=1 distinctIdx=0), but with no END marker the buffer
        // sat for 208 s rejecting the same bytes on every parse pass and
        // would have stayed indefinitely. Dropping the noise lets the next
        // legitimate catalog burst start clean.
        private readonly Dictionary<byte, int> _lastAppendTickMs = new();
        // Per-session Environment.TickCount of last PROGRESS — a parse pass in
        // which this session yielded at least one valid catalog record. Seeded
        // on first append so a session that never parses anything still has a
        // clock. This, not _lastAppendTickMs, is what the stale-garbage cleanup
        // measures: bundle VG9V7XB2 (W18/R12, 2026-08-22) had the wheel's
        // device-log FF records riding sess=0x01 at ~1 Hz, so the arrival-based
        // test never went stale and the buffer grew 2713 → 5003 B in three
        // minutes with full=prefix=abbr=backref=0 throughout — heading for the
        // destructive ClearOverflowingSessions wipe at 64 kB. Bytes arriving is
        // not progress; records parsing is.
        private readonly Dictionary<byte, int> _lastProgressTickMs = new();
        // Threshold above which a no-progress session buffer is considered
        // stale noise rather than in-flight catalog data. Set to 30 s — well
        // above any plausible wheel inter-chunk gap during an actual catalog
        // emission (PH bridge captures show full catalog bursts complete in
        // under 5 s) but short enough to clean up before the buffer
        // accumulates more garbage on top.
        private const int StaleGarbageThresholdMs = 30_000;
        private volatile List<string>? _catalog;
        // Cached URL → 1-based idx for the current _catalog. Published
        // together with _catalog and read without locking; FindIdxByUrl is
        // called per string channel per tick (~33 Hz × ~23 channels), so
        // the linear scan it used to do shows up in the hot path.
        private volatile Dictionary<string, int>? _idxByUrl;
        private volatile int _lastActivityMs;
        private int _lastParseLen;
        // u32 value of the most-recently-seen wheel-side END marker
        // (tag 0x06 size 0x00000004 value u32) inside a catalog push.
        // PitHouse echoes this exact value as the END marker of its own
        // tier-def emissions — the wheel uses it as a tier-def version
        // handshake; non-matching END = treated as duplicate / unbound
        // (verified 2026-05-17 from sim/logs/bridge-20260517-070054.jsonl:
        // wheel END=42 → PH tier-def END=42; wheel END=43 → PH tier-def
        // END=43; wheel END=68 → PH retransmits END=68 each time).
        // Updated inside AppendChunkIfNew when a 0x06 marker is observed.
        private volatile uint _lastWheelEndMarker;
        // Tick when the END marker last changed value. Useful for "wait
        // until the wheel has emitted its post-switch END" gating.
        private volatile int _lastWheelEndMarkerTickMs;
        // Per-session END marker. Unlike _lastWheelEndMarker (which is the LAST
        // valid END seen across ALL sessions), this records the END u32 found
        // in each session's OWN buffer. Required because the wheel can advertise
        // a real catalog+END on one session (e.g. sess=0x02, END=4) while
        // another session (sess=0x01) is degenerate with no valid END — and a
        // tier-def emitted on sess=0x01 must echo the sess=0x01 END, NOT the
        // cross-session merged value. Echoing the wrong-session END makes the
        // wheel reject the tier-def (verified: R5 base cold start closed
        // sess=0x01 after we echoed sess=0x02's END=4). Keyed by session byte;
        // only populated when that session's buffer contains a valid
        // tag-0x06 size-4 END record. Guarded by _bufferLock.
        private readonly Dictionary<byte, uint> _endMarkerBySession = new();
        // END settle tracking, per session. The END marker is a ~1 Hz tick that
        // carries the wheel's cumulative catalog record count, so a tick can land
        // mid-announcement (bundle DJQ23F6D: b19 b22 END=179, then 25 back-refs +
        // 27 URLs, END=231). The announcement is finished once a tick re-asserts the
        // same value with no records since. Guarded by _bufferLock.
        private readonly Dictionary<byte, int> _endChangedTickBySession = new();
        private readonly Dictionary<byte, uint> _settledEndBySession = new();
        // END value each session buffer was last trimmed through: the walk's
        // "previous END" for the bytes that remain.
        private readonly Dictionary<byte, uint> _trimmedEndBySession = new();
        // Sessions that have ever produced ≥1 valid URL/back-ref catalog record
        // in TryParse. Used by HasRealCatalogOnSession to distinguish a session
        // carrying the wheel's real channel catalog from a degenerate one (the
        // cold R5 base advertised idx=0/empty on sess=0x01 while the real 4
        // channels were on sess=0x02). Guarded by _bufferLock.
        private readonly HashSet<byte> _sessionsWithValidUrls = new();

        // Live-set tracking: dashboard switches don't drop stale idxs from
        // _catalog (preserving prior bindings is required for back-ref
        // resolution under the wire protocol — see the parser's class
        // docs). For consumers that need "ONLY the channels in the wheel's
        // currently-loaded dashboard" (catalog-only profile synthesis,
        // tier-def channel filter), we additionally track which idxs the
        // wheel touched in the current END-marker generation and publish
        // a masked view of the catalog. _pendingIdxs accumulates each idx
        // (full URL or back-ref) parsed since the last END marker bump;
        // when LastWheelEndMarker advances, _liveCatalog is rebuilt as
        // _catalog with non-pending positions blanked, and _pendingIdxs is
        // cleared for the next generation.
        private readonly HashSet<int> _pendingIdxs = new HashSet<int>();
        private volatile List<string>? _liveCatalog;
        // END-marker value at last commit. Diagnostic only (used in log).
        private uint _committedEndMarker;
        // Switch-boundary signal: arm-count from HotSwitchCoordinator. Every
        // ArmBurst (host-initiated OR wheel-initiated switch) increments the
        // counter. CommitLiveSet REPLACES _liveCatalog on the first commit
        // observing a new arm count (real switch boundary — clears stale
        // entries from prior dashboard), then UNIONs subsequent commits at
        // the same arm count (multi-batch publication of the same dashboard's
        // catalog — preserves entries across all batches in the burst).
        //
        // Replaces an earlier time-based gate that assumed users wouldn't
        // switch dashboards within 10 s of each other — wrong, rapid-fire
        // dashboard switching is a normal user pattern. Arm-count is an
        // event-driven signal that fires exactly on real switch boundaries
        // regardless of timing. Callback because the parser doesn't directly
        // depend on HotSwitchCoordinator; TelemetrySender wires it at
        // construction.
        private Func<int>? _getArmCount;
        private int _lastSeenArmCount = -1;
        public void SetArmCountProvider(Func<int>? getArmCount) => _getArmCount = getArmCount;
        // Set of every markerValue that has already triggered a commit
        // since session start. Per the docs (session-02-channel-catalog.md
        // §"Back-references and END-marker generations"), the wheel emits:
        //   (a) keepalive ENDs at the CURRENT generation's marker (same
        //       value as last commit — handled by the markerValue ==
        //       _committedEndMarker fast path);
        //   (b) historical re-affirmation ENDs at PRIOR generations'
        //       markers, with full-URL records before them re-declaring
        //       the prior dashboard's idxs (so the wheel's back-ref table
        //       stays consistent on the host). These come at DIFFERENT
        //       markerValues from the current generation but are NOT real
        //       switches — they're the wheel replaying past mappings.
        // The doc explicitly states "switch END markers bump to a new
        // value", so any markerValue we've already committed in this
        // session cannot be a real switch — it must be re-affirmation.
        // Tracking the full set lets us drop case (b) cleanly; the prior
        // single-uint check only caught case (a) and let (b) overwrite
        // _liveCatalog with stale prior-dashboard idxs (observed
        // 2026-05-24 on slot=1→slot=0 contracting switches: parse pass
        // produced end=24→3 liveIdxs={1,2,3} followed by end=3→24
        // liveIdxs={1..18}, leaving _liveCatalog with the 18 ETS2-ATS
        // idxs instead of the 3 Simple Rally idxs).
        private readonly HashSet<uint> _committedMarkers = new HashSet<uint>();
        // True from a session (re)start until the next successful commit. The
        // wheel's END counter is per-WHEEL-SESSION and restarts low on every
        // session open (observed 5 → 17 → 18 → 27 → 79 across four opens in one
        // plugin run), while _committedMarkers persisted for the life of the
        // sender — which survives plugin reloads. Every value the counter re-treads
        // therefore looked like re-affirmation and CommitLiveSet dropped it, so
        // _liveCatalog froze on whatever generation happened to commit first and no
        // later advertisement could ever correct it (bundle 5XR0GQDB: the wheel
        // published a complete 18-channel catalog twice, but the live set stayed
        // pinned to an earlier 17-channel burst plus 3 slots held over from a prior
        // dashboard — LastLapTime was never subscribed and could not be re-mapped).
        // BeginCatalogEpoch clears the marker set at that boundary; this flag makes
        // the epoch's FIRST commit an unconditional replace (no same-burst union, no
        // cross-switch preservation) because the wheel re-declares its whole catalog
        // from scratch after a session open — carrying slots over from the previous
        // epoch is what leaked the prior dashboard's idxs into the tier-def.
        private bool _epochFirstCommitPending;

        /// <summary>u32 value of the most-recently-seen wheel-side END
        /// marker (tag 0x06) in a catalog push. PitHouse echoes this in
        /// its own tier-def END markers as a version handshake — see
        /// field docs.</summary>
        public uint LastWheelEndMarker => _lastWheelEndMarker;
        public int LastWheelEndMarkerTickMs => _lastWheelEndMarkerTickMs;

        /// <summary>The END u32 the wheel announced in THIS session's own
        /// catalog buffer, or 0 if that session has not pushed a valid
        /// tag-0x06 size-4 END record. Unlike <see cref="LastWheelEndMarker"/>
        /// (cross-session "last END seen anywhere"), this never returns an END
        /// that belongs to a different session — the value a tier-def emitted
        /// on <paramref name="session"/> must echo. 0 matches the PitHouse
        /// cold-start fallback before the wheel has pushed a usable END.</summary>
        public uint GetEndMarkerForSession(byte session)
        {
            lock (_bufferLock)
                return _endMarkerBySession.TryGetValue(session, out var v) ? v : 0u;
        }

        /// <summary>True while some session's END marker has changed since
        /// <paramref name="sinceTickMs"/> and the wheel has not yet re-asserted it —
        /// the latest END is a running count inside an announcement that is still
        /// arriving, not a finished generation.</summary>
        public bool HasUnsettledEndSince(int sinceTickMs)
        {
            lock (_bufferLock)
            {
                foreach (var kv in _endChangedTickBySession)
                {
                    if (kv.Value - sinceTickMs <= 0) continue;
                    if (!_endMarkerBySession.TryGetValue(kv.Key, out var cur)) continue;
                    if (!_settledEndBySession.TryGetValue(kv.Key, out var settled) || settled != cur)
                        return true;
                }
                return false;
            }
        }

        /// <summary>True once <paramref name="session"/> has carried BOTH ≥1
        /// valid channel-URL record AND a valid END u32. Used to gate
        /// cold-start tier-def emission: the wheel binds tier-def by the
        /// catalog idx of the session the tier-def rides on, so emitting before
        /// that session's catalog is real (e.g. the cold R5 base, whose real
        /// catalog was only on sess=0x02 while sess=0x01 was idx=0/empty) makes
        /// the wheel reject the tier-def and close the session.</summary>
        public bool HasRealCatalogOnSession(byte session)
        {
            lock (_bufferLock)
                return _sessionsWithValidUrls.Contains(session)
                    && _endMarkerBySession.ContainsKey(session);
        }

        /// <summary>One-line cold-start wedge triage: why is (or isn't)
        /// HasRealCatalogOnSession satisfied for this session — does it have valid
        /// URL records parsed, an END marker recorded, and how much is buffered /
        /// committed. Logged from the cold-start catalog wait so a wedge is
        /// diagnosable from SimHub.txt alone (no wire trace needed).</summary>
        public string DescribeSession(byte session)
        {
            lock (_bufferLock)
            {
                bool urls = _sessionsWithValidUrls.Contains(session);
                bool hasEnd = _endMarkerBySession.TryGetValue(session, out var ev);
                int bufBytes = _buffersBySession.TryGetValue(session, out var b) ? b.Count : 0;
                int nonEmpty = 0;
                if (_catalog != null) foreach (var u in _catalog) if (!string.IsNullOrEmpty(u)) nonEmpty++;
                return $"0x{session:X2}[validUrls={urls} end={(hasEnd ? ev.ToString() : "NONE")} "
                     + $"buf={bufBytes}B catalog={nonEmpty}/{_catalog?.Count ?? 0} live={_liveCatalog?.Count ?? 0}]";
            }
        }

        /// <summary>Latest parsed catalog (idx-1 positional, "" for unannounced
        /// gaps). Null until the first parse succeeds. Reads are volatile.
        /// Contains URLs from every dashboard the wheel has ever loaded in
        /// the current session — stale idxs from prior dashes remain so
        /// back-ref resolution keeps working. Callers that need the
        /// current dash's URLs ONLY should use <see cref="LiveCatalog"/>.</summary>
        public IReadOnlyList<string>? Catalog => _catalog;

        /// <summary>Catalog filtered to the wheel's most-recently-committed
        /// END-marker generation: same positional shape as
        /// <see cref="Catalog"/>, but slots not touched in the current
        /// generation are blanked (empty strings). Null until the first
        /// END marker bump observes a non-empty pending set. Use this for
        /// tier-def synthesis and channel-mapping UI — drops stale idxs
        /// from prior dashes after a switch.</summary>
        public IReadOnlyList<string>? LiveCatalog => _liveCatalog;

        /// <summary>Channel count in the latest catalog, or 0 if none.</summary>
        public int Count => _catalog?.Count ?? 0;

        /// <summary>Size of the current END-marker generation (<see cref="LiveCatalog"/>),
        /// or 0 before one commits. Diagnostics render this list; <see cref="Count"/>
        /// is the never-pruned union across every generation.</summary>
        public int LiveCount => _liveCatalog?.Count ?? 0;

        /// <summary>Build the first-occurrence-wins URL → 1-based idx map from
        /// an arbitrary catalog list. Used by callers that receive the catalog
        /// as a parameter rather than going through the parser instance.</summary>
        public static Dictionary<string, int> BuildIdxByUrl(IReadOnlyList<string> catalog)
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (catalog == null) return map;
            for (int i = 0; i < catalog.Count; i++)
            {
                string url = catalog[i];
                if (!string.IsNullOrEmpty(url) && !map.ContainsKey(url))
                    map[url] = i + 1;
            }
            return map;
        }

        /// <summary>Look up a URL's wheel-firmware-canonical channel idx
        /// (1-based) in the latest catalog. Returns -1 if the catalog isn't
        /// populated yet or the URL isn't in it. Case-insensitive match.</summary>
        public int FindIdxByUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return -1;
            var map = _idxByUrl;
            if (map == null) return -1;
            return map.TryGetValue(url, out var ix) ? ix : -1;
        }

        /// <summary>Environment.TickCount of the last AppendChunkIfNew call.
        /// Used by quiet-window waits.</summary>
        public int LastActivityMs => _lastActivityMs;

        /// <summary>Run the stall escape for sessions holding chunks behind an
        /// unfilled hole. Returns true when a head was skipped forward, i.e. a
        /// parse now has something new to read. The tick loop calls this so the
        /// escape stays reachable while the head is stuck and the buffer is NOT
        /// growing, without re-parsing the unchanged buffer every tick.</summary>
        public bool TryEscapePendingStall()
        {
            lock (_bufferLock)
            {
                if (_headBlockedSinceTickMs.Count == 0) return false;
                return EscapePendingStallLocked();
            }
        }

        /// <summary>Total buffer size across all sessions (for diagnostics and
        /// the "did the buffer grow since last parse?" check). The maximum
        /// individual session buffer size is exposed via
        /// <see cref="MaxSessionBufferLength"/> for overflow guards.</summary>
        public int BufferLength
        {
            get
            {
                lock (_bufferLock)
                {
                    int total = 0;
                    foreach (var s in _sessionOrder)
                        if (_buffersBySession.TryGetValue(s, out var b))
                            total += b.Count;
                    return total;
                }
            }
        }

        /// <summary>Largest individual session buffer size. Used by the
        /// overflow-clear guard so end-marker spam on one session doesn't
        /// trigger a full wipe of another session that still has unparsed
        /// catalog records.</summary>
        public int MaxSessionBufferLength
        {
            get
            {
                lock (_bufferLock)
                {
                    int max = 0;
                    foreach (var s in _sessionOrder)
                        if (_buffersBySession.TryGetValue(s, out var b) && b.Count > max)
                            max = b.Count;
                    return max;
                }
            }
        }

        /// <summary>Seq-ORDERED append. Bytes reach the session's linear buffer
        /// only in seq order: an in-order chunk is appended and drains anything it
        /// unblocks, a chunk above the head is held until the hole fills, and a
        /// chunk below the head is either a retransmit (dropped) or proof the head
        /// was set by a stray chunk (re-base). Returns true if bytes were appended,
        /// false if the chunk was deduped or queued.</summary>
        public bool AppendChunkIfNew(byte session, int seq, byte[] chunkBytes, int offset, int length)
        {
            // length == 0 is a KEEPALIVE (payload is the 4-byte CRC and nothing
            // else). It carries no bytes but it DOES consume a sequence number,
            // so it must run the bookkeeping below. Returning early here stalls
            // the contiguous head on the keepalive's seq forever: every later
            // chunk looks like a forward gap, gets parked in _pendingChunks, and
            // the buffer stops growing — which also stops TickAbsorbCatalogIfChanged
            // from ever calling TryParse, so the stall escape never runs either.
            // Bundle A77WDXAV (W17/CS-Pro, 2026-08-23): keepalives at seq 0x11/0x12
            // froze the head, and the wheel's post-switch catalog re-advertisement
            // (back-ref records at 0x13-0x18 plus a new END=10) was parked and
            // never parsed — so the dash kept the previous dashboard's channels.
            if (chunkBytes == null || length < 0) return false;
            bool firstChunkOnSession = false;
            lock (_bufferLock)
            {
                bool haveBase = _nextExpectedSeq.TryGetValue(session, out int expected);

                if (haveBase)
                {
                    if (_appendedSeqs.TryGetValue(session, out var already) && already.Contains(seq))
                        return false;                       // retransmit of an absorbed chunk
                    if (_pendingChunks.TryGetValue(session, out var held) && held.ContainsKey(seq))
                        return false;                       // duplicate of a chunk already queued
                    if (seq < expected)
                    {
                        // Unseen seq below the head. Two causes, one response:
                        // our base came from a stray chunk that preceded the
                        // real generation, or the wheel restarted its outbound
                        // counter for a new burst (documented and observed —
                        // see SessionDataReassembler's Restart case, and bundle
                        // EJ92X08Y where sess=0x09 ran 0x5C then restarted at
                        // 0x0A). Either way the head is wrong and the buffer is
                        // mis-based, so re-base on this chunk.
                        //
                        // Deliberately NOT gated on distance below the head. A
                        // distance gate reads a counter restart — or a 16-bit
                        // seq wrap at 0xFFFF→0x0000 — as an ancient retransmit
                        // and drops it, and every chunk after it, for the life
                        // of the session: the catalog wedges permanently with
                        // no recovery path. Genuine retransmits are already
                        // filtered above by the _appendedSeqs set, which covers
                        // SeqHistoryWindow of history — far more than the
                        // wheel's ~1.3 s retransmit timer can outrun.
                        MozaLog.Debug(
                            $"[AZOM] Catalog parser: re-basing sess=0x{session:X2} from seq={expected} "
                            + $"to seq={seq} — unseen chunk below the head means the head was set by a "
                            + "stray chunk; dropping the mis-based buffer so the generation can reassemble");
                        DropSessionReassemblyLocked(session);
                        haveBase = false;
                    }
                }

                if (haveBase && seq > expected)
                {
                    // Hole ahead of this chunk. Hold it in seq order rather than
                    // splicing it into the linear buffer out of place.
                    if (!_pendingChunks.TryGetValue(session, out var pend))
                    {
                        pend = new SortedDictionary<int, byte[]>();
                        _pendingChunks[session] = pend;
                    }
                    if (pend.Count < MaxPendingChunksPerSession)
                    {
                        var copy = new byte[length];
                        if (length > 0) Array.Copy(chunkBytes, offset, copy, 0, length);
                        pend[seq] = copy;
                        if (!_headBlockedSinceTickMs.ContainsKey(session))
                            _headBlockedSinceTickMs[session] = Environment.TickCount;
                    }
                    return false;
                }

                // In order (or establishing the base): append, then drain
                // whatever this chunk unblocks.
                firstChunkOnSession = AppendBytesLocked(session, chunkBytes, offset, length);
                MarkAppendedLocked(session, seq);
                _nextExpectedSeq[session] = seq + 1;
                DrainPendingLocked(session);

                _lastAppendTickMs[session] = Environment.TickCount;
                // Seed the progress clock on first sight of the session so a
                // buffer that never parses a record still ages out.
                if (!_lastProgressTickMs.ContainsKey(session))
                    _lastProgressTickMs[session] = Environment.TickCount;
                var buf = _buffersBySession[session];
                // Scan the FULL session buffer (not just the new chunk —
                // the END marker may straddle chunk boundaries) for the
                // most recent tag 0x06 size=4 record and capture its u32
                // value. Iterate forward so the LAST seen wins.
                //
                // Compute the scan's final value FIRST, then compare against
                // the prior _lastWheelEndMarker once. The old in-place mutate
                // (set _lastWheelEndMarker inside the loop, stamp the tick
                // on every difference) caused spurious tick updates whenever
                // the buffer contained multiple historical END markers from
                // re-affirmation pushes (e.g., 340 earlier, 416 later, both
                // already seen). Each visit alternated _lastWheelEndMarker
                // between values, so even though the final value was
                // unchanged, the tick stamped at scan time — defeating the
                // HotSwitchCoordinator's "newEndSinceArm" gate (verified
                // 2026-05-25: first hot-switch emission fired at sinceArm=232ms
                // with END value unchanged because the in-loop update
                // re-stamped the tick on the historical 340→416 transition
                // inside one scan).
                uint scanFinalEnd = _lastWheelEndMarker;
                bool foundEndThisSession = false;
                uint sessionEnd = 0;
                int bcnt = buf.Count;
                for (int ci = 0; ci + 8 < bcnt; ci++)
                {
                    if (buf[ci] != 0x06) continue;
                    if (buf[ci + 1] != 0x04 || buf[ci + 2] != 0 || buf[ci + 3] != 0 || buf[ci + 4] != 0) continue;
                    scanFinalEnd = (uint)(buf[ci + 5]
                        | (buf[ci + 6] << 8)
                        | (buf[ci + 7] << 16)
                        | (buf[ci + 8] << 24));
                    // Record per-session too: only THIS session's buffer is
                    // scanned here, so a valid END found means it belongs to
                    // `session` (no cross-session contamination — the whole
                    // point of _endMarkerBySession).
                    foundEndThisSession = true;
                    sessionEnd = scanFinalEnd;
                }
                if (foundEndThisSession)
                {
                    if (!_endMarkerBySession.TryGetValue(session, out var priorSessionEnd)
                        || priorSessionEnd != sessionEnd)
                        _endChangedTickBySession[session] = Environment.TickCount;
                    _endMarkerBySession[session] = sessionEnd;
                }
                if (scanFinalEnd != _lastWheelEndMarker)
                {
                    _lastWheelEndMarker = scanFinalEnd;
                    _lastWheelEndMarkerTickMs = Environment.TickCount;
                }
            }
            _lastActivityMs = Environment.TickCount;
            if (firstChunkOnSession)
            {
                // One-shot log per session-first-use so SimHub.txt records which
                // session(s) the wheel chose for the catalog without needing a
                // wire trace. Cheap (one debug line per session per session-cycle).
                MozaLog.Debug(
                    $"[AZOM] Catalog parser: first chunk on sess=0x{session:X2} seq={seq} len={length}");
            }
            return true;
        }

        /// <summary>Concatenate one chunk's bytes onto a session's linear
        /// buffer. Caller holds <c>_bufferLock</c>. Returns true if this created
        /// the session's buffer.</summary>
        private bool AppendBytesLocked(byte session, byte[] src, int offset, int length)
        {
            bool first = false;
            if (!_buffersBySession.TryGetValue(session, out var buf))
            {
                buf = new List<byte>();
                _buffersBySession[session] = buf;
                _sessionOrder.Add(session);
                first = true;
            }
            for (int i = 0; i < length; i++)
                buf.Add(src[offset + i]);
            return first;
        }

        /// <summary>Record a seq as absorbed and prune the history window.
        /// Caller holds <c>_bufferLock</c>.</summary>
        private void MarkAppendedLocked(byte session, int seq)
        {
            if (!_appendedSeqs.TryGetValue(session, out var set))
            {
                set = new HashSet<int>();
                _appendedSeqs[session] = set;
            }
            set.Add(seq);
            if (set.Count > SeqHistoryWindow * 2)
            {
                int cutoff = seq - SeqHistoryWindow;
                set.RemoveWhere(s => s < cutoff);
            }
        }

        /// <summary>Append every held chunk that the newly-arrived head byte
        /// unblocks, in seq order. Caller holds <c>_bufferLock</c>.</summary>
        private void DrainPendingLocked(byte session)
        {
            if (!_pendingChunks.TryGetValue(session, out var pend) || pend.Count == 0)
            {
                _headBlockedSinceTickMs.Remove(session);
                return;
            }
            int expected = _nextExpectedSeq[session];
            while (pend.TryGetValue(expected, out var bytes))
            {
                pend.Remove(expected);
                AppendBytesLocked(session, bytes, 0, bytes.Length);
                MarkAppendedLocked(session, expected);
                expected++;
            }
            _nextExpectedSeq[session] = expected;
            if (pend.Count == 0) _headBlockedSinceTickMs.Remove(session);
            else _headBlockedSinceTickMs[session] = Environment.TickCount;
        }

        /// <summary>Drop a session's buffer and all reassembly state so the next
        /// chunk starts a clean generation. Caller holds <c>_bufferLock</c>.
        /// Does NOT touch the parsed catalog — back-references from prior
        /// generations must survive.</summary>
        private void DropSessionReassemblyLocked(byte session)
        {
            if (_buffersBySession.Remove(session))
                _sessionOrder.Remove(session);
            _appendedSeqs.Remove(session);
            _nextExpectedSeq.Remove(session);
            _pendingChunks.Remove(session);
            _headBlockedSinceTickMs.Remove(session);
            _lastAppendTickMs.Remove(session);
            _lastProgressTickMs.Remove(session);
            _trimmedEndBySession.Remove(session);
            _lastParseLen = 0;
        }

        /// <summary>Give up on a hole that never filled and resume from the
        /// lowest held chunk, so one permanently-lost chunk can't wedge a
        /// session forever. Caller holds <c>_bufferLock</c>. Returns true if any
        /// session's head was skipped forward.</summary>
        private bool EscapePendingStallLocked()
        {
            bool escaped = false;
            int now = Environment.TickCount;
            foreach (var session in _sessionOrder.ToArray())
            {
                if (!_headBlockedSinceTickMs.TryGetValue(session, out int since)) continue;
                if (!_pendingChunks.TryGetValue(session, out var pend) || pend.Count == 0)
                {
                    _headBlockedSinceTickMs.Remove(session);
                    continue;
                }
                bool overdue = (now - since) >= PendingStallEscapeMs;
                bool overfull = pend.Count >= MaxPendingChunksPerSession;
                if (!overdue && !overfull) continue;
                int expected = _nextExpectedSeq.TryGetValue(session, out var e) ? e : 0;
                int resumeAt = -1;
                foreach (var k in pend.Keys) { resumeAt = k; break; }   // SortedDictionary: lowest
                MozaLog.Debug(
                    $"[AZOM] Catalog parser: hole at seq={expected} on sess=0x{session:X2} never filled "
                    + $"({(overfull ? "queue full" : $"{(now - since) / 1000}s")}, {pend.Count} chunk(s) held) — "
                    + $"skipping to seq={resumeAt}; that generation stays incomplete until the wheel re-sends");
                _nextExpectedSeq[session] = resumeAt;
                DrainPendingLocked(session);
                escaped = true;
            }
            return escaped;
        }

        /// <summary>Reset the per-session buffers (typically on session restart
        /// or before a forced reparse). Does NOT clear the parsed catalog — the
        /// wheel relies on prior idx→URL bindings for back-references after a
        /// dash switch.
        ///
        /// DOES clear which session carried the catalog/END. The wheel assigns
        /// the catalog and FF roles per session open and can swap them between
        /// cycles on the same wheel (bundle 5NDCADWR, W17/CS-Pro 2026-10-11:
        /// catalog on 0x02 at the first start, on 0x01 after a rim hot-swap).
        /// Carrying the previous cycle's roles across let the pre-init catalog
        /// wait pass at 0 ms and sent the tier-def and FF-init to the wrong
        /// sessions; the wheel closed 0x02 and never bound.</summary>
        public void ClearBuffer()
        {
            lock (_parseLock)
            {
                lock (_bufferLock)
                {
                    _buffersBySession.Clear();
                    _sessionOrder.Clear();
                    // Drop seq-dedup tracking too — fresh buffer means fresh
                    // session, retransmit memory should not bleed across.
                    _appendedSeqs.Clear();
                    _nextExpectedSeq.Clear();
                    _pendingChunks.Clear();
                    _headBlockedSinceTickMs.Clear();
                    _lastAppendTickMs.Clear();
                    _lastProgressTickMs.Clear();
                    _endMarkerBySession.Clear();
                    _endChangedTickBySession.Clear();
                    _settledEndBySession.Clear();
                    _trimmedEndBySession.Clear();
                    _sessionsWithValidUrls.Clear();
                }
                _lastParseLen = 0;
            }
        }

        /// <summary>Hard-limit safety net: wipe any session buffer that
        /// individually exceeds <paramref name="maxPerSession"/> bytes.
        ///
        /// Proactive trimming inside <see cref="TryParse"/> (drop bytes up
        /// to and including the last committed END marker) keeps the buffer
        /// bounded to in-flight bytes in normal operation, so this method
        /// should never fire — it exists only as a defence against
        /// pathological scenarios where the wheel never sends a new END
        /// marker (no committed boundary to trim against). Set the limit
        /// well above the largest plausible in-flight generation so a
        /// long but legitimate burst doesn't get wiped.
        ///
        /// IMPORTANT: this is destructive. Any in-flight (uncommitted)
        /// bytes in the wiped session are lost — the wheel will need to
        /// re-send the generation for the host to catch up. Per-session
        /// seq-dedup entries are dropped so the resend isn't rejected as
        /// a retransmit.
        ///
        /// Returns the number of sessions wiped.</summary>
        public int ClearOverflowingSessions(int maxPerSession)
        {
            int cleared = 0;
            lock (_bufferLock)
            {
                // Walk a snapshot of session keys since we may remove entries.
                for (int i = _sessionOrder.Count - 1; i >= 0; i--)
                {
                    byte sess = _sessionOrder[i];
                    if (!_buffersBySession.TryGetValue(sess, out var buf)) continue;
                    if (buf.Count <= maxPerSession) continue;
                    int wiped = buf.Count;
                    _buffersBySession.Remove(sess);
                    _sessionOrder.RemoveAt(i);
                    _appendedSeqs.Remove(sess);
                    _nextExpectedSeq.Remove(sess);
                    _pendingChunks.Remove(sess);
                    _headBlockedSinceTickMs.Remove(sess);
                    _lastAppendTickMs.Remove(sess);
                    _lastProgressTickMs.Remove(sess);
                    _trimmedEndBySession.Remove(sess);
                    cleared++;
                    MozaLog.Warn(
                        $"[AZOM] Catalog parser: HARD-LIMIT wipe sess=0x{sess:X2} ({wiped} bytes > {maxPerSession}) — " +
                        "proactive trim failed to bound this session (no committed END marker in buffer). " +
                        "Any in-flight catalog data is LOST; wheel must re-send to recover.");
                }
                if (cleared > 0)
                    _lastParseLen = 0;
            }
            return cleared;
        }

        /// <summary>Drop bytes from the front of each session buffer up to
        /// and including the latest END marker whose value is already in
        /// <see cref="_committedMarkers"/>. Called at the end of every
        /// <see cref="TryParse"/> pass to keep buffers bounded to in-flight
        /// content only.
        ///
        /// Safety: the back-ref handler resolves idx → URL from
        /// <see cref="_catalog"/> (the merged historical map), NOT from the
        /// buffer, so dropping the original tag-0x04 / tag-0x06 record
        /// bytes does not break future back-ref resolution. The
        /// <see cref="_committedMarkers"/> set keeps us idempotent: any
        /// already-committed END marker the wheel re-sends as a keepalive
        /// is still dropped (correctly) on the next parse.
        ///
        /// Bytes AFTER the latest committed END (in-flight content for the
        /// next generation that hasn't yet been bounded by a NEW END
        /// marker) are preserved.
        ///
        /// If no committed END marker is present in a session's buffer,
        /// nothing is trimmed for that session — there is no safe boundary,
        /// and all bytes are potentially in-flight content the parser will
        /// need on a future pass.</summary>
        private void TrimProcessedBytes()
        {
            lock (_bufferLock)
            {
                int newTotal = 0;
                foreach (var sess in _sessionOrder)
                {
                    if (!_buffersBySession.TryGetValue(sess, out var buf) || buf.Count == 0)
                        continue;

                    // Forward scan: find offset of byte immediately AFTER
                    // the latest END marker (0x06 0x04 0x00 0x00 0x00 u32)
                    // whose value is in _committedMarkers. Iterating forward
                    // and overwriting `trimTo` means the last match wins,
                    // matching the "latest committed END" requirement.
                    int trimTo = 0;
                    uint trimEnd = 0;
                    int n = buf.Count;
                    for (int i = 0; i + 8 < n; i++)
                    {
                        if (buf[i] != 0x06) continue;
                        if (buf[i + 1] != 0x04
                            || buf[i + 2] != 0
                            || buf[i + 3] != 0
                            || buf[i + 4] != 0) continue;
                        uint val = (uint)(buf[i + 5]
                            | (buf[i + 6] << 8)
                            | (buf[i + 7] << 16)
                            | (buf[i + 8] << 24));
                        if (_committedMarkers.Contains(val))
                        {
                            trimTo = i + 9; // byte immediately past this END
                            trimEnd = val;
                        }
                    }
                    if (trimTo > 0)
                    {
                        buf.RemoveRange(0, trimTo);
                        _trimmedEndBySession[sess] = trimEnd;
                    }
                    newTotal += buf.Count;
                }
                // Re-stamp _lastParseLen so the "buffer grew since last
                // parse" trigger in TickAbsorbCatalogIfChanged compares
                // against the POST-trim total rather than the pre-trim one
                // (which would otherwise look like a buffer shrink and
                // suppress the next parse even if new bytes arrive).
                _lastParseLen = newTotal;
            }
        }

        /// <summary>
        /// Start a new catalog epoch: forget which END-marker values have already
        /// been committed, and make the next commit an unconditional replace.
        /// Call on every session (re)start that does NOT go through
        /// <see cref="Reset"/> — i.e. the warm/persistent-wire path, which keeps
        /// <see cref="Catalog"/> so back-refs still resolve.
        ///
        /// The generation-dedup in CommitLiveSet ("already committed this END value
        /// ⇒ re-affirmation, drop it") is only valid WITHIN one wheel session: the
        /// wheel's END counter restarts low on each session open, so across opens it
        /// re-treads values the host has already burned. Without this reset the live
        /// set froze permanently after a few reconnects — see
        /// <see cref="_epochFirstCommitPending"/>.
        /// </summary>
        public void BeginCatalogEpoch()
        {
            lock (_parseLock)
            {
                _committedEndMarker = 0;
                _committedMarkers.Clear();
                _pendingIdxs.Clear();
                _lastSeenArmCount = -1;
                _epochFirstCommitPending = true;
            }
        }

        /// <summary>Reset both buffers AND parsed catalog. Use only on full session
        /// restart (StartInner) where prior bindings are stale.</summary>
        public void Reset()
        {
            lock (_parseLock)
            {
                ClearBuffer();
                _catalog = null;
                _idxByUrl = null;
                _lastActivityMs = 0;
                _liveCatalog = null;
                BeginCatalogEpoch();
            }
        }

        /// <summary>Returns the total buffer length (across sessions) the last
        /// time TryParse observed it. Caller compares against
        /// <see cref="BufferLength"/> to detect "buffer grew since last parse"
        /// without locking.</summary>
        public int LastParsedBufferLen => _lastParseLen;

        /// <summary>A name after "\1" as the wheel shortens it in announcements after a dashboard
        /// switch; after a reconnect it sends them in full.</summary>
        internal static string ExpandShorthand(string suffix)
        {
            suffix = suffix
                .Replace("\\t", "TyreTemp")
                .Replace("\\P", "TyrePressure")
                // \b → "BrakeTemp": fourth member of the tire-corner
                // instrumentation family (alongside TyreTemp via \t
                // and TyrePressure via \P). Inferred — not directly
                // observed in any PH bridge capture (none of those
                // wheels emit BrakeTemp channels), but the issue
                // #43 user's broken catalog showed 4 corrupted
                // entries at \bRearRight / \bFrontRight / \bRearLeft
                // / \bFrontLeft positioned alongside the parallel
                // TyreTemp/TyrePressure rows for the same corners,
                // which is the only sensible expansion. Their
                // working capture had the same channels as full
                // "BrakeTempXxx" names, confirming the channel
                // family exists on the wheel side. If a future
                // PH capture shows \b expanding to something else,
                // revisit.
                .Replace("\\b", "BrakeTemp")
                .Replace("{TT}", "TyresTemperature");
            return s_corner.Replace(suffix, m =>
                (m.Groups[1].Value == "F" ? "Front" : "Rear") + (m.Groups[2].Value == "L" ? "Left" : "Right")
                + (m.Groups[3].Value switch { "I" => "Inner", "M" => "Middle", "O" => "Outer", _ => "" }));
        }

        private static readonly System.Text.RegularExpressions.Regex s_corner
            = new System.Text.RegularExpressions.Regex(@"\{([FR])([LR])([IMO]?)\}");

        /// <summary>
        /// Parse the wheel's channel catalog from buffered 7c:00 session data. The
        /// wheel sends tag 0x04 entries with channel URLs during the preamble.
        /// Each session's buffer is parsed independently and successfully-parsed
        /// records are merged into the shared <see cref="Catalog"/>; no-op if no
        /// buffer contains URL records.
        /// </summary>
        public void TryParse()
        {
            lock (_parseLock) TryParseLocked();
        }

        private void TryParseLocked()
        {
            // Snapshot all session buffers under lock, in arrival order, then
            // release the lock before parsing (parsing is purely CPU work on
            // the snapshots and shouldn't block appends).
            List<(byte session, byte[] bytes, uint prevEnd)> snapshots;
            int totalBytes;
            lock (_bufferLock)
            {
                if (_sessionOrder.Count == 0) return;
                // Give up on any hole that never filled before snapshotting, so a
                // single lost chunk cannot wedge a session's reassembly forever.
                EscapePendingStallLocked();
                snapshots = new List<(byte, byte[], uint)>(_sessionOrder.Count);
                totalBytes = 0;
                foreach (var s in _sessionOrder)
                {
                    if (!_buffersBySession.TryGetValue(s, out var buf) || buf.Count == 0) continue;
                    snapshots.Add((s, buf.ToArray(),
                        _trimmedEndBySession.TryGetValue(s, out var te) ? te : 0u));
                    totalBytes += buf.Count;
                }
            }
            _lastParseLen = totalBytes;
            if (snapshots.Count == 0) return;

            // Clear pending at start: the parse loop walks the whole buffer
            // each pass and rebuilds pending in byte order. Carrying pending
            // across passes would let URLs from an in-flight (uncommitted)
            // generation pollute the FIRST commit of the next pass — that
            // commit would erroneously include them in a prior generation's
            // live set. TrimProcessedBytes at the end of each parse keeps
            // post-commit bytes out of the buffer, but pre-commit in-flight
            // bytes are preserved (they sit after the latest committed END
            // marker) — those get re-parsed on the next pass and accumulate
            // correctly into a fresh pending; when their END marker
            // eventually lands they commit cleanly without contamination
            // from prior carry-over.
            _pendingIdxs.Clear();

            var parsed = new Dictionary<int, string>();
            // Per-session diagnostic counters; aggregated at end for the
            // summary log line, but also emitted per-session below so
            // record-loss on one specific session is visible.
            var perSessionStats = new List<(byte session, int full, int prefix, int abbr,
                int backref, int backrefFail, int sizeReject, int plausReject,
                int distinctIdxBefore, int distinctIdxAfter)>();
            int totalFull = 0, totalPrefix = 0, totalAbbr = 0;
            int totalBackref = 0, totalBackrefFail = 0;
            int totalSizeReject = 0, totalPlausReject = 0;
            var existingCatalog = _catalog;

            foreach (var (session, buffer, trimmedEnd) in snapshots)
            {
                // Pre-scan: any tag=0x04 URL records OR tag=0x06 END markers
                // present? Skip the (expensive) parse + diag logging when the
                // buffer has neither.
                //
                // END markers MUST trigger the walk even without URL records:
                // a chunk that only carries a 0x06 marker still needs to be
                // processed so CommitLiveSet can commit pending content from
                // prior chunks (or, if the marker is new and pending is empty,
                // so subsequent passes accumulate against the correct prior
                // generation). Skipping END-only chunks was the second half
                // of the 2026-05-25 Nebula bug — after the brute-force buffer
                // wipe lost the URL records, the lone END=324 chunk that
                // arrived afterwards never made it into the parse loop and
                // _liveCatalog was frozen on the prior dashboard forever.
                bool hasUrlRecord = false;
                bool hasEndMarker = false;
                for (int b = 0; b + 5 < buffer.Length; b++)
                {
                    if (buffer[b] == 0x04)
                    {
                        uint sz = (uint)(buffer[b + 1] | (buffer[b + 2] << 8)
                                       | (buffer[b + 3] << 16) | (buffer[b + 4] << 24));
                        if (sz >= 1 && sz < 200 && b + 5 + (int)sz <= buffer.Length)
                        {
                            hasUrlRecord = true;
                            break;
                        }
                    }
                    else if (!hasEndMarker
                             && b + 8 < buffer.Length
                             && buffer[b] == 0x06
                             && buffer[b + 1] == 0x04
                             && buffer[b + 2] == 0
                             && buffer[b + 3] == 0
                             && buffer[b + 4] == 0)
                    {
                        hasEndMarker = true;
                        // Don't break — keep looking for URL records so the
                        // diagnostic log line accurately reflects what's
                        // present. URL records short-circuit; END markers
                        // are a fallback.
                    }
                }
                if (!hasUrlRecord && !hasEndMarker) continue;

                int distinctIdxBefore = parsed.Count;
                int sFull = 0, sPrefix = 0, sAbbr = 0;
                int sBackref = 0, sBackrefFail = 0;
                int sSizeReject = 0, sPlausReject = 0;

                // Diagnostic: hex-dump first 128 bytes of this session's buffer.
                // Tagged with session id so diag readers can see whether catalog
                // bytes came from mgmt (0x01) or telemetry (FlagByte) and spot
                // cross-session straddles if they ever happen. Behind the wire
                // gate: TryParse runs every 30 ms tick while a catalog burst grows
                // the buffer, and an unconditional 384-char line per pass evicted
                // the diagnostic ring.
                if (MozaLog.WireDebugEnabled)
                {
                    int dumpLen = Math.Min(buffer.Length, 128);
                    var hex = new StringBuilder(dumpLen * 3);
                    for (int d = 0; d < dumpLen; d++)
                    {
                        if (d > 0) hex.Append('-');
                        hex.Append(buffer[d].ToString("X2"));
                    }
                    MozaLog.Debug(
                        $"[AZOM] Catalog buffer dump sess=0x{session:X2} ({buffer.Length} bytes): {hex}");
                }

                // Scan-forward for `04`-tag URL records. Each record encodes its
                // canonical wheel-firmware idx in the byte at offset i+5 (1-based).
                // Wheel re-indexes URLs per dashboard — same URL gets different idx
                // before/after a dash switch (verified in moza-wire 161929: idx 4 =
                // Gear under Core, idx 4 = TyreTempFrontRight under Grids). Plugin
                // MUST honor the wheel's idx, not parse-order positional.
                //
                // Catalog stored as List<string?> indexed by idx-1; nulls fill
                // unannounced gaps. Merge writes URLs at canonical positions.
                // Live-set commit helper. Called inline whenever the parse
                // loop crosses an END marker (tag 0x06): the records BEFORE
                // the marker belong to one generation, records AFTER belong
                // to the next. By committing at boundaries we cleanly
                // separate the wheel's keepalive re-announcements
                // (back-refs → END → next keepalive) from a real dashboard
                // switch's set, so post-switch live catalogs aren't
                // polluted by stale prior-dash back-refs that landed in
                // _pendingIdxs in the same parse pass.
                // Commit live set for the just-walked END marker.
                // `markerValue` is the u32 value of THIS END marker (taken
                // from buffer[i+5..i+8] at the parse loop's current position),
                // not _lastWheelEndMarker — which holds the LATEST end marker
                // value in the buffer set by the pre-parse wire scan and is
                // wrong for any non-final END in a multi-END buffer.
                //
                // Within a generation, the FIRST commit (markerValue differs
                // from _committedEndMarker) defines that dashboard's channel
                // set. Subsequent commits at the SAME markerValue are
                // current-generation keepalive re-affirmation. Subsequent
                // commits at a DIFFERENT-BUT-ALREADY-SEEN markerValue are
                // PRIOR-GENERATION re-affirmation: the wheel re-declares
                // older dashboards' full-URL mappings (so its back-ref table
                // stays consistent on the host) terminated by the END
                // marker of THAT older generation. Both cases must drop —
                // commits at any previously-committed marker would let
                // stale prior-dashboard idxs overwrite the current
                // dashboard's _liveCatalog. The doc states "switch END
                // markers bump to a new value", so a real switch always
                // brings a markerValue not yet in _committedMarkers.
                // Discarding same-marker bursts also implicitly preserves
                // the FIRST commit's idxs against later subset bursts
                // (e.g. wheel emitting {1,2,3} after first committing
                // {1..9} would otherwise blank channels 4..9 — the
                // dropped-Gear case).
                void CommitLiveSet(uint markerValue)
                {
                    if (_pendingIdxs.Count == 0) return;

                    if (_committedMarkers.Contains(markerValue))
                    {
                        // A same-marker re-advertise is normally a keepalive or a
                        // prior-generation re-affirmation — the first commit at this
                        // marker was authoritative, so drop it.
                        //
                        // EXCEPTION — dropped-chunk recovery: on a saturated link
                        // (radar/track-map dashes push h2b to ~93% of the 115200
                        // budget) the wheel's catalog advertisement loses inbound
                        // chunks, leaving a PERMANENT hole in _liveCatalog (observed
                        // idx 244-251 ri, 98-101, 123). The wheel re-advertises at the
                        // SAME END marker, so this dedup throws away the very copy that
                        // would fill the hole. If this re-advertise carries an idx that
                        // is currently MISSING from the live set (and we now have a URL
                        // for it), let it through to UNION the gap closed. Converges:
                        // once filled, the idx is no longer missing, so the next
                        // same-marker re-advertise dedups normally.
                        bool fillsLiveGap = false;
                        foreach (var ix in _pendingIdxs)
                        {
                            int k = ix - 1;
                            if (k < 0) continue;
                            bool missingInLive = _liveCatalog == null
                                || k >= _liveCatalog.Count
                                || string.IsNullOrEmpty(_liveCatalog[k]);
                            if (!missingInLive) continue;
                            bool haveUrl = parsed.ContainsKey(ix)
                                || (_catalog != null && k < _catalog.Count
                                    && !string.IsNullOrEmpty(_catalog[k]));
                            if (haveUrl) { fillsLiveGap = true; break; }
                        }
                        if (!fillsLiveGap)
                        {
                            _pendingIdxs.Clear();
                            return;
                        }
                        // else fall through: UNION the recovered idxs into _liveCatalog.
                    }

                    var targetIdxs = new HashSet<int>(_pendingIdxs);

                    // Switch-boundary detection via HotSwitchCoordinator arm
                    // count. The first commit observed after a new arm count
                    // (a real switch event — host-initiated SwitchToProfile or
                    // wheel-initiated slot-record) REPLACES _liveCatalog.
                    // Subsequent commits at the same arm count UNION with
                    // prior _liveCatalog — these are continuation batches of
                    // the same publication burst (CS-Pro W17 sends 3-4 END
                    // markers within ~5 s during a single switch, each carrying
                    // a different idx subset; UNION preserves the full set).
                    // Rapid-fire user switches each bump the arm count, so a
                    // back-to-back A→B→C sequence correctly REPLACES on each
                    // boundary regardless of timing.
                    int currentArmCount = _getArmCount?.Invoke() ?? 0;
                    bool firstSinceArm = currentArmCount != _lastSeenArmCount;
                    // Epoch boundary (session (re)open) outranks the arm count: the
                    // wheel re-declares its full catalog after a session open, so the
                    // first commit of an epoch replaces outright — see
                    // _epochFirstCommitPending.
                    bool epochFirst = _epochFirstCommitPending;
                    bool useUnion = !epochFirst && !firstSinceArm && _liveCatalog != null;
                    _lastSeenArmCount = currentArmCount;

                    // No SetEquals dedup here: two real switches CAN produce
                    // identical idx sets with different URL content (e.g.,
                    // dash A uses idxs 1-5 with URLs {Speed, RPM, Gear, Lap,
                    // Fuel}; user switches to dash B which also uses idxs 1-5
                    // but with URLs {SpeedMph, EngineTemp, Gear, BestLap,
                    // FuelPct}). Skipping the commit on idx-set match would
                    // leave _liveCatalog pointing at dash A's URLs even
                    // though the wheel has re-bound those idxs to dash B's
                    // URLs in _catalog (via the full-URL records). The
                    // _committedMarkers.Contains(markerValue) check above
                    // already prevents redundant commits at the SAME end
                    // value; per-pass commits at DIFFERENT end values must
                    // always fire so URL changes propagate.
                    // Build masked positional catalog. URL at each idx
                    // resolves from parsed (latest in this pass) first,
                    // falling back to _catalog (prior generations).
                    int maxIdx = 0;
                    foreach (var ix in targetIdxs) if (ix > maxIdx) maxIdx = ix;
                    int catCount = _catalog?.Count ?? 0;
                    // Always include the prior live-catalog extent so the cross-switch
                    // preservation below can reach idxs a dropped/incomplete generation
                    // left out of targetIdxs (e.g. idx 81 = Gear).
                    int liveCount = _liveCatalog?.Count ?? 0;
                    int size = Math.Max(Math.Max(maxIdx, catCount), liveCount);
                    var masked = new List<string>(size);
                    int preservedIdxs = 0;
                    for (int k = 0; k < size; k++)
                    {
                        int oneIdx = k + 1;
                        if (targetIdxs.Contains(oneIdx))
                        {
                            if (parsed.TryGetValue(oneIdx, out var pu))
                                masked.Add(pu);
                            else if (_catalog != null && k < _catalog.Count)
                                masked.Add(_catalog[k]);
                            else
                                masked.Add("");
                        }
                        else if (useUnion
                                 && _liveCatalog != null
                                 && k < _liveCatalog.Count
                                 && !string.IsNullOrEmpty(_liveCatalog[k]))
                        {
                            // Same-burst UNION: preserve idxs from prior
                            // commits in this same publication burst (same
                            // arm count). Wheel emits the post-switch catalog
                            // in multiple END-marker batches; without this
                            // union the last batch's idx subset would blank
                            // everything else (observed CS-Pro W17 8→6→4 ch
                            // shrinkage across a single switch's batches).
                            masked.Add(_liveCatalog[k]);
                        }
                        else if (!useUnion
                                 && !epochFirst
                                 && _liveCatalog != null
                                 && k < _liveCatalog.Count
                                 && !string.IsNullOrEmpty(_liveCatalog[k])
                                 && _catalog != null
                                 && k < _catalog.Count
                                 && string.Equals(_liveCatalog[k], _catalog[k], StringComparison.Ordinal))
                        {
                            // Cross-switch preservation of an UNCHANGED channel. A switch
                            // normally REPLACES the live set with the winning generation,
                            // but the wheel re-advertises its catalog across several
                            // generations and one can arrive INCOMPLETE — a dropped catalog
                            // chunk under Wine/USB silently omits a contiguous idx range.
                            // REPLACE then blanks stable telemetry channels the new
                            // dashboard still uses (observed on a radar-dash switch: idx
                            // 77-81 YellowFlag/WhiteFlag/Flag_Orange/EngineStarted/Gear
                            // dropped → gear stuck on neutral, flags dead). Preserve an idx
                            // from the prior live set ONLY when its URL is unchanged vs the
                            // current parsed _catalog: a genuinely re-bound idx (different
                            // URL on a real A→B switch) still drops, and old-dashboard
                            // channels can't leak (their URL no longer matches _catalog).
                            masked.Add(_liveCatalog[k]);
                            preservedIdxs++;
                        }
                        else
                        {
                            masked.Add("");
                        }
                    }
                    _liveCatalog = masked;
                    int liveNonEmpty = 0;
                    for (int k = 0; k < masked.Count; k++)
                        if (!string.IsNullOrEmpty(masked[k])) liveNonEmpty++;
                    MozaLog.Debug(
                        $"[AZOM] Live catalog committed: end={_committedEndMarker}→{markerValue} " +
                        $"liveIdxs={{{string.Join(",", targetIdxs.OrderBy(x => x))}}} " +
                        (useUnion
                            ? $"(same-burst UNION arm={currentArmCount}, total live={liveNonEmpty})"
                            : epochFirst
                                ? $"(epoch-first replace arm={currentArmCount}, no preservation, total live={liveNonEmpty})"
                                : $"(replace arm={currentArmCount}, preservedUnchanged={preservedIdxs}, total live={liveNonEmpty})"));
                    _committedEndMarker = markerValue;
                    _committedMarkers.Add(markerValue);
                    _epochFirstCommitPending = false;
                    _pendingIdxs.Clear();
                }

                // Settle detection: an END that repeats the previous END's value
                // with no records in between means the announcement is finished.
                uint prevEnd = trimmedEnd;
                int recordsSinceEnd = 0;
                uint settledEnd = 0;
                int i = 0;
                while (i + 6 < buffer.Length)
                {
                    byte tag = buffer[i];
                    if (tag == 0x06)
                    {
                        // END marker: tag 0x06, size=4 (LE), u32 value.
                        // Records BEFORE this byte belong to the now-ending
                        // generation; records AFTER belong to the next.
                        // The loop guard only ensures i+6 is in-bounds, so the
                        // full 9-byte record (through i+8) must be checked here.
                        if (i + 8 < buffer.Length
                            && buffer[i + 1] == 0x04 && buffer[i + 2] == 0
                            && buffer[i + 3] == 0 && buffer[i + 4] == 0)
                        {
                            uint markerValue = (uint)(buffer[i + 5]
                                | (buffer[i + 6] << 8)
                                | (buffer[i + 7] << 16)
                                | (buffer[i + 8] << 24));
                            if (recordsSinceEnd == 0 && markerValue == prevEnd && markerValue != 0)
                                settledEnd = markerValue;
                            prevEnd = markerValue;
                            recordsSinceEnd = 0;
                            CommitLiveSet(markerValue);
                            i += 9;
                            continue;
                        }
                    }
                    if (tag != 0x04) { i++; continue; }
                    uint param = (uint)(buffer[i + 1] | (buffer[i + 2] << 8) |
                                 (buffer[i + 3] << 16) | (buffer[i + 4] << 24));
                    if (param < 1 || param >= 200 || i + 5 + (int)param > buffer.Length)
                    {
                        sSizeReject++;
                        i++; continue;
                    }
                    recordsSinceEnd++;
                    int idx = buffer[i + 5];  // wheel-firmware-canonical idx (1-based)
                    int urlLen = (int)param - 1;
                    int urlStart = i + 6;

                    if (urlLen == 0)
                    {
                        // Backref: payload is just the idx byte. Resolve URL from
                        // the existing catalog at this idx; record the same idx
                        // in our parse map so merge preserves the binding.
                        //
                        // Successful back-refs DO add to _pendingIdxs. Earlier
                        // versions excluded them on the theory that keepalive
                        // bursts re-announce every historical idx via back-ref
                        // and would balloon the live set with stale entries.
                        // That theory was wrong in practice: keepalive bursts
                        // terminate at an ALREADY-COMMITTED end marker, so the
                        // _committedMarkers.Contains(markerValue) drop at the
                        // top of CommitLiveSet clears any pending the keepalive
                        // accumulated before it can affect _liveCatalog.
                        //
                        // Crediting back-refs is REQUIRED for dashboard
                        // switches that re-use existing wheel idxs without
                        // re-announcing them as full URLs (verified 2026-05-25
                        // moza-wire-20260525-204404 trace: Nebula switch sent
                        // back-refs for idxs 5-8 + full URLs for idxs 1-4,
                        // followed by a NEW end marker; the back-ref'd 5-8
                        // were dropped from _pendingIdxs, so the new end
                        // committed only {1..4} instead of {1..8} and the
                        // synthesised profile filter then stripped the back-
                        // ref'd channels as "not in catalog").
                        if (existingCatalog != null && idx >= 1 && idx <= existingCatalog.Count
                            && !string.IsNullOrEmpty(existingCatalog[idx - 1]))
                        {
                            parsed[idx] = existingCatalog[idx - 1];
                            _pendingIdxs.Add(idx);
                            sBackref++;
                        }
                        else
                        {
                            // Cannot resolve to a URL — skip pending so we
                            // don't commit an empty-string slot into the
                            // live set.
                            sBackrefFail++;
                        }
                        i += 5 + (int)param;
                        continue;
                    }

                    // Accepted URL prefixes on the wire:
                    //   "v1/"            literal (may embed \s, see below)
                    //   0x01             abbreviation for "v1/gameData/"
                    //   0x5C 0x31  "\1"  abbreviation for "v1/gameData/"
                    //   0x5C 0x70  "\p"  abbreviation for "v1/gameData/patch/"
                    // Embedded (mid-URL, inside a literal "v1/"):
                    //   0x5C 0x73  "\s"  abbreviation for "preset/" — handled
                    //                    in the literal branch below.
                    // The `\p` form was missing — channels like
                    // `patch/TrackPositionPercent` were emitted by the wheel
                    // as `\pTrackPositionPercent` and rejected here, never
                    // entered _pendingIdxs, and got blanked out of LiveCatalog
                    // on the dashboard-switch commit (the slot was visible to
                    // the wheel but invisible to host synth → channel missing
                    // from the channel-mapping grid and from the live tier-
                    // def we sub back).
                    // 0x5C abbreviation second-byte codes the wheel emits:
                    //   \1 (0x31) → v1/gameData/        \p (0x70) → v1/gameData/patch/
                    //   \l (0x6C) → v1/gameData/patch/Location_<suffix>  (track-map nodes)
                    //   \L (0x4C) → v1/gameData/patch/Location           (track-map base)
                    // \l/\L were previously unhandled: every track-map record hit
                    // plausReject and the i++ resync below then walked 1 byte at a
                    // time through the rest of the buffer, mis-framing real records
                    // after it (a CS-Pro track-map dash emits 64 Location records →
                    // 64 plausReject + cascade, dropping channels that follow).
                    bool abbr5c = buffer[urlStart] == 0x5C && urlLen >= 2
                        && ((urlLen >= 4 && (buffer[urlStart + 1] == 0x31
                                             || buffer[urlStart + 1] == 0x70))
                            || (urlLen >= 3 && buffer[urlStart + 1] == 0x6C)
                            || (urlLen >= 2 && buffer[urlStart + 1] == 0x4C));
                    bool plausible = abbr5c
                        || (urlLen >= 3
                            && ((buffer[urlStart] == (byte)'v'
                                 && buffer[urlStart + 1] == (byte)'1'
                                 && buffer[urlStart + 2] == (byte)'/')
                                || buffer[urlStart] == 0x01));
                    if (!plausible) { sPlausReject++; i++; continue; }

                    // Stricter check: validate every byte of the URL body is in
                    // an expected character set. URLs are ASCII printable; the
                    // 0x01 prefix and 0x5C/0x31 abbrev markers are special-cased
                    // but the trailing characters of those forms are still
                    // printable ASCII or placeholders like {FL} and {RLI}.
                    // Without this, a "false 0x04 tag" inside another record's
                    // data — combined with happen-to-pass plausibility on the
                    // first 3 bytes — leaks a corrupt URL into the catalog
                    // (observed 2026-05-09: same Grids switch produced "v1/
                    // gameDa???????t???" deterministically).
                    bool wholeUrlOk = true;
                    int scanStart = urlStart;
                    int scanLen = urlLen;
                    if (buffer[urlStart] == 0x01)
                    {
                        scanStart = urlStart + 1; scanLen = urlLen - 1;
                    }
                    else if (buffer[urlStart] == 0x5C
                             && (buffer[urlStart + 1] == 0x31
                                 || buffer[urlStart + 1] == 0x70
                                 || buffer[urlStart + 1] == 0x6C
                                 || buffer[urlStart + 1] == 0x4C))
                    {
                        scanStart = urlStart + 2; scanLen = urlLen - 2;
                    }
                    for (int k = 0; k < scanLen; k++)
                    {
                        byte ch = buffer[scanStart + k];
                        // Allow printable ASCII (0x20..0x7E). Permit tab (0x09)
                        // because some abbreviation expansions retain it briefly.
                        if (ch == 0x09) continue;
                        if (ch < 0x20 || ch > 0x7E) { wholeUrlOk = false; break; }
                    }
                    if (!wholeUrlOk) { sPlausReject++; i++; continue; }
                    string url;
                    if (buffer[urlStart] == 0x01)
                    {
                        url = "v1/gameData/" + Encoding.ASCII.GetString(
                            buffer, urlStart + 1, urlLen - 1);
                        sPrefix++;
                    }
                    else if (buffer[urlStart] == 0x5C && buffer[urlStart + 1] == 0x31)
                    {
                        string suffix = Encoding.ASCII.GetString(
                            buffer, urlStart + 2, urlLen - 2);
                        suffix = ExpandShorthand(suffix);
                        url = "v1/gameData/" + suffix;
                        sAbbr++;
                    }
                    else if (buffer[urlStart] == 0x5C && buffer[urlStart + 1] == 0x70)
                    {
                        // \p (0x5C 0x70) abbreviation for "v1/gameData/patch/".
                        // Observed for patch/TrackPositionPercent (track
                        // completion %) and likely other patch/* channels that
                        // Telemetry.json knows about — patch/TrackName,
                        // patch/DisplayTrackName, patch/GameName, etc.
                        url = "v1/gameData/patch/" + Encoding.ASCII.GetString(
                            buffer, urlStart + 2, urlLen - 2);
                        sAbbr++;
                    }
                    else if (buffer[urlStart] == 0x5C && buffer[urlStart + 1] == 0x6C)
                    {
                        // \l (0x5C 0x6C) → v1/gameData/patch/Location_<suffix>,
                        // the per-opponent track-map ring (\l0..\l62). Suffix is
                        // the ASCII decimal index. Wire-verified CS-Pro track-map
                        // dash 2026-06-07 + plugin trace 2026-06-05. Auto-included
                        // in the subscription when present — the wheel only
                        // advertises it for Map-widget dashboards, and the host
                        // includes whatever the catalog declares (see
                        // DashboardProfileStore.BuildProfileFromCatalog).
                        url = "v1/gameData/patch/Location_" + Encoding.ASCII.GetString(
                            buffer, urlStart + 2, urlLen - 2);
                        sAbbr++;
                    }
                    else if (buffer[urlStart] == 0x5C && buffer[urlStart + 1] == 0x4C)
                    {
                        // \L (0x5C 0x4C) → v1/gameData/patch/Location, the track-map
                        // base channel (no node suffix).
                        url = "v1/gameData/patch/Location";
                        sAbbr++;
                    }
                    else
                    {
                        // Literal "v1/" URL. The wheel still embeds the
                        // abbreviation code \s (0x5C 0x73) for the "preset/"
                        // path segment, e.g. "v1/\sTimeStamp" for
                        // v1/preset/TimeStamp (the preset namespace: TimeStamp,
                        // CurrentTorque, SteeringWheelAngle). Wire-verified both
                        // ways: the SAME TimeStamp channel appears as the full
                        // literal "v1/preset/TimeStamp" (moza-wire
                        // 20260602-212424 idx 35) AND abbreviated as
                        // "v1/\sTimeStamp" (20260602-184935 idx 2), so \s →
                        // "preset/" reproduces the known URL. Expanding here
                        // (rather than storing "v1/\sTimeStamp" verbatim) lets
                        // the catalog URL match Telemetry.json + the channel-
                        // mapping UI. A backslash never occurs in a fully-
                        // expanded URL, so this is a no-op on normal literals.
                        url = Encoding.ASCII.GetString(buffer, urlStart, urlLen)
                            .Replace("\\s", "preset/");
                        sFull++;
                    }
                    if (idx >= 1)
                    {
                        parsed[idx] = url;
                        _pendingIdxs.Add(idx);
                    }
                    i += 5 + (int)param;
                }

                if (settledEnd != 0)
                {
                    lock (_bufferLock)
                    {
                        if (!_settledEndBySession.TryGetValue(session, out var priorSettled)
                            || priorSettled != settledEnd)
                            MozaLog.Debug($"[AZOM] Catalog END settled sess=0x{session:X2} end={settledEnd}");
                        _settledEndBySession[session] = settledEnd;
                    }
                }

                int distinctIdxAfter = parsed.Count;
                perSessionStats.Add((session, sFull, sPrefix, sAbbr, sBackref,
                    sBackrefFail, sSizeReject, sPlausReject,
                    distinctIdxBefore, distinctIdxAfter));
                totalFull += sFull; totalPrefix += sPrefix; totalAbbr += sAbbr;
                totalBackref += sBackref; totalBackrefFail += sBackrefFail;
                totalSizeReject += sSizeReject; totalPlausReject += sPlausReject;
            }

            if (perSessionStats.Count > 0)
            {
                // Per-session breakdown — one line per session that contributed URL
                // records. Lets diag readers spot which session lost which records.
                // Repeat-suppressed: TryParse re-runs every tick during a burst and
                // the counters only move when a record lands.
                foreach (var s in perSessionStats)
                {
                    int newOnSess = s.distinctIdxAfter - s.distinctIdxBefore;
                    MozaLog.DebugIfChanged("catalog-parse-" + s.session,
                        $"[AZOM] Catalog parse sess=0x{s.session:X2}: " +
                        $"full={s.full} prefix={s.prefix} abbr={s.abbr} " +
                        $"backref={s.backref} backrefFail={s.backrefFail} " +
                        $"sizeReject={s.sizeReject} plausReject={s.plausReject} " +
                        $"distinct-idx+={newOnSess}");
                }
                // Aggregate summary line, preserves the pre-split format for
                // anyone grepping for "Catalog parse stats: full=...".
                MozaLog.DebugIfChanged("catalog-parse-stats",
                    $"[AZOM] Catalog parse stats: full={totalFull} prefix={totalPrefix} " +
                    $"abbr={totalAbbr} backref={totalBackref} backrefFail={totalBackrefFail} " +
                    $"sizeReject={totalSizeReject} plausReject={totalPlausReject} " +
                    $"distinct-idx={parsed.Count}");
            }

            // Stale-garbage cleanup. Sessions that have produced zero valid
            // records (full+prefix+abbr+backref == 0) for StaleGarbageThresholdMs
            // are holding non-catalog noise — drop them so the parser doesn't
            // keep emitting the same backrefFail/sizeReject counters on every
            // pass, and so subsequent legitimate catalog chunks start from a
            // clean buffer. Sessions that previously contributed valid records
            // have those records preserved in _catalog, so clearing the buffer
            // loses nothing recoverable.
            //
            // The clock is PROGRESS (_lastProgressTickMs), not arrival. An
            // arrival-based test only catches a session that also goes quiet;
            // a wheel that keeps pushing non-catalog bytes on a catalog session
            // — device-log FF records on sess=0x01, ~1 Hz — resets an
            // arrival clock forever and the buffer grows unbounded until the
            // destructive 64 kB ClearOverflowingSessions wipe. Progress-based
            // subsumes the arrival case: a quiet no-record buffer makes no
            // progress either.
            // The pre-scan-skipped sessions (no URL/END at all) are NOT in
            // perSessionStats, so iterate _sessionOrder directly and check
            // staleness for any buffer with no current-pass valid records.
            int nowTick = Environment.TickCount;
            var validRecordsBySession = new Dictionary<byte, bool>();
            foreach (var s in perSessionStats)
                validRecordsBySession[s.session] = (s.full + s.prefix + s.abbr + s.backref) > 0;
            lock (_bufferLock)
            {
                // Persist which sessions have EVER carried a real catalog
                // record this connection. HasRealCatalogOnSession reads this to
                // gate cold-start tier-def emission on the session actually
                // carrying the wheel's channel catalog.
                foreach (var kv in validRecordsBySession)
                    if (kv.Value) _sessionsWithValidUrls.Add(kv.Key);

                // Refresh the progress clock for every session that yielded a
                // record on this pass, BEFORE the drop scan below.
                foreach (var kv in validRecordsBySession)
                    if (kv.Value) _lastProgressTickMs[kv.Key] = nowTick;

                for (int i = _sessionOrder.Count - 1; i >= 0; i--)
                {
                    byte sess = _sessionOrder[i];
                    if (!_buffersBySession.TryGetValue(sess, out var sBuf) || sBuf.Count == 0)
                        continue;
                    // Sessions absent from validRecordsBySession were pre-scan-
                    // skipped (no URL/END found) — treat as "no valid records".
                    if (validRecordsBySession.TryGetValue(sess, out bool hadValid) && hadValid)
                        continue;
                    if (!_lastProgressTickMs.TryGetValue(sess, out int lastProgress))
                        continue;
                    int ageMs = nowTick - lastProgress;
                    if (ageMs < StaleGarbageThresholdMs)
                        continue;
                    int idleMs = _lastAppendTickMs.TryGetValue(sess, out int lastAppend)
                        ? nowTick - lastAppend
                        : -1;
                    int wiped = sBuf.Count;
                    _buffersBySession.Remove(sess);
                    _sessionOrder.RemoveAt(i);
                    _appendedSeqs.Remove(sess);
                    _nextExpectedSeq.Remove(sess);
                    _pendingChunks.Remove(sess);
                    _headBlockedSinceTickMs.Remove(sess);
                    _lastAppendTickMs.Remove(sess);
                    _lastProgressTickMs.Remove(sess);
                    _trimmedEndBySession.Remove(sess);
                    MozaLog.Debug(
                        $"[AZOM] Catalog parser: dropped stale buffer sess=0x{sess:X2} " +
                        $"({wiped}B, no valid records for {ageMs / 1000}s, last append " +
                        $"{(idleMs < 0 ? "n/a" : idleMs / 1000 + "s")} ago) — " +
                        "wheel sent non-catalog bytes that the parser has been re-rejecting.");
                }
            }

            if (parsed.Count > 0)
            {
                // Build/extend the idx-positional catalog. Latest wheel
                // announcement wins per idx (dashboard switches re-index URLs).
                var prior = _catalog;
                int maxIdx = parsed.Keys.Max();
                int newSize = Math.Max(maxIdx, prior?.Count ?? 0);
                var merged = new List<string>(newSize);
                for (int k = 0; k < newSize; k++)
                {
                    string? entry = (prior != null && k < prior.Count) ? prior[k] : null;
                    if (parsed.TryGetValue(k + 1, out var u)) entry = u;
                    merged.Add(entry ?? "");
                }
                bool changed = prior == null
                    || prior.Count != merged.Count
                    || !prior.SequenceEqual(merged, StringComparer.OrdinalIgnoreCase);
                if (changed)
                {
                    _catalog = merged;
                    _idxByUrl = BuildIdxByUrl(merged);
                    var diff = new StringBuilder();
                    foreach (var kv in parsed.OrderBy(kv => kv.Key))
                    {
                        bool wasDifferent = prior == null
                            || kv.Key - 1 >= prior.Count
                            || !string.Equals(prior[kv.Key - 1], kv.Value, StringComparison.OrdinalIgnoreCase);
                        if (wasDifferent) diff.Append($" [{kv.Key}]={kv.Value}");
                    }
                    MozaLog.Debug(
                        $"[AZOM] Wheel channel catalog updated (size {prior?.Count ?? 0}→{merged.Count}):{diff}");
                }
            }

            // Live-set commits happen inline in the parse loop (CommitLiveSet
            // helper above) at each tag-0x06 END marker. By the time we get
            // here, every committed generation has already been published
            // to _liveCatalog. No post-merge commit needed.

            // Proactive buffer trim: drop bytes up to and including the
            // latest END marker we've committed (either just now in this
            // parse pass, or in a prior pass). Keeps each session buffer
            // bounded to in-flight bytes for the next generation. Without
            // this, the append-only buffer grows unbounded as keepalive
            // END markers accumulate, eventually tripping the hard-limit
            // safety wipe which loses any in-flight bytes too. See
            // _committedMarkers / TrimProcessedBytes docs for safety
            // argument.
            //
            // Run unconditionally — committedMarkers may have entries from
            // prior parse passes that older buffer bytes can be trimmed
            // against, even if this particular pass added nothing new.
            TrimProcessedBytes();
        }
    }
}
