using System;
using System.IO;
using System.Linq;
using Azom.UI.DjsonImport;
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
                             ["Left"] = x, ["Top"] = y, ["Width"] = w, ["Height"] = h };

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
            var rect = Convert(group)[0]["children"]![0]!;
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
    }
}
