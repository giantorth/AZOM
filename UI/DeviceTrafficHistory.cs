using System;
using System.Runtime.CompilerServices;
using Azom.Protocol;

namespace Azom.UI
{
    /// <summary>
    /// Rolling traffic per device for the Status tab: a <see cref="BandwidthHistory"/>
    /// for every bus id each serial pipe has carried, fed from the pipes'
    /// <see cref="BusTrafficCounters"/> by a plugin-lifetime timer, so a row's
    /// graph shows its full window the moment the tab opens.
    /// </summary>
    internal sealed class DeviceTrafficHistory
    {
        private readonly object _gate = new object();
        private readonly int _capacity;
        // The newest samples spanning one second.
        private readonly int _samplesPerSecond;
        // Indexed by bus id; null until that id has carried a byte.
        private readonly ConditionalWeakTable<BusTrafficCounters, BandwidthHistory?[]> _pipes =
            new ConditionalWeakTable<BusTrafficCounters, BandwidthHistory?[]>();

        /// <param name="sampleIntervalMs">How often <see cref="Sample"/> runs.</param>
        public DeviceTrafficHistory(int capacity, int sampleIntervalMs)
        {
            _capacity = Math.Max(1, capacity);
            _samplesPerSecond = Math.Max(1, Math.Min(_capacity, (int)Math.Round(1000.0 / Math.Max(1, sampleIntervalMs))));
        }

        public void Sample()
        {
            var live = BusTrafficCounters.Live();
            // Every ring advances in the same locked pass, so Take sums them sample for sample.
            lock (_gate)
            {
                foreach (var pipe in live)
                {
                    var ids = _pipes.GetValue(pipe, _ => new BandwidthHistory?[256]);
                    for (int id = 0; id < ids.Length; id++)
                    {
                        long rx = pipe.RxBytes(id);
                        long tx = pipe.TxBytes(id);
                        var h = ids[id];
                        if (h == null)
                        {
                            if (rx == 0 && tx == 0) continue;
                            ids[id] = h = new BandwidthHistory(_capacity);
                        }
                        h.Record(rx, tx);
                    }
                }
            }
        }

        /// <summary>The summed traffic of the bus ids on <paramref name="pipe"/> that
        /// <paramref name="includes"/> selects; capacity-long, oldest first.</summary>
        public Series Take(BusTrafficCounters pipe, Func<int, bool> includes)
        {
            var inSum = new double[_capacity];
            var outSum = new double[_capacity];
            lock (_gate)
            {
                if (_pipes.TryGetValue(pipe, out var ids))
                {
                    for (int id = 0; id < ids.Length; id++)
                    {
                        var h = ids[id];
                        if (h == null || !includes(id)) continue;
                        var s = h.Take();
                        for (int i = 0; i < _capacity; i++)
                        {
                            inSum[i] += s.In[i];
                            outSum[i] += s.Out[i];
                        }
                    }
                }
            }
            double outLastSecond = 0;
            for (int i = _capacity - _samplesPerSecond; i < _capacity; i++)
                outLastSecond += outSum[i];
            return new Series(inSum, outSum, outLastSecond / _samplesPerSecond);
        }

        /// <summary>Bytes/s, oldest first.</summary>
        internal readonly struct Series
        {
            public readonly double[] In;
            public readonly double[] Out;
            /// <summary>Mean outbound rate over the last second.</summary>
            public readonly double OutLastSecond;

            public Series(double[] inSamples, double[] outSamples, double outLastSecond)
            {
                In = inSamples;
                Out = outSamples;
                OutLastSecond = outLastSecond;
            }
        }
    }
}
