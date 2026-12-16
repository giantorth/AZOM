using System;
using System.Threading;
using Azom.Protocol;

namespace Azom.Telemetry.Sessions
{
    /// <summary>
    /// Session open/close state machine for <see cref="TelemetrySender"/>:
    /// the cold-start/warm session-close sweep + 0x01/0x02 opens with the
    /// slow-bring-up extended wait (ProbeAndOpenSessions), the open/close
    /// ack waits, the session-control frame builders (open/close/ack/prime/end),
    /// the fc:00 ack latch the inbound dispatcher signals, and the gap-aware
    /// contiguous-ack tracking used during catalog binding. Reads the
    /// connection live through <see cref="TelemetrySender.ConnectionRef"/>
    /// (the sender's connection is replaced by Rebind, so it must never be
    /// captured) and the target device id through
    /// <see cref="TelemetrySender.TargetDeviceId"/>.
    /// </summary>
    internal sealed class SessionLifecycle
    {
        private readonly TelemetrySender _sender;

        internal SessionLifecycle(TelemetrySender sender)
        {
            _sender = sender;
        }

        // fc:00 ack bookkeeping, written by NoteAck on the serial read thread;
        // lock-free, never lock these. Per-session generation counters let an
        // open/close waiter detect ITS ack without resetting state another
        // session's ack may have just written. _ackSeqBySession = -1 signals
        // "ack present but seq unknown" (5-byte fc:00 form); see
        // docs/protocol/sessions/chunk-format.md. _ackReceived is only the
        // wake-up signal (set by the dispatcher after NoteAck).
        private readonly int[] _ackGen = new int[256];
        private readonly int[] _ackSeqBySession = new int[256];
        private volatile byte _lastAckedSession;
        private readonly ManualResetEventSlim _ackReceived = new ManualResetEventSlim(false);
        internal ManualResetEventSlim AckReceived => _ackReceived;

        /// <summary>Record a wheel fc:00 ack for <paramref name="session"/>.
        /// Serial read thread; the caller sets <see cref="AckReceived"/> after.</summary>
        internal void NoteAck(byte session, int ackSeq)
        {
            Volatile.Write(ref _ackSeqBySession[session], ackSeq);
            _lastAckedSession = session;
            Interlocked.Increment(ref _ackGen[session]);
        }

        private int AckGen(byte session) => Volatile.Read(ref _ackGen[session]);

        // Wheel session-layer readiness latch. Set by TelemetryInboundDispatcher
        // when the wheel pushes its first spontaneous sess=0x09 device-init
        // (type=0x81) — the most reliable "I'm alive and ready for session-level
        // traffic" signal the wheel emits during a slow hot-attach boot
        // (~20s after wheel-telemetry-mode reads first succeed). Consumed by
        // ProbeAndOpenSessions to retry sess=0x01/0x02 opens that timed out
        // while the wheel was still booting.
        internal volatile bool _wheelReadyObserved;

        // Stale-session settle: while held, inbound-chunk acks are dropped so the
        // host session layer stays genuinely silent (see ProbeAndOpenSessions).
        // Written on the StartInner thread, read on the serial read thread.
        private volatile bool _suppressSessionAcks;
        private int _suppressedAckCount;

        // Gap-aware catalog ack: highest CONTIGUOUS inbound seq per catalog
        // session (mgmt/telem) during binding. A dropped catalog chunk under
        // Wine leaves a seq gap (observed 07→0c on sess=0x01); acking the
        // post-gap seq tells the wheel we received chunks we didn't, so it never
        // resends and the catalog stays truncated → dash wedged. Instead we
        // re-ack the last contiguous seq across a gap. Pre-Active only;
        // steady-state telemetry keeps specific-seq acks. Reset per session open
        // (ResetContigAck) and per StartInner.
        private readonly object _contigAckLock = new object();
        private readonly System.Collections.Generic.Dictionary<byte, int> _contigAckSeqBySession
            = new System.Collections.Generic.Dictionary<byte, int>();
        // Seqs received ABOVE the current contiguous high — i.e. chunks that
        // arrived while a hole was still open. Kept so the chunk that finally
        // fills the hole can ack straight through everything already in hand
        // instead of acking only itself. Without this, one out-of-order chunk
        // costs a full retransmit of every chunk above it: bundle VG9V7XB2
        // (W18/R12, 2026-08-22) had seq 0x0b land ~15 ms after 0x0c..0x15, the
        // ack pinned at 0x0a, and the wheel re-sent 0x0c..0x1f 1.27 s later —
        // which its own port-2 congestion control logged as Loss: 68.75%,
        // shrinking Window to 5 and stretching its send interval.
        // Guarded by _contigAckLock; bounded so a pathological gap can't grow
        // it without limit (past the cap we simply degrade to dup-acking).
        private readonly System.Collections.Generic.Dictionary<byte, System.Collections.Generic.HashSet<int>>
            _aheadSeqsBySession = new System.Collections.Generic.Dictionary<byte, System.Collections.Generic.HashSet<int>>();
        private const int MaxAheadSeqsPerSession = 256;

        /// <summary>Latch set by <see cref="Lifecycle.TelemetryInboundDispatcher"/>
        /// the first time the wheel pushes a spontaneous sess=0x09 device-init
        /// (type=0x81). Consumed by <see cref="ProbeAndOpenSessions"/> to detect
        /// the slow-bring-up hot-attach case where the wheel's session layer
        /// comes online after the initial 500 ms open-ack budget but before the
        /// 20 s extended-wait timeout. Also wakes <see cref="_ackReceived"/> so
        /// the extended wait returns immediately.</summary>
        internal void MarkWheelReadyObserved()
        {
            _wheelReadyObserved = true;
            _ackReceived.Set();
        }

        /// <summary>Clear the wheel-ready latch — called at Start/Stop
        /// boundaries via <see cref="Lifecycle.DisplayWatchdog.Reset"/>
        /// so a subsequent reconnect re-arms detection from a clean slate.</summary>
        internal void ResetWheelReadyObserved() => _wheelReadyObserved = false;

        /// <summary>Gap-aware ack-seq for a catalog-bearing session during the
        /// binding phase. Advances on contiguous seqs, acks retransmits of
        /// already-seen seqs specifically, and on a gap (a missing catalog
        /// chunk) re-acks the last CONTIGUOUS seq instead of acking past the
        /// hole — so we never tell the wheel we received chunks we didn't, and
        /// it gets a chance to resend. Chunks that arrive above an open hole are
        /// remembered, so the chunk that closes the hole acks through all of
        /// them at once and the wheel re-sends nothing it already delivered.
        /// Once Active (steady-state telemetry) it acks the seq verbatim,
        /// preserving the existing specific-seq behaviour (a dropped keepalive
        /// must not stall the ack). Reset per session open.</summary>
        internal ushort GapAwareCatalogAckSeq(byte session, int seq)
        {
            if (_sender.StateIsActive)
                return (ushort)seq;
            lock (_contigAckLock)
            {
                int contig = _contigAckSeqBySession.TryGetValue(session, out var c) ? c : -1;
                // Wheel restarted its outbound counter (or the 16-bit seq
                // wrapped): every subsequent seq would read as a retransmit and
                // the contiguous head would never advance again. Re-base.
                if (contig >= 0 && seq < contig - MaxAheadSeqsPerSession)
                {
                    _contigAckSeqBySession.Remove(session);
                    _aheadSeqsBySession.Remove(session);
                    contig = -1;
                }
                if (seq <= contig)
                    return (ushort)seq;                      // retransmit of an acked seq
                if (contig < 0 || seq == contig + 1)
                {
                    contig = seq;                            // first frame, or in-order
                    // Drain everything this chunk unblocks: out-of-order arrival
                    // only delays the ack, it must not force a resend.
                    if (_aheadSeqsBySession.TryGetValue(session, out var ahead))
                    {
                        while (ahead.Remove(contig + 1)) contig++;
                    }
                    _contigAckSeqBySession[session] = contig;
                    return (ushort)contig;
                }
                // seq > contig + 1: chunk(s) between contig and seq missing so
                // far. Hold the cumulative ack at the last contiguous seq, but
                // remember this one so closing the hole acks straight through.
                if (!_aheadSeqsBySession.TryGetValue(session, out var set))
                {
                    set = new System.Collections.Generic.HashSet<int>();
                    _aheadSeqsBySession[session] = set;
                }
                if (set.Count < MaxAheadSeqsPerSession) set.Add(seq);
                return (ushort)contig;
            }
        }

        /// <summary>Drop the gap-aware contiguous-ack baseline for a session so a
        /// fresh open (new seq generation) starts clean. Called from
        /// SendSessionOpen and the StartInner reset.</summary>
        internal void ResetContigAck(byte session)
        {
            lock (_contigAckLock)
            {
                _contigAckSeqBySession.Remove(session);
                _aheadSeqsBySession.Remove(session);
            }
        }

        /// <summary>StartInner reset: drop every session's contiguous-ack baseline.</summary>
        internal void ClearContigAck()
        {
            lock (_contigAckLock)
            {
                _contigAckSeqBySession.Clear();
                _aheadSeqsBySession.Clear();
            }
        }

        /// <summary>Stop() teardown: reset the ack latch so a stale signal can't
        /// satisfy the next Start's open wait.</summary>
        internal void ResetAckEvent()
        {
            try { _ackReceived.Reset(); } catch (ObjectDisposedException) { }
        }

        /// <summary>Sender Dispose(): release the ack event.</summary>
        internal void DisposeAckEvent()
        {
            try { _ackReceived.Dispose(); } catch { }
        }

        /// <summary>
        /// Open management + telemetry sessions PitHouse-style: directly open
        /// session 0x01 (mgmt) and 0x02 (telem) rather than probing 48 ports.
        ///
        /// Why this isn't a probe loop: PitHouse never probes. It opens 0x01/0x02
        /// after a power-cycle and relies on them. The old 48-port probe existed
        /// to co-exist with a concurrent PitHouse instance, but SimHub + PitHouse
        /// can't share the serial port anyway, and the burst of 96 close+open
        /// frames at 4ms pacing saturated the write queue for 4s. During that
        /// window the <see cref="AzomPlugin.PollStatus"/> watchdog (2s interval,
        /// 3-miss threshold) would fire mid-handshake and reset the wheel state,
        /// looping forever before telemetry could start.
        ///
        /// Pre-probe close is targeted to host-managed sessions only (0x01..0x03):
        /// if the previous SimHub instance crashed without sending end markers,
        /// the wheel firmware still holds those sessions as open and a fresh
        /// SendSessionOpen would be ignored. We close just enough to reclaim
        /// the host-managed slots.
        ///
        /// Wheel-managed sessions (0x04..0x0a) are LEFT ALONE during a plugin
        /// reload (game switch) — wheel device-inits these to push state
        /// (0x05/0x07 file-transfer ack, 0x09 configJson state, 0x0a RPC).
        /// Closing them severs wheel-side state and prevents the wheel from
        /// re-pushing configJson on session 0x09 — without that handshake the
        /// dashboard never renders. Pithouse never closes these sessions
        /// mid-session either; verified in
        /// usb-capture/ksp/mozahubstartup.pcapng (no host close-burst, wheel
        /// device-inits 0x09 t=28.123 after host primes it with data on 0x09
        /// at t=2.345 / 6.346).
        ///
        /// On a COLD START (fresh SimHub process — see
        /// <paramref name="isColdStart"/>), we DO close the full host-touchable
        /// range 0x01..0x0a. The wheel may still be holding sessions open from
        /// a prior SimHub instance that exited without a clean Stop(), and on
        /// CS-Pro / KS-Pro that stale state silently swallows our session-open
        /// frames until manual user intervention (toggling the plugin
        /// "Connection enabled" off and on, which closes the port and forces
        /// the wheel to reset). The wider close on cold start mimics that
        /// recovery proactively. It re-pushes configJson on reconnect because
        /// the wheel re-emits its state burst once we send a fresh open
        /// request — the cold-start path always runs through that burst
        /// anyway, so there's no handshake to disturb.
        /// </summary>
        internal void ProbeAndOpenSessions(bool isColdStart, CancellationToken cancel)
        {
            if (!_sender.ConnectionRef.IsConnected)
                return;

            const byte MgmtSession = 0x01;
            const byte TelemSession = 0x02;
            const int OpenAckTimeoutMs = 500;
            const int CloseAckTimeoutMs = 500;

            // Reclaim any sessions left open by a prior SimHub crash/kill.
            // - Cold start in a fresh SimHub process: close 0x01..0x0A (wide).
            //   The wide range covers host-managed slots PLUS wheel-managed
            //   ones (0x04..0x0a) that the prior process may have left
            //   half-engaged. CS-Pro / KS-Pro have been observed to silently
            //   ignore fresh opens with that residual state in place; manually
            //   toggling the plugin off/on recovers it because that path
            //   closes the OS serial port and forces the wheel to drop its
            //   sessions. The wide close emulates that recovery without
            //   needing user intervention.
            // - Plugin reload mid-SimHub (game switch via persistent wire):
            //   close 0x01..0x03 only. Wheel-managed 0x04..0x0a are kept
            //   intact so the configJson handshake (sess=0x09) stays bound —
            //   if we closed it the wheel would need to re-emit its full
            //   configJson burst and the dashboard would re-render. Verified
            //   safe behaviour matches PitHouse's reload pattern.
            //
            // TryCloseSession waits up to 500ms for the fc:00 ack: when the
            // wheel acks, the close has definitively been processed and we
            // can re-open against a clean state immediately. Silent closes
            // are accepted and we proceed regardless.
            // Narrow close FIRST (0x01..0x03) for BOTH cold start and reload. The old
            // code did a WIDE 0x01..0x0A close on a fresh process (isColdStart), which
            // tears down the wheel's display-content sessions (0x04..0x08). On a SimHub
            // RESTART (fresh process but the wheel still engaged, display up) that makes
            // the wheel force-reload its current dashboard, and the large radar/track-map
            // dash hard-faults the display firmware → full reboot (MOZA logo). The narrow
            // close matches the reload path, which never reboots. A genuinely stale wheel
            // (true cold start, residual half-engaged 0x04..0x0A state) is caught below —
            // when its opens stay silent past the 20 s bring-up wait it is escalated to
            // the wide close there, harmless since its display isn't up.
            const byte NarrowLastClosePort = 0x03;
            MozaLog.Debug(
                $"[AZOM] Closing stale sessions (0x01..0x{NarrowLastClosePort:X2} narrow; " +
                "wide 0x04..0x0A escalated only if the wheel stays silent)...");

            // Close 0x01..0x03, reporting whether ANY close drew an fc:00 ack.
            // Null return = caller must abort (cancelled / Idle / disconnected).
            bool? CloseNarrowRange(string tag)
            {
                bool anyAcked = false;
                for (byte port = 1; port <= NarrowLastClosePort; port++)
                {
                    if (cancel.IsCancellationRequested
                        || _sender.StateIsIdle || !_sender.ConnectionRef.IsConnected) return null;
                    bool acked = TryCloseSession(port, CloseAckTimeoutMs, cancel);
                    anyAcked |= acked;
                    MozaLog.Debug(
                        $"[AZOM] SessionClose 0x{port:X2} {(acked ? "acked" : "no ack within " + CloseAckTimeoutMs + "ms")}{tag}");
                }
                return anyAcked;
            }

            bool? narrowAcked = CloseNarrowRange("");
            if (narrowAcked == null) return;
            bool anyCloseAcked = narrowAcked.Value;

            // Warm-restart dashboard-list recovery. The reload path (above) leaves
            // sess=0x09 bound to avoid a re-render — correct ONLY when our configJson
            // dashboard list survived (static cache, same process). When we reload
            // with NO list (fresh state) but the wheel still thinks 0x09 is bound from
            // the prior session, the wheel will NOT re-push its dashboard list. Without
            // that list the host can't tell the wheel is already on its current dash,
            // so it force-applies it — and on the large radar/track-map dash that
            // re-load LOCKS (older fw) or crashes→reboots (newer fw) the display.
            // Small dashes survive the force-apply, which is exactly why only the radar
            // dash breaks on warm restart. Closing 0x09 here makes the wheel re-emit
            // its configJson burst on the configJson-open we send next, restoring the
            // list so the slot-match path can skip the crashing re-apply. This now
            // fires on a fresh process too (isColdStart): the narrow close above no
            // longer sweeps 0x09, so a SimHub restart needs it here to recover the list.
            // Gate on the actual LIST, not LastState!=null: a stale LastState object
            // survives in ConfigJsonClient's static cache across reloads while its
            // ConfigJsonList is empty — that empty list is exactly the "no dashboard
            // list" failure, and checking LastState!=null wrongly skipped the recovery.
            int cfgListCount = _sender.ConfigJson?.LastState?.ConfigJsonList?.Count ?? 0;
            MozaLog.Info(
                $"[AZOM] Cold-start configJson list check: isColdStart={isColdStart} " +
                $"cachedDashListCount={cfgListCount}");
            if (cfgListCount == 0
                && !cancel.IsCancellationRequested && !_sender.StateIsIdle
                && _sender.ConnectionRef.IsConnected)
            {
                bool acked9 = TryCloseSession(0x09, CloseAckTimeoutMs, cancel);
                anyCloseAcked |= acked9;
                MozaLog.Info(
                    "[AZOM] Forced sess=0x09 close (EMPTY configJson dashboard list) to " +
                    $"re-trigger the wheel's dashboard-list push {(acked9 ? "(acked)" : "(no ack)")}");
            }

            // Stale-session settle. An acked close means the wheel STILL HELD that
            // session — state left behind by a prior host instance (crashed/killed
            // SimHub, earlier PitHouse run): this StartInner has opened nothing yet,
            // and against a clean wheel every close above times out (verified: the
            // post-silence Start in the CS-Pro 2026-07-21 bundle drew zero acks).
            // The wheel acks the close but does NOT tear the stale instance down
            // until the host's session layer goes quiet — the same ~11 s interlock
            // the Stop→Start gate enforces. Re-opening immediately lands on the
            // stale instance: it acks the opens too, yet never emits its engagement
            // stream (no sess=0x09 device-init, no configJson state, no slot echo),
            // so the dashboard stays dead. In that bundle the stale sess=0x02 kept
            // its pre-close seq for 10+ min; the manual telemetry off/on then
            // engaged in <2 s purely because its gate held 11 s of host silence.
            // Replicate that proven cycle inline: hold the silence — dropping our
            // inbound-chunk acks meanwhile, since the proven window had the
            // dispatcher unsubscribed and acking the stale keepalives is host
            // traffic that can keep the wheel from retiring the session — then
            // close again (expect no acks) and open fresh.
            if (anyCloseAcked)
            {
                const int SettleSliceMs = 100;
                int settleMs = Lifecycle.SilenceGate.StopReopenSilenceMs;
                MozaLog.Info(
                    "[AZOM] Stale wheel session state detected (close acked = wheel still held " +
                    $"a session from a prior host instance) — holding {settleMs}ms of host " +
                    "session-layer silence so the wheel tears it down, then re-closing before " +
                    "the opens (prevents the never-engaging stale-session wedge)");
                _suppressSessionAcks = true;
                try
                {
                    int slept = 0;
                    while (slept < settleMs)
                    {
                        if (cancel.IsCancellationRequested
                            || _sender.StateIsIdle || !_sender.ConnectionRef.IsConnected) return;
                        try { Thread.Sleep(SettleSliceMs); } catch { }
                        slept += SettleSliceMs;
                    }
                }
                finally
                {
                    _suppressSessionAcks = false;
                    int dropped = Interlocked.Exchange(ref _suppressedAckCount, 0);
                    if (dropped > 0)
                        MozaLog.Debug(
                            $"[AZOM] Stale-session settle done — {dropped} inbound chunk ack(s) " +
                            "suppressed during the silence window");
                }

                bool? recheck = CloseNarrowRange(" (post-settle)");
                if (recheck == null) return;
                if (recheck.Value)
                    MozaLog.Warn(
                        "[AZOM] Wheel still acked a session close after the stale-session settle — " +
                        "proceeding with fresh opens; DisplayWatchdog escalates if engagement fails");

                cfgListCount = _sender.ConfigJson?.LastState?.ConfigJsonList?.Count ?? 0;
                if (cfgListCount == 0
                    && !cancel.IsCancellationRequested && !_sender.StateIsIdle
                    && _sender.ConnectionRef.IsConnected)
                {
                    bool acked9b = TryCloseSession(0x09, CloseAckTimeoutMs, cancel);
                    MozaLog.Info(
                        "[AZOM] Forced sess=0x09 close (EMPTY configJson dashboard list, post-settle) " +
                        $"{(acked9b ? "(acked)" : "(no ack)")}");
                }
            }

            // Baselines for the extended wait below, taken as each open goes out:
            // an ack that lands after that open's own budget expired still
            // counts as its late ack.
            int mgmtAckGen0 = AckGen(MgmtSession);
            byte mgmtPort = TryOpenSession(MgmtSession, OpenAckTimeoutMs, cancel);
            if (_sender.StateIsIdle || !_sender.ConnectionRef.IsConnected) return;
            int telemAckGen0 = AckGen(TelemSession);
            byte telemetryPort = TryOpenSession(TelemSession, OpenAckTimeoutMs, cancel);

            // Slow-bring-up hardware (CS-Pro on Universal Hub): wheel takes
            // 12-15 s to first ack a session-control frame after device-lock.
            // If both opens stayed silent within the 500 ms budget, block here
            // for the engagement signal before letting the rest of cold-start
            // (hub enum, session 0x09 prime, tier-def emission, etc.) blast
            // state into a wheel that hasn't woken yet. Health wheels never
            // hit this branch; for CS-Pro the wheel eventually fc:00-acks
            // sess=0x02 (~14 s on the 0.9.3-dev capture) and we proceed from
            // a known-awake state. Pairs with DisplayWatchdog's 20 s
            // sess=0x01 grace — the watchdog catches the rarer case where the
            // wheel acks something but never engages sess=0x01 specifically.
            if (mgmtPort == 0 && telemetryPort == 0 && _sender.ConnectionRef.IsConnected)
            {
                const int ExtendedAckWaitMs = 20_000;
                const int ExtendedAckSliceMs = 100;
                MozaLog.Info(
                    $"[AZOM] Both sess=0x{MgmtSession:X2}/0x{TelemSession:X2} opens silent within " +
                    $"{OpenAckTimeoutMs}ms — waiting up to {ExtendedAckWaitMs}ms for slow-bring-up " +
                    "wheel (CS-Pro on Universal Hub takes ~14 s)");
                bool gotLateAck = false;
                _wheelReadyObserved = false;
                try { _ackReceived.Reset(); }
                catch (ObjectDisposedException) { return; }
                // Slice the wait so a SUPERSESSION (a new Start() cancelling our
                // token) or an external Stop()/disconnect releases the start
                // semaphore within one slice instead of pinning it for the full
                // 20 s. A single blocking Wait here observed neither `cancel` nor
                // `_state`, so a Stop→Start inside the window (e.g. the user
                // toggling telemetry-enable mid-bring-up) parked this StartInner
                // the whole 20 s holding the semaphore; the re-Start then hit
                // "could not acquire start lock after 10s" and telemetry never
                // came up — KS+CM2 cold start, diagnostics bundle 2026-06-08.
                int extWaited = 0;
                while (extWaited < ExtendedAckWaitMs)
                {
                    if (cancel.IsCancellationRequested
                        || _sender.StateIsIdle || !_sender.ConnectionRef.IsConnected) return;
                    // An open-ack whose Set the Reset above swallowed.
                    if (AckGen(MgmtSession) != mgmtAckGen0 || AckGen(TelemSession) != telemAckGen0)
                    {
                        gotLateAck = true;
                        break;
                    }
                    try
                    {
                        if (_ackReceived.Wait(ExtendedAckSliceMs, cancel))
                        {
                            gotLateAck = true;
                            break;
                        }
                    }
                    catch (OperationCanceledException) { return; }
                    catch (ObjectDisposedException) { return; }
                    extWaited += ExtendedAckSliceMs;
                }
                if (_sender.StateIsIdle || !_sender.ConnectionRef.IsConnected) return;
                // Belt-and-suspenders: even if the Wait timed out, the
                // dispatcher may have flipped _wheelReadyObserved (or landed an
                // ack) in the microseconds between timeout-fire and our read.
                // Honour it.
                bool lateMgmtAck = AckGen(MgmtSession) != mgmtAckGen0;
                bool lateTelemAck = AckGen(TelemSession) != telemAckGen0;
                gotLateAck |= lateMgmtAck || lateTelemAck;
                byte ackedSession = lateTelemAck ? TelemSession
                    : lateMgmtAck ? MgmtSession
                    : _lastAckedSession;
                bool wheelReadyWake = _wheelReadyObserved && !lateMgmtAck && !lateTelemAck;
                if (wheelReadyWake)
                {
                    // Wheel just came online via sess=0x09 device-init in
                    // response to our nudge. Its initial sess=0x01/0x02 opens
                    // (sent before the wheel's session layer was up) were
                    // dropped on the wheel side — re-issue both with a wider
                    // budget now that the wheel is demonstrably listening.
                    // Verified 2026-05-25 W17 hot-attach: first fc:00 on
                    // sess=0x02 follows within ~1 s of a fresh open frame
                    // from the wheel-ready point.
                    const int WheelReadyRetryMs = 2_000;
                    MozaLog.Info(
                        "[AZOM] Wheel session-layer ready observed (sess=0x09 device-init) — " +
                        $"retrying sess=0x{MgmtSession:X2}/0x{TelemSession:X2} opens with " +
                        $"{WheelReadyRetryMs}ms budget");
                    if (_sender.ConnectionRef.IsConnected)
                        mgmtPort = TryOpenSession(MgmtSession, WheelReadyRetryMs, cancel);
                    if (_sender.StateIsIdle || !_sender.ConnectionRef.IsConnected) return;
                    if (_sender.ConnectionRef.IsConnected)
                        telemetryPort = TryOpenSession(TelemSession, WheelReadyRetryMs, cancel);
                }
                else if (gotLateAck)
                {
                    MozaLog.Info(
                        $"[AZOM] Late ack on sess=0x{ackedSession:X2} after extended wait " +
                        "— wheel is alive, proceeding with cold-start");
                    if (lateMgmtAck) mgmtPort = MgmtSession;
                    if (lateTelemAck) telemetryPort = TelemSession;
                    // Retry the still-unacked side with a 1 s budget — wheel
                    // should ack promptly now that it's awake. CS-Pro famously
                    // never acks sess=0x01, so the mgmt retry will time out
                    // and we fall through to the MgmtSession default below.
                    if (mgmtPort == 0 && _sender.ConnectionRef.IsConnected)
                        mgmtPort = TryOpenSession(MgmtSession, 1_000, cancel);
                    if (telemetryPort == 0 && _sender.ConnectionRef.IsConnected)
                        telemetryPort = TryOpenSession(TelemSession, 1_000, cancel);
                }
                else
                {
                    // Both opens stayed silent through the full 20 s bring-up wait AND
                    // (with narrow-close-first above) we have NOT yet done the destructive
                    // wide 0x04..0x0A close. A silent wheel here is the genuine stale-
                    // residual case the wide close exists for (CS-Pro/KS-Pro silently
                    // ignoring fresh opens with half-engaged 0x04..0x0A state). Its display
                    // is NOT rendering, so the reload/reboot the wide close can provoke is
                    // harmless. Escalate to the wide close now and re-issue the opens
                    // against the cleared state. A WARM restart never reaches here — its
                    // wheel is engaged and acks the opens above — so its display-content
                    // sessions stay intact and the radar dash isn't force-reloaded.
                    MozaLog.Warn(
                        $"[AZOM] No ack within {ExtendedAckWaitMs}ms — escalating to the wide " +
                        "0x04..0x0A close (stale wheel session state) and re-opening.");
                    for (byte wport = 0x04; wport <= 0x0A; wport++)
                    {
                        if (cancel.IsCancellationRequested
                            || _sender.StateIsIdle || !_sender.ConnectionRef.IsConnected) return;
                        bool ackedW = TryCloseSession(wport, CloseAckTimeoutMs, cancel);
                        MozaLog.Debug(
                            $"[AZOM] SessionClose 0x{wport:X2} " +
                            $"{(ackedW ? "acked" : "no ack within " + CloseAckTimeoutMs + "ms")} (wide escalation)");
                    }
                    if (_sender.ConnectionRef.IsConnected)
                        mgmtPort = TryOpenSession(MgmtSession, OpenAckTimeoutMs, cancel);
                    if (_sender.StateIsIdle || !_sender.ConnectionRef.IsConnected) return;
                    if (_sender.ConnectionRef.IsConnected)
                        telemetryPort = TryOpenSession(TelemSession, OpenAckTimeoutMs, cancel);
                }
            }

            // Asymmetric open failure: mgmt acked (wheel demonstrably alive) but
            // the telem session drew no ack. PitHouse retries session opens at a
            // flat ~1 s cadence and tolerates 10+ rounds (bridge captures); a
            // single 500 ms attempt is not enough after a port bounce. CS-Pro
            // bundle 2026-07-28: reconnect after a "Not ready" port wedge left
            // the wheel replaying the 0x01 open-ack for every later open (0x02 /
            // 0x03 opens answered with fc:00:01), the lone attempt timed out,
            // FlagByte collapsed onto mgmt and the pipeline came up fake-Active —
            // tier-def blind-retransmit 0/9 chunks acked across all 6 rounds,
            // kind=4 switches ignored, display dead until a manual toggle. Retry
            // flat; if the wheel still refuses, escalate the full Stop→silence→
            // Start cycle (the proven session-layer reset) through the recovery
            // dispatcher rather than proceeding into a known-dead lane. Collapse
            // onto mgmt only when the dispatcher refuses (debounced/capped/parked)
            // so the pipeline still limps instead of dead-stopping.
            if (telemetryPort == 0 && mgmtPort != 0)
            {
                const int TelemOpenRetryRounds = 10;
                const int TelemOpenRetryBudgetMs = 1_000;
                MozaLog.Info(
                    $"[AZOM] Telem session 0x{TelemSession:X2} open silent while mgmt acked — " +
                    $"retrying flat: up to {TelemOpenRetryRounds} rounds at ~{TelemOpenRetryBudgetMs}ms (PitHouse parity)");
                for (int round = 1; round <= TelemOpenRetryRounds && telemetryPort == 0; round++)
                {
                    if (cancel.IsCancellationRequested
                        || _sender.StateIsIdle || !_sender.ConnectionRef.IsConnected) return;
                    telemetryPort = TryOpenSession(TelemSession, TelemOpenRetryBudgetMs, cancel);
                    MozaLog.Debug(
                        $"[AZOM] Telem open retry round {round}/{TelemOpenRetryRounds}: " +
                        $"{(telemetryPort != 0 ? "acked" : "no ack")}");
                }
                if (telemetryPort == 0
                    && _sender.Recovery.RequestRestart(
                        $"telem session 0x{TelemSession:X2} refused {TelemOpenRetryRounds} open retries " +
                        "while mgmt acked — wheel session layer stuck (post-reconnect ack-replay state); " +
                        "cycling the pipeline instead of collapsing telemetry onto the mgmt session"))
                {
                    return; // the queued restart supersedes this StartInner
                }
            }

            _sender._mgmtPort = mgmtPort;

            // Session-open frames use seq=port. Data chunks must start
            // AFTER the open seq. PitHouse bridge capture shows first
            // session 0x02 data at seq=4 (not 2). Initialize outbound
            // seq counters so SendSessionPropertyBody (Math.Max(2, seq))
            // and SendTierDefinition (Math.Max(2, seq+1)) produce
            // correct first-use values.
            // Under the seq lock for consistency with the tick-thread writers.
            lock (_sender._session02SeqLock) { _sender._session02OutboundSeq = TelemSession + 1; } // port=2 → first data seq=3

            if (telemetryPort != 0)
            {
                _sender.FlagByte = telemetryPort;
                MozaLog.Debug(
                    $"[AZOM] Sessions opened: mgmt=0x{mgmtPort:X2} telem=0x{telemetryPort:X2}");
            }
            else if (mgmtPort != 0)
            {
                _sender.FlagByte = mgmtPort;
                MozaLog.Warn(
                    $"[AZOM] Telem session 0x{TelemSession:X2} did not ack, using mgmt 0x{mgmtPort:X2} for telemetry");
            }
            else
            {
                // No acks — proceed anyway using PitHouse defaults. Real wheels
                // may silently accept data on 0x02 even without an explicit ack.
                _sender.FlagByte = TelemSession;
                MozaLog.Warn(
                    "[AZOM] No session acks received, proceeding with defaults mgmt=0x01 telem=0x02");
                _sender._mgmtPort = MgmtSession;
            }
        }

        /// <summary>
        /// Send a SESSION_OPEN for the given session byte and wait up to
        /// <paramref name="timeoutMs"/> for a matching fc:00 ack. Returns the
        /// session byte on success, 0 on timeout.
        ///
        /// Single-attempt: an earlier revision added a 3× retry loop with
        /// Thread.Sleep between attempts, but every Reset()/Wait() on
        /// <see cref="_ackReceived"/> opened a window where <see cref="TelemetrySender.Dispose"/>
        /// running on the UI thread (SimHub plugin teardown / game-switch
        /// reload) could dispose the event mid-Wait, throwing
        /// <see cref="ObjectDisposedException"/> out of the bg StartInner
        /// thread up through <see cref="ThreadPool.QueueUserWorkItem"/> —
        /// unhandled in .NET Framework 4.8 plugin hosts. The retry was also
        /// speculative: under normal conditions the wheel acks promptly, and
        /// genuine drops cause the wheel itself to retransmit its own opens.
        ///
        /// The wheel's echoed ack_seq is parsed (<see cref="_ackSeqBySession"/>)
        /// for diagnostic logging but not used to gate the open — firmware
        /// variants legitimately echo non-matching seqs and rejecting those
        /// breaks disable+re-enable recovery in the field.
        ///
        /// The ack window starts once the frame is on the wire (see
        /// <see cref="SendAndAwaitWire"/>).
        /// </summary>
        internal byte TryOpenSession(byte session, int timeoutMs, CancellationToken cancel)
        {
            try { _ackReceived.Reset(); } catch (ObjectDisposedException) { return 0; }
            int gen0 = AckGen(session);

            if (!SendAndAwaitWire(BuildSessionOpenFrame(session, session), "OpenSession", session, cancel))
                return 0;
            // Re-base at wire time: stale keepalives acked while the open sat
            // queued must not seed the fresh generation's baseline.
            ResetContigAck(session);

            if (!WaitForAck(session, gen0, timeoutMs, "OpenSession")) return 0;
            int gotAckSeq = Volatile.Read(ref _ackSeqBySession[session]);
            if (gotAckSeq != -1 && gotAckSeq != session)
            {
                MozaLog.Debug(
                    $"[AZOM] OpenSession 0x{session:X2}: ack_seq={gotAckSeq} " +
                    $"(expected {session}); accepting (firmware may use own port counter)");
            }
            return session;
        }

        /// <summary>
        /// Wait until an fc:00 ack for <paramref name="session"/> lands after
        /// the <paramref name="gen0"/> snapshot, up to <paramref name="timeoutMs"/>.
        /// Acks for other sessions only wake the loop. Order per round is
        /// check → Reset → re-check → Wait, so a Set that the Reset swallows is
        /// still seen through the counter. False on timeout or dispose.
        /// </summary>
        private bool WaitForAck(byte session, int gen0, int timeoutMs, string? staleLogTag)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (true)
            {
                if (AckGen(session) != gen0) return true;
                int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                if (remaining <= 0) return false;
                try { _ackReceived.Reset(); } catch (ObjectDisposedException) { return false; }
                if (AckGen(session) != gen0) return true;

                bool gotSignal;
                try { gotSignal = _ackReceived.Wait(remaining); }
                catch (ObjectDisposedException) { return false; }
                if (gotSignal && staleLogTag != null && AckGen(session) == gen0)
                    MozaLog.Debug(
                        $"[AZOM] {staleLogTag} 0x{session:X2}: ignoring stale ack for 0x{_lastAckedSession:X2}");
            }
        }

        /// <summary>
        /// Send a SessionClose for the given session and wait up to
        /// <paramref name="timeoutMs"/> for the matching fc:00 ack. Returns
        /// true on ack, false on timeout. Reuses the same ack path as
        /// <see cref="TryOpenSession"/> — the wheel signals close
        /// acceptance with fc:00 [session] just as it does for open
        /// acceptance.
        ///
        /// Best-effort: a timeout is NOT fatal. Callers proceed with the
        /// subsequent open regardless; firmwares that omit close-acks
        /// degrade to the prior blind-blast behavior.
        ///
        /// The ack window starts once the frame is on the wire (see
        /// <see cref="SendAndAwaitWire"/>). An ack that lands while it is still
        /// queued counts: the wheel acks closes only for sessions it still holds.
        /// </summary>
        internal bool TryCloseSession(byte session, int timeoutMs, CancellationToken cancel)
        {
            try { _ackReceived.Reset(); } catch (ObjectDisposedException) { return false; }
            int gen0 = AckGen(session);

            if (!SendAndAwaitWire(BuildSessionCloseFrame(session), "SessionClose", session, cancel))
                return false;

            return WaitForAck(session, gen0, timeoutMs, null);
        }

        // Liveness cap on the wire wait only; a cold-start backlog drains in a few
        // seconds (3.5 s in bundle C2PFR74Y).
        private const int WireWaitCapMs = 10_000;
        private const int WireWaitSliceMs = 50;
        private const int WireWaitLogMs = 250;

        /// <summary>
        /// Queue an ack-timed session-control frame on the paced FIFO (so it keeps
        /// its order against queued session traffic) and block until it is written.
        /// At cold start the FIFO can sit seconds behind the connect-time settings
        /// burst: an ack window started at enqueue expires before the frame is sent,
        /// so a stale wheel's close-acks miss the settle in ProbeAndOpenSessions and
        /// land in the next open's window instead. False if the frame was discarded
        /// or the start abandoned.
        /// </summary>
        private bool SendAndAwaitWire(byte[] frame, string what, byte session, CancellationToken cancel)
        {
            var written = _sender.ConnectionRef.SendTracked(frame);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!written.Wait(WireWaitSliceMs))
            {
                if (cancel.IsCancellationRequested
                    || _sender.StateIsIdle || !_sender.ConnectionRef.IsConnected) return false;
                if (sw.ElapsedMilliseconds >= WireWaitCapMs)
                {
                    MozaLog.Warn(
                        $"[AZOM] {what} 0x{session:X2} still queued after {WireWaitCapMs}ms — " +
                        "starting its ack window anyway");
                    return true;
                }
            }
            if (!written.Result) return false;
            if (sw.ElapsedMilliseconds >= WireWaitLogMs)
                MozaLog.Debug($"[AZOM] {what} 0x{session:X2} waited {sw.ElapsedMilliseconds}ms in the write queue");
            return true;
        }

        /// <summary>
        /// Send a type=0x00 end-marker on the given session. Used to reclaim sessions
        /// left open after a previous SimHub crash/kill, where End() did not run.
        /// If the session is already closed, the wheel silently ignores this frame.
        /// </summary>
        internal void SendSessionClose(byte session)
        {
            _sender.ConnectionRef.Send(BuildSessionCloseFrame(session));
        }

        private byte[] BuildSessionCloseFrame(byte session)
        {
            // Length byte is the payload count (cmd + data, not incl. group/dev/cksum).
            // Payload is 6 bytes: 7C 00 <session> 00 <ack_lo> <ack_hi>. Must match
            // len=6 — a shorter frame with len=6 caused the wheel/sim to over-read
            // and corrupt the next frame in the stream, breaking the read loop.
            var frame = new byte[]
            {
                MozaProtocol.MessageStart, 0x06,
                // Target the active dashboard device (wheel 0x17 / CM2 0x14|0x12),
                // matching SendSessionOpen — closing on the wheel left a CM2's
                // stale sessions open and spammed the wheel with rejected cmds.
                MozaProtocol.TelemetrySendGroup, _sender.TargetDeviceId,
                0x7C, 0x00,
                session, 0x00,          // type=0x00 (end marker)
                0x00, 0x00,             // ack_seq = 0 (LE)
                0x00                    // checksum placeholder
            };
            frame[frame.Length - 1] = MozaProtocol.CalculateWireChecksum(frame);
            return frame;
        }

        internal void SendSessionOpen(byte session, byte port)
        {
            // Fresh seq generation incoming — clear the gap-aware contiguous
            // ack baseline so the re-opened session re-bases cleanly.
            ResetContigAck(session);
            _sender.ConnectionRef.Send(BuildSessionOpenFrame(session, port));
        }

        private byte[] BuildSessionOpenFrame(byte session, byte port)
        {
            var frame = new byte[]
            {
                MozaProtocol.MessageStart, 0x0A,
                MozaProtocol.TelemetrySendGroup, _sender.TargetDeviceId,
                0x7C, 0x00,
                session, 0x81,          // session byte + type (channel open)
                port, 0x00,             // seq = port (LE)
                port, 0x00,             // session_id = port (LE)
                0xFD, 0x02,             // receive_window = 765 (LE)
                0x00                    // checksum placeholder
            };
            frame[14] = MozaProtocol.CalculateWireChecksum(frame);
            return frame;
        }

        /// <summary>
        /// Send the paired PORT-OPEN + FT-ACTIVATE control frames that make the
        /// wheel device-init a fresh file-transfer session. Ground truth
        /// (bridge-upload-groundtruth-20260816, current W17 firmware): PitHouse
        /// sends <c>7C 27 0F 80 05 00 03 00 FE 01</c> +
        /// <c>7C 23 46 80 (sess+2) 00 (sess) 00 FE 01</c>, and the wheel
        /// device-inits session <paramref name="ftSession"/> ~25 ms later with a
        /// fresh open-seq. Host data seq must then start at open-seq + 3.
        /// The FT-ACT port field is always sessB + 2 across every observed
        /// PitHouse activation (uploads: (6,4); downloads: (0x0D,0x0B), (0x0E,0x0C)).
        /// </summary>
        internal void SendFileTransferActivate(byte ftSession)
        {
            var portOpen = new byte[]
            {
                MozaProtocol.MessageStart, 0x0A,
                MozaProtocol.TelemetrySendGroup, _sender.TargetDeviceId,
                0x7C, 0x27, 0x0F, 0x80,
                0x05, 0x00,             // port 5
                0x03, 0x00,             // session 3
                0xFE, 0x01,
                0x00                    // checksum placeholder
            };
            portOpen[14] = MozaProtocol.CalculateWireChecksum(portOpen);
            _sender.ConnectionRef.Send(portOpen);

            var ftActivate = new byte[]
            {
                MozaProtocol.MessageStart, 0x0A,
                MozaProtocol.TelemetrySendGroup, _sender.TargetDeviceId,
                0x7C, 0x23, 0x46, 0x80,
                (byte)(ftSession + 2), 0x00,
                ftSession, 0x00,
                0xFE, 0x01,
                0x00                    // checksum placeholder
            };
            ftActivate[14] = MozaProtocol.CalculateWireChecksum(ftActivate);
            _sender.ConnectionRef.Send(ftActivate);
        }

        internal void SendSessionAck(byte session, ushort ackSeq)
        {
            // Stale-session settle window: total host session-layer silence is the
            // point — acking the stale instance's keepalives would reset the wheel's
            // quiet timer. Wheel retransmit recovers any genuinely-new chunk once
            // the window closes.
            if (_suppressSessionAcks)
            {
                Interlocked.Increment(ref _suppressedAckCount);
                return;
            }
            var frame = new byte[]
            {
                MozaProtocol.MessageStart, 0x05,
                MozaProtocol.TelemetrySendGroup, _sender.TargetDeviceId,
                0xFC, 0x00,
                session,
                (byte)(ackSeq & 0xFF),
                (byte)(ackSeq >> 8),
                0x00
            };
            frame[9] = MozaProtocol.CalculateWireChecksum(frame);
            // Priority lane: acks must not get buried behind tier-def bursts in
            // the one-shot FIFO. Wheel times out sessions whose acks lag past
            // ~1 s and silently drops them (observed root cause of issue #43
            // "telemetry dies after dashboard switch"): during the switch, the
            // ~1300-frame tier-def burst stalled sess=0x02 acks behind 4ms-paced
            // FIFO, wheel concluded sess=0x02 was dead, telemetry never recovered
            // until full handshake reset. PH wire traces show sess=0x02 ack-lag
            // stays ≤ 870 ms even under heavy h2b load.
            _sender.ConnectionRef.SendPriority(frame);
        }

        /// <summary>
        /// Prime a wheel-managed session with a zero-length data frame to
        /// encourage the wheel to device-init its end. Pithouse does this on
        /// session 0x09 (configJson state push) at startup — verified in
        /// usb-capture/ksp/mozahubstartup.pcapng frames 639/1211 (host sends
        /// `7c 00 09 01 [seq] [ack] 00 00` at t=2.345/6.346, wheel device-inits
        /// 0x09 type=0x81 at t=28.123 as part of its 0x05/0x07/0x09/0x0a burst).
        /// Wheels that have never had the host prime 0x09 only open 0x05/0x07
        /// in the burst, leaving configJson handshake stuck and dashboard
        /// rendering blocked.
        /// </summary>
        /// <returns>The frame that was sent, so callers on a seeded counter
        /// can register it with the retransmitter (a lost keepalive leaves a
        /// seq hole that pins the wheel's cumulative ack forever).</returns>
        internal byte[] SendSessionPrime(byte session, ushort seq)
        {
            var frame = new byte[]
            {
                MozaProtocol.MessageStart, 0x0A,
                MozaProtocol.TelemetrySendGroup, _sender.TargetDeviceId,
                0x7C, 0x00,
                session, 0x01,                  // type=0x01 (data chunk)
                (byte)(seq & 0xFF),
                (byte)(seq >> 8),
                0x00, 0x00,                     // ack_seq = 0
                0x00, 0x00,                     // 2 bytes of empty data (matches Pithouse)
                0x00                            // checksum placeholder
            };
            frame[frame.Length - 1] = MozaProtocol.CalculateWireChecksum(frame);
            _sender.ConnectionRef.Send(frame);
            return frame;
        }

        internal void SendSessionEnd(byte session, ushort seq)
        {
            var end = new byte[]
            {
                MozaProtocol.MessageStart, 0x06,
                MozaProtocol.TelemetrySendGroup, _sender.TargetDeviceId,
                0x7C, 0x00,
                session, 0x00,
                (byte)(seq & 0xFF), (byte)((seq >> 8) & 0xFF),
                0x00
            };
            end[end.Length - 1] = MozaProtocol.CalculateWireChecksum(end);
            _sender.ConnectionRef.Send(end);
        }
    }
}
