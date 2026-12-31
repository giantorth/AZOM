using System;
using System.Collections.Generic;

namespace Azom.Telemetry
{
    /// <summary>What a value frame's tier last sent.</summary>
    internal sealed class FrameLane
    {
        public byte[]? Sent;
        public int SentMs;
    }

    /// <summary>
    /// Sends the value frames of a converted SimHub dashboard, which borrows nearly every channel:
    /// each at its own rate would take more than the serial link has. A frame goes out when it
    /// changed, or after <see cref="KeepaliveMs"/>; over the budget those that waited longest go
    /// first, fast ones counting more. The budget is what everything else leaves of the link, and
    /// less while the wheel is behind.
    /// </summary>
    internal sealed class ChangedFrameSender
    {
        /// <summary>For everything together, of about 11520 on the link.</summary>
        internal const int LinkBytesPerSecond = 9800;
        internal const int MaxBytesPerSecond = 8000;
        internal const int MinBytesPerSecond = 3000;
        private const int StepUp = 1000;
        internal const int FastMs = 55;
        internal const int KeepaliveMs = 1000;
        private const int FastWeight = 8;
        private const double Burst = 500;

        internal readonly struct Offer
        {
            public Offer(FrameLane lane, byte[] frame, bool fast, int index) { Lane = lane; Frame = frame; Fast = fast; Index = index; }
            public FrameLane Lane { get; }
            public byte[] Frame { get; }
            public bool Fast { get; }
            public int Index { get; }
        }

        private readonly List<(long Score, Offer Offer)> _due = new List<(long, Offer)>();
        private double _tokens = Burst;
        private int _lastMs;
        private int _adaptedMs;
        private int _sent;

        public int BytesPerSecond { get; private set; } = 5000;

        /// <summary>Once a second: whether the wheel is slow to ack what it gets, and what went
        /// over the link in the last second, these frames included.</summary>
        public void Adapt(bool behind, int linkBytes, int nowMs)
        {
            int elapsed = unchecked(nowMs - _adaptedMs);
            if (elapsed >= 0 && elapsed < 500) return;
            // After a pause there is nothing to compare.
            int others = elapsed < 0 || elapsed > 3000 ? 0 : Math.Max(0, linkBytes - (int)(_sent * 1000L / elapsed));
            _adaptedMs = nowMs;
            _sent = 0;
            int next = Math.Min(LinkBytesPerSecond - others, behind ? BytesPerSecond * 3 / 4 : BytesPerSecond + StepUp);
            BytesPerSecond = Math.Max(MinBytesPerSecond, Math.Min(MaxBytesPerSecond, next));
        }

        public void Send(IEnumerable<Offer> offers, int nowMs, Action<Offer> send)
        {
            _tokens = Math.Min(Burst, _tokens + Math.Max(0, Math.Min(1000, unchecked(nowMs - _lastMs))) * BytesPerSecond / 1000.0);
            _lastMs = nowMs;
            _due.Clear();
            foreach (var o in offers)
            {
                int waited = o.Lane.Sent == null ? KeepaliveMs : Math.Max(0, unchecked(nowMs - o.Lane.SentMs));
                if (o.Lane.Sent != null && (waited < FastMs || waited < KeepaliveMs && Same(o.Lane.Sent, o.Frame))) continue;
                _due.Add(((long)waited * (o.Fast ? FastWeight : 1), o));
            }
            _due.Sort((a, b) => a.Score != b.Score ? b.Score.CompareTo(a.Score) : a.Offer.Index.CompareTo(b.Offer.Index));
            foreach (var (_, o) in _due)
            {
                if (_tokens <= 0) break;
                _tokens -= o.Frame.Length;
                _sent += o.Frame.Length;
                o.Lane.Sent = o.Frame;
                o.Lane.SentMs = nowMs;
                send(o);
            }
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }
    }
}
