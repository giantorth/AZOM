using System.IO;
using System.Linq;
using Azom.Telemetry.Frames;
using Newtonsoft.Json.Linq;

namespace UnitTests
{
    /// <summary>The names the wheel shortens when it announces a dashboard's channels.</summary>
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
    }
}
