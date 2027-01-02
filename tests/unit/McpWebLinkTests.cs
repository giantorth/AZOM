using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using Azom.Mcp;
using Newtonsoft.Json.Linq;

namespace UnitTests
{
    public static class McpWebLinkTests
    {
        /// <summary>The relay's side of the connection.</summary>
        private sealed class Relay : IDisposable
        {
            private readonly HttpListener _http = new HttpListener();
            public readonly string Url;
            public string Authorization = "";
            private WebSocket _ws = null!;

            public Relay()
            {
                var free = new TcpListener(IPAddress.Loopback, 0);
                free.Start();
                int port = ((IPEndPoint)free.LocalEndpoint).Port;
                free.Stop();
                Url = "ws://127.0.0.1:" + port;
                _http.Prefixes.Add($"http://127.0.0.1:{port}/");
                _http.Start();
            }

            public bool Accept(int ms = 10_000)
            {
                var next = _http.GetContextAsync();
                if (!next.Wait(ms)) return false;
                Assert.Equal("/plugin", next.Result.Request.Url!.AbsolutePath, "path");
                Authorization = next.Result.Request.Headers["Authorization"] ?? "";
                _ws = next.Result.AcceptWebSocketAsync(null).Result.WebSocket;
                return true;
            }

            public (JObject Head, string Body) Ask(JObject headers, string body)
            {
                var bytes = Encoding.UTF8.GetBytes(new JObject { ["id"] = "r1", ["headers"] = headers }.ToString(Newtonsoft.Json.Formatting.None) + "\n" + body);
                // In two frames, like a message a proxy split.
                _ws.SendAsync(new ArraySegment<byte>(bytes, 0, 10), WebSocketMessageType.Text, false, default).Wait();
                _ws.SendAsync(new ArraySegment<byte>(bytes, 10, bytes.Length - 10), WebSocketMessageType.Text, true, default).Wait();
                using var all = new MemoryStream();
                var buffer = new byte[8192];
                using var limit = new CancellationTokenSource(10_000);
                WebSocketReceiveResult part;
                do
                {
                    part = _ws.ReceiveAsync(new ArraySegment<byte>(buffer), limit.Token).Result;
                    all.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);
                string text = Encoding.UTF8.GetString(all.ToArray());
                int end = text.IndexOf('\n');
                return (JObject.Parse(text.Substring(0, end)), text.Substring(end + 1));
            }

            public void Close(int code) => _ws.CloseOutputAsync((WebSocketCloseStatus)code, "", default).Wait();

            public void Dispose() => _http.Close();
        }

        private const string Call = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"echo\",\"arguments\":{\"x\":\"ü€\"}}}";

        private static bool Soon(Func<bool> done)
        {
            for (int i = 0; i < 200 && !done(); i++) Thread.Sleep(25);
            return done();
        }

        public static void TestWebKeys()
        {
            var access = new McpAccess();
            Assert.True(McpSignIn.Prepare(access, web: true) && !McpSignIn.Prepare(access, web: true), "made once");
            Assert.True(access.Secret!.Length == 43 && access.Key.Length == 43 && access.DesktopKey == "", "the relay's lengths, and no extension");
            // From: printf %s A{43} | openssl dgst -sha256 -binary | base64url
            Assert.Equal("DwBzhbb51LfusnSGBa_hqYSgo7-j8BTQnip4TOnlzRo", McpAccess.WebKeyOf(new string('A', 43)), "the relay's hash");
            string key = access.Key;
            access.Key = McpSignIn.NewKey();
            Assert.True(McpSignIn.Prepare(access, web: true) && access.Key != key && access.Key == McpAccess.WebKeyOf(access.Secret!), "an edited file gets a new pair");
        }

        public static void TestConversation()
        {
            using var relay = new Relay();
            var access = new McpAccess();
            McpSignIn.Prepare(access, web: true);
            var signIn = new McpSignIn(access, () => { });
            var texts = new McpSignInTexts { Card = "Help › AI tool support › Web apps" };
            using var link = new McpWebLink(new McpProtocol(new FakeMcpContent()), signIn, () => texts, new[] { relay.Url });
            link.Start();
            Assert.True(relay.Accept() && Soon(() => link.IsConnected), "connects");
            Assert.Equal("Bearer " + access.Secret, relay.Authorization, "the secret");

            var (head, body) = relay.Ask(new JObject(), Call);
            Assert.True((string?)head["id"] == "r1" && (int)head["status"]! == 200, head.ToString());
            string text = (string)JObject.Parse(body)["result"]!["content"]![0]!["text"]!;
            int tab = text.IndexOf("click AZOM in its left menu"), card = text.IndexOf("Help › AI tool support › Web apps");
            Assert.True(tab > 0 && card > tab, "the main tab comes first: " + text);

            signIn.Approve(signIn.CodeFor(signIn.SetupKey).Code);
            (_, body) = relay.Ask(new JObject(), Call);
            Assert.True(body.Contains("ü€"), body);
            (head, body) = relay.Ask(new JObject { ["mcp-protocol-version"] = "2099-01-01" }, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}");
            Assert.True(body.Contains("\"error\""), "headers get through: " + body);
            (head, body) = relay.Ask(new JObject(), "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
            Assert.True((int)head["status"]! == 202 && body == "", "a notification");

            string old = relay.Authorization;
            signIn.Disconnect();
            link.Reconnect();
            Assert.True(relay.Accept() && relay.Authorization != old && relay.Authorization == "Bearer " + access.Secret, "a new secret after disconnecting the app");

            relay.Close(1001);
            Assert.True(relay.Accept(), "comes back when the relay restarts");
            relay.Close(4001);
            Assert.True(Soon(() => link.WasReplaced) && !relay.Accept(2500) && !link.IsConnected, "stays away once another PC took over");
        }

        public static void TestRefusal()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var access = new McpAccess();
            McpSignIn.Prepare(access, web: true);
            using var link = new McpWebLink(new McpProtocol(new FakeMcpContent()), new McpSignIn(access, () => { }), () => new McpSignInTexts(),
                new[] { "ws://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port, "ws://127.0.0.1:1" });
            link.Start();
            void Answer(string word)
            {
                var next = listener.AcceptTcpClientAsync();
                Assert.True(next.Wait(5000), "asks for " + word);
                using var client = next.Result;
                var reader = new StreamReader(client.GetStream());
                string head = "";
                while (reader.ReadLine() is string line && line.Length > 0) head += line + "\n";
                Assert.True(head.Contains("\nAzom-Version: " + new FakeMcpContent().ServerVersion + "\n"), head);
                var bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 403 Forbidden\r\nazom-refusal: {word}\r\nAzom-Message: Because of {word}.\r\nRetry-After: 0\r\nContent-Length: 0\r\n\r\n");
                client.GetStream().Write(bytes, 0, bytes.Length);
                Assert.True(Soon(() => link.Refusal == word) && link.Problem == $"Because of {word}." && !link.IsConnected, $"{link.Refusal}: {link.Problem}");
            }
            Answer("update");
            Assert.True(!listener.AcceptTcpClientAsync().Wait(2500), "doesn't insist");
            listener.Stop();
        }

        public static void TestSecondRelay()
        {
            using var relay = new Relay();
            var access = new McpAccess();
            McpSignIn.Prepare(access, web: true);
            using var link = new McpWebLink(new McpProtocol(new FakeMcpContent()), new McpSignIn(access, () => { }), () => new McpSignInTexts(),
                new[] { "ws://127.0.0.1:1", relay.Url });
            link.Start();
            Assert.True(relay.Accept(), "tries the other address");
        }
    }
}
