using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Azom.Telemetry.Sessions
{
    /// <summary>
    /// Reliable-stream retransmit queue for SerialStream session-data chunks
    /// (frames matching <c>7E N 43 [dev] 7C 00 [session] [type=01] [seq_lo seq_hi]
    /// [payload] [crc32]</c>). PitHouse re-emits each unacked chunk continuously
    /// until the wheel acks via <c>fc:00 [session] [ack_seq:u16 LE]</c>; plugin
    /// previously fired-and-forgot, leaving session-02 chunk rate ~70× below
    /// PitHouse on the wire (2026-04-29 nebula diff).
    ///
    /// Usage:
    ///   1. Send a session-data chunk with <see cref="Send"/>, and a due one again
    ///      with <see cref="Resend"/>. The backoff runs from the moment the chunk is
    ///      written, not queued: resends of chunks still waiting would only make the
    ///      write queue longer, and everything in it later.
    ///   2. In the fc:00 ack handler, call <see cref="Ack"/> with the parsed
    ///      session and ack_seq. All chunks with seq &lt;= ack_seq drop from the
    ///      session's queue.
    ///   3. Periodically call <see cref="DueRetransmits"/> and resend each
    ///      returned frame. Returns frames whose previous send was &gt;=
    ///      <paramref name="intervalMs"/> ago; chunks past
    ///      <paramref name="maxRetries"/> are dropped to bound queue size.
    /// </summary>
    public sealed class SessionRetransmitter
    {
        // Per-chunk exponential backoff. First retry hits fast (catches transient
        // wire drops within ~100ms), subsequent rounds widen so a stuck chunk
        // doesn't keep flooding the link at fixed cadence.
        private const int InitialBackoffMs = 100;
        private const int MaxBackoffMs = 2000;

        // Hard cap so a stalled session (wheel not acking) can't grow the queue
        // unboundedly. Sized for ~4× peak realistic burst: a hot-switch + property-
        // push storm under Grids-class profiles is ~500 unacked chunks; 2048
        // absorbs back-to-back stalls without dropping legitimate in-flight chunks
        // (~720 KB at ~350 B/entry). Eviction is LRU by LastSentTicks — a chunk
        // that just got retx'd is more recently useful than one waiting on first
        // retry, so we drop the staler entry.
        private const int MaxQueueSize = 2048;

        private sealed class Pending
        {
            public byte[] Frame = Array.Empty<byte>();
            public int LastSentTicks;
            public int SendCount;
            public int NextDelayMs;
            // The copy in the write queue; null once it was written or discarded.
            public Task<bool>? Waiting;

            public bool IsWaiting(int now)
            {
                if (Waiting == null) return false;
                if (!Waiting.IsCompleted) return true;
                Waiting = null;
                LastSentTicks = now;
                return false;
            }
        }

        private readonly Dictionary<(byte session, int seq), Pending> _queue
            = new Dictionary<(byte, int), Pending>();
        // Per-session index of _queue's seqs, kept sorted ascending, so an ack
        // drains a prefix instead of scanning the whole queue (seqs are tracked
        // in rising order, so inserts are appends). Mirrors _queue exactly;
        // mutated only alongside it, under _lock.
        private readonly Dictionary<byte, List<int>> _seqsBySession
            = new Dictionary<byte, List<int>>();
        private readonly object _lock = new object();
        // Lock-free mirror of _queue.Count so the per-tick DueRetransmits and
        // per-ack Ack calls skip the lock + allocations entirely while idle
        // (same pattern as PendingResponseTracker._pendingCount). Updated
        // inside the lock after every mutation.
        private volatile int _count;
        private static readonly List<byte[]> s_noneDue = new List<byte[]>();

        // Wraparound watch — fired once per minute when seq approaches the u16
        // limit. Saved monotonically so warning rate is bounded regardless of
        // chunk rate.
        private int _lastWrapWarnTickCount;
        private const int SeqWrapWarnThreshold = 60000;
        private const int WrapWarnIntervalMs = 60000;

        // Throttled eviction warn — same pattern as wrap warn so a backed-up
        // session doesn't spam logs.
        private int _lastEvictWarnTickCount;
        private const int EvictWarnIntervalMs = 60000;

        // Session whose chunks must never be dropped on retry exhaustion, and
        // whose retransmits are confined to the peer's ack frontier. 0 = none.
        // Single-valued rather than a set: only one upload runs at a time
        // (WheelUploadCoordinator.RunBackgroundUpload takes an exclusive claim),
        // and nothing else needs the guarantee yet.
        private byte _heldSession;

        // Chunks removed because the peer ACKED them — never because we gave up
        // on them. Monotonic. The upload's flow control needs "is the peer's
        // window moving", and QueueSize cannot answer that: it falls both when
        // the peer acks and when DueRetransmits evicts a chunk at maxRetries.
        // Conflating the two is what let bundle 8MKDKT7R run for six minutes
        // without its 90 s stall abort ever firing — every eviction re-armed
        // the deadline — while the host emitted 1082 chunks past a wheel ack
        // that had been frozen at seq 1391 the whole time.
        private long _ackedChunks;

        // Frames re-offered on the held session. A held chunk is only re-sent
        // because the peer never acked it, so this rising IS the loss signal a
        // transfer's congestion window needs — distinct from the ack counter,
        // which says the peer is making progress but not at what cost.
        private long _heldRetransmits;

        public int QueueSize { get { lock (_lock) return _queue.Count; } }

        /// <summary>
        /// Count of chunks the peer has acknowledged since this retransmitter
        /// was created. Monotonic, and never advanced by eviction or
        /// <see cref="DropSession"/> — so a caller watching it for liveness sees
        /// only genuine peer progress. See <see cref="_ackedChunks"/>.
        /// </summary>
        public long AckedChunkCount { get { lock (_lock) return _ackedChunks; } }

        /// <summary>
        /// Monotonic count of retransmissions issued on the held session — the
        /// loss signal for <c>WheelUploadCoordinator</c>'s congestion window.
        /// Zero while a transfer is landing cleanly.
        /// </summary>
        public long HeldRetransmitCount { get { lock (_lock) return _heldRetransmits; } }

        /// <summary>
        /// Mark <paramref name="session"/> as a reliable stream for the duration
        /// of a transfer: its unacked chunks are never dropped on retry
        /// exhaustion, and its retransmits are confined to
        /// <see cref="HeldRetransmitWindow"/> seqs above the peer's ack
        /// frontier. Call <see cref="ReleaseHold"/> when the transfer ends.
        /// </summary>
        public void HoldSession(byte session)
        {
            lock (_lock) _heldSession = session;
        }

        /// <summary>Undo <see cref="HoldSession"/>. No-op if a different
        /// session is held (a later transfer already took the hold).</summary>
        public void ReleaseHold(byte session)
        {
            lock (_lock) { if (_heldSession == session) _heldSession = 0; }
        }

        /// <summary>
        /// How many seqs above a held session's lowest unacked chunk stay
        /// eligible for retransmit. The peer's fc:00 ack is CUMULATIVE: it
        /// discards everything past its first gap until that gap is filled, so
        /// re-sending the whole unacked span is both useless and actively
        /// harmful — in bundle 8MKDKT7R it put 1255 distinct frames on the wire
        /// 20.9 times each (24.7x amplification, 6.3 kB/s, 64 % of a half-duplex
        /// link) while starving the one chunk that would have unblocked the
        /// transfer. Small window, so the missing chunk gets the bandwidth.
        /// </summary>
        private const int HeldRetransmitWindow = 8;

        /// <summary><see cref="Track"/> a chunk and send it. <paramref name="send"/> queues it
        /// and returns a task that completes when it was written or discarded.</summary>
        public void Send(byte[] frame, Func<byte[], Task<bool>> send)
        {
            Track(frame);
            Resend(frame, send);
        }

        /// <summary>Send a tracked chunk again.</summary>
        public void Resend(byte[] frame, Func<byte[], Task<bool>> send)
        {
            var written = send(frame);
            if (frame == null || frame.Length < 12) return;
            lock (_lock)
                if (_queue.TryGetValue((frame[6], frame[8] | (frame[9] << 8)), out var chunk)) chunk.Waiting = written;
        }

        /// <summary>Whether chunks of <paramref name="session"/> are still in the write queue.</summary>
        public bool HasWaiting(byte session)
        {
            if (_count == 0) return false;
            lock (_lock)
            {
                if (!_seqsBySession.TryGetValue(session, out var seqs)) return false;
                int now = Environment.TickCount;
                foreach (int seq in seqs)
                    if (_queue[(session, seq)].IsWaiting(now)) return true;
                return false;
            }
        }

        /// <summary>
        /// Inspect <paramref name="frame"/>; if it's a group-0x43 session-data
        /// chunk, enqueue it for retransmit. No-op otherwise. Any target device:
        /// the wheel and the CM2 both fc:00-ack every data chunk (CM2:
        /// <c>cm2.pcapng</c>, <c>cm2(1).pcapng</c>). Frame must be the unstuffed
        /// wire form: <c>7E N 43 dev 7C 00 sess type seq_lo seq_hi …</c>.
        /// </summary>
        public void Track(byte[] frame)
        {
            if (frame == null || frame.Length < 12) return;
            if (frame[0] != 0x7E) return;
            if (frame[2] != 0x43) return;
            if (frame[4] != 0x7C || frame[5] != 0x00) return;
            if (frame[7] != 0x01) return;  // data chunks only — skip type=00 ends and type=81 opens

            byte session = frame[6];
            int seq = frame[8] | (frame[9] << 8);
            var entry = new Pending
            {
                Frame = (byte[])frame.Clone(),
                LastSentTicks = Environment.TickCount,
                SendCount = 1,
                NextDelayMs = InitialBackoffMs,
            };
            bool warn = false;
            int queueSize = 0;
            bool evictWarn = false;
            int evictedSeq = 0;
            byte evictedSession = 0;
            int evictedQueueSize = 0;
            lock (_lock)
            {
                _queue[(session, seq)] = entry;
                IndexSeqLocked(session, seq);
                if (seq >= SeqWrapWarnThreshold
                    && entry.LastSentTicks - _lastWrapWarnTickCount >= WrapWarnIntervalMs)
                {
                    _lastWrapWarnTickCount = entry.LastSentTicks;
                    warn = true;
                    queueSize = _queue.Count;
                }

                if (_queue.Count > MaxQueueSize)
                {
                    // LRU by LastSentTicks — drop the entry whose last send is
                    // furthest in the past. A chunk that just got retx'd is more
                    // recently useful than one waiting on first retry.
                    (byte, int) victimKey = default;
                    int victimTicks = int.MaxValue;
                    bool haveVictim = false;
                    foreach (var kv in _queue)
                    {
                        // Never evict a held session's chunk — see HoldSession.
                        // The frontier window plus the transfer's own stall
                        // abort keep a held queue far below MaxQueueSize, so
                        // skipping these cannot leave the cap unenforceable.
                        if (_heldSession != 0 && kv.Key.session == _heldSession) continue;
                        if (!haveVictim || kv.Value.LastSentTicks < victimTicks)
                        {
                            victimTicks = kv.Value.LastSentTicks;
                            victimKey = kv.Key;
                            haveVictim = true;
                        }
                    }
                    if (haveVictim)
                    {
                        RemoveLocked(victimKey.Item1, victimKey.Item2);
                        evictedSession = victimKey.Item1;
                        evictedSeq = victimKey.Item2;
                        evictedQueueSize = _queue.Count;
                        if (entry.LastSentTicks - _lastEvictWarnTickCount >= EvictWarnIntervalMs)
                        {
                            _lastEvictWarnTickCount = entry.LastSentTicks;
                            evictWarn = true;
                        }
                    }
                }
                _count = _queue.Count;
            }
            if (warn)
            {
                global::Azom.MozaLog.Warn(
                    $"[AZOM] session 0x{session:X2} seq approaching u16 wrap: {seq} (queue={queueSize})");
            }
            if (evictWarn)
            {
                global::Azom.MozaLog.Warn(
                    $"[AZOM] retransmit queue over cap {MaxQueueSize}, evicted oldest " +
                    $"sess=0x{evictedSession:X2} seq={evictedSeq} (queue={evictedQueueSize})");
            }
        }

        /// <summary>
        /// Drop all queued chunks for <paramref name="session"/> with seq &lt;=
        /// <paramref name="ackSeq"/>. Mirrors how PitHouse stops retransmitting
        /// on ack.
        /// </summary>
        public void Ack(byte session, int ackSeq) => AckCore(session, ackSeq, countAsAcked: true);

        // countAsAcked distinguishes a genuine peer ack from a caller throwing
        // the session away (DropSession routes here with int.MaxValue). Only
        // the former may advance AckedChunkCount, or a teardown would look like
        // progress to anything watching it for liveness.
        private void AckCore(byte session, int ackSeq, bool countAsAcked)
        {
            if (_count == 0) return;   // idle fast path — read-thread caller
            lock (_lock)
            {
                if (!_seqsBySession.TryGetValue(session, out var seqs) || seqs.Count == 0) return;
                int at = seqs.BinarySearch(ackSeq);
                int removed = at >= 0 ? at + 1 : ~at;   // count of seqs <= ackSeq
                if (removed == 0) return;
                for (int i = 0; i < removed; i++) _queue.Remove((session, seqs[i]));
                seqs.RemoveRange(0, removed);
                _count = _queue.Count;
                if (countAsAcked) _ackedChunks += removed;
            }
        }

        /// <summary>Add <paramref name="seq"/> to its session's sorted index
        /// (no-op when already present — a re-Track replaces the entry in
        /// place). Caller holds _lock.</summary>
        private void IndexSeqLocked(byte session, int seq)
        {
            if (!_seqsBySession.TryGetValue(session, out var seqs))
            {
                seqs = new List<int>();
                _seqsBySession[session] = seqs;
            }
            if (seqs.Count == 0 || seq > seqs[seqs.Count - 1])
            {
                seqs.Add(seq);
                return;
            }
            int at = seqs.BinarySearch(seq);
            if (at < 0) seqs.Insert(~at, seq);
        }

        /// <summary>Remove one entry from both indexes. Caller holds _lock.</summary>
        private bool RemoveLocked(byte session, int seq)
        {
            if (!_queue.Remove((session, seq))) return false;
            if (_seqsBySession.TryGetValue(session, out var seqs))
            {
                int at = seqs.BinarySearch(seq);
                if (at >= 0) seqs.RemoveAt(at);
            }
            return true;
        }

        /// <summary>
        /// Drop a specific <c>(session, seq)</c> chunk from the queue. Used by
        /// callers that supersede a pending push (e.g. an FF property push of
        /// the same <c>kind</c> replacing an older one) so the older chunk
        /// doesn't keep retransmitting a stale value alongside the new one.
        /// No-op if the entry is absent.
        /// </summary>
        public void Drop(byte session, int seq)
        {
            lock (_lock)
            {
                if (RemoveLocked(session, seq))
                    _count = _queue.Count;
            }
        }

        /// <summary>True iff the given <c>(session, seq)</c> is still pending
        /// (i.e. enqueued and not yet ack-cleared by <see cref="Ack"/> nor
        /// dropped by <see cref="Drop"/>). Used by the tier-def blind-
        /// retransmit early-exit to detect when the wheel has acked all of
        /// the tracked blind chunks so we can stop blasting.</summary>
        public bool Contains(byte session, int seq)
        {
            if (_count == 0) return false;
            lock (_lock) return _queue.ContainsKey((session, seq));
        }

        /// <summary>Whether the peer still has to ack chunks of <paramref name="session"/>.</summary>
        public bool HasPending(byte session)
        {
            if (_count == 0) return false;
            lock (_lock) return _seqsBySession.TryGetValue(session, out var seqs) && seqs.Count > 0;
        }

        /// <summary>
        /// Return frames whose per-chunk backoff has elapsed. Chunks past
        /// <paramref name="maxRetries"/> sends are dropped (assume permanent
        /// loss). Each successful retransmit doubles the chunk's next delay
        /// (capped at <see cref="MaxBackoffMs"/>) so a stuck chunk doesn't
        /// keep flooding the link. Each session's frames come in rising seq
        /// order: the peer discards whatever arrives past a gap.
        /// </summary>
        public List<byte[]> DueRetransmits(int maxRetries)
        {
            if (_count == 0) return s_noneDue;   // idle fast path — 2×/tick caller
            int now = Environment.TickCount;
            List<byte[]>? output = null;
            lock (_lock)
            {
                byte held = _heldSession;
                List<(byte, int)>? doomed = null;
                // Walk the sorted index, not _queue: a Dictionary that reuses
                // freed slots enumerates close to backwards.
                foreach (var kv in _seqsBySession)
                {
                    byte session = kv.Key;
                    var seqs = kv.Value;
                    bool isHeld = held != 0 && session == held;
                    foreach (int seq in seqs)
                    {
                        // Held session: the window is anchored on the lowest
                        // unacked seq, the chunk the peer is waiting for. It
                        // discards anything past the gap, so spending wire on
                        // that only delays the fill.
                        if (isHeld && seq >= seqs[0] + HeldRetransmitWindow) break;
                        var chunk = _queue[(session, seq)];
                        if (chunk.IsWaiting(now)) continue;
                        if (now - chunk.LastSentTicks < chunk.NextDelayMs) continue;
                        // A held session's chunks are never dropped: on a
                        // reliable stream an evicted chunk is not recovery, it
                        // is a guaranteed deadlock — the peer's cumulative ack
                        // can never advance past the hole. Keep offering it at
                        // the capped backoff and let the transfer's own stall
                        // timeout (which watches AckedChunkCount) decide to give
                        // up and report a failure.
                        if (chunk.SendCount >= maxRetries && !isHeld)
                        {
                            (doomed ??= new List<(byte, int)>()).Add((session, seq));
                            continue;
                        }
                        (output ??= new List<byte[]>()).Add(chunk.Frame);
                        if (isHeld) _heldRetransmits++;
                        chunk.LastSentTicks = now;
                        chunk.SendCount++;
                        int next = chunk.NextDelayMs * 2;
                        chunk.NextDelayMs = next > MaxBackoffMs ? MaxBackoffMs : next;
                    }
                }
                if (doomed != null)
                {
                    foreach (var k in doomed) RemoveLocked(k.Item1, k.Item2);
                    _count = _queue.Count;
                }
            }
            return output ?? s_noneDue;
        }

        /// <summary>Drop every queued chunk for <paramref name="session"/> —
        /// a fresh device-init starts a new seq generation, and stale prior-
        /// generation chunks would retransmit unackable seqs into it.</summary>
        public void DropSession(byte session)
            => AckCore(session, int.MaxValue, countAsAcked: false);

        public void Clear()
        {
            lock (_lock)
            {
                _queue.Clear();
                _seqsBySession.Clear();
                _count = 0;
            }
        }
    }
}
