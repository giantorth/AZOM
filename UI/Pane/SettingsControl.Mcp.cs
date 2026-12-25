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
    // The Help tab's Local AI tool support card: the local MCP server (docs/mcp.md).
    public partial class SettingsControl
    {
        private string? _mcpAppShown;

        private void SyncMcpToggle()
        {
            McpServerCheck.IsChecked = _plugin.Settings.McpServerEnabled;
            McpActionStatusText.Text = "";
            _mcpAppShown = null;
            RefreshMcpStatus();
        }

        private void ApplyMcpServer()
        {
            Task.Run(() =>
            {
                // Read here, not captured: quick flips queue tasks that may run out of order.
                try { _plugin.McpLifecycle?.SetEnabled(_plugin.Settings.McpServerEnabled); }
                catch (Exception ex) { MozaLog.Warn($"[AZOM/Mcp] Switching the server failed: {ex.Message}"); }
            });
        }

        private void RefreshMcpStatusTick()
        {
            if (HelpTab.IsSelected) RefreshMcpStatus();
        }

        private void RefreshMcpStatus()
        {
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
            RefreshMcpApp(app);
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
            ApproveMcpCode();
        }

        private void McpConnectButton_Click(object sender, RoutedEventArgs e)
        {
            var signIn = _plugin.McpLifecycle?.SignIn;
            if (signIn?.App != null) DisconnectMcpApp(signIn);
            else ApproveMcpCode();
        }

        private async void ApproveMcpCode()
        {
            var signIn = _plugin.McpLifecycle?.SignIn;
            string typed = McpCodeBox.Text;
            if (signIn == null || string.IsNullOrWhiteSpace(typed)) return;
            try
            {
                string? app = await Task.Run(() => signIn.Approve(typed));
                if (app == null) McpCodeStatusText.Text = Strings.Status_McpCodeUnknown;
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM/Mcp] Saving the connected app failed: {ex.Message}");
                McpCodeStatusText.Text = ex.Message;
            }
            RefreshMcpStatus();
        }

        // The code row, or once an app is connected its name, stars and Disconnect. Touched
        // only when that changes: the user may be typing.
        private void RefreshMcpApp(McpApp? app)
        {
            string shown = app?.KeyHash ?? "";
            if (shown == _mcpAppShown) return;
            _mcpAppShown = shown;
            McpCodeLabel.Text = app?.Name ?? Strings.SliderLabel_McpCode;
            McpCodeBox.Text = app == null ? "" : "******";
            McpCodeBox.IsReadOnly = app != null;
            McpCodeBox.Focusable = app == null;
            McpConnectButton.Content = app == null ? Strings.Button_McpConnect : Strings.Button_McpDisconnect;
            McpCodeStatusText.Text = app == null ? "" : string.Format(Strings.Mcp_AppAddedFmt, app.Added.ToLocalTime().ToString("g"));
        }

        private async void DisconnectMcpApp(McpSignIn signIn)
        {
            string problem = "";
            try { await Task.Run(() => signIn.Disconnect()); }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM/Mcp] Saving the disconnect failed: {ex.Message}");
                problem = ex.Message;
            }
            RefreshMcpStatus();
            if (problem.Length > 0) McpCodeStatusText.Text = problem;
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
