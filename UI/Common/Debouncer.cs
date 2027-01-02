using System;
using System.Windows.Threading;

namespace Azom.UI
{
    /// <summary>
    /// Runs an action once input has paused for the interval: every
    /// <see cref="Schedule"/> restarts the wait. UI thread only (a
    /// <see cref="DispatcherTimer"/>, created on first use).
    /// </summary>
    internal sealed class Debouncer
    {
        private readonly TimeSpan _interval;
        private readonly Action _action;
        private DispatcherTimer? _timer;

        public Debouncer(TimeSpan interval, Action action)
        {
            _interval = interval;
            _action = action;
        }

        public void Schedule()
        {
            if (_timer == null)
            {
                _timer = new DispatcherTimer { Interval = _interval };
                _timer.Tick += (s, e) => Run();
            }
            _timer.Stop();
            _timer.Start();
        }

        /// <summary>Drop a pending run.</summary>
        public void Cancel() => _timer?.Stop();

        /// <summary>Run a pending action now, e.g. before the page goes away.</summary>
        public void Flush()
        {
            if (_timer != null && _timer.IsEnabled) Run();
        }

        private void Run()
        {
            _timer?.Stop();
            _action();
        }
    }
}
