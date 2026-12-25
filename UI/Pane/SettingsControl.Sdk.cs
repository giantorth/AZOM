using System;
using System.Windows;
using Azom.Sdk;
using Azom.Resources;

namespace Azom.UI
{
    // Partial-class continuation of SettingsControl holding the CoAP / UDP
    // control toggles, on the Options tab's Games and Advanced cards. Per-request
    // rows are no longer mirrored into a UI list — both servers log every
    // request through MozaLog, so the traffic rides the ring buffer into the
    // diagnostics bundle instead.
    public partial class SettingsControl
    {
        /// <summary>
        /// Seed the SDK toggles from settings. Called from SeedOptionsControls,
        /// inside the event suppressor.
        /// </summary>
        private void SyncSdkToggles()
        {
            SdkEmulationEnabledCheck.IsChecked = _plugin.Settings.SdkEmulationEnabled;
            UdpControlEnabledCheck.IsChecked = _plugin.Settings.UdpControlEnabled;
            RefreshSdkStatus();
        }

        /// <summary>
        /// Bring both servers in line with the settings, no plugin restart needed.
        /// Off-loaded to the ThreadPool because the stub spawn/teardown
        /// (CreateProcess + JobObject under Wine) can take a moment and must not
        /// stall the WPF thread; the 500 ms RefreshSdkStatusTick renders the
        /// resulting status. Both calls are idempotent.
        /// </summary>
        private void ApplySdkServers()
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    // Read here, not captured: quick flips queue tasks that may run out of order.
                    _plugin.SdkLifecycle?.SetEmulationEnabled(_plugin.Settings.SdkEmulationEnabled);
                    _plugin.SdkLifecycle?.SetUdpControlEnabled(_plugin.Settings.UdpControlEnabled);
                }
                catch { /* helper logs its own failures; status reflects them */ }
            });
            RefreshSdkStatus();
        }

        /// <summary>
        /// Render the stub-manager line under the SDK toggle.
        /// </summary>
        private void RefreshSdkStatus()
        {
            if (SdkCoapStatusText != null)
            {
                SdkCoapStatusText.Text = string.Format(
                    "{0}: {1}",
                    Strings.Label_StubManager,
                    DescribeStubStatus(_plugin.SdkStubManager, _plugin.Settings.SdkEmulationEnabled));
            }
        }

        private static string DescribeStubStatus(Sdk.CoapStubManager? stub, bool enabledIntent)
        {
            if (stub == null)
                return enabledIntent ? Strings.Sdk_Status_Starting : Strings.Sdk_Status_Disabled;
            return stub.IsRunning
                ? string.Format(Strings.Sdk_Status_RunningPid, stub.ProcessId)
                : Strings.Sdk_Status_Stopped;
        }

        /// <summary>
        /// Tick hook used by the SettingsControl refresh DispatcherTimer to
        /// poll the stub manager's live state. Cheap — one formatted string.
        /// </summary>
        private void RefreshSdkStatusTick()
        {
            if (!OptionsTab.IsSelected) return;
            RefreshSdkStatus();
        }

        // ===== Event handlers =====

        private void SdkEmulationEnabledCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            _plugin.Settings.SdkEmulationEnabled = SdkEmulationEnabledCheck.IsChecked == true;
            _plugin.SaveSettings();
            ApplySdkServers();
            // The SDK nudge (now in the shared PluginBanners control) self-hides
            // within its 500 ms tick once SdkEmulationEnabled flips.
        }

        private void UdpControlEnabledCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents) return;
            _plugin.Settings.UdpControlEnabled = UdpControlEnabledCheck.IsChecked == true;
            _plugin.SaveSettings();
            ApplySdkServers();
        }

        // ===== One-time "enable SDK support" nudge banner =====

        // The SDK-setup nudge banner + its Configure/Dismiss handlers live in the
        // shared PluginBanners control. The plugin pane wires that control's
        // ConfigureSdkInApp delegate here so Configure lands on the Options tab,
        // which is where the SDK toggles now live.
        internal void NavigateToSdkSettings()
        {
            try { if (MainTabs != null && OptionsTab != null) MainTabs.SelectedItem = OptionsTab; }
            catch (Exception ex) { MozaLog.Debug($"[SdkPrompt] navigate failed: {ex.Message}"); }
        }
    }
}
