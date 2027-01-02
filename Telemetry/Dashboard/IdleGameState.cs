
namespace Azom.Telemetry.Dashboard
{
    /// <summary>
    /// Game open / driving with hysteresis, for the idle dashboard: some games drop
    /// their telemetry or flag a menu for seconds at a time, and each flip would switch
    /// the screen. Going idle takes a sustained stop; leaving idle is immediate.
    /// Thread-safe; fed from DataUpdate.
    /// </summary>
    internal sealed class IdleGameState
    {
        public const long IdleHoldMs = 30_000;

        private struct Settled
        {
            public bool Value;
            private long _sinceMs; // the stop's first sample; valid while _pending
            private bool _pending;

            public bool Update(bool raw, long nowMs)
            {
                if (raw || !Value) return Set(raw);
                if (!_pending)
                {
                    _pending = true;
                    _sinceMs = nowMs;
                }
                return nowMs - _sinceMs >= IdleHoldMs && Set(false);
            }

            public bool Set(bool value)
            {
                bool changed = Value != value;
                Value = value;
                _pending = false;
                return changed;
            }
        }

        private readonly object _gate = new object();
        private Settled _open, _driving;
        private long _lastFeedMs;

        public bool GameOpen { get { lock (_gate) return _open.Value; } }
        public bool Driving { get { lock (_gate) return _driving.Value; } }

        /// <summary>Feed one sample; <paramref name="nowMs"/> must be monotonic.
        /// Returns true when the settled state changed.</summary>
        public bool Update(bool open, bool driving, long nowMs)
        {
            driving &= open;
            lock (_gate)
            {
                _lastFeedMs = nowMs;
                return _open.Update(open, nowMs) | _driving.Update(driving, nowMs);
            }
        }

        /// <summary>A feed quiet for <see cref="IdleHoldMs"/> means no game.</summary>
        public void ExpireQuietFeed(long nowMs)
        {
            lock (_gate)
            {
                if (nowMs - _lastFeedMs < IdleHoldMs) return;
                _open.Set(false);
                _driving.Set(false);
            }
        }
    }
}
