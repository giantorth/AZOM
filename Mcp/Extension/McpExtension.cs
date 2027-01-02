using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    /// <summary>
    /// The Claude Desktop extension (.mcpb): Claude's own connectors are reached from
    /// Anthropic's servers, so a localhost address needs this instead. The script
    /// reads the port from mcp.json and makes its own key. Host-free.
    /// </summary>
    internal static class McpExtension
    {
        internal const string FileName = "azom.mcpb";
        private const string ScriptResource = "Azom.Mcp.Extension.index.js";

        internal static byte[] Build(IMcpContent content)
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                Add(zip, "manifest.json", Manifest(content).ToString(Formatting.Indented));
                Add(zip, "server/index.js", Script());
                Add(zip, "server/offline.json", Offline(content).ToString(Formatting.None));
            }
            return ms.ToArray();
        }

        private static void Add(ZipArchive zip, string name, string text)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
            writer.Write(text);
        }

        private static string Script()
        {
            using var reader = new StreamReader(typeof(McpExtension).Assembly.GetManifestResourceStream(ScriptResource)
                ?? throw new InvalidOperationException(ScriptResource + " is missing"));
            return reader.ReadToEnd();
        }

        private static JObject Manifest(IMcpContent content) => new JObject
        {
            ["manifest_version"] = "0.3",
            ["name"] = "azom",
            ["display_name"] = "AZOM",
            ["version"] = SemVer(content.ServerVersion),
            ["description"] = "Explain, tune and change MOZA sim racing settings in the AZOM SimHub plugin",
            ["author"] = new JObject { ["name"] = "AZOM", ["url"] = "https://github.com/giantorth/AZOM" },
            ["homepage"] = "https://github.com/giantorth/AZOM",
            ["documentation"] = McpGuides.OnlineIndex,
            ["server"] = new JObject
            {
                ["type"] = "node",
                ["entry_point"] = "server/index.js",
                ["mcp_config"] = new JObject { ["command"] = "node", ["args"] = new JArray("${__dirname}/server/index.js") },
            },
            ["tools"] = new JArray(content.Tools.Select(t => new JObject { ["name"] = t.Name, ["description"] = t.Title })),
            ["compatibility"] = new JObject { ["platforms"] = new JArray("win32") },
        };

        /// <summary>Manifests need major.minor.patch; a development build may have less or more.</summary>
        internal static string SemVer(string version)
        {
            var m = Regex.Match(version, @"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?");
            return m.Success ? m.Value : "0.0.0";
        }

        /// <summary>What the script answers while SimHub isn't running.</summary>
        private static JObject Offline(IMcpContent content)
        {
            var protocol = new McpProtocol(content);
            var results = new JObject();
            foreach (var method in new[] { "initialize", "tools/list", "prompts/list", "resources/list", "resources/templates/list" })
            {
                var reply = protocol.Handle(new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method }.ToString(), _ => null);
                results[method] = JObject.Parse(reply.Json!)["result"];
            }
            var init = results["initialize"]!;
            results["server/discover"] = new JObject
            {
                ["supportedVersions"] = new JArray(new[] { McpProtocol.ModernVersion }.Concat(McpProtocol.LegacyVersions)),
                ["capabilities"] = init["capabilities"]!.DeepClone(),
                ["instructions"] = init["instructions"]!.DeepClone(),
            };
            return new JObject { ["versions"] = new JArray(McpProtocol.LegacyVersions), ["results"] = results };
        }

        /// <summary>The commands that add the server to an app, for the Help tab.</summary>
        internal static string ClaudeCodeCommand(string url) => "claude mcp add --transport http -s user azom " + url;
        internal static string CodexCommand(string url) => "codex mcp add azom --url " + url;
    }
}
