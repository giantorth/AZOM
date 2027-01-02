using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Azom.Mcp
{
    /// <summary>
    /// The MCP endpoint, <c>http://localhost:&lt;port&gt;/mcp/&lt;key&gt;</c>, on the loopback
    /// addresses only. A plain socket server rather than <see cref="HttpListener"/>:
    /// Wine's http.sys binds a <c>localhost</c> prefix to every interface.
    /// Every request needs a local Host, no foreign Origin; the tools need a key
    /// the user let in (<see cref="McpSignIn"/>).
    /// </summary>
    internal sealed class McpHttpServer : IDisposable
    {
        internal const string EndpointPath = "/mcp";
        private const int IoTimeoutMs = 15_000;
        private const int MaxConnections = 16;

        private readonly McpProtocol _protocol;
        private readonly McpSignIn _signIn;
        private readonly Func<McpSignInTexts> _texts;
        private readonly int _port;
        private TcpListener? _v4;
        private TcpListener? _v6;
        private volatile bool _stopped;
        private int _connections;
        private long _requests;

        internal McpHttpServer(McpProtocol protocol, McpSignIn signIn, Func<McpSignInTexts> texts, int port)
        {
            _protocol = protocol;
            _signIn = signIn;
            _texts = texts;
            _port = port;
        }

        /// <summary>Requests answered since the start.</summary>
        internal long Requests => Interlocked.Read(ref _requests);

        /// <summary>The port in use (the one picked when started on port 0).</summary>
        internal int Port => ((IPEndPoint?)_v4?.LocalEndpoint)?.Port ?? _port;

        internal static string UrlFor(int port) => $"http://localhost:{port}{EndpointPath}";
        internal static string UrlFor(int port, string key) => UrlFor(port) + "/" + key;

        /// <summary>Bind and accept. Throws <see cref="SocketException"/> when the port is taken.</summary>
        internal void Start()
        {
            _v4 = Listen(IPAddress.Loopback, _port);
            // Clients resolving localhost to ::1 first; IPv4 alone serves the rest.
            try { _v6 = Listen(IPAddress.IPv6Loopback, Port); }
            catch (SocketException ex) { MozaLog.Debug($"[AZOM/Mcp] No IPv6 loopback listener: {ex.Message}"); }
            Accept(_v4);
            if (_v6 != null) Accept(_v6);
        }

        private static TcpListener Listen(IPAddress address, int port)
        {
            // Exclusive: no other process may bind over the port and receive the keys.
            var listener = new TcpListener(address, port) { ExclusiveAddressUse = true };
            try { listener.Start(); }
            catch { listener.Stop(); throw; }
            return listener;
        }

        private void Accept(TcpListener listener)
        {
            new Thread(() =>
            {
                while (!_stopped)
                {
                    TcpClient client;
                    try { client = listener.AcceptTcpClient(); }
                    catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException || ex is InvalidOperationException)
                    {
                        if (_stopped) return;
                        Thread.Sleep(100);
                        continue;
                    }
                    if (Interlocked.Increment(ref _connections) > MaxConnections)
                    {
                        Interlocked.Decrement(ref _connections);
                        client.Close();
                        continue;
                    }
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try { Serve(client); }
                        catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException) { }
                        catch (Exception ex) { MozaLog.Warn($"[AZOM/Mcp] Connection failed: {ex}"); }
                        finally
                        {
                            client.Close();
                            Interlocked.Decrement(ref _connections);
                        }
                    });
                }
            }) { IsBackground = true, Name = "AZOM MCP accept" }.Start();
        }

        // One request per connection.
        private void Serve(TcpClient client)
        {
            client.NoDelay = true;
            client.ReceiveTimeout = IoTimeoutMs;
            client.SendTimeout = IoTimeoutMs;
            // Reads are buffered, writes are not: one buffer for both would refuse to
            // answer while unread input sits in it.
            var stream = client.GetStream();
            using var input = new BufferedStream(stream);
            McpReply reply;
            try
            {
                var request = McpHttpRequest.ReadHead(input, stream);
                if (request == null) return;
                reply = Answer(request);
            }
            catch (McpHttpException ex) { reply = new McpReply(ex.Status, null); }
            Write(stream, reply);
            client.Client.Shutdown(SocketShutdown.Send);
            // Closing over unread input resets the connection and can lose the answer.
            client.ReceiveTimeout = 1000;
            var rest = new byte[4096];
            for (int left = McpHttpRequest.MaxBodyBytes; left > 0;)
            {
                int n = input.Read(rest, 0, rest.Length);
                if (n <= 0) break;
                left -= n;
            }
        }

        private McpReply Answer(McpHttpRequest request)
        {
            if (!IsLocalHost(request.Header("Host")) || !IsLocalOrigin(request.Header("Origin")))
                return new McpReply(403, null);
            var caller = CallerOf(request.Path);
            if (caller == null) return new McpReply(404, null);
            if (request.Method != "POST") return new McpReply(405, null);
            string? type = request.Header("Content-Type");
            if (type == null || !type.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase))
                return new McpReply(415, null);
            string body = request.ReadBody();
            Interlocked.Increment(ref _requests);
            return _stopped ? new McpReply(503, null) : _protocol.Handle(body, request.Header, caller);
        }

        /// <summary>The app an address belongs to; null when it isn't one of this server's.</summary>
        private McpCaller? CallerOf(string path)
        {
            if (path == EndpointPath)
                return new McpCaller { Refusal = () => _texts().DeadAddress() };
            if (!path.StartsWith(EndpointPath + "/", StringComparison.Ordinal)) return null;
            string key = path.Substring(EndpointPath.Length + 1);
            if (!McpSignIn.IsKey(key)) return null;
            return new McpCaller
            {
                Named = name => _signIn.Named(key, name),
                Refusal = () => _signIn.Refusal(key, _texts()),
            };
        }

        /// <summary>Host names this PC only, whatever a hostile page's DNS points at 127.0.0.1.</summary>
        internal static bool IsLocalHost(string? host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            string name = host!;
            if (name[0] == '[')
            {
                int end = name.IndexOf(']');
                if (end < 0) return false;
                string rest = name.Substring(end + 1);
                return name.Substring(0, end + 1) == "[::1]" && (rest.Length == 0 || IsPort(rest));
            }
            int colon = name.IndexOf(':');
            if (colon >= 0)
            {
                if (!IsPort(name.Substring(colon))) return false;
                name = name.Substring(0, colon);
            }
            return name == "127.0.0.1" || name.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsPort(string s) =>
            s.Length > 1 && s[0] == ':' && ushort.TryParse(s.Substring(1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out _);

        /// <summary>No Origin (every app that isn't a browser page) or a page served from this PC.</summary>
        internal static bool IsLocalOrigin(string? origin)
        {
            if (origin == null) return true;
            foreach (var scheme in new[] { "http://", "https://" })
                if (origin.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
                    return IsLocalHost(origin.Substring(scheme.Length));
            return false;
        }

        private static void Write(Stream stream, McpReply reply)
        {
            var body = reply.Json == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(reply.Json);
            var head = new StringBuilder("HTTP/1.1 ").Append(reply.Status).Append(' ').Append(Reason(reply.Status)).Append("\r\n");
            if (reply.Json != null) head.Append("Content-Type: application/json\r\n");
            if (reply.Status == 405) head.Append("Allow: POST").Append("\r\n");
            head.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            head.Append("Cache-Control: no-store\r\nConnection: close\r\n\r\n");
            var bytes = Encoding.ASCII.GetBytes(head.ToString());
            stream.Write(bytes, 0, bytes.Length);
            stream.Write(body, 0, body.Length);
        }

        private static string Reason(int status) => status switch
        {
            200 => "OK", 202 => "Accepted", 400 => "Bad Request", 403 => "Forbidden",
            404 => "Not Found", 405 => "Method Not Allowed", 411 => "Length Required", 413 => "Payload Too Large",
            415 => "Unsupported Media Type", 431 => "Request Header Fields Too Large", 501 => "Not Implemented",
            503 => "Service Unavailable", _ => "Error",
        };

        /// <summary>Stop accepting. Requests in progress finish on their own; the caller may be
        /// the UI thread they are waiting for, so nothing here waits for them.</summary>
        public void Dispose()
        {
            _stopped = true;
            try { _v4?.Stop(); } catch (SocketException) { }
            try { _v6?.Stop(); } catch (SocketException) { }
        }
    }
}
