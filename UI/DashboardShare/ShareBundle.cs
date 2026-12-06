using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Azom.UI.DashboardShare
{
    internal enum ShareProblemCode
    {
        // Errors — the bundle is refused.
        NotBundle,
        TooLarge,
        NewerFormat,
        BadEntry,
        BadManifest,
        BadName,
        BadField,
        BadLicense,
        BadMzdash,
        TooManyNodes,
        ImageMissing,
        ImageExtra,
        ImageBad,
        PreviewBad,
        MappingRejected,
        // Warnings.
        UnknownChannels,
    }

    internal enum MappingRejection
    {
        UnknownChannel,
        NotUsed,
        Empty,
        TooLong,
        Javascript,
        Character,
        Function,
    }

    /// <summary>One finding. Carries a code and arguments, not text — the UI localizes
    /// (<c>ShareUi</c>).</summary>
    internal sealed class ShareProblem
    {
        public ShareProblem(ShareProblemCode code, params string[] args)
        {
            Code = code;
            Args = args ?? Array.Empty<string>();
        }

        public ShareProblemCode Code { get; }
        public string[] Args { get; }
        public bool IsError => Code != ShareProblemCode.UnknownChannels;

        public override string ToString() => Args.Length == 0 ? Code.ToString() : $"{Code}({string.Join(", ", Args)})";

        internal static ShareProblem Mapping(string url, MappingRejection why, string detail = "")
            => new ShareProblem(ShareProblemCode.MappingRejected, url, why.ToString(), detail);
    }

    /// <summary>
    /// <c>manifest.json</c>: what the author says about the dashboard. Everything that can
    /// be derived from the files (display, channels, images) is derived, never stored.
    /// </summary>
    internal sealed class ShareManifest
    {
        public int Format { get; set; } = ShareBundleFormat.FormatVersion;
        /// <summary>Catalog id; "" for a bundle that never went through the catalog.</summary>
        public string Id { get; set; } = "";
        public int Version { get; set; } = 1;
        public string Name { get; set; } = "";
        public string Author { get; set; } = "";
        public string Description { get; set; } = "";
        public List<string> Tags { get; set; } = new List<string>();
        public string License { get; set; } = ShareBundleFormat.DefaultLicense;
        /// <summary>Channel URL → SimHub property path or NCalc formula.</summary>
        public Dictionary<string, string> Mappings { get; set; }
            = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        internal string ToJson()
        {
            var mappings = new JObject();
            foreach (var kv in Mappings.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                mappings[kv.Key] = kv.Value;
            var o = new JObject
            {
                ["format"] = Format,
                ["id"] = Id,
                ["version"] = Version,
                ["name"] = Name,
                ["author"] = Author,
                ["description"] = Description,
                ["tags"] = new JArray(Tags),
                ["license"] = License,
                ["mappings"] = mappings,
            };
            return o.ToString(Formatting.Indented);
        }

        /// <summary>Parse, or null with a problem recorded. Field values are checked by
        /// <see cref="ShareBundleFormat.Validate"/>, not here.</summary>
        internal static ShareManifest? FromJson(string text, List<ShareProblem> problems)
        {
            JObject o;
            try { o = JObject.Parse(text); }
            catch (JsonException)
            {
                problems.Add(new ShareProblem(ShareProblemCode.BadManifest));
                return null;
            }

            if (o["format"]?.Type != JTokenType.Integer)
            {
                problems.Add(new ShareProblem(ShareProblemCode.BadManifest));
                return null;
            }
            int format = (int)o["format"]!;
            if (format > ShareBundleFormat.FormatVersion)
            {
                problems.Add(new ShareProblem(ShareProblemCode.NewerFormat, format.ToString()));
                return null;
            }

            var m = new ShareManifest { Format = format };
            bool ok = true;
            m.Id = Str(o, "id", ref ok, required: false);
            m.Name = Str(o, "name", ref ok, required: true);
            m.Author = Str(o, "author", ref ok, required: false);
            m.Description = Str(o, "description", ref ok, required: false);
            m.License = Str(o, "license", ref ok, required: true);

            var version = o["version"];
            if (version?.Type == JTokenType.Integer) m.Version = (int)version;
            else ok = false;

            if (o["tags"] is JArray tags)
            {
                foreach (var t in tags)
                {
                    if (t.Type != JTokenType.String) { ok = false; break; }
                    m.Tags.Add((string)t!);
                }
            }
            else if (o["tags"] != null) ok = false;

            if (o["mappings"] is JObject mappings)
            {
                foreach (var p in mappings.Properties())
                {
                    if (p.Value.Type != JTokenType.String || m.Mappings.ContainsKey(p.Name)) { ok = false; break; }
                    m.Mappings[p.Name] = (string)p.Value!;
                }
            }
            else if (o["mappings"] != null) ok = false;

            if (!ok)
            {
                problems.Add(new ShareProblem(ShareProblemCode.BadManifest));
                return null;
            }
            return m;
        }

        private static string Str(JObject o, string key, ref bool ok, bool required)
        {
            var t = o[key];
            if (t == null || t.Type == JTokenType.Null)
            {
                if (required) ok = false;
                return "";
            }
            if (t.Type != JTokenType.String) { ok = false; return ""; }
            return (string)t!;
        }
    }

    internal sealed class ShareImage
    {
        public ShareImage(string hex, string ext, byte[] data)
        {
            Hex = hex;
            Ext = ext;
            Data = data;
        }

        /// <summary>Lower-case MD5 of <see cref="Data"/>.</summary>
        public string Hex { get; }
        /// <summary>Lower-case, no dot.</summary>
        public string Ext { get; }
        public byte[] Data { get; }
        public string FileName => Hex + "." + Ext;
    }

    /// <summary>One <c>.azomdash</c>, in memory. See docs/dashboard-sharing.md.</summary>
    internal sealed class ShareBundle
    {
        public ShareManifest Manifest { get; set; } = new ShareManifest();
        public byte[] Mzdash { get; set; } = Array.Empty<byte>();
        public List<ShareImage> Images { get; set; } = new List<ShareImage>();
        /// <summary>PNG previews, one per screen, in screen order.</summary>
        public List<byte[]> Previews { get; set; } = new List<byte[]>();

        // Derived by ShareBundleFormat.Validate.
        public JObject? MzdashRoot { get; internal set; }
        public string MzdashText { get; internal set; } = "";
        public DashboardDisplayInfo? Display { get; internal set; }
        /// <summary>Channels the dashboard reads, in discovery order.</summary>
        public IReadOnlyList<string> Channels { get; internal set; } = Array.Empty<string>();
        public int NodeCount { get; internal set; }
    }
}
