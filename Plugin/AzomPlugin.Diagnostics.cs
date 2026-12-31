using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using System.Windows.Media;
using GameReaderCommon;
using SimHub.Plugins;
using Azom.Devices;
using Azom.Devices.StalksTruckSim;
using Azom.Hardware;
using Azom.Protocol;
using Azom.Resources;
using Azom.Settings;
using Azom.Telemetry;
using Azom.Telemetry.Dashboard;
using Azom.Telemetry.Era;
using Azom.Telemetry.Frames;
using Azom.Telemetry.TileServer;
using Azom.UI.UpdateCheck;
using Timer = System.Timers.Timer;

namespace Azom
{
    public partial class AzomPlugin
    {

        /// <summary>True when some display pipeline is live and can render a test
        /// pattern: a tier-def sender is Active, or a standalone FSR1/CM1 driver runs.</summary>
        internal bool IsAnyDashboardDisplayRunning =>
            (_telemetrySender?.IsActive ?? false)
            || (_cm2Sender?.IsActive ?? false)
            || (_fsr1Driver?.IsRunning ?? false)
            || (_cm1Driver?.IsRunning ?? false);

        /// <summary>True when the FSR V1 standalone 0x42 display driver is running
        /// (connected FSR1 wheel). The tier-def sender never goes Active for an FSR1,
        /// so the dashboard UI gates the selector/status on this instead.</summary>
        internal bool IsFsr1DriverRunning => _fsr1Driver?.IsRunning ?? false;

        /// <summary>True when the CM1 standalone group-0x35 display driver is running.</summary>
        internal bool IsCm1DriverRunning => _cm1Driver?.IsRunning ?? false;

        /// <summary>The dual-display coordinator, for the diagnostics bundle to read the
        /// CM1/CM2 discrimination state. Null before Init wires it.</summary>
        internal Telemetry.DualDisplayCoordinator? DualDisplay => _dualDisplay;

        /// <summary>True when the wheel's OWN screen is driven by the tier-def
        /// <see cref="_telemetrySender"/> (a display wheel like W17/W18) rather than
        /// the standalone FSR1 0x42 driver — so the test button may safely start it.</summary>
        internal bool WheelUsesTierDefDisplaySender =>
            !IsFsr1DisplayWheel && (WheelModelInfo?.HasDisplay == true);

        /// <summary>The sender that drives the CM2 dashboard. DECOUPLED: the CM2 is
        /// ALWAYS driven by the dedicated <see cref="_cm2Sender"/> (created whenever a
        /// CM2 is present, regardless of the wheel), so this is simply that sender —
        /// null when no CM2 is attached. The CM2 dash UI reads its WheelState/
        /// ConfigJsonList. (Previously this fell back to the MAIN sender for a
        /// screenless wheel, because the main sender drove the CM2 then.)</summary>
        internal TelemetrySender? ActiveCm2Sender => _cm2Sender;

        /// <summary>
        /// The CM2's selected dashboard name (independent of the wheel's), held on the
        /// CM2 page's current profile as a <c>wheel:&lt;name&gt;</c> key so every pick —
        /// the CM2 page combo, a saved dash-side switch, an adopted boot slot — is saved to
        /// the active profile and recalled on any profile switch. The plugin-wide
        /// <c>Cm2SelectedDashboard</c> is kept in step as the fallback for a profile
        /// that has no pick yet. Reads the idle dashboard while one is showing, or the one
        /// browsed to on the dash (<see cref="NoteCm2Browsed"/>); a write is
        /// an explicit pick and ends it until the next game.
        /// </summary>
        internal string ActiveCm2DashboardName
        {
            get => _idleDashboards?.Cm2OverrideName ?? _cm2BrowsedDashboard ?? SavedCm2DashboardName;
            set
            {
                _idleDashboards?.YieldCm2();
                _cm2BrowsedDashboard = null;
                string name = value ?? "";
                if (_settings != null) _settings.Cm2SelectedDashboard = name;
                var profile = _deviceProfiles?.DashProfileFor(Cm2PageGuid);
                if (profile != null)
                    global::Azom.Telemetry.DashboardBindingCoordinator.SetProfileDashboard(profile,
                        name.Length > 0 ? Telemetry.Dashboard.WheelDashboardKey.Prefix + name : null, _cm2Sender);
                // A first-ever pick gives pickless profiles a key for their legacy bucket.
                if (_settings != null) DeviceProfileMigration.MigrateCm2MappingKeys(_settings);
            }
        }

        // On the CM2's screen but not the profile's pick; channel mappings follow it.
        private volatile string? _cm2BrowsedDashboard;

        /// <summary>The CM2 went to a dashboard that isn't to be saved. Ends the idle
        /// dashboard until the next game, as a pick does.</summary>
        internal void NoteCm2Browsed(string name)
        {
            _idleDashboards?.YieldCm2();
            _cm2BrowsedDashboard =
                string.Equals(name, SavedCm2DashboardName, StringComparison.OrdinalIgnoreCase) ? null : name;
        }

        internal void ForgetCm2Browsed() => _cm2BrowsedDashboard = null;

        /// <summary>The CM2 profile's own pick, ignoring a showing idle or browsed dashboard.</summary>
        internal string SavedCm2DashboardName
        {
            get
            {
                var key = _deviceProfiles?.DashProfileFor(Cm2PageGuid, seed: false)?.TelemetryDashboardKey;
                if (Telemetry.Dashboard.WheelDashboardKey.IsWheelKey(key))
                    return key!.Substring(Telemetry.Dashboard.WheelDashboardKey.Prefix.Length);
                return _settings?.Cm2SelectedDashboard ?? "";
            }
        }

        /// <summary>Channel-mapping key for the CM2's selected dashboard on its current
        /// profile (<c>wheel:&lt;name&gt;</c>); the legacy <see cref="Cm2LegacyDashKey"/>
        /// bucket only while no dashboard has ever been picked.</summary>
        internal string Cm2MappingDashKey
        {
            get
            {
                string name = ActiveCm2DashboardName;
                return name.Length > 0 ? Telemetry.Dashboard.WheelDashboardKey.Prefix + name : Cm2LegacyDashKey;
            }
        }

        /// <summary>Switch the CM2 dash to a dashboard slot (FF kind=4 on the CM2
        /// sender), independent of the wheel. Returns false when the switch never
        /// reached the wire.</summary>
        internal bool OnCm2DashboardSwitched(uint slot, int? page = null) =>
            _dashboardBindingCoordinator.OnDashboardSwitched(slot, ActiveCm2Sender, page);

        // Surface configJson wheel state for the Diagnostics tab.
        internal WheelDashboardState? WheelStateForDiagnostics =>
            _telemetrySender?.WheelState;

        // Tile-server state (b2h session 0x03 parse).
        internal TileServerState? TileServerStateForDiagnostics =>
            _telemetrySender?.TileServerState;

        // Wheel channel catalog.
        internal System.Collections.Generic.IReadOnlyList<string>? WheelChannelCatalogForDiagnostics =>
            _telemetrySender?.WheelChannelCatalog;

        // Catalog-parser internals for the diag tab. Surfaces buffer/parse/CRC
        // counters so we can tell at a glance why a missing catalog is missing.
        internal (int BufferBytes, int LastParsedBufferBytes, int CrcRejects, int LastActivityMsAgo,
                  int LiveCatalogCount, int MergedCatalogCount)
            CatalogParserDiagnostics
        {
            get
            {
                var s = _telemetrySender;
                if (s == null) return (0, 0, 0, -1, 0, 0);
                int lastAct = s.CatalogLastActivityTickMs;
                int ago = lastAct == 0 ? -1 : Environment.TickCount - lastAct;
                return (s.CatalogBufferLength, s.CatalogLastParsedBufferLen,
                        s.CatalogCrcRejects, ago, s.CatalogLiveCount, s.CatalogCount);
            }
        }

        // Per-session traffic counters (in/out chunk counts).
        internal System.Collections.Generic.IReadOnlyDictionary<byte, (int In, int Out)>? SessionCountsForDiagnostics =>
            _telemetrySender?.SessionCounts;

        // Active telemetry running flag.
        internal bool TelemetryEnabledForDiagnostics =>
            _telemetrySender?.Enabled ?? false;

        // Frame-counter readout.
        internal int FramesSentForDiagnostics =>
            _telemetrySender?.FramesSent ?? 0;

        // Bandwidth + wire-error counters surfaced in the Diagnostics tab.
        internal global::Azom.Protocol.WriteBudget.Snapshot SerialBudgetForDiagnostics
            => _connection?.CurrentBudget ?? default;
        internal global::Azom.Protocol.MozaSerialConnection.WireErrorCounters SerialWireErrorsForDiagnostics
            => _connection?.WireErrors ?? default;

        // Subscription diagnostics for the "Subscription" section of the Diagnostics tab.
        internal TelemetrySender.SubscriptionDiagnostics? SubscriptionForDiagnostics =>
            _telemetrySender?.LastSubscription;

        // Inbound chunks on the tier-def session captured in the 5 s window after
        // the last subscription send, and which session that was.
        internal System.Collections.Generic.IReadOnlyList<byte[]>? SubscriptionResponseForDiagnostics =>
            _telemetrySender?.LastSubscriptionResponse;
        internal byte SubscriptionResponseSessionForDiagnostics =>
            _telemetrySender?.LastSubscriptionResponseSession ?? 0;
    }
}
