using System.IO;
using System.Linq;
using System.Text;
using Azom.Telemetry.Frames;
using Azom.Telemetry.Sessions;
using Newtonsoft.Json.Linq;

namespace UnitTests
{
    /// <summary>What the wheel announces about its dashboard's channels.</summary>
    internal static class ChannelCatalogTests
    {
        public static void TestShorthandGivesKnownChannels()
        {
            using var reader = new StreamReader(typeof(ChannelCatalogParser).Assembly.GetManifestResourceStream("Azom.Data.Telemetry.json")!);
            var known = ((JContainer)JToken.Parse(reader.ReadToEnd())).DescendantsAndSelf().OfType<JProperty>()
                .Where(p => p.Name == "url").Select(p => (string)p.Value!).ToHashSet();
            var names = new[] { "FL", "FR", "RL", "RR" }
                .SelectMany(c => new[] { "\\t{" + c + "}&unit=F", "\\t{" + c + "I}&unit=F", "\\t{" + c + "M}&unit=F", "\\t{" + c + "O}&unit=F", "\\b{" + c + "}", "TyreDirt{" + c + "}" })
                .Concat(new[] { "Min", "Max", "Avg" }.SelectMany(k => new[] { "{TT}" + k, "{TT}" + k + "&F" }))
                .Concat(new[] { "\\PFL&kpa", "Rpm" });
            foreach (var name in names)
            {
                string url = "v1/gameData/" + ChannelCatalogParser.ExpandShorthand(name);
                Assert.True(known.Contains(url), name + " gives " + url);
            }
            Assert.Equal("TyreTempRearLeftOuter&unit=F", ChannelCatalogParser.ExpandShorthand("\\t{RLO}&unit=F"), "outer");
        }

        public static void TestSwitchLeavesOnlyTheNewDashboard()
        {
            var wheel = new Wheel();
            wheel.Send(Name(1, "Gear"), Name(2, "Rpm"), Name(3, "SpeedKmh"), End(3));
            Assert.Equal("Gear,Rpm,SpeedKmh", wheel.Live, "first dashboard");

            wheel.Send(Free(2), Free(1), End(5));
            Assert.Equal(",,SpeedKmh", wheel.Live, "some channels removed");
            wheel.Send(Free(3), End(6));
            Assert.Equal("", wheel.Live, "all removed");
            Assert.True(wheel.Parser.HasAnnounced && wheel.Parser.HasNoChannels, "still a wheel with a catalog");

            wheel.Send(Name(1, "Rpm"));
            Assert.Equal("", wheel.Live, "waits for the END marker");
            Assert.Equal(1, wheel.Parser.FindIdxByUrl("v1/gameData/Rpm"), "known before it");
            wheel.Send(Name(2, "FuelLevel"), End(8), End(8));
            Assert.Equal("Rpm,FuelLevel", wheel.Live, "second dashboard");
            Assert.True(!wheel.Parser.HasNoChannels, "has channels again");
            Assert.Equal(-1, wheel.Parser.FindIdxByUrl("v1/gameData/Gear"), "channel of the first one");
        }

        public static void TestReopenedSessionReplacesTheChannels()
        {
            var wheel = new Wheel();
            wheel.Send(Name(1, "Gear"), Name(2, "Rpm"), Name(3, "SpeedKmh"), End(90));
            wheel.Parser.ClearBuffer();
            wheel.Parser.BeginCatalogEpoch();
            Assert.Equal("Gear,Rpm,SpeedKmh", wheel.Live, "kept until the wheel names them again");
            wheel.Send(Name(1, "Rpm"), End(1));
            wheel.Send(Name(2, "FuelLevel"), End(2));
            Assert.Equal("Rpm,FuelLevel", wheel.Live, "after it did");
        }

        public static void TestLogRecordsDontRemoveChannels()
        {
            var wheel = new Wheel();
            wheel.Send(Name(1, "Gear"), Name(2, "Rpm"), End(2));
            byte[] log = SessionPropertyPushBuilder.WrapFfRecord(new byte[] { 14, 0, 0, 0 }.Concat(Free(1)).Concat(End(9)).Concat(new byte[40]).ToArray());
            wheel.Send(log.Take(30).ToArray());
            Assert.Equal("Gear,Rpm", wheel.Live, "log record half there");
            wheel.Send(log.Skip(30).ToArray());
            Assert.Equal(0, wheel.Parser.BufferLength, "bytes kept after it");
            wheel.Send(Free(2), End(3));
            Assert.Equal("Gear", wheel.Live, "catalog goes on after it");
        }

        private sealed class Wheel
        {
            public readonly ChannelCatalogParser Parser = new ChannelCatalogParser();
            private int _seq = 5;
            public string Live => string.Join(",", Parser.LiveCatalog!.Select(u => u.Replace("v1/gameData/", "")));

            public void Send(params byte[][] records)
            {
                byte[] bytes = records.SelectMany(r => r).ToArray();
                Parser.AppendChunkIfNew(1, _seq++, bytes, 0, bytes.Length);
                Parser.TryParse();
            }
        }

        private static byte[] Record(byte tag, byte[] body) => new byte[] { tag, (byte)body.Length, 0, 0, 0 }.Concat(body).ToArray();
        private static byte[] Name(byte idx, string name) => Record(4, new[] { idx }.Concat(Encoding.ASCII.GetBytes("\\1" + name)).ToArray());
        private static byte[] Free(byte idx) => Record(4, new[] { idx });
        private static byte[] End(byte count) => Record(6, new byte[] { count, 0, 0, 0 });
    }
}
