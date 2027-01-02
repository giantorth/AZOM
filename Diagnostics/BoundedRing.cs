using System;

namespace Azom.Diagnostics
{
    /// <summary>
    /// Fixed-capacity ring: <see cref="Add"/> overwrites the oldest item once full.
    /// Not synchronised — owners guard it with the lock that also covers their own
    /// state (peaks, dedup). Behind the plugin log, the firmware/device log rings and
    /// the graph histories.
    /// </summary>
    internal sealed class BoundedRing<T>
    {
        private readonly T[] _items;
        private int _next;   // slot the next Add writes

        public BoundedRing(int capacity) => _items = new T[Math.Max(1, capacity)];

        public int Capacity => _items.Length;

        /// <summary>Items held, saturating at <see cref="Capacity"/>.</summary>
        public int Count { get; private set; }

        public void Add(T item)
        {
            _items[_next] = item;
            _next = (_next + 1) % _items.Length;
            if (Count < _items.Length) Count++;
        }

        public void Clear()
        {
            Array.Clear(_items, 0, _items.Length);
            _next = 0;
            Count = 0;
        }

        /// <summary>Everything held, oldest first.</summary>
        public T[] ToArray()
        {
            var a = new T[Count];
            CopyNewestTo(a, 0, Count);
            return a;
        }

        /// <summary>
        /// The newest <paramref name="count"/> items (at most <see cref="Count"/>),
        /// oldest first, into <paramref name="dst"/> from <paramref name="index"/>.
        /// Returns how many were copied.
        /// </summary>
        public int CopyNewestTo(T[] dst, int index, int count)
        {
            int n = Math.Min(count, Count);
            int start = (_next - n + _items.Length) % _items.Length;
            for (int i = 0; i < n; i++)
                dst[index + i] = _items[(start + i) % _items.Length];
            return n;
        }

        /// <summary>
        /// A <paramref name="length"/>-long array with the newest items at its right
        /// end and default values before them — the layout the graphs draw, full
        /// width from the first sample.
        /// </summary>
        public T[] ToRightAligned(int length)
        {
            var a = new T[length];
            int n = Math.Min(length, Count);
            CopyNewestTo(a, length - n, n);
            return a;
        }
    }
}
