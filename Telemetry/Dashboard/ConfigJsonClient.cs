using System;
using System.Collections.Generic;
using System.Text;
using Azom.Protocol;
using Azom.Telemetry.Sessions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Azom.Telemetry.Dashboard
{
    /// <summary>
    /// Session 0x09 configJson RPC. Device pushes a compressed JSON state blob
    /// listing enabled / disabled dashboards; host replies with a compressed
    /// `configJson()` object whose `dashboards` array is PitHouse's canonical
    /// library (dashboards the host could upload on demand).
    ///
    /// Without at least one round-trip on this session, PitHouse's Dashboard
    /// Manager UI stays empty even if mzdash uploads succeeded — the UI
    /// reads the wheel's reported state, not its own upload log.
    /// </summary>
    public sealed class ConfigJsonClient
    {
        // One reassembler per config session: 0x09 and 0x0a carry independent
        // seq spaces, and a wheel whose 0x0a was primed pushes on both.
        private readonly SessionDataReassembler _inbox09 = new();
        private readonly SessionDataReassembler _inbox0a = new();
        private const string Tag09 = "sess=0x09";
        private const string Tag0a = "sess=0x0a";

        /// <summary>Receives every decoded config-session message that is not a
        /// state blob — the wheel's RPC replies, which ride the same session.
        /// Set by the owning sender.</summary>
        public Action<byte[]>? OtherMessage { get; set; }
        private WheelDashboardState? _lastState;

        // Cross-instance cache. The wheel's dashboard library (ConfigJsonList,
        // EnabledDashboards) is stable across plugin reloads in the same SimHub
        // process, so a successful parse in any prior instance is still valid
        // until the wheel is physically swapped. Without this fallback, a
        // sess=0x09 chunk drop on cold-start leaves _lastState null forever
        // for that plugin instance — and that's how the wheel ends up stuck
        // on the wrong dashboard after a game switch, because neither the
        // catalog re-sync probe nor ApplyTelemetryDashboardFromProfile can
        // resolve a wheel:<name> key to a slot without it.
        //
        // Reset by HardReset() — wheel hot-swap, schema upgrade, dispose.
        //
        // One slot per target device: the wheel sender and the CM2 sender each
        // own a ConfigJsonClient, and a single shared slot let one device's
        // TitleId=4 delta merge onto the other's library (and HardReset wipe the
        // other lane). Array element refs are atomic, so readers need no lock.
        private static readonly WheelDashboardState?[] s_cachedByDevice = new WheelDashboardState?[256];

        // Serialises every read-modify-write of _lastState / the cache slot: the
        // read thread merges wheel deltas while upload-completion and library-sync
        // workers apply host deltas. Static because the slot is shared across
        // instances. Readers just take the published reference.
        private static readonly object s_stateLock = new();

        /// <summary>Target device id (0x17 wheel, 0x14/0x12 CM2) that selects this
        /// client's cross-instance cache slot. Set by the owning sender.</summary>
        public byte CacheKey { get; set; } = MozaProtocol.DeviceWheel;

        private WheelDashboardState? CachedLastState
        {
            get => System.Threading.Volatile.Read(ref s_cachedByDevice[CacheKey]);
            set => System.Threading.Volatile.Write(ref s_cachedByDevice[CacheKey], value);
        }

        /// <summary>Most recent dashboard state parsed from the device.
        /// Falls back to the cross-instance cache when this instance hasn't
        /// completed a parse yet (e.g. mid-cold-start, or a chunk-drop
        /// rendered this session's parse impossible). Callers that need
        /// only library data (ConfigJsonList, EnabledDashboards id→name)
        /// get usable answers; callers that need fresh slot state should
        /// observe TelemetrySender.WheelReportedSlot instead.</summary>
        public WheelDashboardState? LastState => _lastState ?? CachedLastState;

        /// <summary>State decoded from THIS session's wheel push, with NO
        /// cross-session cache fallback (unlike <see cref="LastState"/>). Null until
        /// the wheel actually pushes its configJson on 0x09 this connection — the
        /// signal the sess=0x09 retry needs so it keeps re-requesting until the real
        /// list lands rather than stopping on a stale cache.</summary>
        internal WheelDashboardState? LiveState => _lastState;

        /// <summary>UTC ticks of the most recent forward gap still open on
        /// either config session, or 0 if none. Used by the gap-recovery
        /// watchdog to decide when to escalate from passive (wait for wheel
        /// auto-retransmit) to active (prime+open-request).</summary>
        public long LastForwardGapUtcTicks =>
            Math.Max(_inbox09.LastForwardGapUtcTicks, _inbox0a.LastForwardGapUtcTicks);

        /// <summary>Result of an <see cref="OnChunk(byte, int, byte[], out int)"/> call.</summary>
        public enum ChunkResult
        {
            /// <summary>Chunk accepted; no complete state yet (more chunks expected).</summary>
            Buffered,
            /// <summary>State decoded — caller can read <see cref="LastState"/>.</summary>
            StateReady,
            /// <summary>Seq gap detected: a prior chunk was dropped on the wire.
            /// The buffer is kept and the out ackSeq is the pre-gap seq, so
            /// acking it makes the wheel retransmit from the gap.</summary>
            GapDetected,
        }

        private string _lastMissingShape = "";

        /// <summary>
        /// Compact wheel-confirmed deletions out of the cached slot table —
        /// call the moment the wheel's TitleId=4 confirm delta lands
        /// (TelemetrySender.OnConfigJsonStateReadyCheckPendingDelete). The
        /// wheel compacts its own render table (order-preserving) when it
        /// ACCEPTS the host's follow-up list-without-name — mid-session; a
        /// port bounce does NOT rebuild that table (wire-verified 2026-08-17).
        /// Compacting the cache here keeps the host's name→slot mapping in
        /// lockstep with the wheel's imminent compaction.
        /// </summary>
        public void CompactConfirmedDeletes()
        {
            HashSet<string> doomed;
            int before;
            List<string> table;
            lock (s_stateLock)
            {
                var basis = _lastState ?? CachedLastState;
                if (basis == null || basis.ConfirmedRemovedNames.Count == 0) return;
                doomed = new HashSet<string>(basis.ConfirmedRemovedNames, StringComparer.Ordinal);
                table = new List<string>(basis.ConfigJsonList);
                before = table.Count;
                table.RemoveAll(n => doomed.Contains(n));
                var s = CloneWithList(basis, table);
                s.ConfirmedRemovedNames = Array.Empty<string>();
                _lastState = s;
                CachedLastState = s;
            }
            try
            {
                MozaLog.Info(
                    $"[AZOM] Slot table compacted: {before} → {table.Count} entries " +
                    $"(removed: {string.Join(", ", doomed)})");
            }
            catch { }
        }

        /// <summary>
        /// Apply a host-caused library mutation to the cached slot table. The
        /// wheel maintains its configJsonList itself (ordinal-sorted) and
        /// updates it LIVE on enable/delete — but never re-pushes it
        /// mid-session (full TitleId=1 pushes only happen at connect;
        /// wire-verified 2026-08-16, both plugin and PitHouse sessions). So
        /// the host predicts the wheel's table by applying its OWN deltas to
        /// the wheel-reported list: enabled names insert at their ordinal
        /// position, removed names drop. This is deliberately NOT wholesale
        /// adoption of the declared list (disproven — the wheel's set can
        /// contain entries the enabled-only declaration omits) — only the
        /// names this host just mutated move.
        /// </summary>
        public void ApplyLibraryDelta(string? addName, string? removeName)
        {
            List<string> list;
            lock (s_stateLock)
            {
                var basis = _lastState ?? CachedLastState;
                if (basis == null) return;
                list = new List<string>(basis.ConfigJsonList);
                bool changed = false;
                if (!string.IsNullOrEmpty(removeName))
                    changed |= list.RemoveAll(n => string.Equals(n, removeName, StringComparison.Ordinal)) > 0;
                if (!string.IsNullOrEmpty(addName)
                    && list.FindIndex(n => string.Equals(n, addName, StringComparison.Ordinal)) < 0)
                {
                    int at = 0;
                    while (at < list.Count && string.CompareOrdinal(list[at], addName) < 0) at++;
                    list.Insert(at, addName!);
                    changed = true;
                }
                if (!changed) return;
                AdoptList(basis, list);
            }
            try
            {
                MozaLog.Debug(
                    $"[AZOM] Slot-table prediction updated (add='{addName}' remove='{removeName}'): " +
                    $"{list.Count} entries");
            }
            catch { }
        }

        /// <summary>Clone <paramref name="basis"/> with a replacement
        /// <see cref="WheelDashboardState.ConfigJsonList"/> and publish it as
        /// the cached state. Caller holds <see cref="s_stateLock"/>.</summary>
        private void AdoptList(WheelDashboardState basis, List<string> names)
        {
            var s = CloneWithList(basis, names);
            _lastState = s;
            CachedLastState = s;
        }

        private static WheelDashboardState CloneWithList(WheelDashboardState basis, List<string> names)
        {
            return new WheelDashboardState
            {
                TitleId = basis.TitleId,
                DisplayVersion = basis.DisplayVersion,
                ResetVersion = basis.ResetVersion,
                SortTag = basis.SortTag,
                RootDirPath = basis.RootDirPath,
                ConfigJsonList = new List<string>(names),
                EnabledDashboards = basis.EnabledDashboards,
                DisabledDashboards = basis.DisabledDashboards,
                ImageRefMap = basis.ImageRefMap,
                ImagePath = basis.ImagePath,
                FontRefMap = basis.FontRefMap,
                RootPath = basis.RootPath,
                CapturedAt = DateTime.UtcNow,
                EnabledListKind = basis.EnabledListKind,
                DisabledListKind = basis.DisabledListKind,
                EnabledDeletedIds = basis.EnabledDeletedIds,
                DisabledDeletedIds = basis.DisabledDeletedIds,
                ConfirmedRemovedNames = basis.ConfirmedRemovedNames,
            };
        }

        /// <summary>
        /// Feed one device→host chunk payload from config session
        /// <paramref name="session"/> (0x09 or 0x0a). Detects when a
        /// chunk seq is missing and signals the
        /// caller to re-handshake — without this, a single dropped chunk under
        /// Wine SerialPort R/W contention silently corrupts the zlib stream and
        /// the configJson handshake fails for the lifetime of the session.
        /// Returns <see cref="ChunkResult.GapDetected"/> on missing seq; the buffer
        /// is kept and <paramref name="ackSeq"/> is the pre-gap seq to ack so the
        /// wheel retransmits from the gap.
        /// </summary>
        public ChunkResult OnChunk(byte session, int seq, byte[] chunkPayload, out int ackSeq)
        {
            var inbox = session == 0x0a ? _inbox0a : _inbox09;
            bool accepted = inbox.AddChunk(seq, chunkPayload, session == 0x0a ? Tag0a : Tag09);
            // Cumulative ack value (pre-gap on a forward gap, -1 = none). Read
            // before decoding: draining the buffer resets the high-water mark,
            // but the chunk that completed the message still needs its ack.
            ackSeq = inbox.HighWaterSeq;
            if (!accepted)
                return ChunkResult.GapDetected;
            // One chunk can complete more than one message: the wheel packs the
            // next message's head behind the previous one.
            var result = ChunkResult.Buffered;
            byte[]? decomp;
            while ((decomp = inbox.TryDecompress()) != null)
            {
                var state = WheelStateParser.Parse(decomp, out var missing);
                if (state == null)
                {
                    OtherMessage?.Invoke(decomp);
                    continue;
                }
                // TitleId=4 pushes are deltas — merge into the prior state so the
                // cached inventory doesn't collapse to the last delta.
                lock (s_stateLock)
                {
                    state = WheelDashboardState.Merge(_lastState ?? CachedLastState, state);
                    _lastState = state;
                    CachedLastState = state;
                }
                result = ChunkResult.StateReady;
                try
                {
                    // Info: the delete/enable acceptance-test monitor line.
                    MozaLog.Info(
                        $"[AZOM] configJson state received: TitleId={state.TitleId} " +
                        $"displayVersion={state.DisplayVersion} resetVersion={state.ResetVersion} " +
                        $"configJsonList={state.ConfigJsonList.Count} " +
                        $"enabled={state.EnabledDashboards.Count} disabled={state.DisabledDashboards.Count} " +
                        $"imageRefMap={state.ImageRefMap.Count} imagePath={state.ImagePath.Count} " +
                        $"rootDirPath='{state.RootDirPath}'");
                }
                catch { /* logging optional in unit tests */ }
                if (missing.Count > 0)
                {
                    string shape = string.Join(",", missing);
                    if (shape != _lastMissingShape)
                    {
                        _lastMissingShape = shape;
                        try
                        {
                            MozaLog.Debug(
                                $"[AZOM] configJson state missing {missing.Count} expected top-level field(s): {shape}. " +
                                "Firmware may be older than 2025-11 or schema has drifted.");
                        }
                        catch { /* logging optional in unit tests */ }
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Clear the in-progress reassembly buffer ONLY. <see cref="LastState"/>
        /// is preserved so a Stop/Start cycle (e.g. dashboard switch) doesn't
        /// drop the dashboard library cache while we're waiting for the wheel
        /// to re-burst. Wire-trace evidence (2026-05-09) showed that a single
        /// b2h chunk drop on sess=0x09 during the post-Start re-burst left the
        /// plugin with no state for the rest of the session — the wheel does
        /// NOT re-burst on a re-issued OpenRequest once it considers the
        /// session initialised, so the only way to repopulate state was a
        /// full plugin restart. Caching the last-good state across Stop/Start
        /// removes that failure mode for any session that has seen at least
        /// one successful burst.
        ///
        /// Use <see cref="HardReset"/> for the full lifecycle reset (plugin
        /// instance dispose / wheel hot-swap).
        /// </summary>
        public void ClearBuffer()
        {
            _inbox09.Clear();
            _inbox0a.Clear();
        }

        /// <summary>Drop one config session's reassembly state: a device-init
        /// restarts the wheel's seq on it at open-seq + 1.</summary>
        public void ResetSession(byte session) => (session == 0x0a ? _inbox0a : _inbox09).Clear();

        /// <summary>
        /// Full reset: clears reassembly buffer AND <see cref="LastState"/>.
        /// Call only when the cached state is known stale (wheel hot-swap,
        /// plugin instance dispose, mzdash library replacement). Routine
        /// Stop/Start should use <see cref="ClearBuffer"/>.
        /// </summary>
        public void HardReset()
        {
            ClearBuffer();
            lock (s_stateLock)
            {
                _lastState = null;
                CachedLastState = null;
            }
            _lastMissingShape = "";
        }

        /// <summary>
        /// Build the host's `configJson()` reply. Pass the library names the
        /// host wants to expose to the wheel — PitHouse's 2025-11 capture used
        /// ["Core","Grids","Mono","Nebula","Pulse","Rally V1".."Rally V6"].
        /// The wheel echoes the list back in its next state blob's
        /// <c>configJsonList</c> field.
        /// </summary>
        public static byte[] BuildConfigJsonReply(IReadOnlyList<string> dashboards, int id = 11)
        {
            string json = BuildReplyJson(dashboards, id);
            byte[] uncompressed = Encoding.UTF8.GetBytes(json);
            // The 9-byte envelope of device→host state blobs on session 0x09. Its
            // comp_size convention is what made the wheel discard earlier replies,
            // so the host's library list never drove dashboard enablement (byte-diff
            // vs PitHouse reply, bridge-enable-toggle-20260816: PH comp=208 for a
            // 204 B zlib; ours was comp=263 for 263 B) — see Zlib.Envelope.
            return Zlib.Envelope(uncompressed);
        }

        private static string BuildReplyJson(IReadOnlyList<string> dashboards, int id)
        {
            var inner = new JObject
            {
                ["dashboardRootDir"] = "",
                ["dashboards"] = new JArray(dashboards),
                ["fontRootDir"] = "",
                ["fonts"] = new JArray(),
                ["imageRootDir"] = "",
                ["sortTags"] = 0,
            };
            var root = new JObject
            {
                ["configJson()"] = inner,
                ["id"] = id,
            };
            return root.ToString(Formatting.None);
        }
    }
}
