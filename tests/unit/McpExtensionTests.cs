using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Azom.Mcp;
using Newtonsoft.Json.Linq;

namespace UnitTests
{
    public static class McpExtensionTests
    {
        private static string Entry(byte[] mcpb, string name)
        {
            using var zip = new ZipArchive(new MemoryStream(mcpb));
            using var r = new StreamReader(zip.GetEntry(name)!.Open());
            return r.ReadToEnd();
        }

        public static void TestPackage()
        {
            var mcpb = McpExtension.Build(new FakeMcpContent());
            var manifest = JObject.Parse(Entry(mcpb, "manifest.json"));
            Assert.Equal("0.0.0", (string?)manifest["version"], "version of a development build");
            Assert.True(Entry(mcpb, (string)manifest["server"]!["entry_point"]!).Contains("mcp.json"), "script");
            Assert.Equal(4, JObject.Parse(Entry(mcpb, "server/offline.json"))["results"]!["tools/list"]!["tools"]!.Count(), "tools kept");
            Assert.Equal("2.0.1-pr12.abc", McpExtension.SemVer("2.0.1-pr12.abc"), "prerelease");
            Assert.Equal("2.0.0", McpExtension.SemVer("2.0.0.0"), "four parts");
        }

        /// <summary>The script as Claude Desktop runs it, with the server up and without it.
        /// Skipped where Node isn't installed.</summary>
        public static void TestScript()
        {
            string dir = Path.Combine(Path.GetTempPath(), "azom-mcpb-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(dir, "MozaSimHubPlugin"));
            try
            {
                using (var zip = new ZipArchive(new MemoryStream(McpExtension.Build(new FakeMcpContent())))) zip.ExtractToDirectory(dir);
                using (var server = McpProtocolTests.NewServer(out var signIn, out _))
                {
                    server.Start();
                    signIn.Disconnect();
                    void Save() => new McpAccess { Port = server.Port, DesktopKey = signIn.DesktopKey }.Save(Path.Combine(dir, "MozaSimHubPlugin", "mcp.json"));
                    Save();
                    var before = Talk(dir);
                    if (before == null) { Console.WriteLine("     (no node: script not tested)"); return; }
                    Assert.Equal(4, Answer(before, 6)["result"]!["tools"]!.Count(), "not connected: tools");
                    string code = CodeIn(Text(before, 2));
                    Assert.True(code.Length == 7 && code == CodeIn(Text(before, 3)), "calls made together show one code");
                    Assert.Equal("Claude Desktop", signIn.Approve(code), "approved");

                    var on = Talk(dir)!;
                    Assert.Equal(6, on.Length, "one answer per request");
                    Assert.Equal("2025-06-18", (string?)Answer(on, 1)["result"]!["protocolVersion"], "initialize");
                    Assert.Equal("{\"got\":\"hé\"}", Text(on, 2), "call");
                    Assert.Equal("complete", (string?)Answer(on, 3)["result"]!["resultType"], "modern call");
                    Assert.Equal("# text", (string?)Answer(on, 4)["result"]!["contents"]![0]!["text"], "name that needs encoding");
                    Assert.Equal(-32601, (int)Answer(on, 5)["error"]!["code"]!, "error passed on");

                    signIn.Disconnect();
                    Assert.True(Text(Talk(dir)!, 2).Contains("isn't valid"), "old key");
                    Save();
                    Assert.True(CodeIn(Text(Talk(dir)!, 2)).Length == 7, "follows the new key");
                }
                var off = Talk(dir)!;
                Assert.Equal(6, off.Length, "offline: one answer per request");
                Assert.Equal("2025-06-18", (string?)Answer(off, 1)["result"]!["protocolVersion"], "offline initialize");
                Assert.True(Text(off, 2).Contains("click AZOM in its left menu"), "offline call");
                Assert.Equal(4, Answer(off, 6)["result"]!["tools"]!.Count(), "offline tools");
            }
            finally { Directory.Delete(dir, true); }
        }

        private static JToken Answer(JObject[] all, int id) => all.Single(a => (int)a["id"]! == id);
        private static string Text(JObject[] all, int id) => (string)Answer(all, id)["result"]!["content"]![0]!["text"]!;

        private static string CodeIn(string text) => Regex.Match(text, @"\d{3} \d{3}").Value;

        private static ProcessStartInfo Script(string dir)
        {
            var info = new ProcessStartInfo("node", $"\"{Path.Combine(dir, "server", "index.js")}\"")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            };
            info.Environment["LOCALAPPDATA"] = dir;
            return info;
        }

        private static JObject[]? Talk(string dir)
        {
            const string modern = "\"_meta\":{\"io.modelcontextprotocol/protocolVersion\":\"2026-07-28\",\"io.modelcontextprotocol/clientCapabilities\":{}}";
            Process p;
            try { p = Process.Start(Script(dir))!; }
            catch (System.ComponentModel.Win32Exception) { return null; }
            using (p)
            {
                p.ErrorDataReceived += (_, __) => { };
                p.BeginErrorReadLine();
                foreach (var line in new[]
                {
                    "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}",
                    "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
                    "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"echo\",\"arguments\":{\"x\":\"hé\"}}}",
                    "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{" + modern + ",\"name\":\"echo\",\"arguments\":{\"x\":\"a\"}}}",
                    "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"resources/read\",\"params\":{" + modern + ",\"uri\":\"azom://guide/ü\"}}",
                    "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"nope\"}",
                    "{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/list\"}",
                }) p.StandardInput.WriteLine(line);
                p.StandardInput.Close();
                var output = p.StandardOutput.ReadToEndAsync();
                if (!output.Wait(TimeSpan.FromSeconds(20))) { p.Kill(); throw new Exception("the script didn't finish"); }
                return output.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(JObject.Parse).ToArray();
            }
        }
    }
}
