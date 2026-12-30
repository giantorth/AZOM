using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Azom.Mcp;
using Azom.Resources;

namespace Azom.UI
{
    // The Help tab's AI tool support card: the MCP server (docs/mcp.md).
    public partial class SettingsControl
    {
        private string? _mcpAppShown, _mcpWebAppShown;

        private void SetMcpEnabled() =>
            _plugin.McpLifecycle?.SetEnabled(_plugin.Settings.McpServerEnabled, _plugin.Settings.McpWebEnabled);

        private void SyncMcpToggle()
        {
            McpServerCheck.IsChecked = _plugin.Settings.McpServerEnabled;
            McpWebCheck.IsChecked = _plugin.Settings.McpWebEnabled;
            McpActionStatusText.Text = "";
            _mcpAppShown = _mcpWebAppShown = null;
            RefreshMcpStatus();
        }

        private void ApplyMcpServer()
        {
            Task.Run(() =>
            {
                // Read here, not captured: quick flips queue tasks that may run out of order.
                try { SetMcpEnabled(); }
                catch (Exception ex) { MozaLog.Warn($"[AZOM/Mcp] Switching the server failed: {ex.Message}"); }
            });
        }

        private void RefreshMcpStatusTick()
        {
            if (HelpTab.IsSelected) RefreshMcpStatus();
        }

        private void RefreshMcpStatus()
        {
            RefreshMcpWebStatus();
            var mcp = _plugin.McpLifecycle;
            bool running = mcp?.IsRunning == true;
            McpStatusText.Text = running ? string.Format(Strings.Mcp_Status_RunningFmt, "localhost:" + mcp!.Port)
                : !_plugin.Settings.McpServerEnabled ? ""
                : mcp?.Problem ?? Strings.Sdk_Status_Starting;
            var app = running ? mcp!.SignIn!.App : null;
            SetRowVisible(McpSetupRows, running && app == null);
            SetRowVisible(McpExtensionRow, running && app == null);
            SetRowVisible(McpCodeRow, running);
            if (!running) return;
            string url = McpHttpServer.UrlFor(mcp!.Port, mcp.SignIn!.SetupKey);
            SetMcpText(McpClaudeCodeBox, McpExtension.ClaudeCodeCommand(url));
            SetMcpText(McpCodexBox, McpExtension.CodexCommand(url));
            SetMcpText(McpAddressBox, url);
            RefreshMcpApp(app, ref _mcpAppShown, McpCodeLabel, McpCodeBox, McpConnectButton, McpCodeStatusText);
        }

        private void RefreshMcpWebStatus()
        {
            var mcp = _plugin.McpLifecycle;
            var web = _plugin.Settings.McpWebEnabled ? mcp?.Web : null;
            McpWebStatusText.Text = !_plugin.Settings.McpWebEnabled ? ""
                : web == null ? mcp?.WebProblem ?? Strings.Sdk_Status_Starting
                : web.WasReplaced ? Strings.Mcp_WebReplaced
                : web.IsConnected ? string.Format(Strings.Mcp_Status_RunningFmt, McpWebLink.Host)
                : web.Refusal switch
                {
                    "update" => Strings.Mcp_WebRefusedUpdate,
                    "addresses" => Strings.Mcp_WebRefusedAddresses,
                    "blocked" => Strings.Mcp_WebRefusedBlocked,
                    _ => web.Problem ?? Strings.Sdk_Status_Starting,
                };
            var app = web != null ? mcp!.WebSignIn!.App : null;
            SetRowVisible(McpWebSetupRows, web != null && app == null);
            SetRowVisible(McpWebCodeRow, web != null);
            if (web == null) return;
            SetMcpText(McpWebAddressBox, McpWebLink.UrlFor(mcp!.WebSignIn!.SetupKey));
            RefreshMcpApp(app, ref _mcpWebAppShown, McpWebCodeLabel, McpWebCodeBox, McpWebConnectButton, McpWebCodeStatusText);
        }

        // Setting the same text again would drop the user's selection.
        private static void SetMcpText(TextBox box, string text)
        {
            if (box.Text != text) box.Text = text;
        }

        private void McpServerCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            _plugin.Settings.McpServerEnabled = McpServerCheck.IsChecked == true;
            _plugin.SaveSettings();
            McpActionStatusText.Text = "";
            _mcpAppShown = null;
            ApplyMcpServer();
        }

        private void McpWebCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            _plugin.Settings.McpWebEnabled = McpWebCheck.IsChecked == true;
            _plugin.SaveSettings();
            _mcpWebAppShown = null;
            ApplyMcpServer();
            RefreshMcpStatus();
        }

        private void McpCopyButton_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as Button)?.Tag is TextBox box)) return;
            try
            {
                ClipboardText.Set(this, box.Text);
                McpActionStatusText.Text = Strings.Status_McpSetupCopied;
            }
            catch (Exception ex) { McpActionStatusText.Text = ex.Message; }
        }

        private void McpCodeBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            ApproveMcpCode((TextBox)sender);
        }

        private void McpConnectButton_Click(object sender, RoutedEventArgs e)
        {
            var mcp = _plugin.McpLifecycle;
            bool web = sender == McpWebConnectButton;
            if ((web ? mcp?.WebSignIn : mcp?.SignIn)?.App != null) DisconnectMcpApp(mcp!, web);
            else ApproveMcpCode(web ? McpWebCodeBox : McpCodeBox);
        }

        private async void ApproveMcpCode(TextBox box)
        {
            var mcp = _plugin.McpLifecycle;
            var status = box == McpWebCodeBox ? McpWebCodeStatusText : McpCodeStatusText;
            string typed = box.Text;
            if (mcp == null || string.IsNullOrWhiteSpace(typed)) return;
            try
            {
                // Either box takes either code.
                string? app = await Task.Run(() => mcp.SignIn?.Approve(typed) ?? mcp.WebSignIn?.Approve(typed));
                if (app == null) status.Text = Strings.Status_McpCodeUnknown;
                else box.Text = "";
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM/Mcp] Saving the connected app failed: {ex.Message}");
                status.Text = ex.Message;
            }
            RefreshMcpStatus();
        }

        // The code row, or once an app is connected its name, stars and Disconnect. Touched
        // only when that changes: the user may be typing.
        private void RefreshMcpApp(McpApp? app, ref string? was, TextBlock label, TextBox box, Button button, TextBlock status)
        {
            string shown = app?.KeyHash ?? "";
            if (shown == was) return;
            was = shown;
            label.Text = app?.Name ?? Strings.SliderLabel_McpCode;
            box.Text = app == null ? "" : "******";
            box.IsReadOnly = app != null;
            box.Focusable = app == null;
            button.Content = app == null ? Strings.Button_McpConnect : Strings.Button_McpDisconnect;
            status.Text = app == null ? "" : string.Format(Strings.Mcp_AppAddedFmt, app.Added.ToLocalTime().ToString("g"));
        }

        private async void DisconnectMcpApp(McpLifecycleCoordinator mcp, bool web)
        {
            string problem = "";
            try { await Task.Run(() => { if (web) mcp.DisconnectWebApp(); else mcp.SignIn?.Disconnect(); }); }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM/Mcp] Saving the disconnect failed: {ex.Message}");
                problem = ex.Message;
            }
            RefreshMcpStatus();
            if (problem.Length > 0) (web ? McpWebCodeStatusText : McpCodeStatusText).Text = problem;
        }

        private void McpSaveExtensionButton_Click(object sender, RoutedEventArgs e)
        {
            var mcp = _plugin.McpLifecycle;
            if (mcp == null) return;
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = McpExtension.FileName,
                Filter = Strings.Mcp_ExtensionFilter,
                DefaultExt = ".mcpb",
                AddExtension = true,
                OverwritePrompt = true,
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
            try
            {
                File.WriteAllBytes(dlg.FileName, mcp.BuildExtension());
                McpActionStatusText.Text = string.Format(Strings.Status_ExportedTo, dlg.FileName);
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM/Mcp] Saving the extension failed: {ex.Message}");
                McpActionStatusText.Text = ex.Message;
            }
        }
    }
}
