using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Azom.Mcp;
using Newtonsoft.Json.Linq;

namespace UnitTests
{
    public static class McpDashboardTests
    {
        private static DashboardDocument New() => DashboardDocument.Create("Test", 780, 248, null);
        private static DashboardDocument None(string _) => throw new McpToolException("no other");

        private static (List<int> Added, List<int> Changed) Edit(DashboardDocument d, string changes, Func<string, DashboardDocument>? open = null)
            => d.Edit(JArray.Parse(changes), open ?? None);

        private static string Fails(DashboardDocument d, string changes)
        {
            string before = d.Text();
            try { Edit(d, changes); }
            catch (McpToolException ex)
            {
                Assert.Equal(before, d.Text(), "nothing changed");
                return ex.Message;
            }
            throw new Exception("accepted: " + changes);
        }

        public static void TestCreate()
        {
            var d = DashboardDocument.Parse(New().Text());
            Assert.Equal((780, 248, 1), (d.Width, d.Height, d.Pages.Count()), "canvas and page");
            Assert.Equal(1, DashboardDocument.Id(d.Pages.First()), "page id");
        }

        public static void TestAddReadsBackAsWritten()
        {
            var d = New();
            var spec = JObject.Parse(@"{""type"":""Text"",""name"":""Gear"",""x"":10,""y"":20,""w"":200,""h"":180,""text"":""N"",""size"":150,""weight"":700,
                ""color"":""#FFE04C"",""align"":""right"",""border"":2,""border_color"":""#FFFFFF"",""radius"":8,
                ""bind"":{""text"":{""value"":""v1/gameData/Gear"",""format"":""gear""},""color"":""Telemetry.get(\""v1/gameData/Rpm\"").value > 7000 ? '#FF0000' : '#FFFFFF'""}}");
            var (added, _) = d.Edit(new JArray(new JObject { ["do"] = "add", ["in"] = 1, ["elements"] = new JArray(spec) }), None);
            var node = d.Find(added.Single());
            Assert.Equal("Telemetry.get(\"v1/gameData/Gear\").value", (string?)node["binding"]!["text.text"]!["methods"]![0], "channel wrapped");
            Assert.Equal("AlignRight", (string?)node["text"]!["horizontalAlignment"], "word");
            Assert.Equal("SOLID", (string?)node["text"]!["fontColor"]!["type"], "colour");
            Assert.True(new[] { "allBorders", "bordersTop", "bordersLeft" }.All(b => (int)node["borderStyle"]![b]! == 2), "all borders");
            var read = DashboardDocument.Read(node, true);
            read.Remove("id");
            Assert.True(JToken.DeepEquals(Sorted(spec), Sorted(read)), "read back: " + read);
        }

        private static JToken Sorted(JToken t) => t is JObject o ? new JObject(o.Properties().OrderBy(p => p.Name).Select(p => new JProperty(p.Name, Sorted(p.Value)))) : t;

        public static void TestEveryTypeReadsAsDefault()
        {
            foreach (var type in DashboardElements.Types.Where(t => t != "Screen"))
            {
                var d = New();
                var (added, _) = Edit(d, $"[{{\"do\":\"add\",\"in\":1,\"elements\":[{{\"type\":\"{type}\"{(type == "Layer" ? "" : ",\"x\":1,\"y\":2,\"w\":30,\"h\":40")}}}]}}]");
                var read = DashboardDocument.Read(d.Find(added.Single()), true);
                Assert.Equal(type == "Layer" ? "id,name,type" : "h,id,name,type,w,x,y", string.Join(",", read.Properties().Select(p => p.Name).OrderBy(x => x)), type);
            }
        }

        public static void TestOrderMoveCopyRemove()
        {
            var d = New();
            var (added, _) = Edit(d, @"[{""do"":""add"",""in"":1,""elements"":[{""type"":""Rectangle"",""name"":""a"",""x"":0,""y"":0,""w"":9,""h"":9},
                {""type"":""Layer"",""name"":""l"",""children"":[{""type"":""Rectangle"",""name"":""b"",""x"":0,""y"":0,""w"":9,""h"":9}]}]}]");
            int a = added[0], layer = added[1], b = added[2];
            Edit(d, $"[{{\"do\":\"move\",\"ids\":[{a}],\"in\":{layer},\"before\":{b}}}]");
            Assert.Equal($"{a},{b}", string.Join(",", DashboardDocument.Children(d.Find(layer)).Select(DashboardDocument.Id)), "moved under b");
            var (copied, _) = Edit(d, $"[{{\"do\":\"copy\",\"ids\":[{layer}],\"to\":{{\"name\":\"l2\"}}}}]");
            Assert.Equal(3, copied.Count, "copied with children");
            Assert.Equal(d.Count, DashboardDocument.Tree(d.Root).Select(DashboardDocument.Id).Distinct().Count(), "unique ids");
            Edit(d, "[{\"do\":\"copy\",\"ids\":[1]}]");
            Assert.Equal(2, d.Pages.Count(), "page copied");
            var other = New();
            Edit(other, $"[{{\"do\":\"copy\",\"ids\":[{layer}],\"from\":\"x\",\"in\":1}}]", _ => d);
            Assert.Equal(5, other.Count, "copied from another");
            Edit(d, $"[{{\"do\":\"remove\",\"ids\":[{layer}]}}]");
            Assert.True(DashboardDocument.Tree(d.Root).All(n => DashboardDocument.Id(n) != a), "removed with children");
            Assert.True(Fails(d, $"[{{\"do\":\"remove\",\"ids\":[{a}]}}]").Contains("no element"), "gone");
            Assert.True(Fails(d, $"[{{\"do\":\"move\",\"ids\":[{copied[0]}],\"in\":{copied[0]}}}]").Contains("itself"), "into itself");
            Assert.True(Fails(other, "[{\"do\":\"remove\",\"ids\":[1]}]").Contains("needs a page"), "last page");
        }

        public static void TestSetAndUnbind()
        {
            var d = New();
            int id = Edit(d, @"[{""do"":""add"",""in"":1,""elements"":[{""type"":""LinearGauge"",""x"":0,""y"":0,""w"":100,""h"":9,""max"":1,""grows"":""up"",""bind"":{""value"":""v1/gameData/Throttle""}}]}]").Added[0];
            Edit(d, $"[{{\"do\":\"set\",\"ids\":[{id}],\"to\":{{\"grows\":\"left\",\"linearGauge.alternateStyle.gaugeColor\":\"#FF0000\",\"bind\":{{\"value\":null,\"visible\":\"v1/gameData/PitLimiter\"}}}}}}]");
            var read = DashboardDocument.Read(d.Find(id), true);
            Assert.Equal("left", (string?)read["grows"], "direction");
            Assert.Equal("#FF0000", (string?)read["linearGauge.alternateStyle.gaugeColor"], "full path");
            Assert.Equal("{\"visible\":\"v1/gameData/PitLimiter\"}", read["bind"]!.ToString(Newtonsoft.Json.Formatting.None), "binding");
        }

        public static void TestRefusals()
        {
            var d = New();
            string Text(string more) => $"[{{\"do\":\"add\",\"in\":1,\"elements\":[{{\"type\":\"Text\",\"x\":0,\"y\":0,\"w\":100,\"h\":40{more}}}]}}]";
            string Bound(string js) => Text(",\"bind\":{\"text\":" + new JValue(js).ToString(Newtonsoft.Json.Formatting.None) + "}");
            foreach (var (changes, says) in new[]
            {
                (Text(",\"colour\":\"#FFFFFF\""), "isn't a property of Text"), (Text(",\"color\":\"red\""), "needs a colour"), (Text(",\"font\":\"Arial\""), "is one of: "),
                (Text(",\"size\":\"big\""), "needs a number"), (Text(",\"align\":\"middle\""), "left, center, right"), (Text(",\"children\":[{\"type\":\"Text\"}]"), "has no children"),
                (Bound("v1/gameData/Speedkmh"), "v1/gameData/SpeedKmh"), (Bound("Telemetry.get('v1/gameData/Nope').value"), "isn't a channel"),
                (Bound("var a = 1; return a;"), "wrap statements"), (Bound("(1 + 2"), "missing ')'"), (Bound("1 + 2)"), "too many"), (Bound("'a"), "isn't closed"),
                (Bound("Telemetry.get('v1/gameData/Rpm')?.value"), "?."), (Bound("// speed\n1"), "comment"),
                ("[{\"do\":\"add\",\"in\":99,\"elements\":[{\"type\":\"Layer\"}]}]", "no element 99"), ("[{\"do\":\"paint\"}]", "do is one of"),
                ("[{\"do\":\"add\",\"in\":1,\"elements\":[{\"type\":\"Button\"}]}]", "can't be added"), ("[{\"do\":\"set\",\"ids\":[0],\"to\":{\"x\":1}}]", "dashboard itself"),
                ("[{\"do\":\"add\",\"in\":1,\"elements\":[{\"type\":\"Text\",\"x\":0}]}]", "needs y"),
            })
                Assert.True(Fails(d, changes).Contains(says), $"{changes}: {Fails(d, changes)}");
            string many = "[{\"do\":\"add\",\"in\":1,\"elements\":[" + string.Join(",", Enumerable.Repeat("{\"type\":\"Layer\"}", 820)) + "]}]";
            Assert.True(Fails(d, many).Contains("817"), "too many");
        }

        public static void TestExpressionsAccepted()
        {
            var d = New();
            foreach (var js in new[] { "(() => {\n  // it's fine\n  var a = Telemetry.get(\"v1/gameData/Rpm\").value;\n  return a > 1 ? 'x)' : `y${a}`;\n})()",
                "String(Telemetry.get('v1/gameData/Rpm').value).replace(/[\"(]/g, '')", "_result > 0 ? .5 : 1", "Telemetry.get(\"v1/preset/TimeStamp\").value % 500 < 250" })
                d.Edit(new JArray(new JObject { ["do"] = "add", ["in"] = 1, ["elements"] = new JArray(new JObject
                    { ["type"] = "Text", ["x"] = 0, ["y"] = 0, ["w"] = 90, ["h"] = 40, ["bind"] = new JObject { ["text"] = js } }) }), None);
        }

        public static void TestWarnings()
        {
            var d = New();
            Edit(d, @"[{""do"":""add"",""in"":1,""elements"":[{""type"":""Text"",""name"":""lap"",""x"":0,""y"":0,""w"":60,""h"":40,""text"":""00:00.000""},
                {""type"":""Text"",""name"":""fits"",""x"":0,""y"":50,""w"":200,""h"":40,""text"":""00:00.000""},{""type"":""Rectangle"",""name"":""off"",""x"":800,""y"":0,""w"":10,""h"":10}]}]");
            var w = DashboardCheck.Run(d, null, false);
            Assert.Equal(2, w.Count, string.Join("\n", w));
            Assert.True(w[0].Contains("cut off") && w[1].Contains("outside"), string.Join("\n", w));
            Edit(d, @"[{""do"":""add"",""in"":1,""elements"":[{""type"":""Layer""},{""type"":""Layer"",""visible"":false}]}]");
            Assert.Equal(3, DashboardCheck.Run(d, null, false).Count, "hidden layer");
        }

        public static void TestPictures()
        {
            const string dot = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
            static string Says(Action a)
            {
                try { a(); }
                catch (McpToolException ex) { return ex.Message; }
                return "";
            }
            var p = DashboardPicture.FromBase64("data:image/png;base64," + dot);
            Assert.Equal((1, 1), (p.Width, p.Height), "png size");
            Assert.True(DashboardElements.Image.IsMatch(p.Src) && p.Src.EndsWith(".png"), p.Src);
            Assert.True(p.CheckSize(780, 248) == null, "fits");

            var bytes = Convert.FromBase64String(dot);
            Assert.True(Says(() => DashboardPicture.Read(bytes.Take(bytes.Length - 12).ToArray())).Contains("not complete"), "cut off");
            bytes[45] ^= 1;
            Assert.True(Says(() => DashboardPicture.Read(bytes)).Contains("damaged"), "damaged");
            Assert.True(Says(() => DashboardPicture.FromBase64("?")).Contains("base64"), "base64");
            Assert.True(Says(() => DashboardPicture.Read(new byte[] { 0x4D, 0x5A, 0, 0 })).Contains("PNG or a JPEG"), "other type");

            static byte[] Jpeg(int w, int h) => new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 4, 1, 2, 0xFF, 0xC2, 0, 8, 8, (byte)(h >> 8), (byte)h, (byte)(w >> 8), (byte)w, 0, 0xFF, 0xD9 };
            var j = DashboardPicture.Read(Jpeg(2340, 744));
            Assert.Equal((2340, 744), (j.Width, j.Height), "jpeg size");
            Assert.True(j.CheckSize(780, 248)!.Contains("only costs memory"), "larger than the dashboard");
            Assert.True(Says(() => DashboardPicture.Read(Jpeg(2341, 744)).CheckSize(780, 248)).Contains("Nothing was added"), "too large");
        }

        public static void TestPictureFolders()
        {
            string root = Path.Combine(Path.GetTempPath(), "dashes"), sub = Path.Combine(root, "A", "Resource");
            var folders = new[] { Path.Combine(Path.GetTempPath(), "other"), root + Path.DirectorySeparatorChar };
            Assert.True(DashboardPicture.IsIn(Path.Combine(root, "a.png"), folders), "in it");
            Assert.True(DashboardPicture.IsIn(Path.Combine(sub, "a.png"), folders), "below");
            Assert.True(DashboardPicture.IsIn(Path.Combine(sub, "..", "a.png"), folders), "up, but still in it");
            Assert.True(!DashboardPicture.IsIn(Path.Combine(root, "..", "a.png"), folders), "up and out");
            Assert.True(!DashboardPicture.IsIn(root + "2" + Path.DirectorySeparatorChar + "a.png", folders), "same start");
            Assert.True(!DashboardPicture.IsIn(Path.Combine(root, "a.png"), new string[0]), "no folders");
        }

        public static void TestRunsOnValues()
        {
            var d = New();
            JObject T(string name, string property, string js) => new JObject
            {
                ["type"] = "Text", ["name"] = name, ["x"] = 0, ["y"] = 0, ["w"] = 90, ["h"] = 40, ["text"] = "fixed", ["bind"] = new JObject { [property] = js },
            };
            const string speed = "Telemetry.get('v1/gameData/SpeedKmh').value";
            var specs = new JArray(
                T("ok", "text", speed), T("formula", "text", "(() => { var s = " + speed + "; return `${Math.round(s)} km/h`; })()"),
                T("color", "color", speed + " > 80 ? '#FF0000' : '#FFFFFF'"), T("hidden", "visible", speed + " < 10"), T("turned", "rotation", speed + " * 2"),
                T("second", "text", "(() => { if (_data.n === undefined) { _data.n = 1; return 'first'; } return 'later'; })()"),
                T("missing", "text", "speed + 1"), T("nothing", "text", "[1][5]"), T("nan", "rotation", "Number('x')"), T("no color", "color", speed),
                T("endless", "text", "(() => { while (true) {} })()"), T("deep", "text", "(function f() { return f(); })()"),
                T("huge", "text", "new Array(4e9 - 1).fill(1).length"), T("name", "text", "Telemetry.get('v1/gameData/CarModel').value + '!'"),
                T("made up", "text", "Telemetry.get((() => 'v1/gameData/' + 'Rpm')()).value"));
            var ids = d.Edit(new JArray(new JObject { ["do"] = "add", ["in"] = 1, ["elements"] = specs }), None).Added;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var r = DashboardRun.Run(d, JObject.Parse("{\"SpeedKmh\": 88.4}"));
            Assert.True(clock.Elapsed.TotalSeconds < 5, "time limit: " + clock.Elapsed);
            JToken At(int i, string path) => d.Find(ids[i]).SelectToken(path)!;
            Assert.Equal("88.4", (string?)At(0, "text.text"), "number as text");
            Assert.Equal("88 km/h", (string?)At(1, "text.text"), "arrow function and template");
            Assert.Equal("#FF0000", (string?)At(2, "text.fontColor.color"), "colour");
            Assert.Equal(false, (bool)At(3, "general.visible"), "visible");
            Assert.True(Math.Abs((double)At(4, "effect.rotation") - 176.8) < 1e-6, "rotation");
            Assert.Equal("later", (string?)At(5, "text.text"), "_data is kept");
            Assert.Equal("fixed", (string?)At(6, "text.text"), "a failing one keeps its fixed value");
            Assert.Equal("!", (string?)At(13, "text.text"), "a text channel is empty, not 0");
            string all = string.Join("\n", r.Failing);
            Assert.Equal(7, r.Failing.Count, all);
            foreach (var says in new[] { "\"missing\" text fails: speed is not defined", "\"nothing\" text gives nothing", "\"nan\" rotation gives NaN", "\"no color\" color gives 88.4, but needs a colour",
                "\"endless\" text fails", "\"deep\" text fails", "\"huge\" text fails" })
                Assert.True(all.Contains(says), says + " in\n" + all);
            Assert.Equal("v1/gameData/CarModel,v1/gameData/Rpm", string.Join(",", r.Empty), "without a value");
            try { DashboardRun.Run(d, JObject.Parse("{\"Nope\": 1}")); }
            catch (McpToolException ex)
            {
                Assert.True(ex.Message.Contains("doesn't read 'Nope'"), ex.Message);
                return;
            }
            throw new Exception("unknown channel accepted");
        }

        public static void TestUnits()
        {
            var values = new Dictionary<string, object>
            {
                ["DataCorePlugin.GameData.TemperatureUnit"] = "Celcius", ["DataCorePlugin.GameData.TyrePressureUnit"] = "Psi", ["DataCorePlugin.GameData.FuelUnit"] = "Gallons",
                ["DataCorePlugin.GameData.SpeedLocalUnit"] = "Mph", ["DataCorePlugin.GameData.BestLapTime"] = TimeSpan.FromSeconds(80), ["DataCorePlugin.GameRawData.NavigationValues.SpeedLimit.Kph"] = 90.0,
            };
            foreach (var (name, unit) in new (string, string?)[]
            {
                ("DataCorePlugin.GameData.WaterTemperature", "°C"), ("DataCorePlugin.GameData.TyreTemperatureFrontLeftInner", "°C"), ("DataCorePlugin.GameData.TemperatureUnit", null),
                ("DataCorePlugin.GameData.TyrePressureFrontLeft", "psi"), ("DataCorePlugin.GameData.OilPressure", null), ("DataCorePlugin.GameData.Fuel", "US gallons"),
                ("DataCorePlugin.GameData.SpeedKmh", "km/h"), ("DataCorePlugin.GameData.SpeedLocal", "mph"), ("DataCorePlugin.GameData.BestLapTime", "s"), ("DataCorePlugin.GameData.Gear", null),
                ("DataCorePlugin.GameRawData.NavigationValues.SpeedLimit.Kph", "km/h"), ("DataCorePlugin.GameRawData.NavigationValues.SpeedLimit.Value", "m/s"),
                ("DataCorePlugin.GameRawData.TruckValues.CurrentValues.DashboardValues.OilPressure", "psi"),
                ("DataCorePlugin.GameRawData.TruckValues.CurrentValues.DashboardValues.WarningValues.OilPressure", null), ("[DataCorePlugin.GameData.SpeedKmh] * 2 + SpeedKmh", null),
            })
                Assert.Equal(unit, PropertyUnits.Of(name, n => values.TryGetValue(n, out var v) ? v : null), name);
        }

        public static void TestFontNames()
        {
            static byte[] U16(int v) => new[] { (byte)(v >> 8), (byte)v };
            // Family 1, style 2 and 17, typographic family 16; a Chinese family that mustn't win.
            var names = new[] { (1, 0x409, "Lato Black"), (1, 0x804, "\u62C9"), (2, 0x409, "Regular"), (16, 0x409, "Lato"), (17, 0x409, "Black") };
            var records = new List<byte>();
            var texts = new List<byte>();
            foreach (var (id, language, text) in names)
            {
                var t = System.Text.Encoding.BigEndianUnicode.GetBytes(text);
                foreach (var v in new[] { 3, 1, language, id, t.Length, texts.Count }) records.AddRange(U16(v));
                texts.AddRange(t);
            }
            var table = U16(0).Concat(U16(names.Length)).Concat(U16(6 + records.Count)).Concat(records).Concat(texts);
            var file = new byte[] { 0, 1, 0, 0 }.Concat(U16(1)).Concat(new byte[6]).Concat(System.Text.Encoding.ASCII.GetBytes("name")).Concat(new byte[4])
                .Concat(new byte[] { 0, 0, 0, 28 }).Concat(new byte[4]).Concat(table).ToArray();
            var (families, style) = FontNames.Read(file);
            Assert.Equal("Lato,Lato Black", string.Join(",", families), "families");
            Assert.Equal("Black", style, "style");
            Assert.Equal(0, FontNames.Read(file.Take(60).ToArray()).Families.Length, "cut off");
            Assert.Equal(0, FontNames.Read(new byte[0]).Families.Length, "empty");

            // FONT_DIR=Pit House's DashboardFonts: every font a screen has is found in it.
            if (!(Environment.GetEnvironmentVariable("FONT_DIR") is string dir)) return;
            var found = new HashSet<string>(Directory.GetFiles(dir).SelectMany(f => FontNames.Read(File.ReadAllBytes(f)).Families), StringComparer.OrdinalIgnoreCase);
            Assert.Equal("", string.Join(", ", DashboardElements.Fonts.Available.Where(f => !found.Contains(f))), "without a file");
        }

        public static void TestScreenLog()
        {
            const string head = "[ld-linux-aarch64.so.1]", mismatch = head + "TelemetryClient::onSenderReceive::TelemetryBitPackageError:type size not match";
            var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
            var lines = new List<(DateTime, string)>
            {
                (now, "[Thu Dec 10 03:00:00 2026]" + head + "old error"),
                (now.AddMinutes(-20), "[Thu Dec 31 03:20:00 2026]" + mismatch),
                (now, "[Thu Jan  1 00:00:05 1970]" + head + "Crash handler initialized. Log path: /tmp/crash.log"),
                (now, "[Thu Jan  1 00:00:06 1970]" + head + "[1970-01-01 00:00:06.123] [error] [TouchDiag] no usable touch device found"),
                (now, "[Thu Dec 31 03:21:37 2026]" + mismatch), (now, "[Thu Dec 31 03:21:38 2026]" + mismatch),
                (now, "[Thu Dec 31 03:21:39 2026]" + head + "[2026-12-31 03:21:39.001] [warning] MEMORY_MEDIUM: System memory usage 71.5%, Process RSS 210MB"),
                (now, "[Thu Dec 31 03:21:40 2026]" + head + "[2026-12-31 03:21:40.001] [info] Renderer: PowerVR"),
            };
            var found = DashboardScreenLog.Problems(lines, now.AddMinutes(-1));
            Assert.Equal(3, found.Count, found.ToString());
            Assert.True(((string)found[0]["means"]!).Contains("program started"), "restart");
            Assert.Equal((2, "TelemetryClient::onSenderReceive::TelemetryBitPackageError:type size not match"), ((int)found[1]["times"]!, (string)found[1]["line"]!), "grouped, without the head");
            Assert.True(((string)found[2]["means"]!).Contains("memory"), "memory");
            Assert.Equal(0, DashboardScreenLog.Problems(lines, now.AddMinutes(1)).Count, "nothing since");
        }

        /// <summary>MZDASH_DIR=folder: every real dashboard reads, and what is read can be added again.</summary>
        public static void TestRealDashboards()
        {
            string? dir = Environment.GetEnvironmentVariable("MZDASH_DIR");
            if (dir == null) return;
            int warned = 0, files = 0, elements = 0;
            foreach (var file in dir.Split(':').SelectMany(x => Directory.GetFiles(x, "*.mzdash", SearchOption.AllDirectories)))
            {
                var d = DashboardDocument.Parse(File.ReadAllText(file));
                files++;
                elements += d.Count;
                d.Overview();
                foreach (var x in DashboardRun.Run(DashboardDocument.Parse(d.Text()), new JObject()).Failing)
                    if (Environment.GetEnvironmentVariable("MZDASH_WARN") != null) Console.WriteLine($"  {Path.GetFileName(file)} {x}");
                var warnings = DashboardCheck.Run(d, null, d.Width == 480);
                warned += warnings.Count;
                if (Environment.GetEnvironmentVariable("MZDASH_WARN") != null) foreach (var x in warnings) Console.WriteLine($"  {Path.GetFileName(file)} {x}");
                foreach (var node in d.Pages.SelectMany(DashboardDocument.Children))
                {
                    var read = DashboardDocument.Read(node, true);
                    var again = DashboardDocument.Create("x", d.Width, d.Height, null);
                    try
                    {
                        int id = again.Edit(new JArray(new JObject { ["do"] = "add", ["in"] = 1, ["elements"] = new JArray(read) }), None).Added[0];
                        var second = DashboardDocument.Read(again.Find(id), true);
                        foreach (var o in new[] { read, second }.SelectMany(r => r.DescendantsAndSelf().OfType<JObject>())) o.Remove("id");
                        if (!JToken.DeepEquals(Sorted(read), Sorted(second))) Console.WriteLine($"  {Path.GetFileName(file)} differs:\n{read}\n{second}");
                    }
                    catch (McpToolException ex) { Console.WriteLine($"  {Path.GetFileName(file)}: {ex.Message.Replace("Nothing was changed.\n", "")}"); }
                }
            }
            Console.WriteLine($"  {files} files, {elements} elements, {warned} warnings");
            int pictures = 0;
            foreach (var file in dir.Split(':').SelectMany(x => Directory.GetFiles(x, "*", SearchOption.AllDirectories)).Where(f => DashboardElements.Image.IsMatch(f.Replace('\\', '/'))))
                try
                {
                    DashboardPicture.Read(File.ReadAllBytes(file));
                    pictures++;
                }
                catch (McpToolException ex) { Console.WriteLine($"  {Path.GetFileName(file)}: {ex.Message}"); }
            Console.WriteLine($"  {pictures} images");
        }
    }
}
