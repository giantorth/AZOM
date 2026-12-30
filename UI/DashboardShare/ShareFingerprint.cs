using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Azom.UI.DashboardShare
{
    /// <summary>
    /// The catalog's content fingerprint, to recognise a published dashboard that wasn't
    /// installed from the catalog. Must equal <c>exact_fingerprint</c> in the catalog repo's
    /// validator/azomdash.py, so the JSON is written the way Python's json.dumps does.
    /// </summary>
    internal static class ShareFingerprint
    {
        /// <param name="imageHashes">The MD5 names of the images <paramref name="text"/> references.</param>
        /// <returns>Lower-case hex SHA-256, or null when the text isn't a JSON object.</returns>
        internal static string? Compute(string text, IEnumerable<string> imageHashes)
        {
            JObject root;
            try
            {
                using var reader = new JsonTextReader(new StringReader(text))
                {
                    DateParseHandling = DateParseHandling.None,
                    FloatParseHandling = FloatParseHandling.Double,
                    MaxDepth = 512,
                };
                root = JObject.Load(reader);
            }
            catch (JsonException) { return null; }

            root.Remove("lastModified");
            root.Remove("name");
            (root["window"] as JObject)?.Remove("GUID");

            var sb = new StringBuilder(text.Length);
            Write(sb, root);
            sb.Append('\n');
            sb.Append(string.Join(",", imageHashes.Select(h => h.ToLowerInvariant()).Distinct().OrderBy(h => h, StringComparer.Ordinal)));
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()))).Replace("-", "").ToLowerInvariant();
        }

        private static void Write(StringBuilder sb, JToken t)
        {
            switch (t.Type)
            {
                case JTokenType.Object:
                    sb.Append('{');
                    bool first = true;
                    foreach (var p in ((JObject)t).Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        WriteString(sb, p.Name);
                        sb.Append(':');
                        Write(sb, p.Value);
                    }
                    sb.Append('}');
                    break;
                case JTokenType.Array:
                    sb.Append('[');
                    var items = (JArray)t;
                    for (int i = 0; i < items.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        Write(sb, items[i]);
                    }
                    sb.Append(']');
                    break;
                case JTokenType.String: WriteString(sb, (string)t!); break;
                case JTokenType.Boolean: sb.Append((bool)t ? "true" : "false"); break;
                case JTokenType.Float: sb.Append(Float((double)t)); break;
                case JTokenType.Integer: sb.Append(Convert.ToString(((JValue)t).Value, CultureInfo.InvariantCulture)); break;
                default: sb.Append("null"); break;
            }
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        /// <summary>Python's repr(float): the fewest digits that read back the same, positional
        /// from 1e-4 up to 1e16. In exact integers, because .NET Framework and Mono are off by a
        /// digit now and then, formatting and parsing.</summary>
        internal static string Float(double d)
        {
            var inv = CultureInfo.InvariantCulture;
            long bits = BitConverter.DoubleToInt64Bits(d);
            if (d == 0) return bits < 0 ? "-0.0" : "0.0";

            // |d| = mantissa * 2^power, as an integer times 10^shift.
            int power = (int)((bits >> 52) & 0x7FF);
            long mantissa = bits & 0xFFFFFFFFFFFFFL;
            if (power == 0) power = 1; else mantissa |= 1L << 52;
            power -= 1075;
            var ulp = power >= 0 ? BigInteger.Pow(2, power) : BigInteger.Pow(5, -power);
            var exact = mantissa * ulp;
            int shift = Math.Min(power, 0);
            int length = exact.ToString(inv).Length;

            string digits = "";
            int exp = 0;
            for (int n = 1; n <= 17; n++)
            {
                int drop = length - n;
                var rounded = exact;
                var unit = BigInteger.One;
                if (drop > 0)
                {
                    unit = BigInteger.Pow(10, drop);
                    rounded = BigInteger.DivRem(exact, unit, out var rest);
                    int half = (rest * 2).CompareTo(unit);
                    if (half > 0 || (half == 0 && !rounded.IsEven)) rounded += 1;
                }
                else drop = 0;
                digits = rounded.ToString(inv);
                exp = digits.Length - 1 + drop + shift;
                // Reads back as d when within half the gap to the next double; the gap below a
                // power of two is half as wide, and a tie goes to the even mantissa.
                var off = rounded * unit - exact;
                int near = (BigInteger.Abs(off) * (off.Sign < 0 && mantissa == 1L << 52 ? 4 : 2)).CompareTo(ulp);
                if (near < 0 || (near == 0 && (mantissa & 1) == 0)) break;
            }
            digits = digits.TrimEnd('0');
            string sign = d < 0 ? "-" : "";
            if (exp < -4 || exp >= 16)
                return sign + digits[0] + (digits.Length > 1 ? "." + digits.Substring(1) : "")
                       + "e" + (exp < 0 ? "-" : "+") + Math.Abs(exp).ToString("00", inv);
            if (exp < 0) return sign + "0." + new string('0', -exp - 1) + digits;
            if (digits.Length <= exp + 1) return sign + digits.PadRight(exp + 1, '0') + ".0";
            return sign + digits.Substring(0, exp + 1) + "." + digits.Substring(exp + 1);
        }
    }
}
