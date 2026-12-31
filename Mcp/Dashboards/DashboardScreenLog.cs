using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    /// <summary>What went wrong according to the screen's own log, one entry per kind of line. Host-free.</summary>
    internal static class DashboardScreenLog
    {
        private const int MaxKinds = 12, MaxText = 300;
        // The backlog a screen hands over after connecting can be days old.
        private static readonly TimeSpan s_recent = TimeSpan.FromMinutes(15);

        private static readonly Regex s_clock = new Regex(@"^\[(\w{3} \w{3} +\d+ [\d:]{8} \d{4})\]", RegexOptions.CultureInvariant);
        private static readonly Regex s_head = new Regex(@"^(\[[^\]]*\d{4}\]|\[ld-linux[^\]]*\]|\[\d{4}-[^\]]*\]|\[Service\]|\s)+", RegexOptions.CultureInvariant);
        private static readonly Regex s_bad = new Regex(@"\[error\]|\[warning\]|MEMORY_|error|exception|backtrace|out of memory|Crash handler initialized",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        // In every healthy start of a CS Pro.
        private static readonly Regex s_usual = new Regex(@"\[TouchDiag\]|MemoryMonitor is already running|addFont: file not exists", RegexOptions.CultureInvariant);

        private static readonly (string In, string Means)[] s_known =
        {
            ("type size not match", "The screen throws away whole groups of values, because one value in them has another size than it expects. Fields freeze or lag. It isn't said which: take the channels added last out again."),
            ("MEMORY_", "The screen is short of memory: use fewer or smaller images and fewer elements."),
            ("Crash handler initialized", "The screen's program started. If nobody just switched the device on, it had crashed or locked up."),
        };

        /// <param name="lines">Oldest first.</param>
        /// <param name="since">Only lines that arrived after this.</param>
        internal static JArray Problems(IEnumerable<(DateTime Received, string Text)> lines, DateTime since)
        {
            var all = lines.Select(l => (l.Received, l.Text, Clock: Clock(l.Text))).ToList();
            var newest = all.Select(l => l.Clock).Where(c => c != null).DefaultIfEmpty(null).Max();
            var found = all.Where(l => l.Received >= since && s_bad.IsMatch(l.Text) && !s_usual.IsMatch(l.Text)
                    && (l.Clock == null || newest - l.Clock <= s_recent))
                .Select(l => s_head.Replace(l.Text, "").Trim()).Where(t => t.Length > 0)
                .GroupBy(t => Regex.Replace(t, @"\d+", "0")).ToList();
            return new JArray(found.Skip(Math.Max(0, found.Count - MaxKinds)).Select(g =>
            {
                string text = g.Last();
                var o = new JObject { ["line"] = text.Length > MaxText ? text.Substring(0, MaxText) + "…" : text, ["times"] = g.Count() };
                foreach (var (part, means) in s_known)
                    if (text.IndexOf(part, StringComparison.Ordinal) >= 0) o["means"] = means;
                return o;
            }));
        }

        /// <summary>The screen's own time of a line; null before its clock is set.</summary>
        private static DateTime? Clock(string line)
        {
            var m = s_clock.Match(line);
            return m.Success && DateTime.TryParseExact(m.Groups[1].Value, "ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var t)
                && t.Year >= 2020 ? t : (DateTime?)null;
        }
    }
}
