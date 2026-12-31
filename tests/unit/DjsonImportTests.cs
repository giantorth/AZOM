using System;
using System.IO;
using System.Linq;
using Azom.UI.DjsonImport;
using Jint;
using Newtonsoft.Json.Linq;

namespace UnitTests
{
    public static class DjsonImportTests
    {
        private const string Models = "SimHub.Plugins.OutputPlugins.GraphicalDash.Models.";
        // 1x1 PNG
        private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

        private static JObject Item(string type, double x, double y, double w, double h)
            => new JObject { ["$type"] = Models + type + ", SimHub.Plugins", ["Name"] = type,
                             ["Left"] = x, ["Top"] = y, ["Width"] = w, ["Height"] = h, ["BackgroundColor"] = "#FF102030" };

        private static JObject Bind(string expression)
            => new JObject { ["Formula"] = new JObject { ["Expression"] = expression }, ["Mode"] = 2 };

        /// <summary>Convert one 1694x960 screen for the 847x480 W06: scale 0.5, no offset.</summary>
        private static JObject[] Convert(params JObject[] items) => Convert(false, 960, items);

        private static JObject[] Convert(bool stretch, double baseHeight, params JObject[] items)
        {
            string dir = Path.Combine(Path.GetTempPath(), "azom-djson-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string src = Path.Combine(dir, "Dash.djson");
                File.WriteAllText(src, new JObject
                {
                    ["BaseWidth"] = 1694, ["BaseHeight"] = baseHeight,
                    ["Images"] = new JArray(new JObject { ["Name"] = "Lamp", ["Extension"] = ".png", ["Data"] = Png }),
                    ["Screens"] = new JArray(new JObject { ["Name"] = "S", ["Items"] = new JArray(items) }),
                }.ToString());
                var converter = new DjsonConverter(new ChannelResolver(new[]
                    { new ChannelRow("v1/gameData/Rpm", "DataCorePlugin.GameData.Rpms", "float", 30) }));
                Assert.True(converter.TargetDisplay("W06"), "bare W06 is a known display");
                converter.StretchToFill = stretch;
                var result = converter.Convert(src, Path.Combine(dir, "out"));
                Assert.True(result.Ok, "converted: " + result.Error);
                return JObject.Parse(File.ReadAllText(result.MzdashPath))["children"]![0]!["children"]!
                    .Cast<JObject>().ToArray();
            }
            finally { Directory.Delete(dir, true); }
        }

        public static void TestBareFamilyResolvesToItsDisplay()
        {
            Assert.Equal(847, DisplayCanvasMap.Resolve("W06", out bool known).Width, "W06 width");
            Assert.True(known, "W06 known");
            DisplayCanvasMap.Resolve("W99", out known);
            Assert.True(!known, "W99 unknown");
        }

        public static void TestBoundPositionIsScaled()
        {
            var rect = Item("RectangleItem", 100, 0, 10, 10);
            rect["Bindings"] = new JObject { ["Left"] = Bind("[DataCorePlugin.GameData.Rpms]") };
            string js = (string)Convert(rect)[0]["binding"]!["general.x"]!["methods"]![0]!;
            Assert.Equal("(Number(Telemetry.get(\"v1/gameData/Rpm\").value)*0.5+(0))", js, "bound x");
        }

        public static void TestGroupChildrenAreRelativeAndShiftTheirBindings()
        {
            var child = Item("RectangleItem", 10, 20, 10, 10);
            child["Bindings"] = new JObject { ["Left"] = Bind("[DataCorePlugin.GameData.Rpms]") };
            var group = Item("GroupItem", 200, 100, 400, 300);
            group["Childrens"] = new JArray(child);
            var rect = Convert(group)[0]["children"]!.Last!;   // the group's own box is first
            Assert.Equal(105.0, (double)rect["general"]!["x"]!, "x");
            Assert.Equal(60.0, (double)rect["general"]!["y"]!, "y");
            Assert.True(((string)rect["binding"]!["general.x"]!["methods"]![0]!).EndsWith("*0.5+(100))"), "bound x offset");
        }

        private static void Box(JObject node, double x, double y, double w, double h, string what)
        {
            var g = node["general"]!;
            Assert.Equal((x, y, w, h), ((double)g["x"]!, (double)g["y"]!, (double)g["width"]!, (double)g["height"]!), what);
        }

        public static void TestStretchFillsTheCanvas()
        {
            // 1694x480 source: 0.5 across, 1 down.
            var plain = Item("RectangleItem", 0, 0, 1694, 480);
            var sideways = Item("RectangleItem", 100, 100, 200, 40);   // centre 200,120
            sideways["Rotation"] = 90;
            var gauge = Item("CircularGaugeItem", 100, 100, 200, 200); // centre 200,200
            var text = Item("TextItem", 0, 0, 100, 50);
            text["FontSize"] = 40;

            var fit = Convert(false, 480, plain);
            Box(fit[0], 0, 120, 847, 240, "proportional");

            var n = Convert(true, 480, plain, sideways, gauge, text);
            Box(n[0], 0, 0, 847, 480, "fills");
            Box(n[1], 0, 110, 200, 20, "sideways swaps axes about its centre");
            Box(n[2], 50, 150, 100, 100, "circle stays round about its centre");
            Assert.Equal(20L, (long)n[3]["text"]!["fontSize"]!, "text takes the smaller scale");
        }

        public static void TestToggleImageUsesEmbeddedImage()
        {
            var toggle = Item("ToggleImageItem", 0, 0, 10, 10);
            toggle["OnImage"] = "Lamp";
            toggle["Bindings"] = new JObject { ["Value"] = Bind("[DataCorePlugin.GameData.Rpms] > 5") };
            var image = Convert(toggle)[0];
            Assert.Equal("Image.qml", (string)image["type"]!, "type");
            Assert.True(((string)image["binding"]!["image.src"]!["methods"]![1]!).Contains("MD5/"), "switches to the image");
        }

        public static void TestTextFitsWiderWheelFontAndBorderStaysVisible()
        {
            var text = Item("TextItem", 0, 0, 100, 40);
            text["Font"] = "LCDMono";                          // 0.512 em -> 0Arame 0.6 em
            text["FontSize"] = 60;
            text["Text"] = "123";
            text["BorderStyle"] = new JObject { ["BorderTop"] = 1 };
            var node = Convert(text)[0];
            Assert.Equal(25L, (long)node["text"]!["fontSize"]!, "font size");   // 60*.5*.853
            Assert.Equal(1.0, (double)node["borderStyle"]!["bordersTop"]!, "border");
            Assert.Equal(0.0, (double)node["borderStyle"]!["bordersLeft"]!, "absent border");
        }

        // ===== JavaScript dashboards =====

        private sealed class Properties : IPropertySource
        {
            private readonly System.Collections.Generic.Dictionary<string, object?> _values;
            public Properties(params (string Name, object? Value)[] values) => _values = values.ToDictionary(v => v.Name, v => v.Value);
            public object? Get(string name) => _values.TryGetValue(name, out var v) ? v : null;
            public bool HasPrefix(string prefix) => _values.Keys.Any(k => k.StartsWith(prefix + ".", StringComparison.Ordinal));
        }

        private static JObject Js(string expression)
            => new JObject { ["Formula"] = new JObject { ["Expression"] = expression, ["Interpreter"] = 1, ["JSExt"] = 1 }, ["Mode"] = 2 };

        private static JObject Page(string name, params JObject[] items) => new JObject { ["Name"] = name, ["Items"] = new JArray(items) };

        private static JObject Dash(params JObject[] pages) => new JObject { ["BaseWidth"] = 847, ["BaseHeight"] = 480, ["Screens"] = new JArray(pages) };

        /// <summary>Convert with SimHub's side in place: its pages, and what a channel then gives for a set of properties.</summary>
        private static void Run(JObject dash, (string, JObject)[] widgets, string script, Properties at, int numeric, int strings,
                                Action<JObject[], ConversionReport, Func<Properties, string, object?>> check)
        {
            string dir = Path.Combine(Path.GetTempPath(), "azom-djson-" + Guid.NewGuid().ToString("N")), scripts = Path.Combine(dir, "scripts");
            Directory.CreateDirectory(Path.Combine(dir, "Dash", "JavascriptExtensions"));
            try
            {
                string src = Path.Combine(dir, "Dash", "Dash.djson");
                File.WriteAllText(src, dash.ToString());
                foreach (var (name, widget) in widgets) File.WriteAllText(Path.Combine(dir, "Dash", name), widget.ToString());
                if (script.Length > 0) File.WriteAllText(Path.Combine(dir, "Dash", "JavascriptExtensions", "helpers.js"), script);
                var rows = Enumerable.Range(0, numeric).Select(n => new ChannelRow("v1/gameData/N" + n, "", "float", 30))
                    .Concat(Enumerable.Range(0, strings).Select(n => new ChannelRow("v1/gameData/S" + n, "", "string", 2000)));
                var converter = new DjsonConverter(new ChannelResolver(rows)) { Properties = at, ScriptRoot = scripts };
                converter.TargetDisplay("W06");
                var result = converter.Convert(src, Path.Combine(dir, "out"));
                Assert.True(result.Ok, "converted: " + result.Error);

                object? Channel(Properties now, string url)
                {
                    var source = result.Report.ChannelOverrides.Single(c => c.Url == url).Source;
                    string folder = Directory.GetDirectories(scripts).Single(), run = Path.Combine(dir, "run" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(Path.Combine(run, "JavascriptExtensions"));
                    foreach (var f in Directory.GetFiles(folder)) File.Copy(f, Path.Combine(run, "JavascriptExtensions", Path.GetFileName(f)));
                    var formulas = new DashboardFormulas(run, null, now, new JObject());
                    Assert.True(formulas.Problems.Count == 0, "scripts load: " + string.Join("; ", formulas.Problems));
                    var value = formulas.Evaluate(source.Substring(source.IndexOf("*/", StringComparison.Ordinal) + 2), FormulaContext.None);
                    Assert.True(value.Ok, url + ": " + value.Error);
                    return value.Value;
                }
                check(JObject.Parse(File.ReadAllText(result.MzdashPath))["children"]!.Cast<JObject>().ToArray(), result.Report, Channel);
            }
            finally { Directory.Delete(dir, true); }
        }

        private static JObject[] Elements(JObject node)
            => node["children"]!.Cast<JObject>().SelectMany(c => (string)c["type"]! == "Layer.qml" ? Elements(c) : new[] { c }).ToArray();

        /// <summary>What an element shows on the screen when SimHub has these properties.</summary>
        private static object? Shown(JObject element, string target, Properties now, Func<Properties, string, object?> channel)
        {
            var methods = element["binding"]![target]!["methods"]!;
            var engine = new Jint.Engine();
            engine.SetValue("read", (Func<string, object?>)(url => channel(now, url)));
            engine.Execute("var Telemetry = { get: function (url) { return { value: read(url) }; } };");
            engine.SetValue("_result", engine.Evaluate((string)methods[0]!));
            return engine.Evaluate((string)methods[1]!).ToObject();
        }

        public static void TestRepeatedLayerNumbersItsCopies()
        {
            var text = Item("TextItem", 0, 0, 100, 20);
            text["Bindings"] = new JObject { ["Text"] = Js("return 'R' + repeatindex()") };
            var inner = Item("Layer", 0, 0, 100, 20);
            inner["Childrens"] = new JArray(text);
            var layer = Item("Layer", 0, 0, 100, 20);
            layer["Repetitions"] = 2;
            layer["RepeatTopOffset"] = 30;
            layer["Childrens"] = new JArray(inner);
            Run(Dash(Page("P", layer)), new (string, JObject)[0], "", new Properties(), 4, 1, (pages, _, _) =>
                Assert.Equal("R1@0 R2@30 R3@60", string.Join(" ", Elements(pages[0]).Select(e => $"{e["text"]!["text"]}@{e["general"]!["y"]}")), "copies"));
        }

        public static void TestOverlayPageGoesOntoEveryPage()
        {
            var overlay = Page("O", Item("RectangleItem", 0, 0, 50, 50));
            overlay["IsOverlayLayer"] = true;
            overlay["BackgroundColor"] = "#FFFF0000";
            overlay["OverlayTriggerExpression"] = new JObject { ["Expression"] = "return $prop('Game.Alert') > 0", ["Interpreter"] = 1 };
            var dash = Dash(Page("A", Item("RectangleItem", 0, 0, 10, 10)), overlay, Page("B", Item("RectangleItem", 0, 0, 10, 10)));
            Run(dash, new (string, JObject)[0], "", new Properties(("Game.Alert", 0.0)), 4, 1, (pages, _, channel) =>
            {
                Assert.Equal(2, pages.Length, "pages");
                foreach (var page in pages)
                {
                    var all = Elements(page);
                    Assert.Equal(2, all.Length, "the page's own element and the overlay's, no background");
                    Assert.Equal(false, Shown(all[1], "general.visible", new Properties(("Game.Alert", 0.0)), channel), "hidden");
                    Assert.Equal(true, Shown(all[1], "general.visible", new Properties(("Game.Alert", 1.0)), channel), "shown");
                }
            });
        }

        private static JObject Widget(double x, double w, params (string Name, string Value)[] variables)
        {
            var widget = Item("WidgetItem", x, 0, w, 100);
            widget["FileName"] = "Card.djson";
            widget["Variables"] = new JObject { ["DashboardVariables"] = new JArray(variables.Select(v => new JObject
                { ["VariableName"] = v.Name, ["ValueExpression"] = new JObject { ["Expression"] = v.Value, ["Interpreter"] = 1 } })) };
            return widget;
        }

        public static void TestScriptGlobalFollowsTheWidgetsVariable()
        {
            var box = Item("RectangleItem", 0, 0, 100, 100);
            box["Bindings"] = new JObject { ["Width"] = Js("return boxWidth") };
            var card = Dash(Page("C", box));
            card["BaseWidth"] = card["BaseHeight"] = 100;
            Run(Dash(Page("P", Widget(0, 100, ("narrow", "return true")), Widget(200, 100, ("narrow", "return false")))), new[] { ("Card.djson", card) },
                "let boxWidth = $prop('variable.narrow') ? 40 : 80;", new Properties(), 4, 1, (pages, _, _) =>
                    Assert.Equal("40 80", string.Join(" ", Elements(pages[0]).Select(e => e["general"]!["width"])), "widths"));
        }

        public static void TestWidgetPagesShareTheirElements()
        {
            JObject CardPage(string color, string property)
            {
                var text = Item("TextItem", 0, 0, 100, 40);
                text["Text"] = "";
                text["TextColor"] = color;
                text["Bindings"] = new JObject { ["Text"] = Js($"return $prop('Game.{property}')") };
                return Page(property, text);
            }
            var card = Dash(CardPage("#FFFF0000", "A"), CardPage("#FF00FF00", "B"), CardPage("#FF0000FF", "C"));
            card["BaseWidth"] = card["BaseHeight"] = 100;
            var widget = Widget(0, 100);
            widget["Bindings"] = new JObject { ["InitialScreenIndex"] = Js("return $prop('Game.Page')") };
            Properties At(double page) => new Properties(("Game.Page", page), ("Game.A", 11.0), ("Game.B", 22.0), ("Game.C", 33.0));
            Run(Dash(Page("P", widget)), new[] { ("Card.djson", card) }, "", At(0), 8, 1, (pages, _, channel) =>
            {
                var text = Elements(pages[0]).Single();
                for (int page = 0; page < 3; page++)
                {
                    Assert.Equal(new[] { "11", "22", "33" }[page], System.Convert.ToString(Shown(text, "text.text", At(page), channel)), "text of page " + page);
                    string color = (string)Shown(text, "text.fontColor", At(page), channel)!;
                    Assert.True(color.EndsWith(new[] { "FF0000", "00FF00", "0000FF" }[page], StringComparison.OrdinalIgnoreCase), "color of page " + page + ": " + color);
                }
            });
        }

        public static void TestValuesShareAStringChannelWhenTheNumericOnesRunOut()
        {
            var texts = Enumerable.Range(0, 12).Select(i =>
            {
                var t = Item("TextItem", 0, i * 30, 200, 30);
                t["Bindings"] = new JObject { ["Text"] = Js($"return $prop('Game.T{i}')") };
                return t;
            }).ToArray();
            var now = new Properties(Enumerable.Range(0, 12).Select(i => ($"Game.T{i}", (object?)(i == 3 ? "a|b" : i == 5 ? "1:23.456" : "#" + i))).ToArray());
            Run(Dash(Page("P", texts)), new (string, JObject)[0], "", now, 2, 2, (pages, report, channel) =>
            {
                var all = Elements(pages[0]);
                var shown = all.Select(e => (string?)Shown(e, "text.text", now, channel)).ToArray();
                Assert.Equal("#0 #1 #2 a/b #4 1:23.456 #6 #7 #8 #9 #10 #11", string.Join(" ", shown), "texts");
                Assert.True(report.ChannelOverrides.Count <= 4, "channels");
            });
        }

        public static void TestTextPropertyStaysATextInAnNCalcFormula()
        {
            var text = Item("TextItem", 0, 0, 100, 40);
            text["Bindings"] = new JObject { ["Visible"] = Bind("[Game.Name] == 'IRacing'") };
            Properties At(string game) => new Properties(("Game.Name", game));
            Run(Dash(Page("P", text)), new (string, JObject)[0], "", At("ACC"), 4, 1, (pages, _, channel) =>
            {
                var e = Elements(pages[0]).Single();
                Assert.Equal(true, Shown(e, "general.visible", At("IRacing"), channel), "the game");
                Assert.Equal(false, Shown(e, "general.visible", At("ACC"), channel), "another game");
            });
        }

        public static void TestAnErrorInSimHubLeavesTheOtherValuesOfItsChannel()
        {
            var engine = new Jint.Engine();
            bool broken = true;
            engine.SetValue("$prop", (Func<string, object?>)(name => name));
            engine.SetValue("simhub", (Func<bool>)(() => broken ? throw new InvalidOperationException("no value") : true));
            engine.Execute("var root = [], getformulavalue, setformulavalue; var clock = 0; Date.now = function () { return clock; };");
            using (var js = new StreamReader(typeof(DjsonImportTests).Assembly.GetManifestResourceStream("Azom.Data.DjsonCarry.js")!)) engine.Execute(js.ReadToEnd());
            engine.Execute(@"azom.variable('variable.v', null);
                azom.item(0, { kind: 'flag', all: [{ formula: function () { return true; } }] });
                azom.item(1, { kind: 'flag', all: [{ formula: function () { return simhub(); } }] });
                azom.item(2, { kind: 'flag', all: [{ vars: { x: { formula: function () { return simhub(); } } }, formula: function () { return $prop('variable.x') === null; } }] });
                azom.item(3, { kind: 'flag', all: [{ formula: function () { return true; } }] });
                azom.carry('c', [[0, 1], [1, 1], [2, 1], [3, 1]]);");
            double Read()
            {
                for (int attempt = 0; ; attempt++)
                {
                    try { return engine.Evaluate("azom.channel('c')").AsNumber(); }
                    catch (InvalidOperationException) when (attempt < 3) { }
                }
            }
            Assert.Equal(1.0 + 4 + 8, Read(), "without the two that fail");
            broken = false;
            Assert.Equal(1.0 + 4 + 8, Read(), "they wait");
            engine.Execute("clock = 31000;");
            Assert.Equal(1.0 + 2 + 8, Read(), "and are asked again");
        }

        public static void TestGradientFollowsPluginSettings()
        {
            var item = Item("RectangleItem", 0, 0, 100, 40);
            item["Bindings"] = new JObject { ["Color"] = Js("return createtwocolorsgradient(1, '#FF0000FF', 0, mapthreecolors(75, 0, 50, 100, '#000000', '#000000', '#FFFFFF'), 100)") };
            Run(Dash(Page("P", item)), new (string, JObject)[0], "", new Properties(), 4, 1, (pages, _, channel) =>
            {
                var fill = Elements(pages[0]).Single()["general"]!["backgroundColor"]!;
                Assert.Equal("GRADIENT_LINEAR", (string)fill["type"]!, "kind");
                Assert.Equal("#0000FF #BCBCBC", string.Join(" ", fill["gradientStops"]!.Select(s => "#" + ((string)s["color"]!).Substring(((string)s["color"]!).Length - 6))), "colors");
            });
        }

        public static void TestNamesNoFileCanHaveAreNoFiles()
        {
            foreach (var name in new[] { "a|b.svg", "<b>.svg", "a\"b.svg", "what?.svg", "*.svg", "C:x.svg", "a\nb.svg" })
                Assert.Equal(false, ImageSet.CanBeFile(name), name);
            Assert.Equal(true, ImageSet.CanBeFile("Icons\\flag-\u00E9 (1).svg"), "a plain one");
        }

        public static void TestShortTextsAndColorsSurviveOneChannel()
        {
            var engine = new Jint.Engine();
            engine.Execute("var $prop = function () { return null; }, format = String, timespantoseconds = Number;" + DashboardCarrier.Script);
            foreach (var text in new[] { "0", "00", "-0.070", "+1.2", "1:23.456", "01:44.535", "12:05", "1:02:03", "P2", "4", "R", "n/a", "53.6", "", "9999" })
            {
                engine.SetValue("sent", engine.Invoke("eval", "azom.encodeText(" + Newtonsoft.Json.JsonConvert.ToString(text) + ")"));
                Assert.True((float)engine.GetValue("sent").AsNumber() == engine.GetValue("sent").AsNumber(), text + " fits a float");
                Assert.Equal(text, engine.Evaluate(DashboardCarrier.DecodeText("sent")).AsString(), "text");
            }
            foreach (var color in new[] { "#ff8000", "#000000", "#ffffff", "#00000000" })
            {
                engine.SetValue("sent", engine.Invoke("eval", "azom.encodeColor('" + color + "')"));
                Assert.Equal(color, engine.Evaluate(DashboardCarrier.DecodeColor("sent")).AsString(), "color");
            }
        }

        private enum MapType { Static, Animated }

        public static void TestEnumOptionIsKnownAsASetting()
        {
            string dir = Path.Combine(Path.GetTempPath(), "azom-djson-" + Guid.NewGuid().ToString("N")), common = Path.Combine(dir, "PluginsData", "Common");
            Directory.CreateDirectory(common);
            try
            {
                File.WriteAllText(Path.Combine(common, "Lovely.Settings.json"), "{ \"MapType\": 1, \"Named\": \"Animated\" }");
                var settings = new PluginSettings(dir);
                Assert.True(settings.Has("Lovely.ld_MapType", MapType.Animated), "stored as a number");
                Assert.True(settings.Has("Lovely.Named", MapType.Animated), "stored by name");
                Assert.True(!settings.Has("Lovely.ld_MapType", MapType.Static), "another value");
            }
            finally { Directory.Delete(dir, true); }
        }

        public static void TestMapFillsItsBox()
        {
            var plain = Item("GeneratedStaticMapItem", 200, 100, 800, 300);   // 100,50 400x150 on the wheel
            plain["BackgroundColor"] = "#00FFFFFF";
            var n = Convert(plain, Item("GeneratedStaticMapItem", 200, 100, 800, 300));
            Assert.Equal("Map.qml", (string)n[0]["type"]!, "type");
            Box(n[0], 75, 25, 450, 200, "150 of 200 is the track");
            Box(n[1], 100, 50, 400, 150, "a box that shows");
        }

        public static void TestTextIsOnWholePixels()
        {
            var plain = Item("TextItem", 11, 5, 101, 41);   // 5.5,62.5 .. 56,83 on the wheel
            plain["HorizontalAlignment"] = 2;
            plain["BackgroundColor"] = "#00FFFFFF";
            plain["Text"] = "LAP";
            var boxed = Item("TextItem", 11, 5, 101, 41);
            boxed["BackgroundColor"] = "#FF202020";
            var n = Convert(plain, boxed);
            foreach (var g in n.Select(x => x["general"]!))
                foreach (var key in new[] { "x", "y", "width", "height" })
                    Assert.Equal(Math.Round((double)g[key]!), (double)g[key]!, key);
            Assert.Equal((5.0, 51.0), ((double)n[0]["general"]!["x"]!, (double)n[0]["general"]!["width"]!), "room for the text");
            Assert.Equal((6.0, 50.0), ((double)n[1]["general"]!["x"]!, (double)n[1]["general"]!["width"]!), "box");
            Assert.Equal((1.0, 0.0), ((double)n[0]["text"]!["paddingRight"]!, (double)n[1]["text"]!["paddingRight"]!), "right padding");
        }

        public static void TestRoundedBorderIsWholePixels()
        {
            var box = Item("RectangleItem", 0, 0, 100, 100);
            box["BorderStyle"] = new JObject { ["BorderTop"] = 5, ["BorderBottom"] = 5, ["BorderLeft"] = 5, ["BorderRight"] = 5,
                ["RadiusTopLeft"] = 13, ["RadiusTopRight"] = 13, ["RadiusBottomLeft"] = 13, ["RadiusBottomRight"] = 13 };
            var style = Convert(box)[0]["borderStyle"]!;
            Assert.Equal((3.0, 7.0), ((double)style["bordersTop"]!, (double)style["radiusTopLeft"]!), "width and radius");
        }
    }
}
