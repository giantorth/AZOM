using System;
using System.Collections.Generic;
using System.Linq;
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
        private readonly ConditionalWeakTable<BusTrafficCounters, Pipe> _pipes =
            new ConditionalWeakTable<BusTrafficCounters, Pipe>();

        private sealed class Pipe
        {
            // Indexed by bus id; null until that id has carried a byte.
            public readonly BandwidthHistory?[] Ids = new BandwidthHistory?[256];
            public readonly List<Group> Groups = new List<Group>();
        }

        // A set of bus ids Take has asked for, whose highest outbound rate is kept
        // from then on (a sum's max can't be had from each id's own).
        private sealed class Group
        {
            public readonly bool[] Includes;
            public double OutMax;

            public Group(bool[] includes) => Includes = includes;
        }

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
                    var state = _pipes.GetValue(pipe, _ => new Pipe());
                    var ids = state.Ids;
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
                    foreach (var g in state.Groups)
                    {
                        double sum = 0;
                        for (int id = 0; id < ids.Length; id++)
                            if (g.Includes[id]) sum += ids[id]?.RecentOut(_samplesPerSecond) ?? 0;
                        if (sum > g.OutMax) g.OutMax = sum;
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
            var wanted = new bool[256];
            for (int id = 0; id < wanted.Length; id++) wanted[id] = includes(id);
            double outMax = 0;
            lock (_gate)
            {
                if (_pipes.TryGetValue(pipe, out var state))
                {
                    var ids = state.Ids;
                    for (int id = 0; id < ids.Length; id++)
                    {
                        var h = ids[id];
                        if (h == null || !wanted[id]) continue;
                        var s = h.Take();
                        for (int i = 0; i < _capacity; i++)
                        {
                            inSum[i] += s.In[i];
                            outSum[i] += s.Out[i];
                        }
                    }
                    var group = state.Groups.Find(g => g.Includes.SequenceEqual(wanted));
                    if (group == null)
                    {
                        state.Groups.Add(group = new Group(wanted));
                        for (int end = _samplesPerSecond; end <= _capacity; end++)
                            group.OutMax = Math.Max(group.OutMax, MeanOfSecond(outSum, end));
                    }
                    outMax = group.OutMax;
                }
            }
            return new Series(inSum, outSum, MeanOfSecond(outSum, _capacity), outMax);
        }

        // Mean of the second of samples before index `end`.
        private double MeanOfSecond(double[] samples, int end)
        {
            double sum = 0;
            for (int i = end - _samplesPerSecond; i < end; i++) sum += samples[i];
            return sum / _samplesPerSecond;
        }

        /// <summary>Bytes/s, oldest first.</summary>
        internal readonly struct Series
        {
            public readonly double[] In;
            public readonly double[] Out;
            /// <summary>Mean outbound rate over the last second.</summary>
            public readonly double OutLastSecond;
            /// <summary>Highest one-second mean outbound rate since these bus ids were
            /// first asked for, the window before that included.</summary>
            public readonly double OutMax;

            public Series(double[] inSamples, double[] outSamples, double outLastSecond, double outMax)
            {
                In = inSamples;
                Out = outSamples;
                OutLastSecond = outLastSecond;
                OutMax = outMax;
            }
        }
    }
}
