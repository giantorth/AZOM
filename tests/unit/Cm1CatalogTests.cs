using System;
using System.Linq;
using Azom.Telemetry.Display;

namespace UnitTests
{
    /// <summary>CM1 field typing and scaling as measured in FSR1_CM1.pcapng.</summary>
    public static class Cm1CatalogTests
    {
        private static Cm1FieldDef Field(string id) => Cm1DashboardCatalog.ByFieldId(id)!;

        public static void TestIntegerFields()
        {
            var ints = Cm1DashboardCatalog.Fields.Where(f => f.Integer).Select(f => f.FieldId).OrderBy(x => x, StringComparer.Ordinal);
            Assert.True(string.Join(" ", ints) == "d9e2 da67 da68 da69 f530 f531 f533 f534 f535 f536 f537 f538 f53b f562",
                "integer keys: " + string.Join(" ", ints));
        }

        public static void TestPedalsAreUnitRange()
        {
            foreach (var id in new[] { "f55d", "f55e", "f55f" })
                Assert.True(Field(id).Scale == 0.01, id + " scale");
        }

        public static void TestFahrenheitTyreTempsMirrorCelsius()
        {
            foreach (int lo in new[] { 0x3d, 0x3e, 0x40, 0x41, 0x42, 0x44, 0x45, 0x46, 0x48, 0x49, 0x4a, 0x4c })
            {
                var c = Field($"f5{lo:x2}");
                var f = Field($"f5{lo + 0x64:x2}");
                Assert.True(f.DefaultProperty == c.DefaultProperty && f.Scale == 1.8 && f.Bias == 32.0,
                    $"{f.FieldId} should be {c.FieldId} in °F");
            }
        }

        public static void TestIntegerEncodingHandlesBadValues()
        {
            var rpm = Field("f533");
            Assert.True(Cm1DisplayEmitter.Encode(rpm, double.NaN).Bits == 0, "NaN");
            Assert.True(Cm1DisplayEmitter.Encode(rpm, double.PositiveInfinity).Bits == int.MaxValue, "infinity");
        }
    }
}
