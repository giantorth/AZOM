using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Azom.Mcp
{
    /// <summary>A request that can't be read, and the status that says so.</summary>
    internal sealed class McpHttpException : Exception
    {
        public readonly int Status;
        public McpHttpException(int status, string message) : base(message) { Status = status; }
    }

    /// <summary>One HTTP/1.1 request: head first, body once the head has been accepted.</summary>
    internal sealed class McpHttpRequest
    {
        internal const int MaxHeadBytes = 32 * 1024;
        internal const int MaxBodyBytes = 2 * 1024 * 1024;

        public string Method = "";
        public string Path = "";
        private readonly Dictionary<string, string> _headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Stream _stream;
        private readonly Stream _output;

        private McpHttpRequest(Stream stream, Stream output) { _stream = stream; _output = output; }

        public string? Header(string name) => _headers.TryGetValue(name, out var v) ? v : null;

        /// <summary>Read the request line and headers from a buffered stream; null when the
        /// client closed first. <paramref name="output"/> is where a 100 Continue goes.</summary>
        public static McpHttpRequest? ReadHead(Stream stream, Stream output)
        {
            int budget = MaxHeadBytes;
            string? line = ReadLine(stream, ref budget);
            if (line == null) return null;
            var parts = line.Split(' ');
            if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
                throw new McpHttpException(400, "Malformed request line");
            var req = new McpHttpRequest(stream, output) { Method = parts[0] };
            int query = parts[1].IndexOf('?');
            req.Path = query < 0 ? parts[1] : parts[1].Substring(0, query);

            while (true)
            {
                line = ReadLine(stream, ref budget) ?? throw new McpHttpException(400, "Truncated headers");
                if (line.Length == 0) return req;
                int colon = line.IndexOf(':');
                if (colon <= 0 || line[0] == ' ' || line[0] == '\t' || line[colon - 1] == ' ')
                    throw new McpHttpException(400, "Malformed header");
                string name = line.Substring(0, colon), value = line.Substring(colon + 1).Trim(' ', '\t');
                if (!req._headers.TryGetValue(name, out var earlier)) req._headers[name] = value;
                // Repeats of these change what the request means, so none is trusted.
                else if (IsSingle(name)) throw new McpHttpException(400, $"Repeated {name} header");
                else req._headers[name] = earlier + ", " + value;
            }
        }

        private static bool IsSingle(string name)
        {
            foreach (var single in new[] { "Host", "Origin", "Authorization", "Content-Length", "Transfer-Encoding",
                         "Content-Type", "MCP-Protocol-Version", "Mcp-Method", "Mcp-Name" })
                if (string.Equals(name, single, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Read the body as UTF-8.</summary>
        public string ReadBody()
        {
            string? coding = Header("Transfer-Encoding"), length = Header("Content-Length");
            if (coding != null && length != null) throw new McpHttpException(400, "Both Content-Length and Transfer-Encoding");
            if (string.Equals(Header("Expect"), "100-continue", StringComparison.OrdinalIgnoreCase))
            {
                var go = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                _output.Write(go, 0, go.Length);
            }

            byte[] body;
            if (coding != null)
            {
                if (!string.Equals(coding, "chunked", StringComparison.OrdinalIgnoreCase))
                    throw new McpHttpException(501, "Unsupported Transfer-Encoding");
                body = ReadChunked();
            }
            else
            {
                if (length == null) throw new McpHttpException(411, "Content-Length required");
                if (!int.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out int n))
                    throw new McpHttpException(400, "Invalid Content-Length");
                if (n > MaxBodyBytes) throw new McpHttpException(413, "Request too large");
                body = ReadExact(n);
            }

            try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(body); }
            catch (ArgumentException) { throw new McpHttpException(400, "Body is not UTF-8"); }
        }

        private byte[] ReadChunked()
        {
            using var body = new MemoryStream();
            while (true)
            {
                int budget = 1024;
                string line = ReadLine(_stream, ref budget) ?? throw new McpHttpException(400, "Truncated body");
                int ext = line.IndexOf(';');
                if (!int.TryParse((ext < 0 ? line : line.Substring(0, ext)).Trim(), NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out int size) || size < 0)
                    throw new McpHttpException(400, "Invalid chunk size");
                if (size == 0) break;
                if (size > MaxBodyBytes - body.Length) throw new McpHttpException(413, "Request too large");
                var chunk = ReadExact(size);
                body.Write(chunk, 0, chunk.Length);
                if (ReadExact(2) is var end && (end[0] != '\r' || end[1] != '\n'))
                    throw new McpHttpException(400, "Malformed chunk");
            }
            int trailers = MaxHeadBytes;
            while (ReadLine(_stream, ref trailers) is string t && t.Length > 0) { }
            return body.ToArray();
        }

        private byte[] ReadExact(int count)
        {
            var buffer = new byte[count];
            int done = 0;
            while (done < count)
            {
                int n = _stream.Read(buffer, done, count - done);
                if (n <= 0) throw new McpHttpException(400, "Truncated body");
                done += n;
            }
            return buffer;
        }

        private static string? ReadLine(Stream stream, ref int budget)
        {
            var line = new StringBuilder();
            while (true)
            {
                int b = stream.ReadByte();
                if (b < 0) return line.Length == 0 ? null : throw new McpHttpException(400, "Truncated request");
                if (--budget < 0) throw new McpHttpException(431, "Headers too large");
                if (b == '\n')
                {
                    if (line.Length > 0 && line[line.Length - 1] == '\r') line.Length--;
                    return line.ToString();
                }
                if (b == 0) throw new McpHttpException(400, "Malformed header");
                line.Append((char)b);
            }
        }
    }
}
