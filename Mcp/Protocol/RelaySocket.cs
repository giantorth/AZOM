using System;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace Azom.Mcp
{
    /// <summary>The relay answered, but doesn't want this plugin now.</summary>
    internal sealed class RelayRefusedException : IOException
    {
        /// <summary>update, addresses, blocked, busy, or a word this version doesn't know.</summary>
        public string Word = "";
        public int RetrySeconds;
        public RelayRefusedException(string message) : base(message) { }
    }

    /// <summary>
    /// A WebSocket client (RFC 6455) for text messages. Not ClientWebSocket: Wine's
    /// websocket.dll has no implementation behind it. One thread receives, any may send.
    /// </summary>
    internal sealed class RelaySocket : IDisposable
    {
        private const int MaxHeadBytes = 16 * 1024;
        private const int MaxMessageBytes = 4 * 1024 * 1024;
        private const int ConnectTimeoutMs = 15_000;
        private const int Text = 1, Binary = 2, Close = 8, Ping = 9, Pong = 10;

        private readonly object _sending = new object();
        private readonly TcpClient _tcp;
        private readonly Stream _stream;
        private readonly RandomNumberGenerator _rng = RandomNumberGenerator.Create();

        /// <summary>Why the server closed the connection; 0 without a reason.</summary>
        internal int CloseCode { get; private set; }

        /// <param name="headers">Whole lines, each with its line end.</param>
        /// <param name="silenceMs">Receive fails when nothing arrives for this long.</param>
        internal RelaySocket(Uri uri, string headers, int silenceMs, RemoteCertificateValidationCallback? validate = null)
        {
            _tcp = new TcpClient();
            try
            {
                if (!_tcp.ConnectAsync(uri.Host, uri.Port).Wait(ConnectTimeoutMs)) throw new IOException("Connecting timed out");
                _tcp.NoDelay = true;
                _tcp.ReceiveTimeout = _tcp.SendTimeout = ConnectTimeoutMs;
                _stream = _tcp.GetStream();
                if (uri.Scheme == "wss")
                {
                    var tls = new SslStream(_stream, false, validate);
                    _stream = tls;
                    tls.AuthenticateAsClient(uri.Host, null, SslProtocols.Tls12, true);
                }
                Upgrade(uri, headers);
                _tcp.ReceiveTimeout = silenceMs;
            }
            catch { Dispose(); throw; }
        }

        private void Upgrade(Uri uri, string headers)
        {
            string key = Convert.ToBase64String(RandomBytes(16));
            var request = Encoding.ASCII.GetBytes($"GET {uri.PathAndQuery} HTTP/1.1\r\nHost: {uri.Authority}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                + $"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n{headers}\r\n");
            _stream.Write(request, 0, request.Length);

            var head = new StringBuilder();
            while (!EndsHead(head))
            {
                int b = _stream.ReadByte();
                if (b < 0 || head.Length >= MaxHeadBytes) throw new IOException("No answer to the handshake");
                head.Append((char)b);
            }
            var lines = head.ToString().Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            string? Header(string name) => lines.Skip(1).Where(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
                .Select(l => l.Substring(name.Length + 1).Trim()).FirstOrDefault();
            if (!lines[0].StartsWith("HTTP/1.1 101", StringComparison.Ordinal))
            {
                if (!(Header("Azom-Refusal") is string word)) throw new IOException("Handshake refused: " + lines[0]);
                string text = new string((Header("Azom-Message") ?? word).Where(c => c >= ' ' && c <= '~').Take(200).ToArray());
                throw new RelayRefusedException(text) { Word = word, RetrySeconds = int.TryParse(Header("Retry-After"), out int s) ? s : 0 };
            }
            string expected;
            using (var sha = SHA1.Create())
                expected = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            if (Header("Sec-WebSocket-Accept") != expected) throw new IOException("Handshake answer isn't a WebSocket's");
        }

        private static bool EndsHead(StringBuilder s) =>
            s.Length >= 4 && s[s.Length - 1] == '\n' && s[s.Length - 2] == '\r' && s[s.Length - 3] == '\n' && s[s.Length - 4] == '\r';

        /// <summary>Has the server answer, which Receive takes as a sign of life.</summary>
        internal void SendPing() => Send(Ping, Array.Empty<byte>());

        internal void Send(string text) => Send(Text, Encoding.UTF8.GetBytes(text));

        private void Send(int opcode, byte[] payload)
        {
            int n = payload.Length, lengthBytes = n < 126 ? 0 : n <= ushort.MaxValue ? 2 : 8;
            var frame = new byte[2 + lengthBytes + 4 + n];
            frame[0] = (byte)(0x80 | opcode);
            frame[1] = (byte)(0x80 | (lengthBytes == 0 ? n : lengthBytes == 2 ? 126 : 127));
            for (int i = 0; i < lengthBytes; i++) frame[1 + lengthBytes - i] = (byte)((long)n >> (8 * i));
            var mask = RandomBytes(4);
            int at = 2 + lengthBytes;
            Buffer.BlockCopy(mask, 0, frame, at, 4);
            at += 4;
            for (int i = 0; i < n; i++) frame[at + i] = (byte)(payload[i] ^ mask[i & 3]);
            lock (_sending) _stream.Write(frame, 0, frame.Length);
        }

        /// <summary>The next message, or null when the server closed the connection.</summary>
        internal string? Receive()
        {
            using var message = new MemoryStream();
            while (true)
            {
                var head = Read(2);
                bool last = (head[0] & 0x80) != 0;
                int opcode = head[0] & 0x0F;
                if ((head[0] & 0x70) != 0 || (head[1] & 0x80) != 0) throw new IOException("Malformed frame");
                long length = head[1];
                if (length >= 126)
                {
                    var more = Read(length == 126 ? 2 : 8);
                    length = 0;
                    foreach (var b in more) length = (length << 8) | b;
                }
                if (length < 0 || message.Length + length > MaxMessageBytes) throw new IOException("Message too large");
                var payload = Read((int)length);
                switch (opcode)
                {
                    case Ping: Send(Pong, payload); continue;
                    case Pong: continue;
                    case Close:
                        if (payload.Length >= 2) CloseCode = (payload[0] << 8) | payload[1];
                        try { Send(Close, payload); } catch (IOException) { }
                        return null;
                    case Binary: throw new IOException("Unexpected binary message");
                }
                message.Write(payload, 0, payload.Length);
                if (last) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }

        private byte[] Read(int count)
        {
            var bytes = new byte[count];
            for (int at = 0; at < count;)
            {
                int n = _stream.Read(bytes, at, count - at);
                if (n <= 0) throw new EndOfStreamException("Connection lost");
                at += n;
            }
            return bytes;
        }

        private byte[] RandomBytes(int count)
        {
            var bytes = new byte[count];
            _rng.GetBytes(bytes);
            return bytes;
        }

        /// <summary>Ends a Receive in progress too.</summary>
        public void Dispose() => _tcp.Close();
    }
}
