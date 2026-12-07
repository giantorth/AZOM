using System;
using System.Diagnostics;

namespace Azom.UI
{
    /// <summary>
    /// Thread-safe rolling history of serial traffic rates (bytes/s in and out),
    /// sampled by a plugin-lifetime background timer — the same model as
    /// <see cref="TemperatureHistory"/> and <see cref="TorqueHistory"/>, so the
    /// Base-tab graph shows its full window the moment it opens, on whichever
    /// page hosts it.
    /// </summary>
    public sealed class BandwidthHistory
    {
        private readonly object _gate = new object();
        private readonly int _capacity;
        private readonly double[] _in;
        private readonly double[] _out;
        private int _writeIndex;
        private int _count;

        // Previous totals; _lastTimestamp 0 = no baseline yet.
        private long _lastInBytes;
        private long _lastOutBytes;
        private long _lastTimestamp;

        private double _inRate;
        private double _outRate;
        private long _peakIn;
        private long _peakOut;

        public BandwidthHistory(int capacity)
        {
            _capacity = Math.Max(1, capacity);
            _in = new double[_capacity];
            _out = new double[_capacity];
        }

        /// <summary>Feed the running byte totals; each call after the first records
        /// the rate since the previous one.</summary>
        public void Record(long totalInBytes, long totalOutBytes)
        {
            long now = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                if (_lastTimestamp != 0)
                {
                    double elapsed = (now - _lastTimestamp) / (double)Stopwatch.Frequency;
                    if (elapsed > 0)
                    {
                        _inRate = Math.Max(0, totalInBytes - _lastInBytes) / elapsed;
                        _outRate = Math.Max(0, totalOutBytes - _lastOutBytes) / elapsed;
                        _in[_writeIndex] = _inRate;
                        _out[_writeIndex] = _outRate;
                        _writeIndex = (_writeIndex + 1) % _capacity;
                        if (_count < _capacity) _count++;
                        if (_inRate > _peakIn) _peakIn = (long)_inRate;
                        if (_outRate > _peakOut) _peakOut = (long)_outRate;
                    }
                }
                _lastInBytes = totalInBytes;
                _lastOutBytes = totalOutBytes;
                _lastTimestamp = now;
            }
        }

        /// <summary>
        /// Chronologically-ordered snapshot, always capacity-long so the graph
        /// renders full width from the first frame (unfilled slots read 0, at the
        /// left). Safe from any thread; the caller owns the returned arrays.
        /// </summary>
        public Snapshot Take()
        {
            lock (_gate)
            {
                var inArr = new double[_capacity];
                var outArr = new double[_capacity];
                int start = (_writeIndex - _count + _capacity) % _capacity;
                int offset = _capacity - _count;
                for (int i = 0; i < _count; i++)
                {
                    int idx = (start + i) % _capacity;
                    inArr[offset + i] = _in[idx];
                    outArr[offset + i] = _out[idx];
                }
                return new Snapshot(inArr, outArr, _count > 0, _inRate, _outRate, _peakIn, _peakOut);
            }
        }

        public static string FormatRate(double bytesPerSec)
        {
            if (bytesPerSec < 1024) return $"{bytesPerSec:F0} B/s";
            if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024:F1} KB/s";
            return $"{bytesPerSec / (1024.0 * 1024):F2} MB/s";
        }

        public sealed class Snapshot
        {
            public Snapshot(double[] inSamples, double[] outSamples, bool hasRate,
                double inRate, double outRate, long peakIn, long peakOut)
            {
                In = inSamples; Out = outSamples; HasRate = hasRate;
                InRate = inRate; OutRate = outRate; PeakIn = peakIn; PeakOut = peakOut;
            }

            public double[] In { get; }
            public double[] Out { get; }
            /// <summary>False until two samples have been taken.</summary>
            public bool HasRate { get; }
            public double InRate { get; }
            public double OutRate { get; }
            /// <summary>Session peaks in bytes/s; 0 until any traffic.</summary>
            public long PeakIn { get; }
            public long PeakOut { get; }
        }
    }
}
