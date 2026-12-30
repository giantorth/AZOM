using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Azom.Mcp
{
    /// <summary>
    /// Lets one app in by code. The address apps are set up with ends in a random key, and the
    /// Claude Desktop extension has a key of its own; no others are accepted. A key does nothing
    /// until the user has typed the code AZOM answers the first call with. Disconnecting
    /// replaces the key that was let in, so its address is dead. Thread-safe and host-free.
    /// </summary>
    internal sealed class McpSignIn
    {
        internal static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);
        // A code about to expire isn't worth showing.
        private static readonly TimeSpan s_shortest = TimeSpan.FromMinutes(1);

        private sealed class Request
        {
            public string Code = "";
            public string Key = "";
            public DateTime Expires;
        }

        private readonly object _gate = new object();
        private readonly McpAccess _access;
        private readonly Action _save;
        private readonly List<Request> _open = new List<Request>();
        private string _name = "";

        /// <summary>For the tests.</summary>
        internal Func<DateTime> UtcNow = () => DateTime.UtcNow;

        /// <param name="access">Went through <see cref="Prepare"/>.</param>
        /// <param name="save">Writes <paramref name="access"/> to its file.</param>
        internal McpSignIn(McpAccess access, Action save) { _access = access; _save = save; }

        /// <summary>The connected app, or null.</summary>
        internal McpApp? App { get { lock (_gate) return _access.App; } }

        // ===== Keys =====

        /// <summary>The key apps are set up with, until the next disconnect.</summary>
        internal string SetupKey { get { lock (_gate) return _access.Key; } }
        /// <summary>For web access: the secret for the relay and the key that follows from it.</summary>
        internal (string Secret, string Key) WebKeys { get { lock (_gate) return (_access.Secret ?? "", _access.Key); } }
        /// <summary>The Claude Desktop extension's key, until the next disconnect.</summary>
        internal string DesktopKey { get { lock (_gate) return _access.DesktopKey; } }

        /// <summary>Make the keys that are missing and drop an app whose key is gone. True when
        /// something changed.</summary>
        internal static bool Prepare(McpAccess access, bool web = false)
        {
            bool changed = false;
            if (web && (access.Secret == null || !IsKey(access.Secret) || access.Key != McpAccess.WebKeyOf(access.Secret)))
            {
                access.Secret = "";
                access.Key = "";
            }
            if (!IsKey(access.Key)) { RenewKey(access); changed = true; }
            if (!web && !IsKey(access.DesktopKey)) { access.DesktopKey = NewKey(); changed = true; }
            if (access.App != null && access.App.KeyHash != Hash(access.Key) && access.App.KeyHash != Hash(access.DesktopKey))
            {
                access.App = null;
                changed = true;
            }
            return changed;
        }

        private static void RenewKey(McpAccess access)
        {
            if (access.Secret == null) { access.Key = NewKey(); return; }
            access.Secret = Base64Url(RandomBytes(32));
            access.Key = McpAccess.WebKeyOf(access.Secret);
        }

        internal static string NewKey() => Base64Url(RandomBytes(16));

        internal static bool IsKey(string text) => Regex.IsMatch(text, @"\A[A-Za-z0-9_-]{22,100}\z");

        // Hashes are compared, so the timing says nothing about a key.
        private static bool Same(string key, string other) => Hash(key) == Hash(other);

        // ===== The app's side =====

        /// <summary>The name an app gave itself, to show once it is connected.</summary>
        internal void Named(string key, string name)
        {
            name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (name.Length == 0) return;
            lock (_gate)
                if (Same(key, _access.Key)) _name = name.Length > 60 ? name.Substring(0, 60) : name;
        }

        /// <summary>What to tell an app instead of carrying out its call: that its address is
        /// dead, that another app is connected, or the code the user has to type. Null for the app that was let in.</summary>
        internal string? Refusal(string key, McpSignInTexts texts)
        {
            lock (_gate)
            {
                if (!Same(key, _access.Key) && !Same(key, _access.DesktopKey)) return texts.DeadAddress();
                if (_access.App?.KeyHash == Hash(key)) return null;
                if (_access.App != null) return texts.Taken(_access.App.Name);
                var (code, minutes) = CodeFor(key);
                return texts.EnterCode(code, minutes);
            }
        }

        /// <summary>The code for an app that isn't let in, and the minutes it is still good for.</summary>
        internal (string Code, int Minutes) CodeFor(string key)
        {
            lock (_gate)
            {
                var now = UtcNow();
                _open.RemoveAll(r => r.Expires <= now || (r.Key == key && r.Expires - now < s_shortest));
                var request = _open.FirstOrDefault(r => r.Key == key);
                if (request == null)
                {
                    request = new Request { Key = key, Expires = now + CodeLifetime };
                    do request.Code = NewCode(); while (_open.Any(r => r.Code == request.Code));
                    _open.Add(request);
                }
                return (request.Code.Insert(3, " "), (int)(request.Expires - now).TotalMinutes);
            }
        }

        // ===== The user's side =====

        /// <summary>The user typed a code: let its app in. Returns the app's name, or null for
        /// an unknown or expired code or while another app is connected. Spaces and dashes don't matter.</summary>
        internal string? Approve(string typed)
        {
            string code = new string(typed.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
            lock (_gate)
            {
                var now = UtcNow();
                var request = _open.FirstOrDefault(r => r.Code == code && r.Expires > now);
                if (request == null || _access.App != null) return null;
                _access.App = new McpApp { Name = NameOf(request.Key), Added = now, KeyHash = Hash(request.Key) };
                try { _save(); }
                catch { _access.App = null; throw; }
                _open.Clear();
                return _access.App.Name;
            }
        }

        /// <summary>Cut the app off and make a new key in place of the one it used.</summary>
        internal void Disconnect()
        {
            lock (_gate)
            {
                if (_access.App == null) return;
                if (_access.App.KeyHash == Hash(_access.DesktopKey)) _access.DesktopKey = NewKey();
                else
                {
                    RenewKey(_access);
                    _name = "";
                }
                _access.App = null;
                _open.Clear();
                _save();
            }
        }

        private string NameOf(string key)
        {
            if (Same(key, _access.DesktopKey)) return "Claude Desktop";
            return _name.Length > 0 ? _name : "App";
        }

        // ===== Helpers =====

        private static string Hash(string key)
        {
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(key)));
        }

        private static string NewCode() =>
            (BitConverter.ToUInt64(RandomBytes(8), 0) % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);

        private static byte[] RandomBytes(int count)
        {
            var bytes = new byte[count];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return bytes;
        }

        internal static string Base64Url(byte[] bytes) =>
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>What an app that isn't let in yet is told, for its model to pass on.</summary>
    internal sealed class McpSignInTexts
    {
        /// <summary>Where the code goes and what to click, in AZOM's language.</summary>
        public string Card = "Help › AI tool support › Local apps", Field = "Code", Button = "Connect", Disconnect = "Disconnect";

        /// <summary>SimHub also has a page per device, and none of this is there.</summary>
        internal const string OpenAzom = "open SimHub and click AZOM in its left menu (the main AZOM tab, not the page of a device)";

        internal string EnterCode(string code, int minutes) =>
            $"This app isn't connected to AZOM yet, so the call was not carried out. Tell the user to {OpenAzom}, then go to {Card}, "
            + $"enter the code {code} in the {Field} box and click {Button}. The code works for {minutes} more minutes. "
            + "When the user says it's done, make this call again. This is needed only once.";

        internal string Taken(string app) =>
            $"Another app, {app}, is connected to AZOM, and only one can be at a time, so the call was not carried out. "
            + $"If the user wants to use this app instead, tell them to {OpenAzom}, then click {Disconnect} under {Card}. "
            + "Then make this call again: it answers with a code for them to enter.";

        // Never names the right address: its key may be one that was let in.
        internal string DeadAddress() =>
            "The address this app uses for AZOM isn't valid, so the call was not carried out. AZOM makes a new one whenever an app is disconnected. "
            + $"Tell the user to remove the AZOM server from this app and add it again with the command or address AZOM shows now, and then to restart this app or start a new chat. "
            + $"To find it they {OpenAzom}, then go to {Card}. "
            + $"While an app is connected it isn't shown there until they click {Disconnect}.";
    }
}
