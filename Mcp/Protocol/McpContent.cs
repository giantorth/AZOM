using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Azom.Mcp
{
    /// <summary>One tool: its listing and its implementation.</summary>
    internal sealed class McpTool
    {
        public string Name = "";
        public string Title = "";
        public string Description = "";
        public JObject InputSchema = new JObject { ["type"] = "object", ["additionalProperties"] = false };
        public bool ReadOnly = true;
        public bool Idempotent = true;
        /// <summary>Run returns a list of content blocks, for pictures.</summary>
        public bool Blocks;
        /// <summary>Returns text as is, anything else as JSON. Throws
        /// <see cref="McpToolException"/> for a failure the model can correct.</summary>
        public Func<JObject, JToken> Run = _ => JValue.CreateNull();
    }

    /// <summary>A failed tool call whose message is meant for the model.</summary>
    internal sealed class McpToolException : Exception
    {
        public McpToolException(string message) : base(message) { }
    }

    /// <summary>Always optional.</summary>
    internal sealed class McpPromptArgument
    {
        public string Name = "";
        public string Description = "";
    }

    internal sealed class McpPrompt
    {
        public string Name = "";
        public string Title = "";
        public string Description = "";
        public McpPromptArgument[] Arguments = Array.Empty<McpPromptArgument>();
        public Func<IReadOnlyDictionary<string, string>, string> Text = _ => "";
    }

    internal sealed class McpResource
    {
        public string Uri = "";
        public string Name = "";
        public string Title = "";
        public string Description = "";
        public string MimeType = "text/markdown";
        public Func<string> Text = () => "";
    }

    /// <summary>What the server offers. Lists are fixed for the server's lifetime.</summary>
    internal interface IMcpContent
    {
        string ServerVersion { get; }
        string Instructions { get; }
        IReadOnlyList<McpTool> Tools { get; }
        IReadOnlyList<McpPrompt> Prompts { get; }
        IReadOnlyList<McpResource> Resources { get; }
    }
}
