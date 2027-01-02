using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    /// <summary>
    /// Makes the MCP server reachable for AI chats on websites: keeps a connection open to
    /// AZOM's relay (a Cloudflare Worker), which passes an app's requests down it.
    /// A request is a line of JSON, <c>{"id","headers"}</c>, and the body; an answer is
    /// <c>{"id","status"}</c> and the body. Host-free.
    /// </summary>
    internal sealed class McpWebLink : IDisposable
    {
        internal const string Host = "mcp.azom.app";
        // The second is outside azom.app's zone, whose bot checks could refuse the plugin.
        private static readonly string[] s_relays = { "wss://" + Host, "wss://azom-mcp-relay.ryan-894.workers.dev" };
        private const int Replaced = 4001;
        private const int MaxWaitSeconds = 60, MinRefusedSeconds = 60, MaxRefusedSeconds = 3600;
        private static readonly TimeSpan s_stable = TimeSpan.FromMinutes(1);

        private readonly McpProtocol _protocol;
        private readonly McpSignIn _signIn;
        private readonly Func<McpSignInTexts> _texts;
        private readonly string[] _relays;
        private readonly int _pingMs;
        private readonly RemoteCertificateValidationCallback? _validate;
        private readonly object _gate = new object();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Random _random = new Random();
        private RelaySocket? _socket;
        private volatile bool _stopped;

        /// <param name="relays">For the tests, like the two after it.</param>
        internal McpWebLink(McpProtocol protocol, McpSignIn signIn, Func<McpSignInTexts> texts,
            string[]? relays = null, int pingMs = 60_000, RemoteCertificateValidationCallback? validate = null)
        {
            _protocol = protocol;
            _signIn = signIn;
            _texts = texts;
            _relays = relays ?? s_relays;
            _pingMs = pingMs;
            _validate = validate;
        }

        internal static string UrlFor(string key) => $"https://{Host}{McpHttpServer.EndpointPath}/{key}";

        internal bool IsConnected { get { lock (_gate) return _socket != null; } }
        /// <summary>Another PC connected with this one's secret, and this one gave up.</summary>
        internal bool WasReplaced { get; private set; }
        /// <summary>Why the last attempt failed, or null.</summary>
        internal string? Problem { get; private set; }

        /// <summary>The word the relay refused this plugin with, or null. <see cref="Problem"/>
        /// has its text, for words this version doesn't know.</summary>
        internal string? Refusal { get; private set; }

        internal void Start() => new Thread(Loop) { IsBackground = true, Name = "AZOM MCP web" }.Start();

        /// <summary>Connect anew, with the secret there is now.</summary>
        internal void Reconnect()
        {
            lock (_gate) _socket?.Dispose();
            _wake.Set();
        }

        public void Dispose()
        {
            _stopped = true;
            Reconnect();
        }

        private void Loop()
        {
            int wait = 1;
            for (int attempt = 0; !_stopped; attempt++)
            {
                var started = DateTime.UtcNow;
                bool connected = false;
                double seconds = 0;
                try
                {
                    if (Run(_relays[attempt % _relays.Length], out connected) == Replaced && !_stopped)
                    {
                        // Coming back would make the two push each other out forever.
                        MozaLog.Warn("[AZOM/Mcp] Another PC uses this one's web address; web access stopped");
                        WasReplaced = true;
                        return;
                    }
                }
                catch (RelayRefusedException ex)
                {
                    if (_stopped) return;
                    if (Refusal != ex.Word) MozaLog.Warn($"[AZOM/Mcp] The relay refused web access ({ex.Word}): {ex.Message}");
                    Problem = ex.Message;
                    Refusal = ex.Word;
                    // Both addresses lead to the same relay.
                    attempt--;
                    seconds = Math.Max(MinRefusedSeconds, Math.Min(MaxRefusedSeconds, ex.RetrySeconds));
                }
                catch (Exception ex)
                {
                    var cause = ex.GetBaseException();
                    if (_stopped) return;
                    if (!(cause is IOException || cause is SocketException || cause is AuthenticationException || cause is ObjectDisposedException || cause is TimeoutException))
                        MozaLog.Warn($"[AZOM/Mcp] Relay connection failed: {cause}");
                    else if (Problem != cause.Message)
                        MozaLog.Info($"[AZOM/Mcp] Relay connection {(connected ? "lost" : "failed")}: {cause.Message}");
                    Problem = cause.Message;
                    Refusal = null;
                }
                // The relay that worked is the one to try again.
                if (connected) attempt--;
                if (connected && DateTime.UtcNow - started > s_stable) wait = 1;
                // Spread out: a new version of the relay drops every PC at once.
                if (seconds == 0)
                {
                    seconds = wait;
                    wait = Math.Min(wait * 2, MaxWaitSeconds);
                }
                if (!_stopped) _wake.WaitOne((int)(seconds * 1000 * (0.5 + _random.NextDouble())));
            }
        }

        /// <summary>Connect and answer until the connection ends. Returns the relay's reason.</summary>
        private int Run(string relay, out bool connected)
        {
            connected = false;
            var (secret, key) = _signIn.WebKeys;
            // The relay answers pings, so silence means a dead link.
            using var socket = new RelaySocket(new Uri(relay + "/plugin"), $"Authorization: Bearer {secret}\r\nAzom-Version: {Version}\r\n", _pingMs * 5 / 2, _validate);
            lock (_gate)
            {
                // Stopped, or the app was disconnected, meanwhile.
                if (_stopped || key != _signIn.SetupKey) return 0;
                _socket = socket;
            }
            connected = true;
            Problem = Refusal = null;
            MozaLog.Info("[AZOM/Mcp] Web access connected");
            try
            {
                var caller = new McpCaller { Named = name => _signIn.Named(key, name), Refusal = () => _signIn.Refusal(key, _texts()) };
                using var ping = new Timer(_ => Try(socket.SendPing), null, _pingMs, _pingMs);
                while (socket.Receive() is string request) Task.Run(() => Try(() => { if (Answer(request, caller) is string a) socket.Send(a); }));
                return socket.CloseCode;
            }
            finally { lock (_gate) _socket = null; }
        }

        /// <summary>So that the relay can ask for an update some day.</summary>
        private string Version => new string(_protocol.ServerVersion.Where(c => c > ' ' && c <= '~').Take(40).ToArray());

        private static void Try(Action send)
        {
            try { send(); }
            catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException) { }
            catch (Exception ex) { MozaLog.Warn($"[AZOM/Mcp] Web request failed: {ex}"); }
        }

        private string? Answer(string request, McpCaller caller)
        {
            int end = request.IndexOf('\n');
            if (end < 0) return null;
            var head = JObject.Parse(request.Substring(0, end));
            var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in (head["headers"] as JObject ?? new JObject()).Properties()) headers[h.Name] = (string?)h.Value;
            var reply = _stopped ? new McpReply(503, null)
                : _protocol.Handle(request.Substring(end + 1), name => headers.TryGetValue(name, out var v) ? v : null, caller);
            return new JObject { ["id"] = head["id"], ["status"] = reply.Status }.ToString(Formatting.None) + "\n" + reply.Json;
        }
    }
}
