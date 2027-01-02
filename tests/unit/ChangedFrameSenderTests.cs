using System.Collections.Generic;
using System.Linq;
using Azom.Telemetry;

namespace UnitTests
{
    internal static class ChangedFrameSenderTests
    {
        /// <summary>Bytes and times sent per lane over 10 s of 30 ms ticks.</summary>
        private static List<int>[] Run(int lanes, int fast, System.Func<int, int, byte> content, out int bytes)
        {
            var sender = new ChangedFrameSender();
            var lane = Enumerable.Range(0, lanes).Select(_ => new FrameLane()).ToArray();
            var sent = lane.Select(_ => new List<int>()).ToArray();
            int total = 0;
            for (int now = 1000; now < 11000; now += 30)
            {
                var offers = lane.Select((l, i) =>
                {
                    var frame = new byte[67];
                    frame[20] = content(i, now);
                    return new ChangedFrameSender.Offer(l, frame, i < fast, i);
                });
                sender.Send(offers, now, o => { sent[o.Index].Add(now); total += o.Frame.Length; });
            }
            bytes = total;
            return sent;
        }

        public static void TestUnchangedFramesOnlyKeepAlive()
        {
            var sent = Run(17, 5, (_, _) => 7, out _);
            foreach (var times in sent) Assert.True(times.Count >= 8 && times.Count <= 12, "about once a second: " + times.Count);
        }

        public static void TestAChangeGoesOutAtOnce()
        {
            var sent = Run(17, 5, (lane, now) => (byte)(lane == 12 && now >= 5290 ? 1 : 0), out _);
            Assert.True(sent[12].Any(t => t >= 5290 && t < 5290 + 90), "within three ticks");
        }

        public static void TestEverythingChangingStaysInTheBudget()
        {
            var sent = Run(14, 2, (_, now) => (byte)(now / 30), out int bytes);
            Assert.True(bytes <= new ChangedFrameSender().BytesPerSecond * 10.2, "bytes in 10 s: " + bytes);
            // Once every frame went out a first time.
            sent = sent.Select(t => t.Where(ms => ms >= 2000).ToList()).ToArray();
            int Longest(List<int> t) => t.Zip(t.Skip(1), (a, b) => b - a).Max();
            Assert.True(sent.Take(2).Max(Longest) <= 100, "fast ones: " + sent.Take(2).Max(Longest) + " ms, " + sent[0].Count / 9.0 + " a second");
            Assert.True(sent.Skip(2).Max(Longest) <= 600, "none starves: " + sent.Skip(2).Max(Longest));
        }

        public static void TestASlowWheelGetsLess()
        {
            var sender = new ChangedFrameSender();
            int now = 0;
            for (int i = 0; i < 10; i++) sender.Adapt(true, 0, now += 1000);
            Assert.Equal(ChangedFrameSender.MinBytesPerSecond, sender.BytesPerSecond, "down to the least");
            for (int i = 0; i < 5; i++) sender.Adapt(false, 0, now += 1000);
            Assert.Equal(ChangedFrameSender.MaxBytesPerSecond, sender.BytesPerSecond, "and back in seconds");
        }

        /// <summary>More changes than fit, next to other traffic.</summary>
        private static double LinkUse(int others)
        {
            var sender = new ChangedFrameSender();
            var lanes = Enumerable.Range(0, 40).Select(_ => new FrameLane()).ToArray();
            int second = 0, total = 0;
            for (int now = 1000; now < 31000; now += 33)
            {
                sender.Send(lanes.Select((l, i) =>
                {
                    var frame = new byte[67];
                    frame[20] = (byte)(now / 33);
                    return new ChangedFrameSender.Offer(l, frame, i < 4, i);
                }), now, o => { second += o.Frame.Length; if (now > 11000) total += o.Frame.Length; });
                if (now % 990 < 33) { sender.Adapt(false, others + second, now); second = 0; }
            }
            return total / 20.0 + others;
        }

        public static void TestUsesWhatTheRestLeavesOfTheLink()
        {
            foreach (int others in new[] { 2500, 4000, 6000 })
            {
                double all = LinkUse(others);
                Assert.True(all > ChangedFrameSender.LinkBytesPerSecond * 0.85 && all < ChangedFrameSender.LinkBytesPerSecond * 1.1, $"next to {others}: {all}");
            }
        }
    }
}
