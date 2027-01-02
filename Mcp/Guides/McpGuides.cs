using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    /// <summary>What the model reads about AZOM: its own short guides (embedded, English),
    /// and the online guides, which are for the user. Host-free.</summary>
    internal static class McpGuides
    {
        internal const string OnlineIndex = "https://azom.app/guides/";
        private const string ResourcePrefix = "Azom.Mcp.Guides.";

        /// <summary>Slugs: the online guides on the same subject.</summary>
        internal static readonly (string Topic, string Title, string Covers, string[] Slugs)[] Topics =
        {
            ("making-changes", "Making changes", "How to change settings safely, what a change applies to, undo. Read this first.", new string[0]),
            ("profiles", "How profiles work", "The profile lists, when SimHub switches them, setting one up for a game", new[] { "import-a-profile" }),
            ("ffb-tuning", "Tuning force feedback", "From what the user feels to the setting to change", new[] { "configure-the-wheelbase", "lfe-effects" }),
            ("equalizer-and-curve", "Equalizer and output curve", "What each band and curve point does, with example curves", new[] { "configure-the-wheelbase" }),
            ("pedals", "Pedals", "Ranges, curves, load cell, mBooster feel, vibration", new[] { "pedals-and-handbrake", "mbooster", "pedal-haptics" }),
            ("dashboards", "Dashboards and channels", "Picking a dashboard, feeding its fields, formulas", new[] { "dashboard-and-channels", "wheel-files" }),
            ("dashboard-design", "Making a dashboard", "How to go about making or changing a dashboard, layout and sizes per screen. Read this before create_dashboard.", new[] { "wheel-files" }),
            ("dashboard-elements", "Dashboard elements", "Reference for edit_dashboard: every element, property, binding and format", new[] { "wheel-files" }),
            ("troubleshooting", "Troubleshooting", "Missing devices, settings without effect, fading force", new[] { "add-your-device", "diagnostics-and-bug-reports" }),
        };

        internal static readonly (string Slug, string Title, string Covers, string[] Areas)[] Online =
        {
            ("getting-started", "Getting Started", "From the download to a connected wheel", new string[0]),
            ("install-the-plugin", "Install the Plugin", "Every screen of the install", new string[0]),
            ("linux-setup", "Linux Setup", "SimHub under Wine", new string[0]),
            ("add-your-device", "Add Your Device", "Register the wheel as a SimHub device", new string[0]),
            ("import-a-profile", "Import a Profile", "Load a Pit House preset, with a diff before applying", new string[0]),
            ("configure-the-wheelbase", "Configure the Wheelbase", "Rotation, FFB strength, damping, equalizer, output curve", new[] { "base", "base_options", "base_lights" }),
            ("lfe-effects", "LFE Effects", "Low-frequency vibration through the wheelbase", new[] { "lfe" }),
            ("pedals-and-handbrake", "Pedals & Handbrake", "Range, direction, calibration, output curves", new[] { "pedals", "handbrake" }),
            ("mbooster", "mBooster", "Active pedal feel and vibration", new[] { "mbooster" }),
            ("pedal-haptics", "Pedal Haptics", "S12 vibration units", new[] { "pedal_haptics" }),
            ("ab9-shifter", "AB9 Active Shifter", "Shift pattern, mechanical feel, vibration", new[] { "ab9" }),
            ("hgp-sgp-shifters", "HGP & SGP Shifters", "H-pattern and sequential shifters", new[] { "shifter" }),
            ("stalks", "Multi-Function Stalks", "As a button box or as keyboard keys", new[] { "stalks" }),
            ("wheel-leds-and-knobs", "Wheel LEDs & Knobs", "RPM lights, knob rings, idle effects", new[] { "wheel", "wheel_leds" }),
            ("atsr-led-profiles", "Advanced LEDs with ATSR", "Telemetry-driven LED effects from ATSR-EVO", new string[0]),
            ("dashboard-and-channels", "Dashboard & Channels", "Telemetry on the wheel's screen, every channel's source", new[] { "wheel_screen", "dash", "channels" }),
            ("wheel-files", "Wheel Files & Dashboard Upload", "Upload dashboards, convert SimHub ones", new string[0]),
            ("controls-and-actions", "Controls & Actions", "Bind wheel buttons to AZOM actions", new string[0]),
            ("control-mapper", "Control Mapper", "Several wheels as one virtual controller", new string[0]),
            ("properties-and-actions", "Properties & Actions Reference", "Every AzomPlugin property and action", new string[0]),
            ("sdk-and-iracing", "SDK & iRacing", "The embedded MOZA SDK server, 360 Hz in iRacing", new string[0]),
            ("options", "Plugin Options", "Plugin-wide switches, updates, device definitions", new[] { "options" }),
            ("diagnostics-and-bug-reports", "Diagnostics & Bug Reports", "The Help tab: reports for support", new string[0]),
        };

        internal static string UrlOf(string slug) => OnlineIndex + slug + "/";

        /// <summary>The online guide for a settings area, or null when there is none.</summary>
        internal static string? ForArea(string area) =>
            Online.Where(g => g.Areas.Contains(area)).Select(g => UrlOf(g.Slug)).FirstOrDefault();

        /// <summary>The model's guide list, and the user's.</summary>
        internal static JObject List() => new JObject
        {
            ["topics"] = new JArray(Topics.Select(t => new JObject { ["topic"] = t.Topic, ["covers"] = t.Covers })),
            ["online_guides"] = OnlineList(),
        };

        internal static JArray OnlineList() => new JArray(Online.Select(g =>
            new JObject { ["title"] = g.Title, ["url"] = UrlOf(g.Slug), ["covers"] = g.Covers }));

        /// <summary>A guide, with the online guides on its subject for the user.</summary>
        internal static string Text(string topic)
        {
            string text = Embedded(topic);
            var slugs = Topics.First(t => t.Topic == topic).Slugs;
            return slugs.Length == 0 ? text : text.TrimEnd() + "\n\n## Online guides for the user\n\n" + Links(slugs);
        }

        /// <summary>Markdown links to online guides; all of them when none are named.</summary>
        internal static string Links(params string[] slugs) => string.Join("\n", Online
            .Where(g => slugs.Length == 0 || slugs.Contains(g.Slug)).Select(g => $"- [{g.Title}]({UrlOf(g.Slug)}): {g.Covers}")) + "\n";

        private static string Embedded(string topic)
        {
            using var stream = typeof(McpGuides).Assembly.GetManifestResourceStream(ResourcePrefix + topic + ".md")
                ?? throw new McpToolException($"There is no guide '{topic}'. There are: {string.Join(", ", Topics.Select(t => t.Topic))}.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}
