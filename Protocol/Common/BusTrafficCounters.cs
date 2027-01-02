using System;
using System.Collections.Generic;
using System.Threading;

namespace Azom.Protocol
{
    /// <summary>
    /// Wire bytes one serial pipe carried, per bus id: the device id a sent frame
    /// addresses, and the id a received frame answers from (its nibble-swapped
    /// source byte). Added by the pipe's read and write threads; readable from any
    /// thread. Every instance not yet retired is listed by <see cref="Live"/>.
    /// </summary>
    internal sealed class BusTrafficCounters
    {
        private static readonly object s_liveLock = new object();
        // Weak: a pipe its owner drops without disposing must not be kept alive here.
        private static readonly List<WeakReference<BusTrafficCounters>> s_live =
            new List<WeakReference<BusTrafficCounters>>();

        private readonly long[] _rx = new long[256];
        private readonly long[] _tx = new long[256];

        public BusTrafficCounters()
        {
            lock (s_liveLock) s_live.Add(new WeakReference<BusTrafficCounters>(this));
        }

        public void AddRx(byte busId, int wireBytes) => Interlocked.Add(ref _rx[busId], wireBytes);
        public void AddTx(byte busId, int wireBytes) => Interlocked.Add(ref _tx[busId], wireBytes);

        public long RxBytes(int busId) => Interlocked.Read(ref _rx[busId]);
        public long TxBytes(int busId) => Interlocked.Read(ref _tx[busId]);

        /// <summary>Drop from <see cref="Live"/>: the pipe is disposed and carries nothing more.</summary>
        public void Retire()
        {
            lock (s_liveLock)
                s_live.RemoveAll(w => !w.TryGetTarget(out var c) || ReferenceEquals(c, this));
        }

        public static List<BusTrafficCounters> Live()
        {
            lock (s_liveLock)
            {
                var result = new List<BusTrafficCounters>(s_live.Count);
                for (int i = s_live.Count - 1; i >= 0; i--)
                {
                    if (s_live[i].TryGetTarget(out var c)) result.Add(c);
                    else s_live.RemoveAt(i);
                }
                result.Reverse();
                return result;
            }
        }
    }
}
