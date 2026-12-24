namespace Azom.Diagnostics
{
    /// <summary>
    /// Detects the wheelbase motor sitting at its thermal limit, which the
    /// Performance Output setting picks. Thread-safe; fed from a background timer.
    /// </summary>
    public sealed class ThermalLimitMonitor
    {
        // Raw units are 100 × °C, as the base reports them.
        public const int ReservedLimitRaw = 6000;
        public const int FullLimitRaw = 7000;

        // A motor regulated to its limit dithers around it, so "at the limit"
        // starts just below; the lower release point stops the state flapping.
        public const int EnterMarginRaw = 100;
        public const int ReleaseMarginRaw = 300;
        public const long EnterHoldMs = 30_000;
        public const long ReleaseHoldMs = 10_000;

        private readonly object _gate = new object();
        private long _sinceMs = -1;
        private volatile bool _atLimit;
        private volatile int _reachedLimitRaw;

        /// <summary>True while the motor is held at its limit.</summary>
        public bool AtLimit => _atLimit;

        /// <summary>The limit last reached (raw), 0 if never. Not cleared on cooldown.</summary>
        public int ReachedLimitRaw => _reachedLimitRaw;

        /// <summary>Limit for a Performance Output register value; 0 when unknown.</summary>
        public static int LimitRawFor(int performanceOutput)
            => performanceOutput == 0 ? ReservedLimitRaw
             : performanceOutput == 1 ? FullLimitRaw
             : 0;

        /// <summary>Feed one sample; <paramref name="nowMs"/> must be monotonic.</summary>
        public void Update(int motorRaw, int performanceOutput, bool connected, long nowMs)
        {
            int limit = LimitRawFor(performanceOutput);
            lock (_gate)
            {
                if (!connected || limit == 0)
                {
                    _atLimit = false;
                    _sinceMs = -1;
                    return;
                }

                bool crossing = _atLimit
                    ? motorRaw < limit - ReleaseMarginRaw
                    : motorRaw >= limit - EnterMarginRaw;
                if (!crossing)
                {
                    _sinceMs = -1;
                    return;
                }
                if (_sinceMs < 0) _sinceMs = nowMs;
                if (nowMs - _sinceMs < (_atLimit ? ReleaseHoldMs : EnterHoldMs)) return;

                _atLimit = !_atLimit;
                _sinceMs = -1;
                if (_atLimit) _reachedLimitRaw = limit;
            }
        }
    }
}
