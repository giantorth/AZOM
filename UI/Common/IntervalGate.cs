using System;

namespace Azom.UI
{
    /// <summary>
    /// Lets a call through at most once per interval. Used to collapse the
    /// Unloaded/Loaded bursts WPF fires when a page is reparented, so each
    /// genuine (re)load issues one batch of device reads.
    /// </summary>
    internal sealed class IntervalGate
    {
        private readonly int _minIntervalMs;
        private int _lastTick;
        private bool _passed;

        public IntervalGate(int minIntervalMs)
        {
            _minIntervalMs = minIntervalMs;
        }

        public bool TryPass()
        {
            int now = Environment.TickCount;
            if (_passed && unchecked(now - _lastTick) < _minIntervalMs) return false;
            _passed = true;
            _lastTick = now;
            return true;
        }
    }
}
