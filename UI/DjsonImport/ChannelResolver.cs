using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Azom.Diagnostics;
using Newtonsoft.Json.Linq;

namespace Azom.UI.DjsonImport
{
    /// <summary>One channel as the resolver needs to see it: its canonical URL and the
    /// SimHub property Telemetry.json binds it to. Keeping this a plain value rather than
    /// taking <c>DashboardProfileStore</c> directly is what lets the whole conversion
    /// pipeline run outside the plugin — see <c>PluginChannelCatalog</c> for the adapter.</summary>
    public readonly struct ChannelRow
    {
        public string Url { get; }
        public string DefaultProperty { get; }
        /// <summary>Telemetry.json codec name. Decides whether a channel can carry an
        /// arbitrary value or would quantise it.</summary>
        public string Compression { get; }
        /// <summary>Tier cadence in ms (30 / 500 / 2000).</summary>
        public int PackageLevel { get; }

        public ChannelRow(string url, string defaultProperty,
                          string compression = "", int packageLevel = 0)
        {
            Url = url ?? "";
            DefaultProperty = defaultProperty ?? "";
            Compression = compression ?? "";
            PackageLevel = packageLevel;
        }
    }

    /// <summary>A catalog channel repurposed to carry a SimHub value that has no channel
    /// of its own.</summary>
    public sealed class ChannelAllocation
    {
        /// <summary>The canonical channel URL the dashboard will read.</summary>
        public string Url { get; set; } = "";
        /// <summary>What the plugin should evaluate and publish on it — a SimHub property
        /// path, or an NCalc/<c>js:</c> expression.</summary>
        public string Source { get; set; } = "";
        /// <summary>Tier cadence of the borrowed channel, in ms.</summary>
        public int PackageLevel { get; set; }
        /// <summary>What it carries, for the report.</summary>
        public string Label { get; set; } = "";
    }

    /// <summary>How a SimHub property reference was satisfied.</summary>
    public enum ChannelResolution
    {
        /// <summary>Telemetry.json's own <c>simhub_property</c> names this property.</summary>
        Direct,
        /// <summary>Data/DjsonPropertyMap.json <c>aliases</c> redirected it to a channel.</summary>
        Alias,
        /// <summary>Derived in wheel JS from channels that do exist.</summary>
        Synthetic,
        /// <summary>Known dead end — no channel exists and none is derivable.</summary>
        Unmappable,
        /// <summary>No channel of its own, so a spare catalog channel was borrowed and
        /// the plugin will publish SimHub's value on it.</summary>
        Allocated,
        /// <summary>Not in any table, and no spare channel was available.</summary>
        Unknown,
    }

    /// <summary>One resolved property reference.</summary>
    public readonly struct ResolvedProperty
    {
        public ChannelResolution Kind { get; }
        /// <summary>A JavaScript fragment producing the value, for the wheel's
        /// <c>binding.methods[0]</c>. Empty when <see cref="IsUsable"/> is false.</summary>
        public string Js { get; }
        /// <summary>Channel URLs this fragment reads. Reported so the caller knows
        /// which channels the dashboard depends on.</summary>
        public IReadOnlyList<string> Urls { get; }
        /// <summary>Why it could not be resolved. Empty on success.</summary>
        public string Reason { get; }

        public ResolvedProperty(ChannelResolution kind, string js, IReadOnlyList<string> urls, string reason)
        {
            Kind = kind;
            Js = js;
            Urls = urls;
            Reason = reason;
        }

        public bool IsUsable => Kind == ChannelResolution.Direct
                             || Kind == ChannelResolution.Alias
                             || Kind == ChannelResolution.Synthetic
                             || Kind == ChannelResolution.Allocated;

        public static ResolvedProperty Fail(ChannelResolution kind, string reason)
            => new ResolvedProperty(kind, "", Array.Empty<string>(), reason);
    }

    /// <summary>
    /// Maps a SimHub property path (<c>[DataCorePlugin.GameData.NewData.SpeedKmh]</c>) onto
    /// a MOZA channel URL, then onto the <c>Telemetry.get("…").value</c> call the wheel's
    /// JS engine understands.
    ///
    /// <para>Three layers, tried in order: Telemetry.json's own <c>simhub_property</c>
    /// reverse index, then the alias table, then the synthetic-expression table. Anything
    /// still unresolved is reported rather than silently dropped.</para>
    ///
    /// <para>Referencing a channel is free: the plugin streams the wheel's whole live
    /// catalog regardless of what the dashboard binds (see the <c>profile = null</c> comment
    /// in <c>DashboardBindingCoordinator</c>), so there is no per-dashboard channel budget
    /// to allocate against here.</para>
    /// </summary>
    public sealed class ChannelResolver
    {
        // simhub property (normalised) -> channel url
        private readonly Dictionary<string, string> _direct =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Bare leaf name -> channel url, for SimHub's shorthand: a dashboard may write
        // [BestLapTime] for [DataCorePlugin.GameData.BestLapTime], and real community
        // dashboards do so constantly. Only GameData properties are indexed here — that
        // is the namespace SimHub resolves the shorthand against.
        private readonly Dictionary<string, string> _byLeaf =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _aliases =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Property claimed by several catalog channels -> the one it binds to.
        private readonly Dictionary<string, string> _primary =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _synthetic =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _unmappable =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _stringValued =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Every URL declared in Telemetry.json, for validating table targets.</summary>
        private readonly HashSet<string> _knownUrls =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The channels there are, for <see cref="DashboardCarrier.Assign"/>.</summary>
        internal IReadOnlyList<ChannelRow> Catalog { get; }

        /// <summary>Takes what no channel has. Null: such properties are dropped. One per
        /// conversion, since the borrowed channels are settings of the dashboard.</summary>
        internal DashboardCarrier? Carrier { get; set; }

        /// <summary>Knows the dashboard's variables and options. Null without a JavaScript engine.</summary>
        internal DashboardFormulas? Formulas { get; set; }

        // CH(v1/gameData/Foo) inside a synthetic template.
        private static readonly Regex ChTokenRegex =
            new Regex(@"CH\(\s*([A-Za-z0-9_/.&=]+)\s*\)",
                RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public ChannelResolver(IEnumerable<ChannelRow> catalog)
        {
            var rows = catalog as IReadOnlyList<ChannelRow> ?? new List<ChannelRow>(catalog);

            Catalog = rows;

            // Every URL claiming each property, so the choice between them can't
            // depend on the order the catalog arrives in.
            var claims = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in rows)
            {
                if (string.IsNullOrEmpty(entry.Url)) continue;
                _knownUrls.Add(entry.Url);

                // Plugin-locked channels resolve internally and are never a
                // target for a dashboard binding.
                if (entry.DefaultProperty.StartsWith("@internal/", StringComparison.Ordinal)) continue;
                if (string.IsNullOrWhiteSpace(entry.DefaultProperty)) continue;

                string key = Normalize(entry.DefaultProperty);
                if (!claims.TryGetValue(key, out var urls))
                {
                    urls = new List<string>(1);
                    claims[key] = urls;
                }
                if (!urls.Contains(entry.Url, StringComparer.OrdinalIgnoreCase)) urls.Add(entry.Url);
            }

            LoadPropertyMap();

            const string gameData = "DataCorePlugin.GameData.";
            foreach (var claim in claims)
            {
                string url = PickPrimary(claim.Key, claim.Value);
                _direct[claim.Key] = url;
                if (claim.Key.StartsWith(gameData, StringComparison.OrdinalIgnoreCase))
                {
                    string leaf = claim.Key.Substring(gameData.Length);
                    if (leaf.Length > 0) _byLeaf[leaf] = url;
                }
            }
        }

        /// <summary>The channel a property binds to when several claim it: the
        /// <c>primary</c> table in DjsonPropertyMap.json, else the ordinal-first URL.</summary>
        private string PickPrimary(string key, List<string> urls)
        {
            if (urls.Count == 1) return urls[0];
            if (_primary.TryGetValue(key, out var primary))
            {
                foreach (var u in urls)
                    if (string.Equals(u, primary, StringComparison.OrdinalIgnoreCase)) return u;
            }
            var sorted = new List<string>(urls);
            sorted.Sort(StringComparer.Ordinal);
            MozaLog.Warn($"[AZOM] DjsonPropertyMap: '{key}' is claimed by {string.Join(", ", sorted)} "
                       + $"with no primary entry — using {sorted[0]}");
            return sorted[0];
        }

        /// <summary>Strip the optional <c>NewData.</c> segment so both spellings of a
        /// GameData property — SimHub dashboards write <c>GameData.NewData.SpeedKmh</c>,
        /// Telemetry.json writes <c>GameData.SpeedKmh</c> — hit the same key.</summary>
        internal static string Normalize(string? property)
        {
            string p = (property ?? "").Trim();
            return p.Replace("DataCorePlugin.GameData.NewData.", "DataCorePlugin.GameData.");
        }

        private void LoadPropertyMap()
        {
            var root = LoadEmbeddedJson("Azom.Data.DjsonPropertyMap.json");
            if (root == null) return;

            CopySection(root["aliases"] as JObject, _aliases, validateUrl: true);
            CopySection(root["primary"] as JObject, _primary, validateUrl: true);
            CopySection(root["synthetic"] as JObject, _synthetic, validateUrl: false);
            CopySection(root["unmappable"] as JObject, _unmappable, validateUrl: false);
            CopySection(root["string_valued"] as JObject, _stringValued, validateUrl: false);
        }

        private void CopySection(JObject? section, Dictionary<string, string> into, bool validateUrl)
        {
            if (section == null) return;
            foreach (var prop in section.Properties())
            {
                // Leading-underscore keys are documentation, and only string values
                // are entries — the _comment arrays are not.
                if (prop.Name.StartsWith("_", StringComparison.Ordinal)) continue;
                if (prop.Value?.Type != JTokenType.String) continue;

                string value = ((string?)prop.Value ?? "").Trim();
                if (value.Length == 0) continue;

                // A table pointing at a URL that no longer exists would fail silently
                // on the wheel (the widget just reads NaN), so reject it at load.
                if (validateUrl && !_knownUrls.Contains(value))
                {
                    MozaLog.Warn($"[AZOM] DjsonPropertyMap: alias '{prop.Name}' targets "
                               + $"unknown channel '{value}' — ignored");
                    continue;
                }

                into[Normalize(prop.Name)] = value;
            }
        }

        private static JObject? LoadEmbeddedJson(string logicalName)
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using var stream = asm.GetManifestResourceStream(logicalName);
                if (stream == null)
                {
                    MozaLog.Warn($"[AZOM] DjsonImport: embedded resource '{logicalName}' not found");
                    return null;
                }
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return JObject.Parse(reader.ReadToEnd());
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] DjsonImport: failed to load '{logicalName}': {ex.Message}");
                return null;
            }
        }

        /// <summary>Resolve one SimHub property path to a wheel-side JS fragment.</summary>
        public ResolvedProperty Resolve(string? property)
        {
            string key = Normalize(property);
            if (key.Length == 0) return ResolvedProperty.Fail(ChannelResolution.Unknown, "empty property");

            if (Formulas != null && Formulas.Fixed.TryGetValue(key, out var fixedValue))
                return new ResolvedProperty(ChannelResolution.Synthetic, fixedValue == null ? "null" : DashboardCarrier.Literal(fixedValue),
                                            Array.Empty<string>(), "");

            if (_direct.TryGetValue(key, out var url))
                return Read(ChannelResolution.Direct, url);

            if (_aliases.TryGetValue(key, out var aliased))
                return Read(ChannelResolution.Alias, aliased);

            // SimHub's bare-name shorthand, tried after the alias table so an explicit
            // alias can still redirect a name the catalog also happens to carry.
            if (key.IndexOf('.') < 0 && _byLeaf.TryGetValue(key, out var byLeaf))
                return Read(ChannelResolution.Alias, byLeaf);

            if (_synthetic.TryGetValue(key, out var template))
                return ExpandSynthetic(template, key);

            // Inside a formula for the wheel there is no text to read; a text item that only
            // shows such a property is carried by BindingTranslator.
            if (_stringValued.TryGetValue(key, out var textReason))
            {
                return ResolvedProperty.Fail(ChannelResolution.Unmappable,
                    $"{textReason} — a formula on the wheel can't use it");
            }

            // A documented dead end is still worth carrying over SimHub: the note only
            // says the wheel has no channel of its own for it, which is exactly what a
            // borrowed channel fixes.
            _unmappable.TryGetValue(key, out var reason);

            var borrowed = Allocate(property!, key);
            if (borrowed.HasValue) return borrowed.Value;

            if (reason != null)
                return ResolvedProperty.Fail(ChannelResolution.Unmappable, reason);

            return ResolvedProperty.Fail(ChannelResolution.Unknown,
                "no channel in Telemetry.json and no entry in DjsonPropertyMap.json");
        }

        /// <summary>Whether the wheel has a channel of its own for the property.</summary>
        internal bool HasChannel(string property)
        {
            string key = Normalize(property);
            return _direct.ContainsKey(key) || _aliases.ContainsKey(key) || _synthetic.ContainsKey(key)
                || key.IndexOf('.') < 0 && _byLeaf.ContainsKey(key);
        }

        /// <summary>
        /// Ask for a borrowed channel for <paramref name="source"/>, a SimHub property path or a
        /// whole expression. The same source shares one. Null when nothing can be borrowed.
        /// </summary>
        public ResolvedProperty? Allocate(string source, string? cacheKey = null)
        {
            string trimmed = (source ?? "").Trim();
            if (Carrier == null || trimmed.Length == 0) return null;
            return new ResolvedProperty(ChannelResolution.Allocated, Carrier.AskSource(trimmed, cacheKey ?? trimmed, Formulas?.IsText(trimmed) == true).Token, Array.Empty<string>(), "");
        }

        private static ResolvedProperty Read(ChannelResolution kind, string url)
            => new ResolvedProperty(kind, ChannelRead(url), new[] { url }, "");

        /// <summary>The wheel-side read for one channel. Double quotes match the
        /// dominant ground-truth form and survive JSON escaping unambiguously.</summary>
        internal static string ChannelRead(string url) => $"Telemetry.get(\"{url}\").value";

        private ResolvedProperty ExpandSynthetic(string template, string key)
        {
            var urls = new List<string>();
            bool bad = false;
            string badUrl = "";

            string js = ChTokenRegex.Replace(template, m =>
            {
                string u = m.Groups[1].Value;
                if (!_knownUrls.Contains(u)) { bad = true; badUrl = u; return "NaN"; }
                if (!urls.Contains(u)) urls.Add(u);
                return ChannelRead(u);
            });

            if (bad)
                return ResolvedProperty.Fail(ChannelResolution.Unmappable,
                    $"synthetic expression for '{key}' references unknown channel '{badUrl}'");

            return new ResolvedProperty(ChannelResolution.Synthetic, js, urls, "");
        }
    }
}
