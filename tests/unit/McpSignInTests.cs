using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using Azom.Mcp;
using Newtonsoft.Json.Linq;

namespace UnitTests
{
    public static class McpSignInTests
    {
        private static JObject Post(HttpClient http, string path, string method, JObject args)
        {
            var body = new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = args };
            var r = http.Send(new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json") });
            return (JObject)JObject.Parse(r.Content.ReadAsStringAsync().Result)["result"]!;
        }

        private static (string Text, bool Failed) Call(HttpClient http, string path)
        {
            var r = Post(http, path, "tools/call", new JObject { ["name"] = "echo", ["arguments"] = new JObject { ["x"] = "a" } });
            return ((string)r["content"]![0]!["text"]!, (bool)r["isError"]!);
        }

        /// <summary>What an app goes through: connect, get a code, call again, be cut off.</summary>
        public static void TestConversation()
        {
            using var server = McpProtocolTests.NewServer(out var signIn, out _);
            server.Start();
            using var http = new HttpClient { BaseAddress = new Uri($"http://localhost:{server.Port}") };
            Assert.True(Call(http, "/mcp/" + signIn.DesktopKey).Text.Contains("Another app, App, is connected"), "one app at a time");
            signIn.Disconnect();
            string path = "/mcp/" + signIn.SetupKey;

            var hello = Post(http, path, "initialize", new JObject { ["protocolVersion"] = "2025-06-18", ["clientInfo"] = new JObject { ["name"] = "my\napp" } });
            Assert.Equal("how to", (string?)hello["instructions"], "connects without a code");
            Assert.Equal(4, Post(http, path, "tools/list", new JObject())["tools"]!.Count(), "lists tools without a code");

            var (text, failed) = Call(http, path);
            string code = Regex.Match(text, @"\d{3} \d{3}").Value;
            Assert.True(failed && code.Length == 7 && text.Contains("click AZOM in its left menu") && text.Contains("Help › AI tool support › Local apps") && text.Contains("in the Code box and click Connect"), text);
            Assert.Equal(code, Regex.Match(Call(http, path).Text, @"\d{3} \d{3}").Value, "same code while waiting");
            Assert.Equal("myapp", signIn.Approve(code), "approved under its own name");
            Assert.Equal(("{\"got\":\"a\"}", false), Call(http, path), "call after the code");

            signIn.Disconnect();
            Assert.True(path != "/mcp/" + signIn.SetupKey, "a new address after disconnecting");
            foreach (var dead in new[] { path, "/mcp", "/mcp/" + McpSignIn.NewKey(), "/mcp/claude-code-" + McpSignIn.NewKey() })
            {
                (text, failed) = Call(http, dead);
                Assert.True(failed && text.Contains("isn't valid") && !Regex.IsMatch(text, @"\d{3} \d{3}") && !text.Contains(signIn.SetupKey), dead + ": " + text);
            }
            Assert.True(Regex.IsMatch(Call(http, "/mcp/" + signIn.SetupKey).Text, @"\d{3} \d{3}"), "the new address gets a code");
        }

        public static void TestCodes()
        {
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            int saved = 0;
            var access = new McpAccess();
            Assert.True(McpSignIn.Prepare(access) && !McpSignIn.Prepare(access), "keys made once");
            var s = new McpSignIn(access, () => saved++) { UtcNow = () => now };
            string key = s.SetupKey, desktop = s.DesktopKey;
            Assert.True(McpSignIn.IsKey(key) && McpSignIn.IsKey(desktop) && key != desktop, "keys");
            s.Named(key, "claude-code");
            var (code, minutes) = s.CodeFor(key);
            Assert.Equal(10, minutes, "minutes");
            Assert.True(s.Approve("") == null && s.Approve("12") == null, "not a code");
            Assert.Equal("claude-code", s.Approve(" " + code.Replace(' ', '-') + " "), "spaces and dashes");
            var texts = new McpSignInTexts();
            Assert.True(s.Refusal(key, texts) == null, "let in");
            Assert.True(saved == 1 && !access.App!.KeyHash.Contains(key), "saved, without the key");
            Assert.True(!McpSignIn.Prepare(access) && access.App != null, "kept over a restart");
            string other = s.CodeFor(desktop).Code;
            Assert.True(s.Approve(other) == null && access.App.Name == "claude-code", "a second app can't take over");

            s.Disconnect();
            Assert.True(saved == 2 && s.Refusal(key, texts) == texts.DeadAddress() && s.Approve(code) == null && s.Approve(other) == null, "disconnected; old codes are gone");
            Assert.True(s.SetupKey != key && s.DesktopKey == desktop, "only the key that was used is replaced");

            string late = desktop, first = s.CodeFor(late).Code;
            now += TimeSpan.FromMinutes(9.5);
            var (second, left) = s.CodeFor(late);
            Assert.True(left == 10 && s.Approve(first) == null | first == second, "a code about to expire is replaced");
            now += McpSignIn.CodeLifetime;
            Assert.True(s.Approve(second) == null, "expired");

            var failing = new McpSignIn(access, () => throw new IOException("full"));
            string c = failing.CodeFor(late).Code;
            bool threw = false;
            try { failing.Approve(c); } catch (IOException) { threw = true; }
            Assert.True(threw && access.App == null && failing.Refusal(late, texts) != null, "an app that can't be saved isn't let in");

            Assert.Equal("Claude Desktop", s.Approve(s.CodeFor(desktop).Code), "the extension");
            key = s.SetupKey;
            s.Disconnect();
            Assert.True(s.DesktopKey != desktop && s.SetupKey == key, "the extension's key is replaced");

            var stale = new McpAccess { Key = McpSignIn.NewKey(), DesktopKey = McpSignIn.NewKey(), App = new McpApp { Name = "old", KeyHash = "x" } };
            Assert.True(McpSignIn.Prepare(stale) && stale.App == null, "an app whose key is gone is dropped");
        }
    }
}
