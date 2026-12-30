using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    /// <summary>One HTTP answer; a null body is an empty one.</summary>
    internal readonly struct McpReply
    {
        public readonly int Status;
        public readonly string? Json;
        public McpReply(int status, string? json) { Status = status; Json = json; }
    }

    /// <summary>The app behind a request.</summary>
    internal sealed class McpCaller
    {
        /// <summary>Told the name the app gives itself.</summary>
        public Action<string> Named = _ => { };
        /// <summary>What to answer a tool call with instead of running it, or null when the
        /// app may use the tools. Everything else is open: it says nothing about the user.</summary>
        public Func<string?> Refusal = () => null;
    }

    /// <summary>
    /// MCP over Streamable HTTP, both eras: the stateless 2026-07-28 revision (version
    /// and capabilities in every request's <c>_meta</c>, mirrored in headers) and the
    /// <c>initialize</c> handshake of 2025-11-25 and earlier. No sessions, no streams:
    /// every request is answered with one JSON object. Host-free, so the unit tests link it.
    /// </summary>
    internal sealed class McpProtocol
    {
        internal const string ModernVersion = "2026-07-28";
        /// <summary>Handshake versions, newest first.</summary>
        internal static readonly string[] LegacyVersions = { "2025-11-25", "2025-06-18", "2025-03-26" };

        internal const int ParseError = -32700, InvalidRequest = -32600, MethodNotFound = -32601,
            InvalidParams = -32602, InternalError = -32603, HeaderMismatch = -32020, UnsupportedVersion = -32022;

        private const string MetaPrefix = "io.modelcontextprotocol/";
        private const string ServerName = "azom";
        private const int ListTtlMs = 300_000;

        private readonly IMcpContent _content;

        internal McpProtocol(IMcpContent content) { _content = content; }

        internal string ServerVersion => _content.ServerVersion;

        private sealed class RpcException : Exception
        {
            public readonly int Code;
            public readonly int Status;
            public readonly JToken? Details;
            public RpcException(int code, string message, int status = 200, JToken? details = null) : base(message)
            {
                Code = code; Status = status; Details = details;
            }
        }

        /// <summary>Answer one POST body. <paramref name="header"/> looks a request header
        /// up by case-insensitive name; null when absent.</summary>
        internal McpReply Handle(string body, Func<string, string?> header, McpCaller? caller = null)
        {
            caller ??= new McpCaller();
            JToken message;
            try { message = Parse(body); }
            catch (JsonException) { return new McpReply(400, Error(null, ParseError, "Parse error").ToString(Formatting.None)); }

            if (message is JArray batch) return HandleBatch(batch, header, caller);
            if (!(message is JObject obj))
                return new McpReply(400, Error(null, InvalidRequest, "Expected a JSON-RPC object").ToString(Formatting.None));
            var reply = HandleOne(obj, header, caller, out int status);
            return new McpReply(status, reply?.ToString(Formatting.None));
        }

        // Batches exist only in 2025-03-26.
        private McpReply HandleBatch(JArray batch, Func<string, string?> header, McpCaller caller)
        {
            string? version = header("MCP-Protocol-Version");
            if (batch.Count == 0 || batch.Count > 50 || (version != null && version != "2025-03-26"))
                return new McpReply(400, Error(null, InvalidRequest, "Batches are not supported").ToString(Formatting.None));
            var replies = new JArray();
            foreach (var item in batch)
            {
                var reply = item is JObject o
                    ? HandleOne(o, header, caller, out _)
                    : Error(null, InvalidRequest, "Expected a JSON-RPC object");
                if (reply != null) replies.Add(reply);
            }
            return replies.Count == 0 ? new McpReply(202, null) : new McpReply(200, replies.ToString(Formatting.None));
        }

        private JObject? HandleOne(JObject msg, Func<string, string?> header, McpCaller caller, out int status)
        {
            var id = msg["id"];
            bool notification = !msg.ContainsKey("id");
            try
            {
                if (!notification && !(id is JValue { Type: JTokenType.String or JTokenType.Integer or JTokenType.Float }))
                {
                    id = null;
                    throw new RpcException(InvalidRequest, "Invalid request id", 400);
                }
                if ((string?)(msg["jsonrpc"] as JValue) != "2.0" || !(msg["method"] is JValue { Type: JTokenType.String } methodToken))
                    throw new RpcException(InvalidRequest, "Not a JSON-RPC 2.0 request", 400);
                string method = (string)methodToken!;
                if (notification) { status = 202; return null; }
                if (msg["params"] is JToken raw && raw.Type != JTokenType.Null && !(raw is JObject))
                    throw new RpcException(InvalidParams, "params must be an object", 400);
                var args = msg["params"] as JObject ?? new JObject();

                bool modern = method != "initialize" && IsModern(args, header);
                if (modern) CheckModernRequest(method, args, header);

                var info = (modern ? args["_meta"]![MetaPrefix + "clientInfo"] : method == "initialize" ? args["clientInfo"] : null) as JObject;
                if ((info?["title"] ?? info?["name"]) is JValue { Type: JTokenType.String } appName) caller.Named((string)appName!);

                var result = Dispatch(method, args, modern, caller);
                if (modern)
                {
                    result.AddFirst(new JProperty("resultType", "complete"));
                    result["_meta"] = new JObject { [MetaPrefix + "serverInfo"] = ServerInfo() };
                }
                status = 200;
                return new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
            }
            catch (RpcException ex)
            {
                status = ex.Status;
                return Error(id, ex.Code, ex.Message, ex.Details);
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM/Mcp] Request failed: {ex}");
                status = 200;
                return Error(id, InternalError, "Internal error");
            }
        }

        // ===== Eras =====

        private static bool IsModern(JObject args, Func<string, string?> header)
        {
            if ((args["_meta"] as JObject)?.ContainsKey(MetaPrefix + "protocolVersion") == true) return true;
            // A header naming no handshake version is a modern client's.
            string? version = header("MCP-Protocol-Version");
            return version != null && !LegacyVersions.Contains(version);
        }

        private static void CheckModernRequest(string method, JObject args, Func<string, string?> header)
        {
            var meta = args["_meta"] as JObject;
            string? version = meta?[MetaPrefix + "protocolVersion"] is JValue { Type: JTokenType.String } v ? (string?)v : null;
            string? headerVersion = header("MCP-Protocol-Version");
            if (version != null && headerVersion != version)
                throw Mismatch("MCP-Protocol-Version", headerVersion, version);
            string? requested = version ?? headerVersion;
            if (requested != ModernVersion)
                throw new RpcException(UnsupportedVersion, "Unsupported protocol version", 400, new JObject
                {
                    ["supported"] = SupportedVersions(),
                    ["requested"] = requested,
                });
            if (version == null || !(meta![MetaPrefix + "clientCapabilities"] is JObject))
                throw new RpcException(InvalidParams, "Missing required _meta fields", 400);

            string? headerMethod = header("Mcp-Method");
            if (headerMethod != method) throw Mismatch("Mcp-Method", headerMethod, method);
            string? field = method == "tools/call" || method == "prompts/get" ? "name"
                : method == "resources/read" ? "uri" : null;
            if (field == null) return;
            string name = RequiredString(args, field);
            string? headerName = DecodeHeaderValue(header("Mcp-Name"));
            if (headerName != name) throw Mismatch("Mcp-Name", headerName, name);
        }

        private static RpcException Mismatch(string name, string? header, string body) =>
            new RpcException(HeaderMismatch, header == null
                ? $"Header mismatch: {name} is missing or malformed"
                : $"Header mismatch: {name} header value '{header}' does not match body value '{body}'", 400);

        /// <summary>A header value, its <c>=?base64?…?=</c> form decoded; null when malformed.</summary>
        internal static string? DecodeHeaderValue(string? value)
        {
            const string prefix = "=?base64?", suffix = "?=";
            if (value == null || value.Length < prefix.Length + suffix.Length
                || !value.StartsWith(prefix, StringComparison.Ordinal) || !value.EndsWith(suffix, StringComparison.Ordinal))
                return value;
            try
            {
                var bytes = Convert.FromBase64String(value.Substring(prefix.Length, value.Length - prefix.Length - suffix.Length));
                return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            }
            catch (Exception ex) when (ex is FormatException || ex is ArgumentException) { return null; }
        }

        private static JArray SupportedVersions() => new JArray(new[] { ModernVersion }.Concat(LegacyVersions));

        private JObject ServerInfo() => new JObject
        {
            ["name"] = ServerName,
            ["title"] = "AZOM",
            ["version"] = _content.ServerVersion,
        };

        private static JObject Capabilities() => new JObject
        {
            ["tools"] = new JObject(),
            ["prompts"] = new JObject(),
            ["resources"] = new JObject(),
        };

        // ===== Methods =====

        private JObject Dispatch(string method, JObject args, bool modern, McpCaller caller)
        {
            switch (method)
            {
                case "server/discover" when modern:
                    return Cached(new JObject
                    {
                        ["supportedVersions"] = SupportedVersions(),
                        ["capabilities"] = Capabilities(),
                        ["instructions"] = _content.Instructions,
                    }, modern);
                case "initialize" when !modern:
                    return Initialize(args);
                case "ping" when !modern:
                    return new JObject();
                case "tools/list":
                    return Cached(new JObject { ["tools"] = new JArray(_content.Tools.Select(ToolListing)) }, modern);
                case "tools/call":
                    return CallTool(args, caller);
                case "prompts/list":
                    return Cached(new JObject { ["prompts"] = new JArray(_content.Prompts.Select(PromptListing)) }, modern);
                case "prompts/get":
                    return GetPrompt(args);
                case "resources/list":
                    return Cached(new JObject { ["resources"] = new JArray(_content.Resources.Select(ResourceListing)) }, modern);
                case "resources/templates/list":
                    return Cached(new JObject { ["resourceTemplates"] = new JArray() }, modern);
                case "resources/read":
                    return ReadResource(args, modern);
                default:
                    throw new RpcException(MethodNotFound, $"Method not found: {method}", modern ? 404 : 200);
            }
        }

        private JObject Initialize(JObject args)
        {
            string? asked = args["protocolVersion"] is JValue { Type: JTokenType.String } v ? (string?)v : null;
            return new JObject
            {
                ["protocolVersion"] = asked != null && LegacyVersions.Contains(asked) ? asked : LegacyVersions[0],
                ["capabilities"] = Capabilities(),
                ["serverInfo"] = ServerInfo(),
                ["instructions"] = _content.Instructions,
            };
        }

        private static JObject Cached(JObject result, bool modern)
        {
            if (!modern) return result;
            result["ttlMs"] = ListTtlMs;
            result["cacheScope"] = "private";
            return result;
        }

        private static JObject ToolListing(McpTool t) => new JObject
        {
            ["name"] = t.Name,
            ["title"] = t.Title,
            ["description"] = t.Description,
            ["inputSchema"] = t.InputSchema.DeepClone(),
            ["annotations"] = new JObject
            {
                ["title"] = t.Title,
                ["readOnlyHint"] = t.ReadOnly,
                ["destructiveHint"] = false,
                ["idempotentHint"] = t.Idempotent,
                ["openWorldHint"] = false,
            },
        };

        private JObject CallTool(JObject args, McpCaller caller)
        {
            string name = RequiredString(args, "name");
            var tool = _content.Tools.FirstOrDefault(t => t.Name == name)
                       ?? throw new RpcException(InvalidParams, $"Unknown tool: {name}");
            if (args["arguments"] is JToken raw && raw.Type != JTokenType.Null && !(raw is JObject))
                throw new RpcException(InvalidParams, "arguments must be an object");
            var given = args["arguments"] as JObject ?? new JObject();

            string text = "";
            JArray? blocks = null;
            bool failed = false;
            try
            {
                if (caller.Refusal() is string refusal) throw new McpToolException(refusal);
                CheckArguments(tool, given);
                var result = tool.Run(given);
                if (tool.Blocks) blocks = (JArray)result;
                else text = result is JValue { Type: JTokenType.String } s ? (string)s! : result.ToString(Formatting.None);
            }
            catch (McpToolException ex)
            {
                text = ex.Message;
                failed = true;
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM/Mcp] Tool {name} failed: {ex}");
                text = $"{name} failed inside AZOM: {ex.Message}";
                failed = true;
            }
            return new JObject
            {
                ["content"] = blocks ?? new JArray(new JObject { ["type"] = "text", ["text"] = text }),
                ["isError"] = failed,
            };
        }

        /// <summary>Names and requiredness only: the tools check types and values, with
        /// messages that say what would work.</summary>
        private static void CheckArguments(McpTool tool, JObject given)
        {
            var known = (tool.InputSchema["properties"] as JObject)?.Properties().Select(p => p.Name).ToList() ?? new List<string>();
            foreach (var p in given.Properties())
                if (!known.Contains(p.Name))
                    throw new McpToolException($"{tool.Name} has no argument '{p.Name}'. "
                        + (known.Count == 0 ? "It takes none." : "It takes: " + string.Join(", ", known) + "."));
            foreach (var r in tool.InputSchema["required"] as JArray ?? new JArray())
                if (given[(string)r!] == null || given[(string)r!]!.Type == JTokenType.Null)
                    throw new McpToolException($"{tool.Name} needs the argument '{r}'.");
        }

        private static JObject PromptListing(McpPrompt p) => new JObject
        {
            ["name"] = p.Name,
            ["title"] = p.Title,
            ["description"] = p.Description,
            ["arguments"] = new JArray(p.Arguments.Select(a => new JObject
            {
                ["name"] = a.Name,
                ["description"] = a.Description,
            })),
        };

        private JObject GetPrompt(JObject args)
        {
            string name = RequiredString(args, "name");
            var prompt = _content.Prompts.FirstOrDefault(p => p.Name == name)
                         ?? throw new RpcException(InvalidParams, $"Unknown prompt: {name}");
            var given = new Dictionary<string, string>(StringComparer.Ordinal);
            if (args["arguments"] is JObject a)
                foreach (var p in a.Properties())
                    if (p.Value is JValue { Type: JTokenType.String } v) given[p.Name] = (string)v!;
            return new JObject
            {
                ["description"] = prompt.Description,
                ["messages"] = new JArray(new JObject
                {
                    ["role"] = "user",
                    ["content"] = new JObject { ["type"] = "text", ["text"] = prompt.Text(given) },
                }),
            };
        }

        private static JObject ResourceListing(McpResource r) => new JObject
        {
            ["uri"] = r.Uri,
            ["name"] = r.Name,
            ["title"] = r.Title,
            ["description"] = r.Description,
            ["mimeType"] = r.MimeType,
        };

        private JObject ReadResource(JObject args, bool modern)
        {
            string uri = RequiredString(args, "uri");
            var res = _content.Resources.FirstOrDefault(r => r.Uri == uri)
                      ?? throw new RpcException(InvalidParams, "Resource not found", 200, new JObject { ["uri"] = uri });
            return Cached(new JObject
            {
                ["contents"] = new JArray(new JObject
                {
                    ["uri"] = res.Uri,
                    ["mimeType"] = res.MimeType,
                    ["text"] = res.Text(),
                }),
            }, modern);
        }

        // ===== Helpers =====

        private static string RequiredString(JObject args, string name) =>
            args[name] is JValue { Type: JTokenType.String } v
                ? (string)v!
                : throw new RpcException(InvalidParams, $"Missing or invalid '{name}'", 400);

        private static JObject Error(JToken? id, int code, string message, JToken? data = null)
        {
            var error = new JObject { ["code"] = code, ["message"] = message };
            if (data != null) error["data"] = data;
            var reply = new JObject { ["jsonrpc"] = "2.0" };
            if (id != null) reply["id"] = id;
            reply["error"] = error;
            return reply;
        }

        private static JToken Parse(string body)
        {
            using var reader = new JsonTextReader(new StringReader(body))
            {
                DateParseHandling = DateParseHandling.None,
                MaxDepth = 64,
            };
            var token = JToken.ReadFrom(reader);
            while (reader.Read())
                if (reader.TokenType != JsonToken.Comment) throw new JsonReaderException("Trailing content");
            return token;
        }
    }
}
