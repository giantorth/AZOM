using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace Azom.Mcp
{
    /// <summary>The app the user let in by typing its code.</summary>
    internal sealed class McpApp
    {
        [JsonProperty("name")] public string Name { get; set; } = "";
        [JsonProperty("added")] public DateTime Added { get; set; }
        /// <summary>SHA-256 of the key at the end of the address it uses.</summary>
        [JsonProperty("keyHash")] public string KeyHash { get; set; } = "";
    }

    /// <summary>
    /// The server's address and the app that may use it, in their own file: AZOM's settings
    /// go into every bug report. The Claude Desktop extension reads its address from here.
    /// </summary>
    internal sealed class McpAccess
    {
        internal const int DefaultPort = 40290;

        [JsonProperty("port")] public int Port { get; set; } = DefaultPort;
        /// <summary>The end of the address apps are set up with (<see cref="McpSignIn"/>).</summary>
        [JsonProperty("key")] public string Key { get; set; } = "";
        /// <summary>The same for the Claude Desktop extension. Its script reads this name.</summary>
        [JsonProperty("desktopKey")] public string DesktopKey { get; set; } = "";
        /// <summary>Web access has a file of its own, with this in it: it proves to the relay
        /// that this is the PC the address belongs to. Null for the local server.</summary>
        [JsonProperty("secret", NullValueHandling = NullValueHandling.Ignore)] public string? Secret { get; set; }
        [JsonProperty("app")] public McpApp? App { get; set; }

        [JsonIgnore] public bool IsValid => Port > 0 && Port <= 65535;

        /// <summary>The key in a web address. It follows from the secret, so the relay stores
        /// nothing, and who has the address still can't pose as the PC.</summary>
        internal static string WebKeyOf(string secret)
        {
            using var sha = SHA256.Create();
            return McpSignIn.Base64Url(sha.ComputeHash(Encoding.UTF8.GetBytes(secret)));
        }

        /// <summary>The saved access, or null when there is none that can be used. Throws
        /// when the file can't be read: replacing it would cut off the connected app.</summary>
        internal static McpAccess? Load(string path)
        {
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path);
            try
            {
                var access = JsonConvert.DeserializeObject<McpAccess>(json);
                if (access != null && access.IsValid)
                {
                    if (string.IsNullOrEmpty(access.App?.KeyHash)) access.App = null;
                    return access;
                }
            }
            catch (JsonException) { }
            MozaLog.Warn($"[AZOM/Mcp] {Path.GetFileName(path)} is not usable — creating a new one");
            return null;
        }

        internal void Save(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonConvert.SerializeObject(this, Formatting.Indented));
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
    }
}
