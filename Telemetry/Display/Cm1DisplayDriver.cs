using System;
using System.Collections.Generic;
using System.Threading;
using System.Timers;
using Azom.Protocol;
using Azom.Settings;
using Azom.Telemetry.TestMode;

namespace Azom.Telemetry.Display
{
    /// <summary>
    /// Standalone driver for the CM1 base-bridged dash (group-0x35 keyed value stream,
    /// dev 0x14, responses 0x41). Runs on its OWN timer, independent of the tier-def
    /// <see cref="TelemetrySender"/>, so it drives the CM1 concurrently with a wheel screen
    /// (FSR1 driver or a tier-def display wheel) sharing the wheelbase
    /// <see cref="MozaSerialConnection"/>. Uses the dash-lane stream slots (18..28),
    /// disjoint from the wheel lane (0..8).
    ///
    /// The CM1 has no tier-def catalog; the field set is the flat
    /// <see cref="Cm1DashboardCatalog"/>. Each tick streams the full set as group-0x35
    /// records (one slot per 10-record chunk, latest-wins) plus a ~1 Hz session ping;
    /// handles host-initiated dashboard selects and follows wheel-side switches via the
    /// <c>Table 7, Param 6 Written: N</c> log (parsed in AzomPlugin). See
    /// docs/protocol/devices/ (CM1 group-0x35).
    /// </summary>
    internal sealed class Cm1DisplayDriver : IDisposable
    {
        private const double TickIntervalMs = 50.0;       // ~20 Hz per field (matches ~80 Hz frame cadence)
        private const int ChunkSlotBase = 18;             // dash lane: slots 18..28
        private const int LaneSlotCount = 11;             // slots 18..28 cleared on stop
        private const int PingSlot = 28;                  // session ping rides the top of the lane
        private const int SlowLaneEvery = 6;              // slow lane every ~300 ms (~3.3 Hz), matches PitHouse

        // The CM1 splits its field set across two lanes by volatility (matching PitHouse):
        // fast (group 0x35, full rate) and slow (group 0x36, ~3 Hz session/slow-changing data).
        private static readonly Cm1FieldDef[] FastFields =
            System.Array.FindAll(Cm1DashboardCatalog.Fields, f => !f.Slow);
        private static readonly Cm1FieldDef[] SlowFields =
            System.Array.FindAll(Cm1DashboardCatalog.Fields, f => f.Slow);

        private readonly MozaSerialConnection _connection;
        private readonly Func<string, double> _resolve;

        private System.Timers.Timer? _timer;
        private int _tickInProgress;
        private volatile bool _running;
        // Start/Stop race from PollStatus and the serial read thread; see
        // Fsr1DisplayDriver._lifecycleLock.
        private readonly object _lifecycleLock = new object();
        private bool _lastConnected;
        private int _tickCounter;
        private readonly List<Cm1DisplayEmitter.Record> _chunkScratch
            = new List<Cm1DisplayEmitter.Record>(Cm1DisplayEmitter.RecordsPerFrame);
        // Table-7 EEPROM write gate, as on the FSR1 (see Fsr1DisplayDriver.ParamWriteMinIntervalMs).
        private int _lastParamWriteMs = Environment.TickCount - Fsr1DisplayDriver.ParamWriteMinIntervalMs;

        public Cm1DisplayDriver(MozaSerialConnection connection, Func<string, double> resolve)
        {
            _connection = connection;
            _resolve = resolve;
        }

        public bool IsRunning => _running;

        public void Start()
        {
            lock (_lifecycleLock)
            {
                if (_running) return;
                _running = true;
                _tickCounter = 0;
                _lastConnected = _connection.IsConnected;
                SendHandshake();
                _timer = new System.Timers.Timer(TickIntervalMs) { AutoReset = true };
                _timer.Elapsed += OnTick;
                _timer.Start();
            }
            MozaLog.Info("[AZOM] CM1 display driver started (group-0x35 → 0x14)");
        }

        public void Stop()
        {
            lock (_lifecycleLock)
            {
                if (!_running && _timer == null) return;
                _running = false;
                if (_timer != null)
                {
                    _timer.Stop();
                    _timer.Elapsed -= OnTick;
                    _timer.Dispose();
                    _timer = null;
                }
            }
            // Clear only the dash-lane slots — leave any co-resident wheel lane (0..8).
            try { _connection.ClearStreamSlots(ChunkSlotBase, LaneSlotCount); } catch { }
        }

        public void Dispose() => Stop();

        private void SendHandshake()
        {
            try
            {
                _connection.Send(Cm1DisplayEmitter.PresenceProbe);
                _connection.Send(Cm1DisplayEmitter.SessionPing);
            }
            catch { }
        }

        private void OnTick(object sender, ElapsedEventArgs e)
        {
            if (Interlocked.CompareExchange(ref _tickInProgress, 1, 0) != 0) return;
            try { Tick(); }
            catch (Exception ex) { MozaLog.Debug($"[AZOM] CM1 driver tick error: {ex.Message}"); }
            finally { Interlocked.Exchange(ref _tickInProgress, 0); }
        }

        private void Tick()
        {
            bool connected = _connection.IsConnected;
            if (!connected) { _lastConnected = false; return; }
            if (!_lastConnected) { _lastConnected = true; SendHandshake(); }

            var plugin = AzomPlugin.Instance;
            int oneHzEvery = Math.Max(1, (int)Math.Round(1000.0 / TickIntervalMs));

            // ~1 Hz session ping keeps the dash engaged (latest-wins on its own slot).
            if (_tickCounter % oneHzEvery == 0)
                _connection.SendStream((StreamKind)PingSlot, Cm1DisplayEmitter.SessionPing);

            // Telemetry disabled by the user: ping only, no value stream. The test
            // pattern overrides this so the dash can be verified with no game running.
            bool testMode = plugin?.DashboardTestPatternActive ?? false;
            if (!(plugin?.ActiveDashTelemetryEnabled ?? false) && !testMode) { _tickCounter++; return; }

            // Host-initiated dashboard switch (group-0x32/0x81 → dev 0x14). The pending
            // slot keeps only the latest pick, so rapid picks coalesce behind the gate.
            if (plugin != null
                && unchecked(Environment.TickCount - _lastParamWriteMs) >= Fsr1DisplayDriver.ParamWriteMinIntervalMs)
            {
                int pending = plugin.TakePendingCm1Select();
                if (pending >= 0)
                {
                    _connection.Send(Cm1DisplayEmitter.BuildSelect(pending));
                    _lastParamWriteMs = Environment.TickCount;
                }
            }

            var resolve = _resolve;
            long testNowMs = testMode ? DashboardTestPattern.NowMs() : 0;
            // Resolved once per tick, not per field; the mapping dict is a copy-on-write snapshot.
            var cm1Maps = plugin?.GetActiveCm1Mappings();
            float ValueFor(Cm1FieldDef f)
            {
                Fsr1FieldMapping? m = null;
                if (cm1Maps != null && !string.IsNullOrEmpty(f.FieldId)
                    && cm1Maps.TryGetValue(f.FieldId, out var fm))
                    m = fm;
                string prop = m?.Property ?? f.DefaultProperty;
                // Test pattern: sweep each field over an inferred natural range
                // (the CM1 catalog carries no per-field range).
                if (testMode)
                {
                    double max = DashboardTestPattern.NaturalMax(f.FieldId, prop);
                    return (float)(DashboardTestPattern.Sweep(f.FieldId, max, testNowMs) * f.Scale);
                }
                if (string.IsNullOrEmpty(prop))
                    return 0f;
                double raw = resolve != null ? resolve(prop) : 0.0;
                // per-field gain (+ bias for °F unit-variant keys); user Scale overrides the gain
                return (float)(raw * (m?.Scale ?? f.Scale) + f.Bias);
            }

            // Stream a field array as keyed value frames on `group`, 10 records per chunk, one
            // stream slot each from slotBase. Returns the first slot after the chunks used, so
            // the slow lane can start immediately after the fast chunks (disjoint, fixed slots).
            int StreamFields(Cm1FieldDef[] fields, byte group, int slotBase)
            {
                int per = Cm1DisplayEmitter.RecordsPerFrame;
                var recs = _chunkScratch;
                recs.Clear();
                int chunk = 0;
                for (int i = 0; i < fields.Length; i++)
                {
                    recs.Add(new Cm1DisplayEmitter.Record(fields[i].Key, ValueFor(fields[i])));
                    if (recs.Count == per || i == fields.Length - 1)
                    {
                        int slot = slotBase + chunk;
                        if (slot < PingSlot)
                            _connection.SendStream((StreamKind)slot,
                                Cm1DisplayEmitter.BuildValueFrame(group, recs));
                        recs.Clear();
                        chunk++;
                    }
                }
                return slotBase + chunk;
            }

            // Stream the field set the way PitHouse does: fast lane (group 0x35) every tick,
            // slow lane (group 0x36, session/slow-changing fields) at ~3 Hz. 10 records per
            // frame, one stream slot per chunk (latest-wins → only ever drops a stale copy of
            // the same chunk, never a different field). Fast chunks occupy slots from
            // ChunkSlotBase; slow chunks occupy the slots immediately after them (disjoint,
            // fixed) so the two lanes never alias.
            int firstSlow = StreamFields(FastFields, Cm1DisplayEmitter.GroupPrimary, ChunkSlotBase);
            if (_tickCounter % SlowLaneEvery == 0)
                StreamFields(SlowFields, Cm1DisplayEmitter.GroupSecondary, firstSlow);

            _tickCounter++;
        }
    }
}
