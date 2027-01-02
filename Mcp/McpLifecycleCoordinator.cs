using System;
using Azom.Settings.Catalog;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using Azom.Resources;

namespace Azom.Mcp
{
    /// <summary>
    /// Starts and stops the MCP server, for local apps and, through the relay
    /// (<see cref="McpWebLink"/>), for AI chats on websites. Each has its own switch, address
    /// and connected app. The port is chosen once and then kept in
    /// mcp.json with the keys: the user's AI apps are set up with them.
    /// </summary>
    internal sealed class McpLifecycleCoordinator
    {
        private const int PortsToTry = 10;
        private static readonly TimeSpan s_retry = TimeSpan.FromSeconds(5);

        // SimHub rebuilds the plugin on every game switch; an undo id must outlive that.
        private static readonly SettingsChangeLog s_changes = new SettingsChangeLog();

        private readonly AzomPlugin _plugin;
        private readonly object _gate = new object();
        private McpHttpServer? _server;
        private McpAccess? _access;
        private McpSignIn? _signIn;
        private McpWebLink? _web;
        private McpSignIn? _webSignIn;
        private McpProtocol? _protocol;
        private Timer? _retryTimer;
        private bool _enabled;

        internal McpLifecycleCoordinator(AzomPlugin plugin) { _plugin = plugin; }

        private static string AccessPath => PathOf("mcp.json");
        private static string WebAccessPath => PathOf("mcp-web.json");
        private static string PathOf(string file) => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AzomPlugin.LocalDataFolder, file);

        internal bool IsRunning { get { lock (_gate) return _server != null; } }
        /// <summary>Why the server isn't running although it is on, or null.</summary>
        internal string? Problem { get; private set; }
        internal long Requests { get { lock (_gate) return _server?.Requests ?? 0; } }
        /// <summary>The port apps are set up with; 0 until the server ran once.</summary>
        internal int Port { get { lock (_gate) return _access?.Port ?? 0; } }
        /// <summary>The code and the connected app; null until the server ran once.</summary>
        internal McpSignIn? SignIn { get { lock (_gate) return _signIn; } }

        internal McpWebLink? Web { get { lock (_gate) return _web; } }
        /// <summary>The same for web access; null until it was on once.</summary>
        internal McpSignIn? WebSignIn { get { lock (_gate) return _webSignIn; } }
        /// <summary>Why web access couldn't be turned on, or null.</summary>
        internal string? WebProblem { get; private set; }

        internal byte[] BuildExtension() => McpExtension.Build(new McpContent(_plugin, s_changes));

        /// <summary>Idempotent in both directions. Not for the UI thread: it reads a file.</summary>
        internal void SetEnabled(bool local, bool web)
        {
            lock (_gate)
            {
                _enabled = local;
                if (local) TryStart();
                else StopLocked();
                SetWeb(web);
            }
        }

        internal void Stop() => SetEnabled(false, false);

        private void StopLocked()
        {
            _retryTimer?.Dispose();
            _retryTimer = null;
            Problem = null;
            if (_server == null) return;
            _server.Dispose();
            _server = null;
            MozaLog.Info("[AZOM/Mcp] Server stopped");
        }

        private void TryStart()
        {
            if (_server != null) return;
            try
            {
                var protocol = Protocol();
                if (_access == null && McpAccess.Load(AccessPath) is McpAccess saved)
                {
                    if (McpSignIn.Prepare(saved)) saved.Save(AccessPath);
                    _access = saved;
                }
                if (_access != null)
                {
                    _signIn ??= NewSignIn(_access);
                    _server = Started(protocol, _signIn, _access.Port);
                }
                else
                {
                    for (int i = 0; _server == null; i++)
                    {
                        var access = new McpAccess { Port = McpAccess.DefaultPort + i };
                        McpSignIn.Prepare(access);
                        var signIn = NewSignIn(access);
                        try { _server = Started(protocol, signIn, access.Port); }
                        catch (SocketException) when (i < PortsToTry - 1) { continue; }
                        access.Save(AccessPath);
                        _access = access;
                        _signIn = signIn;
                    }
                }
                Problem = null;
                _retryTimer?.Dispose();
                _retryTimer = null;
                MozaLog.Info($"[AZOM/Mcp] Server listening on {McpHttpServer.UrlFor(_server.Port)}");
            }
            catch (Exception ex)
            {
                _server?.Dispose();
                _server = null;
                if (Problem != ex.Message) MozaLog.Warn($"[AZOM/Mcp] Server did not start: {ex.Message}");
                Problem = ex.Message;
                // After a game switch Windows can hold the port until the old connections are gone.
                _retryTimer?.Dispose();
                _retryTimer = new Timer(_ => Retry(), null, s_retry, Timeout.InfiniteTimeSpan);
            }
        }

        private McpProtocol Protocol() => _protocol ??= new McpProtocol(new McpContent(_plugin, s_changes));

        private void SetWeb(bool on)
        {
            WebProblem = null;
            if (!on)
            {
                _web?.Dispose();
                _web = null;
                return;
            }
            if (_web != null) return;
            try
            {
                if (_webSignIn == null)
                {
                    var access = McpAccess.Load(WebAccessPath) ?? new McpAccess();
                    if (McpSignIn.Prepare(access, web: true)) access.Save(WebAccessPath);
                    _webSignIn = new McpSignIn(access, () => access.Save(WebAccessPath));
                }
                _web = new McpWebLink(Protocol(), _webSignIn, () => Texts(Strings.SliderLabel_McpWeb));
                _web.Start();
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM/Mcp] Web access did not start: {ex.Message}");
                WebProblem = ex.Message;
            }
        }

        /// <summary>Cut the web app off. The address changes with it, so the relay needs to know.</summary>
        internal void DisconnectWebApp()
        {
            WebSignIn?.Disconnect();
            Web?.Reconnect();
        }

        private void Retry()
        {
            lock (_gate)
                if (_enabled) TryStart();
        }

        private static McpSignIn NewSignIn(McpAccess access) => new McpSignIn(access, () => access.Save(AccessPath));

        private static McpHttpServer Started(McpProtocol protocol, McpSignIn signIn, int port)
        {
            var server = new McpHttpServer(protocol, signIn, () => Texts(Strings.SliderLabel_McpLocal), port);
            try { server.Start(); }
            catch { server.Dispose(); throw; }
            return server;
        }

        private static McpSignInTexts Texts(string part) => new McpSignInTexts
        {
            Card = $"{Strings.TabHeader_Help} › {Strings.Section_AiApps} › {part}",
            Field = Strings.SliderLabel_McpCode,
            Button = Strings.Button_McpConnect,
            Disconnect = Strings.Button_McpDisconnect,
        };
    }
}
