using System;
using System.Diagnostics;
using System.Threading;

namespace Azom.Devices.Haptics
{
    /// <summary>
    /// The plugin-lifetime effect thread of every haptics device — AB9 engine
    /// vibration, wheelbase LFE, S12 pedal haptics and each mBooster pedal: a
    /// fixed-rate <see cref="Tick"/> that idles while <see cref="IsActive"/> is false,
    /// and the liveness of the game feed it renders.
    ///
    /// <para><see cref="Start"/> is idempotent and restartable after <see cref="Stop"/>.
    /// Owners send the device's disables after <see cref="Stop"/> returns, so no tick
    /// can refill a slot behind them.</para>
    /// </summary>
    internal abstract class HapticsWorkerBase : IDisposable
    {
        /// <summary>Poll interval while inactive. Bounds the attach latency and must stay
        /// well under the stop-join timeout.</summary>
        public const int IdleSleepMs = 250;

        /// <summary>A feed older than this counts as no game: game exit, plugin dormant.</summary>
        private const long FeedStaleMs = 250;
        private static readonly long FeedStaleTicks = Stopwatch.Frequency * FeedStaleMs / 1000;

        private readonly int _tickPeriodMs;
        private readonly string _threadName;
        private readonly object _lifecycle = new object();

        // One per started thread, so a Start racing a Stop can't revive the old thread.
        private sealed class Run
        {
            public volatile bool Stop;
            public Thread Thread = null!;
        }
        private Run? _run;

        private volatile bool _feedActive;
        private long _feedTicks;

        protected HapticsWorkerBase(int tickPeriodMs, string threadName)
        {
            _tickPeriodMs = tickPeriodMs;
            _threadName = threadName;
        }

        /// <summary>Prefix of the repeat-suppressed log line a throwing tick writes.</summary>
        protected abstract string TickErrorPrefix { get; }

        /// <summary>False only when <see cref="Tick"/> would be a no-op; the thread idles.</summary>
        protected abstract bool IsActive();

        protected abstract void Tick();

        /// <summary>After the thread has exited (or the join timed out).</summary>
        protected virtual void OnStopped() { }

        public void Start()
        {
            lock (_lifecycle)
            {
                var run = _run;
                if (run != null && run.Thread.IsAlive)
                {
                    run.Stop = false;   // a RequestStop not yet joined: keep that thread
                    return;
                }
                run = new Run();
                var r = run;
                run.Thread = new Thread(() => Loop(r)) { Name = _threadName, IsBackground = true };
                _run = run;
                run.Thread.Start();
            }
        }

        /// <summary>Signal the thread to exit without joining, so an owner stopping
        /// several workers overlaps their joins.</summary>
        public void RequestStop()
        {
            var run = _run;
            if (run != null) run.Stop = true;
        }

        public void Stop()
        {
            Run? run;
            lock (_lifecycle)
            {
                run = _run;
                _run = null;
                if (run != null) run.Stop = true;
            }
            try { run?.Thread.Join(1000); } catch { }
            OnStopped();
        }

        public void Dispose() => Stop();

        /// <summary>Feed from the SimHub data thread: the game is running and not paused
        /// or in a menu.</summary>
        protected void NoteFeed(bool gameActive)
        {
            _feedActive = gameActive;
            Interlocked.Exchange(ref _feedTicks, Stopwatch.GetTimestamp());
        }

        /// <summary>The game is active and its feed fresh.</summary>
        protected bool FeedLive =>
            _feedActive && Stopwatch.GetTimestamp() - Interlocked.Read(ref _feedTicks) <= FeedStaleTicks;

        private void Loop(Run run)
        {
            long freq = Stopwatch.Frequency;
            long periodTicks = freq * _tickPeriodMs / 1000;
            long next = Stopwatch.GetTimestamp() + periodTicks;
            while (!run.Stop)
            {
                bool active;
                try { active = IsActive(); }
                catch { active = true; }   // let the tick's own guards decide
                if (!active)
                {
                    // Polling a predicate cannot miss an attach the way an
                    // edge-armed wake event can.
                    Thread.Sleep(IdleSleepMs);
                    next = Stopwatch.GetTimestamp() + periodTicks;
                    continue;
                }

                try { Tick(); }
                // Repeat-suppressed: a persistent throw would log at the tick rate.
                catch (Exception ex) { MozaLog.DebugIfChanged(TickErrorPrefix, $"{TickErrorPrefix}: {ex.GetType().Name}: {ex.Message}"); }

                long now = Stopwatch.GetTimestamp();
                long delta = next - now;
                if (delta <= 0)
                {
                    // Fell behind by >1 tick; reset the deadline so we don't burst.
                    next = now + periodTicks;
                    continue;
                }
                int sleepMs = (int)Math.Min(50, Math.Max(1, delta * 1000 / freq));
                Thread.Sleep(sleepMs);
                next += periodTicks;
            }
        }
    }
}
