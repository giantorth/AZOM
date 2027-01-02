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
        private readonly Diagnostics.BoundedRing<(double In, double Out)> _rates;

        // Previous totals; _lastTimestamp 0 = no baseline yet.
        private long _lastInBytes;
        private long _lastOutBytes;
        private long _lastTimestamp;

        private double _inRate;
        private double _outRate;
        private long _peakIn;
        private long _peakOut;

        public BandwidthHistory(int capacity) => _rates = new Diagnostics.BoundedRing<(double In, double Out)>(capacity);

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
                        _rates.Add((_inRate, _outRate));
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
                var rates = _rates.ToRightAligned(_rates.Capacity);
                var inArr = new double[rates.Length];
                var outArr = new double[rates.Length];
                for (int i = 0; i < rates.Length; i++)
                {
                    inArr[i] = rates[i].In;
                    outArr[i] = rates[i].Out;
                }
                return new Snapshot(inArr, outArr, _rates.Count > 0, _inRate, _outRate, _peakIn, _peakOut);
            }
        }

        /// <summary>Mean outbound rate over the newest <paramref name="count"/> samples.</summary>
        public double RecentOut(int count)
        {
            double sum = 0;
            lock (_gate)
                foreach (var rate in _rates.ToRightAligned(count)) sum += rate.Out;
            return sum / count;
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
