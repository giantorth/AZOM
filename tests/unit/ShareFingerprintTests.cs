using System;
using Azom.UI.DashboardShare;

namespace UnitTests
{
    /// <summary>Expected values are the catalog validator's own (azomdash.exact_fingerprint,
    /// Python's repr).</summary>
    internal static class ShareFingerprintTests
    {
        public static void TestMatchesTheValidator()
        {
            const string doc = @"{""name"":""x"",""lastModified"":""2026-01-01T00:00:00Z"",""window"":{""GUID"":""g"",""b"":1,""Z"":[1.0,0.1,1e-5,1.5e300,0.0001,123456789012345680.0,-0.0,0.30000000000000004,1e15,1e16,5e-324,-2.5]},""when"":""2026-01-02T03:04:05Z"",""t"":""é\n\""\\/\u0001\u007f \u2028"",""n"":null,""i"":[-3,12345678901234567890],""a"":true,""e"":{},""l"":[]}";
            Assert.Equal("3e914294ae73f4098c30fb5521c169098618f662c4de72827dd8780063a7dfe5",
                ShareFingerprint.Compute(doc, Array.Empty<string>()), "fingerprint");
        }

        public static void TestFloatsLikePython()
        {
            Assert.Equal("1.0", ShareFingerprint.Float(1.0), "1.0");
            Assert.Equal("0.1", ShareFingerprint.Float(0.1), "0.1");
            Assert.Equal("-2.5", ShareFingerprint.Float(-2.5), "-2.5");
            Assert.Equal("1e-05", ShareFingerprint.Float(1e-05), "1e-05");
            Assert.Equal("0.0001", ShareFingerprint.Float(0.0001), "0.0001");
            Assert.Equal("1e+16", ShareFingerprint.Float(1e+16), "1e+16");
            Assert.Equal("1000000000000000.0", ShareFingerprint.Float(1000000000000000.0), "1000000000000000.0");
            Assert.Equal("0.30000000000000004", ShareFingerprint.Float(0.30000000000000004), "0.30000000000000004");
            Assert.Equal("123456.789", ShareFingerprint.Float(123456.789), "123456.789");
            Assert.Equal("0.3333333333333333", ShareFingerprint.Float(0.3333333333333333), "0.3333333333333333");
            Assert.Equal("5e-324", ShareFingerprint.Float(5e-324), "5e-324");
            Assert.Equal("1.7976931348623157e+308", ShareFingerprint.Float(1.7976931348623157e+308), "1.7976931348623157e+308");
            Assert.Equal("100.0", ShareFingerprint.Float(100.0), "100.0");
            Assert.Equal("6.666666666666665e-08", ShareFingerprint.Float(6.666666666666665e-08), "6.666666666666665e-08");
        }

        public static void TestNotJson() => Assert.Equal(null, ShareFingerprint.Compute("[1", Array.Empty<string>()), "not JSON");
    }
}
