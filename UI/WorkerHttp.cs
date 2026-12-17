using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace Azom.UI
{
    /// <summary>
    /// What every client of the plugin's Cloudflare Workers (bug reports, dashboard
    /// sharing) needs: a request body the Workers runtime accepts, and telling a CDN
    /// edge refusal apart from an answer from the Worker itself.
    /// </summary>
    internal static class WorkerHttp
    {
        /// <summary>TLS 1.2/1.3 process-wide, in case no other client set it this session.</summary>
        internal static void EnableModernTls()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                const SecurityProtocolType tls13 = (SecurityProtocolType)12288;
                ServicePointManager.SecurityProtocol |= tls13;
            }
            catch { /* best-effort */ }
        }

        /// <summary>A file part of a multipart body.</summary>
        internal readonly struct FilePart
        {
            public FilePart(string field, string fileName, string contentType, byte[] data)
            {
                Field = field;
                FileName = fileName;
                ContentType = contentType;
                Data = data;
            }

            public string Field { get; }
            public string FileName { get; }
            public string ContentType { get; }
            public byte[] Data { get; }
        }

        /// <summary>
        /// A hand-built multipart/form-data body. .NET Framework's MultipartFormDataContent
        /// emits Content-Disposition names unquoted (name=bundle), which the Workers
        /// runtime's formData() parser rejects with HTTP 400; this writes RFC 7578 quoted
        /// names. Pre-sized and handed over as a buffer slice: the default doubling growth
        /// plus a ToArray() copy tripled a 10 MB body in the x86 process's large-object heap.
        /// </summary>
        internal static HttpContent Multipart(IEnumerable<KeyValuePair<string, string>> fields, params FilePart[] files)
        {
            string boundary = "Azom" + Guid.NewGuid().ToString("N");
            long size = 2048;
            foreach (var f in files) size += f.Data.Length + 256;
            var ms = new MemoryStream((int)Math.Min(size, int.MaxValue));
            void Ascii(string s) { var b = Encoding.ASCII.GetBytes(s); ms.Write(b, 0, b.Length); }
            void Utf8(string s) { var b = Encoding.UTF8.GetBytes(s); ms.Write(b, 0, b.Length); }

            foreach (var kv in fields)
            {
                Ascii($"--{boundary}\r\nContent-Disposition: form-data; name=\"{kv.Key}\"\r\n\r\n");
                Utf8(kv.Value ?? "");
                Ascii("\r\n");
            }
            foreach (var f in files)
            {
                Ascii($"--{boundary}\r\nContent-Disposition: form-data; name=\"{f.Field}\"; filename=\"{f.FileName}\"\r\n" +
                      $"Content-Type: {f.ContentType}\r\n\r\n");
                ms.Write(f.Data, 0, f.Data.Length);
                Ascii("\r\n");
            }
            Ascii($"--{boundary}--\r\n");

            var content = new ByteArrayContent(ms.GetBuffer(), 0, (int)ms.Length);
            content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");
            return content;
        }

        /// <summary>
        /// The CDN answered instead of the Worker. cf-mitigated is Cloudflare's
        /// challenge/block marker; an HTML body is the other tell, since every Worker
        /// answer to a client is JSON or empty.
        /// </summary>
        internal static bool IsEdgeBlock(HttpResponseMessage resp, string body)
        {
            if (resp.Headers.Contains("cf-mitigated")) return true;

            var mediaType = resp.Content?.Headers?.ContentType?.MediaType;
            if (mediaType != null &&
                mediaType.IndexOf("html", StringComparison.OrdinalIgnoreCase) >= 0) return true;

            if (!string.IsNullOrEmpty(body))
            {
                if (body.IndexOf("challenges.cloudflare.com", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (body.IndexOf("cf-browser-verification", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (body.IndexOf("Just a moment", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }
    }
}
