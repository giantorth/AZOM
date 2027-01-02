using System;
using System.Threading;
using System.Timers;
using Azom.Protocol;

namespace Azom.Telemetry.Display
{
    /// <summary>
    /// The shell of the host-driven dash displays (FSR V1, CM1): a timer tick on its own
    /// thread with a re-entry guard, a Start/Stop safe against the PollStatus / serial
    /// read thread race, the handshake on start and on every reconnect, the Table-7
    /// param-write gate, and clearing the driver's own stream slots on stop (never a
    /// co-resident lane's).
    /// </summary>
    internal abstract class DisplayDriverBase : IDisposable
    {
        // Table-7 EEPROM write gate: selects (Param 6) and display brightness (Param 5) are
        // both PERSISTED by the device, and back-to-back commits preceded every observed
        // param-store wedge (2026-08-06 crash bundles — two brightness commits 700 ms apart,
        // storage wedged ~35 s later). 1 s sits above that crash pair with margin while
        // staying at click cadence; the wheel's own combo-cycle writes at ~0.5 s intervals
        // without wedging, so 1 s host writes have headroom. The gate only delays
        // CONSECUTIVE writes — a lone click emits immediately.
        internal const int ParamWriteMinIntervalMs = 1000;

        protected readonly MozaSerialConnection Connection;
        private readonly double _tickIntervalMs;
        private readonly string _label;
        private readonly string _startedMessage;
        private readonly int _slotBase;
        private readonly int _slotCount;

        private System.Timers.Timer? _timer;
        private int _tickInProgress;
        private volatile bool _running;
        // Start/Stop race from PollStatus and the serial read thread (via
        // StartTelemetryIfReady); a check-then-act on _running let two Starts each
        // create a timer and orphan the first. Leaf lock, never taken on a tick.
        private readonly object _lifecycleLock = new object();
        private bool _lastConnected;
        private int _lastParamWriteMs = Environment.TickCount - ParamWriteMinIntervalMs;

        /// <summary>Ticks since Start.</summary>
        protected int TickCounter;

        protected DisplayDriverBase(MozaSerialConnection connection, double tickIntervalMs, string label,
            string startedMessage, int slotBase, int slotCount)
        {
            Connection = connection;
            _tickIntervalMs = tickIntervalMs;
            _label = label;
            _startedMessage = startedMessage;
            _slotBase = slotBase;
            _slotCount = slotCount;
        }

        public bool IsRunning => _running;

        /// <summary>Ticks per second, at least 1.</summary>
        protected int OneHzEvery => Math.Max(1, (int)Math.Round(1000.0 / _tickIntervalMs));

        /// <summary>A persisted param may be written now.</summary>
        protected bool ParamWriteAllowed => unchecked(Environment.TickCount - _lastParamWriteMs) >= ParamWriteMinIntervalMs;

        protected void NoteParamWrite() => _lastParamWriteMs = Environment.TickCount;

        public void Start()
        {
            lock (_lifecycleLock)
            {
                if (_running) return;
                OnStarting();
                _running = true;
                TickCounter = 0;
                _lastConnected = Connection.IsConnected;
                SendHandshake();
                _timer = new System.Timers.Timer(_tickIntervalMs) { AutoReset = true };
                _timer.Elapsed += OnTick;
                _timer.Start();
            }
            MozaLog.Info(_startedMessage);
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
            try { Connection.ClearStreamSlots(_slotBase, _slotCount); } catch { }
        }

        public void Dispose() => Stop();

        /// <summary>Under the lifecycle lock, before the first handshake.</summary>
        protected virtual void OnStarting() { }

        /// <summary>The connection came back; the handshake follows.</summary>
        protected virtual void OnReconnected() { }

        /// <summary>The frames that make the device accept the stream. Must not throw.</summary>
        protected abstract void SendHandshake();

        /// <summary>One tick while connected.</summary>
        protected abstract void TickConnected();

        private void OnTick(object? sender, ElapsedEventArgs e)
        {
            if (Interlocked.CompareExchange(ref _tickInProgress, 1, 0) != 0) return;
            try
            {
                if (!Connection.IsConnected) { _lastConnected = false; return; }
                if (!_lastConnected)
                {
                    _lastConnected = true;
                    OnReconnected();
                    SendHandshake();
                }
                TickConnected();
            }
            catch (Exception ex) { MozaLog.Debug($"[AZOM] {_label} driver tick error: {ex.Message}"); }
            finally { Interlocked.Exchange(ref _tickInProgress, 0); }
        }
    }
}
