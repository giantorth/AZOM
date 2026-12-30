using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Azom.Mcp;
using Newtonsoft.Json.Linq;

namespace UnitTests
{
    internal sealed class FakeMcpContent : IMcpContent
    {
        public string ServerVersion => "9.9";
        public string Instructions => "how to";
        public IReadOnlyList<McpTool> Tools { get; } = new[]
        {
            new McpTool
            {
                Name = "echo", Title = "Echo", Description = "d",
                InputSchema = JObject.Parse("{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"string\"}},\"required\":[\"x\"]}"),
                Run = a => new JObject { ["got"] = a["x"] },
            },
            new McpTool { Name = "refuse", Run = _ => throw new McpToolException("not today") },
            new McpTool { Name = "draw", Blocks = true, Run = _ => new JArray(new JObject { ["type"] = "image", ["data"] = "AA==", ["mimeType"] = "image/png" }) },
            new McpTool { Name = "crash", Run = _ => throw new InvalidOperationException("boom") },
        };
        public IReadOnlyList<McpPrompt> Prompts { get; } = new[]
        {
            new McpPrompt { Name = "p", Text = a => "for " + (a.TryGetValue("game", out var g) ? g : "any") },
        };
        public IReadOnlyList<McpResource> Resources { get; } = new[]
        {
            new McpResource { Uri = "azom://guide/ü", Name = "g", Text = () => "# text" },
        };
    }

    public static class McpProtocolTests
    {
        private static readonly McpProtocol Proto = new McpProtocol(new FakeMcpContent());

        private static (int Status, JToken? Json) Send(string body, params (string, string)[] headers)
        {
            var map = headers.ToDictionary(h => h.Item1, h => h.Item2, StringComparer.OrdinalIgnoreCase);
            var r = Proto.Handle(body, n => map.TryGetValue(n, out var v) ? v : null);
            return (r.Status, r.Json == null ? null : JToken.Parse(r.Json));
        }

        private static (int Status, JToken? Json) Modern(string method, JObject? args = null, string? name = null,
            string version = "2026-07-28", string? headerMethod = null)
        {
            args = args == null ? new JObject() : (JObject)args.DeepClone();
            args["_meta"] = new JObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = version,
                ["io.modelcontextprotocol/clientCapabilities"] = new JObject(),
            };
            var headers = new List<(string, string)> { ("MCP-Protocol-Version", version), ("Mcp-Method", headerMethod ?? method) };
            if (name != null) headers.Add(("Mcp-Name", name));
            return Send(new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = args }.ToString(), headers.ToArray());
        }

        private static int Code(JToken? json) => (int)json!["error"]!["code"]!;

        public static void TestDiscover()
        {
            var (status, json) = Modern("server/discover");
            var r = json!["result"]!;
            Assert.Equal(200, status, "status");
            Assert.Equal("complete", (string?)r["resultType"], "resultType");
            Assert.Equal("2026-07-28", (string?)r["supportedVersions"]![0], "version");
            Assert.True(r["ttlMs"] != null && r["cacheScope"] != null, "cache fields");
            Assert.Equal("9.9", (string?)r["_meta"]!["io.modelcontextprotocol/serverInfo"]!["version"], "server info");
        }

        public static void TestModernCall()
        {
            var (status, json) = Modern("tools/call", JObject.Parse("{\"name\":\"echo\",\"arguments\":{\"x\":\"hé\"}}"), "echo");
            Assert.Equal(200, status, "status");
            Assert.Equal("{\"got\":\"hé\"}", (string?)json!["result"]!["content"]![0]!["text"], "text");
            Assert.Equal(false, (bool)json["result"]!["isError"]!, "isError");
        }

        public static void TestToolFailuresAreResults()
        {
            foreach (var (tool, text) in new[] { ("refuse", "not today"), ("crash", "boom"), ("echo", "needs the argument 'x'") })
            {
                var (status, json) = Modern("tools/call", new JObject { ["name"] = tool }, tool);
                Assert.Equal(200, status, tool);
                Assert.Equal(true, (bool)json!["result"]!["isError"]!, tool);
                Assert.True(((string)json["result"]!["content"]![0]!["text"]!).Contains(text), tool + " text");
            }
            var unknownArg = Modern("tools/call", JObject.Parse("{\"name\":\"echo\",\"arguments\":{\"x\":\"a\",\"y\":1}}"), "echo");
            Assert.True(((string)unknownArg.Json!["result"]!["content"]![0]!["text"]!).Contains("no argument 'y'"), "unknown argument");
        }

        public static void TestPicturesAreBlocks()
        {
            var block = Modern("tools/call", new JObject { ["name"] = "draw" }, "draw").Json!["result"]!["content"]![0]!;
            Assert.Equal(("image", "image/png"), ((string)block["type"]!, (string)block["mimeType"]!), "block");
        }

        public static void TestModernErrors()
        {
            var r = Modern("tools/list", version: "1900-01-01");
            Assert.Equal((400, -32022), (r.Status, Code(r.Json)), "version");
            Assert.True(r.Json!["error"]!["data"]!["supported"]!.Any(v => (string?)v == "2026-07-28"), "supported list");
            r = Modern("nope");
            Assert.Equal((404, -32601), (r.Status, Code(r.Json)), "method");
            r = Modern("ping");
            Assert.Equal(-32601, Code(r.Json), "ping is legacy only");
            r = Modern("tools/list", headerMethod: "tools/call");
            Assert.Equal((400, -32020), (r.Status, Code(r.Json)), "method header");
            r = Modern("tools/call", new JObject { ["name"] = "echo" });
            Assert.Equal((400, -32020), (r.Status, Code(r.Json)), "missing name header");
            r = Send("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", ("MCP-Protocol-Version", "2026-07-28"), ("Mcp-Method", "tools/list"));
            Assert.Equal((400, -32602), (r.Status, Code(r.Json)), "missing _meta");
            r = Modern("resources/read", new JObject { ["uri"] = "azom://none" }, "azom://none");
            Assert.Equal(-32602, Code(r.Json), "resource not found");
        }

        public static void TestEncodedNameHeader()
        {
            string uri = "azom://guide/ü";
            var r = Modern("resources/read", new JObject { ["uri"] = uri }, "=?base64?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(uri)) + "?=");
            Assert.Equal("# text", (string?)r.Json!["result"]!["contents"]![0]!["text"], "read");
            r = Modern("resources/read", new JObject { ["uri"] = uri }, "=?base64?***?=");
            Assert.Equal(-32020, Code(r.Json), "bad base64");
        }

        public static void TestLegacyHandshake()
        {
            var r = Send("{\"jsonrpc\":\"2.0\",\"id\":0,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{}}}");
            Assert.Equal("2025-06-18", (string?)r.Json!["result"]!["protocolVersion"], "echoed version");
            Assert.True(r.Json["result"]!["resultType"] == null, "no modern fields");
            r = Send("{\"jsonrpc\":\"2.0\",\"id\":0,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2099-01-01\"}}");
            Assert.Equal("2025-11-25", (string?)r.Json!["result"]!["protocolVersion"], "offered version");
            r = Send("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", ("MCP-Protocol-Version", "2025-06-18"));
            Assert.Equal((202, null), (r.Status, r.Json), "notification");
            r = Send("{\"jsonrpc\":\"2.0\",\"id\":\"a\",\"method\":\"tools/list\",\"params\":{\"_meta\":{\"progressToken\":1}}}", ("MCP-Protocol-Version", "2025-06-18"));
            Assert.Equal(4, r.Json!["result"]!["tools"]!.Count(), "tools");
            r = Send("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"nope\"}");
            Assert.Equal((200, -32601), (r.Status, Code(r.Json)), "unknown method");
            r = Send("[{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"},{\"jsonrpc\":\"2.0\",\"method\":\"notifications/x\"}]");
            Assert.Equal(1, r.Json!.Count(), "batch");
        }

        public static void TestMalformed()
        {
            foreach (var body in new[] { "", "{", "{} x", "[]", "3", "{\"id\":1}", "{\"jsonrpc\":\"2.0\",\"id\":null,\"method\":\"ping\"}",
                         "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"params\":[1]}" })
                Assert.Equal(400, Send(body).Status, body);
        }

        // ===== HTTP =====

        /// <summary>A server, and the key of the one app it lets in.</summary>
        internal static McpHttpServer NewServer(out McpSignIn signIn, out string key, int port = 0)
        {
            var access = new McpAccess();
            McpSignIn.Prepare(access);
            signIn = new McpSignIn(access, () => { });
            key = signIn.SetupKey;
            signIn.Approve(signIn.CodeFor(key).Code);
            return new McpHttpServer(Proto, signIn, () => new McpSignInTexts(), port);
        }

        private static string s_key = "";
        private static McpSignIn s_signIn = null!;

        private static void WithServer(Action<McpHttpServer, HttpClient> run)
        {
            using var server = NewServer(out s_signIn, out s_key);
            server.Start();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
            run(server, http);
        }

        private static HttpResponseMessage Post(HttpClient http, string body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}",
            string? host = null, string? origin = null, string? path = null, bool chunked = false)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, path ?? "/mcp/" + s_key) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (host != null) req.Headers.Host = host;
            if (origin != null) req.Headers.TryAddWithoutValidation("Origin", origin);
            if (chunked) req.Headers.TransferEncodingChunked = true;
            return http.Send(req);
        }

        public static void TestHttpAccess() => WithServer((server, http) =>
        {
            Assert.Equal(200, (int)Post(http).StatusCode, "authorized");
            Assert.Equal(1L, server.Requests, "request count");
            Assert.Equal(200, (int)Post(http, chunked: true).StatusCode, "chunked");
            Assert.Equal(403, (int)Post(http, origin: "null", body: new string('x', 100_000)).StatusCode, "refusal over unread body");
            Assert.Equal(403, (int)Post(http, host: "evil.example").StatusCode, "foreign host");
            Assert.Equal(403, (int)Post(http, origin: "https://evil.example").StatusCode, "foreign origin");
            Assert.Equal(403, (int)Post(http, origin: "null").StatusCode, "null origin");
            Assert.Equal(200, (int)Post(http, origin: "http://localhost:6274").StatusCode, "local origin");
            foreach (var path in new[] { "/", "/mcp/", "/mcp/short", "/mcp/" + s_key + "/x", "/mcpx", "/.well-known/oauth-protected-resource" })
                Assert.Equal(404, (int)Post(http, path: path).StatusCode, path);
            var get = new HttpRequestMessage(HttpMethod.Get, "/mcp/" + s_key);
            Assert.Equal(405, (int)http.Send(get).StatusCode, "GET");
        });

        public static void TestHttpRawRequests() => WithServer((server, http) =>
        {
            string Raw(string text)
            {
                using var c = new TcpClient("127.0.0.1", server.Port);
                var s = c.GetStream();
                var b = Encoding.ASCII.GetBytes(text);
                s.Write(b, 0, b.Length);
                c.Client.Shutdown(SocketShutdown.Send);
                return new StreamReader(s).ReadToEnd().Split('\r')[0];
            }
            string head = $"POST /mcp/{s_key} HTTP/1.1\r\nHost: localhost:{server.Port}\r\nContent-Type: application/json\r\n";
            Assert.Equal("HTTP/1.1 411 Length Required", Raw(head + "\r\n"), "no length");
            Assert.Equal("HTTP/1.1 413 Payload Too Large", Raw(head + "Content-Length: 99999999\r\n\r\n"), "too large");
            Assert.Equal("HTTP/1.1 400 Bad Request", Raw(head + "Content-Length: 5\r\nContent-Length: 6\r\n\r\nabcde"), "repeated length");
            Assert.Equal("HTTP/1.1 400 Bad Request", Raw(head + "Content-Length: 10\r\n\r\nabc"), "truncated");
            Assert.Equal("HTTP/1.1 400 Bad Request", Raw("nonsense\r\n\r\n"), "request line");
            Assert.Equal("HTTP/1.1 403 Forbidden", Raw("POST /mcp HTTP/1.1\r\n\r\n"), "no host");
            Assert.Equal("HTTP/1.1 431 Request Header Fields Too Large", Raw("POST /mcp HTTP/1.1\r\nX: " + new string('a', 40_000)), "huge header");
            Assert.Equal("", Raw(""), "closed at once");
        });

        public static void TestPortInUse() => WithServer((server, _) =>
        {
            using var second = NewServer(out var otherSignIn, out string otherKey, server.Port);
            bool failed = false;
            try { second.Start(); } catch (SocketException) { failed = true; }
            Assert.True(failed, "a taken port must not start");
        });

        public static void TestLocalHostNames()
        {
            foreach (var ok in new[] { "localhost", "LOCALHOST:1", "127.0.0.1:40290", "[::1]:5", "[::1]" })
                Assert.True(McpHttpServer.IsLocalHost(ok), ok);
            foreach (var bad in new[] { null, "", "localhost.evil.com", "127.0.0.1.evil.com:80", "localhost:80@evil", "[::1]x", "[::1", "0.0.0.0", "192.168.1.2", "localhost:" })
                Assert.True(!McpHttpServer.IsLocalHost(bad), bad ?? "null");
        }

        public static void TestAccessFile()
        {
            string dir = Path.Combine(Path.GetTempPath(), "azom-mcp-" + Guid.NewGuid().ToString("N")), path = Path.Combine(dir, "mcp.json");
            try
            {
                Assert.True(McpAccess.Load(path) == null, "missing file");
                var a = new McpAccess { Port = 1234, Key = "k" };
                a.App = new McpApp { Name = "App", KeyHash = "h", Added = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) };
                a.Save(path);
                a.Save(path);
                var b = McpAccess.Load(path)!;
                Assert.Equal((1234, "k", "App", "h", a.App.Added), (b.Port, b.Key, b.App!.Name, b.App.KeyHash, b.App.Added), "round trip");
                File.WriteAllText(path, "{\"port\":1,\"token\":\"old\",\"app\":{}}");
                Assert.True(McpAccess.Load(path) is { Port: 1, App: null }, "file without an app");
                File.WriteAllText(path, "{\"port\":0}");
                Assert.True(McpAccess.Load(path) == null, "unusable file");
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        }
    }
}
