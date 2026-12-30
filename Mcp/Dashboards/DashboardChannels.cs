using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    /// <summary>One value a dashboard can read.</summary>
    internal sealed class DashboardChannel
    {
        public string Url = "";
        public string Meaning = "";
        public string Range = "";
        public string Type = "";
        /// <summary>How often it is sent, in ms; 0 for the screen's own values.</summary>
        public int EveryMs;
        /// <summary>What AZOM feeds it with; empty when nothing until the user or the model maps it.</summary>
        public string Source = "";
        public bool FromScreen;

        /// <summary>Without the common beginning.</summary>
        public string Short => Url.StartsWith(DashboardChannels.Game, StringComparison.Ordinal) ? Url.Substring(DashboardChannels.Game.Length) : Url;
    }

    /// <summary>The channels of Data/Telemetry.json, and the few the screen fills in itself. Host-free.</summary>
    internal static class DashboardChannels
    {
        internal const string Game = "v1/gameData/";

        // Studio's preset list; the wheel supplies these, AZOM never sends them.
        private static readonly (string Name, string Meaning)[] s_own =
        {
            ("TimeStamp", "Running time of the screen in milliseconds, for blinking and animation"),
            ("SteeringRotateAngle", "Steering wheel angle"),
            ("CurrentTorque", "Wheelbase torque"),
            ("Year", "Date: year"), ("Month", "Date: month"), ("Day", "Date: day"),
            ("Hour", "Clock: hour"), ("Minute", "Clock: minute"), ("Second", "Clock: second"),
        };

        private static readonly Lazy<Dictionary<string, DashboardChannel>> s_all = new Lazy<Dictionary<string, DashboardChannel>>(Load);

        internal static IReadOnlyCollection<DashboardChannel> All => s_all.Value.Values;

        internal static DashboardChannel? Find(string url) => s_all.Value.TryGetValue(url, out var c) ? c : null;

        /// <summary>Every word has to be in the name or the meaning. Names first, then the fed ones.</summary>
        internal static List<DashboardChannel> Search(string words)
        {
            var parts = words.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
            bool In(string text, string word) => text.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0;
            return All.Where(c => parts.All(w => In(c.Url, w) || In(c.Meaning, w)))
                .OrderBy(c => parts.All(w => In(c.Url, w)) ? 0 : 1).ThenBy(c => c.Source.Length > 0 || c.FromScreen ? 0 : 1).ThenBy(c => c.Url.Length).ToList();
        }

        /// <summary>Names that look like a wrong one, for the error message.</summary>
        internal static IEnumerable<string> Near(string url)
        {
            string name = url.Substring(url.LastIndexOf('/') + 1);
            return All.Select(c => (c.Url, D: Distance(c.Url.Substring(c.Url.LastIndexOf('/') + 1).ToLowerInvariant(), name.ToLowerInvariant())))
                .Where(x => x.D <= Math.Max(2, name.Length / 3)).OrderBy(x => x.D).Take(4).Select(x => x.Url);
        }

        private static int Distance(string a, string b)
        {
            var row = Enumerable.Range(0, b.Length + 1).ToArray();
            for (int i = 1; i <= a.Length; i++)
            {
                int diagonal = row[0];
                row[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int next = Math.Min(Math.Min(row[j], row[j - 1]) + 1, diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                    diagonal = row[j];
                    row[j] = next;
                }
            }
            return row[b.Length];
        }

        private static Dictionary<string, DashboardChannel> Load()
        {
            var result = new Dictionary<string, DashboardChannel>(StringComparer.Ordinal);
            using var stream = typeof(DashboardChannels).Assembly.GetManifestResourceStream("Azom.Data.Telemetry.json")
                ?? throw new InvalidOperationException("Telemetry.json isn't embedded");
            using var reader = new StreamReader(stream);
            string En(JToken? t) => ((string?)(t is JObject o ? o["en_US"] : t) ?? "").Trim();
            foreach (var s in (JArray)JObject.Parse(reader.ReadToEnd())["sectors"]!)
            {
                string url = (string?)s["url"] ?? "", source = (string?)s["simhub_property"] ?? "";
                if (url.Length == 0) continue;
                result[url] = new DashboardChannel
                {
                    Url = url, Meaning = En(s["descs"]), Range = En(s["range"]), Type = (string?)s["data_type"] ?? "",
                    EveryMs = (int?)s["package_level"] ?? 0, Source = source,
                };
            }
            foreach (var (name, meaning) in s_own)
                result["v1/preset/" + name] = new DashboardChannel { Url = "v1/preset/" + name, Meaning = meaning, Type = "float", FromScreen = true };
            // The name factory dashboards use for the same clock.
            result["__timeStamp"] = new DashboardChannel { Url = "__timeStamp", Meaning = "Same as v1/preset/TimeStamp", Type = "float", FromScreen = true };
            return result;
        }
    }
}
