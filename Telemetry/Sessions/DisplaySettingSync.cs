namespace Azom.Telemetry.Sessions
{
    /// <summary>
    /// Decides when a screen setting (FF kind=1 brightness, kind=10 standby) has to be
    /// sent. The screen stores it and may report it at session init, so the saved value
    /// is sent only when the screen's is unknown or differs. Called from the UI, tick and
    /// serial read threads; the lock only guards the fields, nothing is sent under it.
    /// </summary>
    internal sealed class DisplaySettingSync
    {
        private readonly object _lock = new object();
        private int _wanted = -1;   // below 1 = leave the screen alone
        private int _device = -1;   // -1 = not known this session
        private bool _pending;

        /// <summary>True once a value is wanted, i.e. the screen's report matters.</summary>
        internal bool HasWanted { get { lock (_lock) return _wanted > 0; } }

        internal void Want(int value)
        {
            lock (_lock) { _wanted = value; _pending = value > 0; }
        }

        /// <summary>A value the user or a profile sent directly. <paramref name="delivered"/>
        /// = the session was up to take it.</summary>
        internal void NoteSent(int value, bool delivered)
        {
            lock (_lock)
            {
                _wanted = value;
                _pending = !delivered;
                if (delivered) _device = value;
            }
        }

        /// <summary>The screen's own report. Only the first of a session re-arms the
        /// send; later ones echo ours, and a screen that rounds must not start a loop.</summary>
        internal void OnReported(int value)
        {
            lock (_lock)
            {
                if (_device < 0) _pending = true;
                _device = value;
            }
        }

        internal void SessionReset() { lock (_lock) _device = -1; }

        /// <summary>The value to send now, or false when nothing differs. Call only
        /// while the session can take it.</summary>
        internal bool TryTake(out int value)
        {
            lock (_lock)
            {
                value = _wanted;
                if (!_pending) return false;
                _pending = false;
                return _wanted > 0 && _wanted != _device;
            }
        }
    }
}
