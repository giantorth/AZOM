using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Azom.Mcp;
using Azom.Settings.Catalog;
using Newtonsoft.Json.Linq;

namespace UnitTests
{
    /// <summary>Two profiles and a shared setting, behind the same types the plugin's catalog uses.</summary>
    internal sealed class McpFixture
    {
        internal sealed class Bag { public Dictionary<string, JToken?> Values = new Dictionary<string, JToken?>(); }

        public readonly Bag A = new Bag(), B = new Bag(), All = new Bag();
        public readonly List<string> Live = new List<string>();
        public readonly SettingsChangeLog Log = new SettingsChangeLog();
        public int Saves, Applies;
        public string Scope = "x";
        public string? Missing;
        public CatalogProfileList Main = null!, Shared = null!;

        public McpFixture()
        {
            var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
            Main = new CatalogProfileList
            {
                Id = "main", Title = "main",
                Profiles = () => new[]
                {
                    new CatalogProfile { Id = ids[0], Name = "Road", Active = true, Target = A },
                    new CatalogProfile { Id = ids[1], Name = "Rally", Target = B },
                },
            };
            Shared = new CatalogProfileList
            {
                Id = "shared", Title = "every profile", IsProfiled = false,
                Profiles = () => new[] { new CatalogProfile { Active = true, Target = All } },
            };
        }

        public SettingsChanger Changer()
        {
            CatalogSetting S(string id, CatalogValue value, CatalogProfileList? list = null, bool clear = true) => new CatalogSetting
            {
                Id = id, Value = value, HeldBy = () => list ?? Main, Scope = Scope, Unavailable = () => Missing,
                Get = p => ((Bag)p).Values.TryGetValue(id, out var v) ? v : null,
                Set = (p, raw, live) => { ((Bag)p).Values[id] = raw; if (live) Live.Add(id); },
                Clear = clear ? (p, _) => ((Bag)p).Values.Remove(id) : null,
            };
            var low = S("t.low", new NumberValue(0, 99, "%"));
            low.Conflict = (shown, _) => shown("t.low") is JToken l && shown("t.high") is JToken h && (int)l >= (int)h ? "low has to be below high" : null;
            var broken = S("t.broken", new NumberValue());
            broken.Set = (_, __, ___) => throw new InvalidOperationException("device gone");
            var list = new[]
            {
                S("t.strength", new NumberValue(0, 100, "%") { ToShown = r => r / 10, ToRaw = v => v * 10 }),
                low, S("t.high", new NumberValue(1, 100, "%")),
                S("t.mode", new ChoiceValue(("off", 0), ("on", 2))),
                S("t.bands", new ListValue(new NumberValue(0, 500), () => 3) { ItemAt = i => new NumberValue(0, i == 2 ? 100 : 500) }),
                S("t.shared", ToggleValue.Bool(), Shared, clear: false), broken,
            };
            foreach (var s in list.Take(3)) s.Applied = _applied ??= () => Applies++;
            return new SettingsChanger(list, Log, () => Saves++);
        }
        private Action? _applied;
    }

    public static class McpSettingsTests
    {
        private static JObject Json(string s) => JObject.Parse(s);

        private static string Fails(Action act)
        {
            try { act(); }
            catch (McpToolException ex) { return ex.Message; }
            throw new Exception("expected a McpToolException");
        }

        public static void TestNumbers()
        {
            var n = new NumberValue(0, 1000, " ms", 50);
            Assert.Equal(150L, (long)n.Read(new JValue(140)), "on the step");
            foreach (var bad in new[] { "-1", "1001", "\"5\"", "true", "null", "[1]", "1e400" })
                Assert.True(Fails(() => n.Read(JToken.Parse(bad))).Length > 0, bad);
            var tenths = new NumberValue(3.8, 49.7, " mm", 0.1) { WholeRaw = false };
            Assert.Equal(12.3, (double)tenths.Read(new JValue(12.3)), "tenth");
            Assert.Equal(49.7, (double)tenths.Read(new JValue(49.7)), "end of the range");
            Assert.Equal("12.3", tenths.Show(new JValue(12.300000190734863f)).ToString(Newtonsoft.Json.Formatting.None), "float noise");
            var scaled = new NumberValue(0, 100, "%") { ToShown = r => r / 2.55, ToRaw = v => v * 2.55 };
            for (int i = 0; i <= 100; i++)
                Assert.Equal((long)i, (long)scaled.Show(scaled.Read(new JValue(i))), "scaled " + i);
        }

        public static void TestOtherValues()
        {
            var c = new ChoiceValue(("off", 0), ("on", 2));
            Assert.Equal(2L, (long)c.Read("ON"), "choice");
            Assert.True(Fails(() => c.Read("maybe")).Contains("\"off\", \"on\""), "choices named");
            Assert.True(((string)c.Show(new JValue(7))!).Contains("unknown"), "unknown raw");
            var colour = new ColorValue();
            Assert.Equal("#0A0B0C", (string?)colour.Show(colour.Read("#0a0b0c")), "colour");
            foreach (var bad in new[] { "red", "#FFF", "#GG0000", "+12345", "# 12345" }) Fails(() => colour.Read(bad));
            Fails(() => new ToggleValue().Read(new JValue(1)));
            var list = new ListValue(new NumberValue(1, 99), () => 3) { Ascending = true, Unset = -1 };
            Fails(() => list.Read(JArray.Parse("[1,2]")));
            Fails(() => list.Read(JArray.Parse("[5,5,6]")));
            Assert.True(Fails(() => list.Read(JArray.Parse("[5,100,6]"))).Contains("entry 2"), "entry named");
            Assert.Equal("[5,null,null]", list.Show(JArray.Parse("[5,-1]")).ToString(Newtonsoft.Json.Formatting.None), "short and unset");
            var bands = new ListValue(new NumberValue(0, 500, "%"), () => 3) { Unset = -1000 };
            var partly = JArray.Parse("[206,-1000,244]");
            Assert.Equal("[206,null,244]", bands.Show(partly).ToString(Newtonsoft.Json.Formatting.None), "unset band");
            Assert.True(JToken.DeepEquals(partly, bands.Read(bands.Show(partly))), "unset band kept when written back");
            Fails(() => new TextValue { MaxLength = 3 }.Read("abcd"));
            Fails(() => new TextValue().Read("a\nb"));
        }

        public static void TestFieldGroups()
        {
            var group = new FieldsValue(("on", ToggleValue.Bool()), ("rate", new NumberValue(0, 20, " Hz")));
            Assert.Equal("{\"rate\":7}", group.Read(Json("{\"rate\": 7}")).ToString(Newtonsoft.Json.Formatting.None), "only what was given");
            Assert.Equal("{\"on\":true,\"rate\":3}", group.Show(Json("{\"on\": true, \"rate\": 3, \"hidden\": 1}")).ToString(Newtonsoft.Json.Formatting.None), "known fields only");
            Assert.True(Fails(() => group.Read(Json("{\"rat\": 7}"))).Contains("on, rate"), "names the fields");
            Assert.True(Fails(() => group.Read(Json("{\"rate\": 21}"))).Contains("\"rate\" goes from 0 to 20 Hz"), "a field's own range");
            Assert.True(Fails(() => group.Read(Json("{}"))).Contains("one or more"), "empty");
            Assert.Equal(0.621, (double)new NumberValue(-1e6, 1e6, "", 1e-6) { WholeRaw = false }.Read(0.621), "small steps keep their decimals");
        }

        public static void TestStalkActions()
        {
            var action = new StalkActionValue();
            foreach (var text in new[] { "none", "tap K", "hold Minus", "latch J", "release latched", "indicator left", "indicator cancel", "wiper stage 3", "wiper swipe", "light stage 0" })
                Assert.Equal(text, (string)action.Show(action.Read(text))!, text);
            Assert.Equal("tap K", (string)action.Show(action.Read("TAP k"))!, "any case");
            Assert.True(StalkActionValue.Action(action.Read("none")) == null, "none is no action");
            foreach (var bad in new[] { "tap", "tap Nope", "wiper stage", "wiper stage x", "honk", "none K" }) Fails(() => action.Read(bad));
            Assert.Equal("sc:19", (string)new KeyValue().Read("p")!, "stored as the capture box does");
            Assert.Equal("P", (string)new KeyValue().Show("sc:19")!, "shown by name");
            Assert.Equal("sc:7E", (string)new KeyValue().Show("sc:7E")!, "a key without a name");
        }

        /// <summary>A setting others depend on is written first, whatever the call's order.</summary>
        public static void TestWritesFollowTheCatalog()
        {
            var f = new McpFixture();
            f.Changer().Change(null, Json("{\"t.mode\": \"on\", \"t.high\": 80, \"t.low\": 10}"), false);
            Assert.Equal("t.low t.high t.mode", string.Join(" ", f.Live), "order");
        }

        public static void TestChangeAndUndo()
        {
            var f = new McpFixture();
            f.A.Values["t.strength"] = new JValue(500L);
            var r = f.Changer().Change(null, Json("{\"t.strength\":60,\"t.mode\":\"on\",\"t.shared\":true}"), false);
            Assert.Equal(3, r["changed"]!.Count(), "changed");
            Assert.Equal((50, 60, "Road"), ((int)r["changed"]![0]!["from"]!, (int)r["changed"]![0]!["to"]!, (string)r["changed"]![0]!["profile"]!), "diff");
            Assert.Equal("every profile", (string?)r["changed"]![2]!["applies_to"], "shared");
            Assert.Equal(600L, (long)f.A.Values["t.strength"]!, "raw");
            Assert.Equal((1, 1, 3), (f.Saves, f.Applies, f.Live.Count), "saved, applied once, live");

            r = f.Changer().Undo((string)r["undo_id"]!);
            Assert.Equal(500L, (long)f.A.Values["t.strength"]!, "restored");
            Assert.True(!f.A.Values.ContainsKey("t.mode"), "back to no value");
            Assert.Equal("t.shared", (string?)r["not_undone"]![0]!["setting"], "no value to go back to");

            r = f.Changer().Undo((string)r["undo_id"]!);
            Assert.Equal((600L, 2L), ((long)f.A.Values["t.strength"]!, (long)f.A.Values["t.mode"]!), "undo undone");
        }

        public static void TestNothingWritten()
        {
            var f = new McpFixture();
            f.A.Values["t.strength"] = new JValue(504L);
            var r = f.Changer().Change(null, Json("{\"t.strength\":60}"), true);
            Assert.Equal(1, r["would_change"]!.Count(), "preview");
            r = f.Changer().Change(null, Json("{\"t.strength\":50}"), false);
            Assert.Equal("t.strength", (string?)r["already_set"]![0], "same as shown");
            Assert.True(r["undo_id"] == null, "nothing to undo");
            string why = Fails(() => f.Changer().Change(null, Json("{\"t.strength\":10,\"t.mode\":\"x\",\"t.strenght\":1}"), false));
            Assert.True(why.StartsWith("Nothing was changed.") && why.Contains("t.mode is one of") && why.Contains("'t.strenght'"), why);
            f.Missing = "it isn't connected.";
            Assert.True(Fails(() => f.Changer().Change(null, Json("{\"t.strength\":10}"), false)).Contains("isn't connected"), "unavailable");
            Assert.Equal((504L, 0, 0), ((long)f.A.Values["t.strength"]!, f.Saves, f.Live.Count), "untouched");
        }

        public static void TestOtherProfileIsOnlyStored()
        {
            var f = new McpFixture();
            var r = f.Changer().Change("rally", Json("{\"t.strength\":10}"), false);
            Assert.Equal(false, (bool)r["changed"]![0]!["in_use"]!, "not in use");
            Assert.Equal((100L, 0, 0, 1), ((long)f.B.Values["t.strength"]!, f.Live.Count, f.Applies, f.Saves), "stored only");
            Assert.True(!f.A.Values.ContainsKey("t.strength"), "the one in use is left alone");
            Assert.True(Fails(() => f.Changer().Change("Drift", Json("{\"t.strength\":10}"), false)).Contains("Road, Rally"), "names listed");
        }

        public static void TestConflictsSeeTheWholeCall()
        {
            var f = new McpFixture();
            f.A.Values["t.low"] = new JValue(10L);
            f.A.Values["t.high"] = new JValue(20L);
            Assert.True(Fails(() => f.Changer().Change(null, Json("{\"t.low\":30}"), false)).Contains("below"), "against the stored one");
            f.Changer().Change(null, Json("{\"t.low\":30,\"t.high\":40}"), false);
            Assert.Equal((30L, 40L), ((long)f.A.Values["t.low"]!, (long)f.A.Values["t.high"]!), "both moved");
        }

        public static void TestPerEntryLimits()
        {
            var f = new McpFixture();
            f.Changer().Change(null, Json("{\"t.bands\":[500,0,100]}"), false);
            Assert.True(Fails(() => f.Changer().Change(null, Json("{\"t.bands\":[1,1,101]}"), false)).Contains("entry 3"), "last band");
        }

        public static void TestUndoOfAnotherDevice()
        {
            var f = new McpFixture();
            var id = (string)f.Changer().Change(null, Json("{\"t.strength\":10}"), false)["undo_id"]!;
            f.Scope = "y";
            var r = f.Changer().Undo(id);
            Assert.True(((string)r["not_undone"]![0]!["why"]!).Contains("another device"), "refused");
            Assert.Equal(100L, (long)f.A.Values["t.strength"]!, "left alone");
            Fails(() => f.Changer().Undo("c999"));
        }

        public static void TestFailedWriteIsReported()
        {
            var f = new McpFixture();
            var r = f.Changer().Change(null, Json("{\"t.broken\":1,\"t.mode\":\"on\"}"), false);
            Assert.Equal("device gone", (string?)r["failed"]![0]!["error"], "reported");
            Assert.Equal(2L, (long)f.A.Values["t.mode"]!, "the rest went through");
        }

        // ===== Guides =====

        private static string Repo([CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "../.."));

        public static void TestGuides()
        {
            foreach (var t in McpGuides.Topics)
            {
                Assert.True(McpGuides.Text(t.Topic).StartsWith("# "), t.Topic);
                foreach (var slug in t.Slugs) Assert.True(McpGuides.Online.Any(g => g.Slug == slug), slug);
            }
            Assert.True(Fails(() => McpGuides.Text("nope")).Contains("troubleshooting"), "topics named");
        }

        public static void TestOnlineGuidesMatchReadme()
        {
            var readme = Regex.Matches(File.ReadAllText(Path.Combine(Repo(), "README.md")), Regex.Escape(McpGuides.OnlineIndex) + "([a-z0-9-]+)/")
                .Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x);
            Assert.Equal(string.Join(" ", readme), string.Join(" ", McpGuides.Online.Select(g => g.Slug).OrderBy(x => x)), "slugs");
        }

        /// <summary>A guide naming a setting that was renamed would send the model looking for it.</summary>
        public static void TestGuidesNameRealSettings()
        {
            string code = string.Concat(Directory.GetFiles(Path.Combine(Repo(), "Settings/Catalog"), "*.cs").Select(File.ReadAllText));
            var table = Regex.Match(code, @"Areas =\s*\{(.*?)\n        \};", RegexOptions.Singleline).Groups[1].Value;
            var areas = Regex.Matches(table, "\\(\"([a-z0-9_]+)\"").Select(m => m.Groups[1].Value).ToHashSet();
            Assert.Equal(19, areas.Count, "areas");
            foreach (var g in McpGuides.Online) foreach (var a in g.Areas) Assert.True(areas.Contains(a), a);
            foreach (var t in McpGuides.Topics)
                foreach (Match m in Regex.Matches(McpGuides.Text(t.Topic), @"`([a-z0-9_]+)\.([a-z0-9_]+)`"))
                {
                    string area = m.Groups[1].Value, name = m.Groups[2].Value;
                    Assert.True(areas.Contains(area), $"{t.Topic}: {m.Value}");
                    // Pedal and effect names are put together from parts.
                    if (area == "mbooster") name = name.Substring(name.IndexOf('_') + 1);
                    Assert.True(code.Contains($"\"{name}\"") || code.Contains($"\"{area}.{name}\"") || code.Contains($"area + \".{name}\"")
                        || name.Split('_') is var p && p.Length > 1 && code.Contains($"\"{p[0]}\"") && code.Contains($"\"{string.Join("_", p.Skip(1))}\""),
                        $"{t.Topic}: {m.Value}");
                }
        }
    }
}
