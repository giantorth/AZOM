using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Newtonsoft.Json;

namespace Azom.Devices.MBooster
{
    // The device persists Sensor Ratio. A debounced settings save could be lost
    // between switching to 100% and a crash, so record the previous value first.
    internal sealed class LoadCellRatioRecovery
    {
        internal const string Register = "mbooster-brake-angle-ratio";
        private readonly string _path;
        private readonly Func<long> _clock;
        private readonly object _gate = new object();
        private readonly HashSet<string> _active = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _requested = new Dictionary<string, long>(StringComparer.Ordinal);
        private Dictionary<string, int>? _original;

        internal LoadCellRatioRecovery(string path, Func<long>? clock = null)
        {
            _path = path;
            _clock = clock ?? Stopwatch.GetTimestamp;
        }

        private Dictionary<string, int> Originals => _original ??= File.Exists(_path)
            ? JsonConvert.DeserializeObject<Dictionary<string, int>>(File.ReadAllText(_path))
                ?? throw new InvalidDataException("Invalid Sensor Ratio recovery data.")
            : new Dictionary<string, int>(StringComparer.Ordinal);

        private void Save(Dictionary<string, int> values)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            AtomicFile.WriteAllText(_path, JsonConvert.SerializeObject(values));
            _original = values;
        }

        internal bool TryBegin(string serial, int ratio)
        {
            if (string.IsNullOrWhiteSpace(serial) || ratio < 0 || ratio >= 100) return false;
            lock (_gate)
            {
                if (Originals.ContainsKey(serial)) return false;
                Save(new Dictionary<string, int>(Originals, StringComparer.Ordinal) { [serial] = ratio });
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
                            Save(remaining);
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
