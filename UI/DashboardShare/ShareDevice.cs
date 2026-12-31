using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Azom.Devices;
using Azom.Telemetry;
using Azom.UI.DjsonImport;

namespace Azom.UI.DashboardShare
{
    /// <summary>Plugin-side facts the share dialogs show: the connected display, and the
    /// SimHub properties a mapping needs.</summary>
    internal static class ShareDevice
    {
        // The display's own hardware string names its family: "RS21-W17-HW RGB-DU-V11".
        private static readonly Regex s_hwFamily = new Regex(@"\bRS21-(W\d{2})-", RegexOptions.CultureInvariant);
        private static readonly Regex s_wheelFamily = new Regex(@"^W\d{2}", RegexOptions.CultureInvariant);
        private static readonly Regex s_bracketed = new Regex(@"\[([^\]]+)\]", RegexOptions.CultureInvariant);

        /// <summary>
        /// The <c>productType</c> of the display this page drives, or null when none is
        /// connected or it can't be named. The wheel reports its display's model name
        /// ("W17 Display"); some wheels leave it empty, so the wheel's own model and then the
        /// display's hardware string stand in. The CM2 is always the S09 display.
        /// </summary>
        internal static string? ConnectedProductType(AzomPlugin plugin, bool cm2)
        {
            if (cm2)
            {
                var sender = plugin.ActiveCm2Sender;
                if (sender == null) return null;
                string m = sender.DisplayModelName?.Trim() ?? "";
                return IsKnown(m) ? m : MozaDeviceConstants.Cm2DisplayModel;
            }

            if (plugin.TelemetrySender == null || !plugin.IsDisplayDetected) return null;
            string model = plugin.DisplayModelName?.Trim() ?? "";
            if (IsKnown(model)) return model;
            // Before the hardware string: a KS Pro's (W18) display says "RS21-W17-HW".
            var wheel = s_wheelFamily.Match(plugin.Data?.WheelModelName ?? "");
            if (wheel.Success && IsKnown(wheel.Value + " Display")) return wheel.Value + " Display";
            var hw = s_hwFamily.Match(plugin.Data?.WheelDisplay.HwVersion ?? "");
            if (hw.Success)
            {
                string fromHw = hw.Groups[1].Value + " Display";
                if (IsKnown(fromHw)) return fromHw;
            }
            return model.Length > 0 ? model : null;
        }

        private static bool IsKnown(string productType)
        {
            DisplayCanvasMap.Resolve(productType, out bool known);
            return known;
        }

        /// <summary>
        /// Plugins a set of mappings reads from that aren't running here: the first segment
        /// of each dotted property (bare path, or every <c>[…]</c> in a formula) with no live
        /// property under it. Undotted short names (<c>[Rpms]</c>) are SimHub's own.
        /// </summary>
        internal static IReadOnlyList<string> MissingPropertyRoots(AzomPlugin plugin, IEnumerable<string> values)
        {
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in plugin.GetAllSimHubPropertyNames())
            {
                int dot = name.IndexOf('.');
                if (dot > 0) roots.Add(name.Substring(0, dot));
            }

            var missing = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in values)
            {
                foreach (var prop in PropertiesIn(value))
                {
                    int dot = prop.IndexOf('.');
                    if (dot <= 0) continue;
                    string root = prop.Substring(0, dot).Trim();
                    if (root.Length == 0 || roots.Contains(root) || !seen.Add(root)) continue;
                    missing.Add(root);
                }
            }
            return missing;
        }

        private static IEnumerable<string> PropertiesIn(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) yield break;
            if (!NCalcExpressionEvaluator.LooksLikeExpression(value))
            {
                yield return value.Trim();
                yield break;
            }
            foreach (Match m in s_bracketed.Matches(value))
                yield return m.Groups[1].Value;
        }
    }
}
