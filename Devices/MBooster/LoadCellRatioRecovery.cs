using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Azom.Devices.MBooster
{
    // The device persists Sensor Ratio, so the previous value must be on disk
    // before switching to 100%: the store saves at once when told to.
    internal sealed class LoadCellRatioRecovery
    {
        internal const string Register = "mbooster-brake-angle-ratio";
        private readonly Func<Dictionary<string, int>?> _load;
        private readonly Action<Dictionary<string, int>, bool> _store;
        private readonly Func<long> _clock;
        private readonly object _gate = new object();
        private readonly HashSet<string> _active = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _requested = new Dictionary<string, long>(StringComparer.Ordinal);

        internal LoadCellRatioRecovery(Func<Dictionary<string, int>?> load,
            Action<Dictionary<string, int>, bool> store, Func<long>? clock = null)
        {
            _load = load;
            _store = store;
            _clock = clock ?? Stopwatch.GetTimestamp;
        }

        private Dictionary<string, int> Originals =>
            _load() ?? new Dictionary<string, int>(StringComparer.Ordinal);

        internal bool TryBegin(string serial, int ratio)
        {
            if (string.IsNullOrWhiteSpace(serial) || ratio < 0 || ratio >= 100) return false;
            lock (_gate)
            {
                if (Originals.ContainsKey(serial)) return false;
                _store(new Dictionary<string, int>(Originals, StringComparer.Ordinal) { [serial] = ratio }, true);
                _active.Add(serial);
                return true;
            }
        }

        internal void End(string serial)
        {
            lock (_gate) _active.Remove(serial);
        }

        internal bool HasEntries { get { lock (_gate) return Originals.Count > 0; } }

        internal int? Previous(string serial)
        {
            lock (_gate) return Originals.TryGetValue(serial, out int value) ? value : (int?)null;
        }

        // On normal completion, restore immediately even if the cached value
        // predates the temporary write. On reconnect, first request a fresh
        // reading. Leave any subsequent edits made outside AZOM untouched.
        internal void Service(string serial, float configured, bool immediate,
            Func<(float Value, long Ticks)> sample, Action<float> write, Action read)
        {
            lock (_gate)
            {
                if (_active.Contains(serial) || !Originals.TryGetValue(serial, out int previous)
                    || previous < 0 || previous >= 100) return;
                float target = configured >= 0 && configured <= 100 ? configured : previous;
                long now = _clock();
                if (!immediate && _requested.TryGetValue(serial, out long requested))
                {
                    var current = sample();
                    if (current.Ticks > requested && current.Value >= 0 && current.Value <= 100)
                    {
                        if (current.Value != 100 || target == 100)
                        {
                            var remaining = new Dictionary<string, int>(Originals, StringComparer.Ordinal);
                            remaining.Remove(serial);
                            _store(remaining, false);
                            _requested.Remove(serial);
                            return;
                        }
                        immediate = true;
                    }
                    // Bound polling and writes if the unit never acknowledges.
                    if (now - requested < Stopwatch.Frequency) return;
                }
                _requested[serial] = now;
                if (immediate) write(target);
                read();
            }
        }
    }
}
