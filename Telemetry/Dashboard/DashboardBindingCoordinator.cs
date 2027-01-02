using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using Azom.Devices;
using Azom.Protocol;
using Azom.Telemetry.Dashboard;
using Azom.Telemetry.Era;
using Azom.Telemetry.Frames;
using Azom.Settings;

namespace Azom.Telemetry
{
    /// <summary>
    /// Dashboard-binding pipeline: telemetry settings push, kind=4 emission for
    /// profile-driven switches, wheel-initiated switch handling, lifecycle gating.
    /// </summary>
    internal sealed class DashboardBindingCoordinator
    {
        private readonly AzomPlugin _plugin;
        private readonly MozaData _data;
        private readonly MozaSerialConnection _connection;
        private readonly DeviceDetectionState _detectionState;

        // ── Pending-apply state ──────────────────────────────────────────────
        //
        // All three fields below are guarded by _stateLock. They were
        // previously bare reference/long fields with no synchronisation
        // even though the writers run on three different threads:
        //   - PollStatus timer thread (TickPendingDashboardRetry)
        //   - Dispatcher / UI thread (manual OnDashboardSwitched* from
        //     combo / load-mzdash / clear-mzdash)
        //   - Profile-change thread (ApplyProfile → SetPendingDashboardKey)
        // Under that race, a manual-click "clear" could be overwritten
        // milliseconds later by a profile-event setter, leaving the
        // system thinking a switch was still pending after the user had
        // explicitly chosen something. The lock is held only for field
        // operations; external calls (sender, plugin, ApplyTelemetrySettings)
        // are made AFTER releasing the lock.
        private readonly object _stateLock = new object();

        /// <summary>Immutable snapshot of an in-flight profile-driven dashboard
        /// apply that deferred because the wheel catalog / sender state wasn't
        /// ready. PollStatus retries via TickPendingDashboardRetry until the
        /// apply succeeds, the profile changes, the user manually switches, or
        /// the deadline elapses. (Plain class rather than a record because
        /// the project targets net48 and records/`with` need IsExternalInit.)</summary>
        private sealed class PendingApply
        {
            public string Key { get; }
            public DateTime DeadlineUtc { get; }
            public int RetryCount { get; }
            public DateTime LastRetryWarnUtc { get; }

            public PendingApply(string key, DateTime deadlineUtc, int retryCount, DateTime lastRetryWarnUtc)
            {
                Key = key;
                DeadlineUtc = deadlineUtc;
                RetryCount = retryCount;
                LastRetryWarnUtc = lastRetryWarnUtc;
            }

            public PendingApply With(int? retryCount = null, DateTime? lastRetryWarnUtc = null)
                => new PendingApply(
                    Key,
                    DeadlineUtc,
                    retryCount ?? RetryCount,
                    lastRetryWarnUtc ?? LastRetryWarnUtc);
        }

        private PendingApply? _pending;

        // Per-plugin-instance memo: avoid re-emitting kind=4 for an already-applied
        // key. Cleared on plugin reload and on ResetWheelDetection.
        private string? _lastAppliedDashboardKey;

        // Throttle for "deferring (key=X): reason" log lines AND text for the
        // UI status label while a pending apply is waiting, one per lane.
        // Independent of _pending so the very first defer from ApplyProfile (which
        // happens BEFORE SetPendingDashboardKey is called) can dedupe its own log line.
        private string? _wheelDeferReason;
        private string? _cm2DeferReason;

        // One-shot latch for the "telemetry disabled for this wheel" skip line in
        // StartTelemetryIfReady. That method has 9 call sites, several event-driven,
        // so an unlatched line would flood the ring buffer. Re-armed on user toggle
        // and on ClearLastAppliedDashboardKey (plugin reload / wheel-detection reset).
        private int _telemetryDisabledSkipLogged;

        private static readonly TimeSpan PendingProfileKeyTimeout = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan RetryWarnInterval = TimeSpan.FromSeconds(30);

        public DashboardBindingCoordinator(
            AzomPlugin plugin,
            MozaData data,
            MozaSerialConnection connection,
            DeviceDetectionState detectionState)
        {
            _plugin = plugin;
            _data = data;
            _connection = connection;
            _detectionState = detectionState;
        }

        /// <summary>A profile-driven apply is waiting on the wheel lane, or on the CM2's.</summary>
        public bool IsPendingDashboardApply(bool cm2)
        {
            lock (_stateLock) { return (cm2 ? _pendingCm2 : _pending) != null; }
        }

        /// <summary>Short description of why that lane's pending profile-driven apply is
        /// waiting, for the UI status label. Null when no apply is pending.</summary>
        public string? PendingDashboardApplyDescription(bool cm2)
        {
            lock (_stateLock)
            {
                if ((cm2 ? _pendingCm2 : _pending) == null) return null;
                return cm2 ? _cm2DeferReason : _wheelDeferReason;
            }
        }

        public void SetPendingDashboardKey(string key)
        {
            var now = DateTime.UtcNow;
            lock (_stateLock)
            {
                _pending = new PendingApply(key, now.Add(PendingProfileKeyTimeout), 0, now);
            }
        }

        public void ClearPendingDashboardKey()
        {
            lock (_stateLock) { _pending = null; }
        }

        // CM2 lane's own deferred recall — never shares the wheel's _pending, so a
        // profile switch can't make one screen cancel or replace the other's.
        private PendingApply? _pendingCm2;

        public void SetPendingCm2DashboardKey(string key)
        {
            var now = DateTime.UtcNow;
            lock (_stateLock)
            {
                _pendingCm2 = new PendingApply(key, now.Add(PendingProfileKeyTimeout), 0, now);
            }
        }

        public void ClearPendingCm2DashboardKey()
        {
            lock (_stateLock) { _pendingCm2 = null; }
        }

        /// <summary>PollStatus: retry a deferred CM2 recall until the CM2 lane takes it,
        /// the CM2 profile's pick changes, or the deadline passes.</summary>
        public void TickPendingCm2DashboardRetry() => TickPendingRetry(cm2: true);

        public void ClearLastAppliedDashboardKey()
        {
            lock (_stateLock) { _lastAppliedDashboardKey = null; }
            Interlocked.Exchange(ref _telemetryDisabledSkipLogged, 0);
        }

        /// <summary>The wheel moved off the profile's dashboard (idle dashboard): drop the
        /// already-applied memo so the profile's re-apply switches back.</summary>
        public void ForgetLastAppliedDashboardKey()
        {
            lock (_stateLock) { _lastAppliedDashboardKey = null; }
        }

        // ── Lock-guarded helpers (call ONLY from outside _stateLock) ─────────

        private string? GetLastAppliedKey()
        {
            lock (_stateLock) { return _lastAppliedDashboardKey; }
        }

        private void SetLastAppliedKey(string? key)
        {
            lock (_stateLock) { _lastAppliedDashboardKey = key; }
        }

        /// <summary>Record a defer reason for the log throttle / UI status.
        /// Returns true if the reason changed and the caller should emit a
        /// Debug log line.</summary>
        private bool RecordDeferReason(bool cm2, string reason)
        {
            lock (_stateLock)
            {
                if ((cm2 ? _cm2DeferReason : _wheelDeferReason) == reason) return false;
                if (cm2) _cm2DeferReason = reason;
                else _wheelDeferReason = reason;
                return true;
            }
        }

        private void ClearDeferReason(bool cm2)
        {
            lock (_stateLock)
            {
                if (cm2) _cm2DeferReason = null;
                else _wheelDeferReason = null;
            }
        }

        /// <summary>Apply telemetry settings from the active wheel overlay to the TelemetrySender.</summary>
        public void ApplyTelemetrySettings()
        {
            var sender = _plugin.TelemetrySender;
            if (sender == null) return;

            // DECOUPLED: the MAIN sender drives ONLY the wheel's own screen (dev 0x17)
            // on the wheelbase connection — NEVER a CM2. A CM2 (bus or USB) is always
            // driven by the dedicated _cm2Sender (DualDisplayCoordinator.EnsureCm2-
            // Pipeline). This is the structural guarantee that the two senders never
            // collide on a CM2 device: the main sender is never POINTED at 0x12/0x14.
            byte targetDeviceId = MozaProtocol.DeviceWheel;
            var desired = _plugin.Connection;

            // Move a mid-session sender to the wheelbase if it's on the WRONG
            // connection (e.g. a persistent USB-CM2 sender reused across a plugin
            // reload). Rebind requires Idle, so Stop() first — StartTelemetryIfReady
            // restarts it on the right pipe.
            if (desired != null
                && !ReferenceEquals(desired, sender.ConnectionRef)
                && !sender.StateIsIdle)
            {
                MozaLog.Info(
                    "[AZOM] Main telemetry sender is on the wrong connection " +
                    $"({sender.ConnectionRef?.CaptureLabel}); stopping to rebind to " +
                    $"{desired.CaptureLabel}");
                sender.Stop();
                Interlocked.Exchange(ref _plugin._telemetryStartRequested, 0);
            }
            // Same connection but a stale CM2 device-id carried over from a pre-
            // decoupling persistent sender: the connection-keyed Stop above MISSES it
            // because a bus CM2 shares the wheelbase connection (only the dev-id
            // differs, 0x14 vs 0x17). Force a clean Stop so the main sender never
            // co-drives a CM2 device alongside _cm2Sender (the dual-driver collision
            // the decoupling prevents). Builds the same Idle→Rebind→restart path.
            else if (!sender.StateIsIdle
                     && (sender.TargetDeviceId == MozaProtocol.DeviceMain
                         || sender.TargetDeviceId == MozaProtocol.DeviceDash))
            {
                MozaLog.Info(
                    "[AZOM] Main telemetry sender still targets a CM2 device " +
                    $"(0x{sender.TargetDeviceId:X2}); stopping to rebind to the wheel (0x17)");
                sender.Stop();
                Interlocked.Exchange(ref _plugin._telemetryStartRequested, 0);
            }
            // StartInner leaves the state Idle while it sleeps out the silence gate,
            // so Idle alone is not "no start in flight" — check StartInProgress too
            // (as EnsureCm2Pipeline does) or a UI-thread apply swaps the connection
            // under a start that then opens sessions on the wrong pipe.
            if (desired != null && sender.StateIsIdle && !sender.StartInProgress)
                sender.Rebind(desired);

            // The wheel screen must NEVER get the standalone Enable (0x0F) frame (it
            // blanks the RPM display) and uses normal (non-widened) inbound fan-in, so
            // StandaloneDashboardMode is always false on the main sender. The
            // _cm2Sender owns standalone mode + the CM2's page-GUID channel mappings.
            sender.StandaloneDashboardMode = false;
            sender.TargetDeviceId = targetDeviceId;
            sender.MappingPageGuid = null;
            sender.MappingDashKeyProvider = null;
            // The main sender always uses lane base 0. Its strict-inbound / shares-
            // connection flags (set when a co-resident _cm2Sender shares the bus) are
            // owned by AzomPlugin.EnsureCm2Pipeline, not reset here.
            sender.StreamSlotBase = 0;

            // Source from the current wheel's overlay (single source of truth).
            // When no wheel is identified yet, ActiveTelemetry* return defaults
            // → paths empty, no profile loaded. The sender stays idle until
            // wheel-model-name resolves the page GUID.
            string telemPath = _plugin.ActiveTelemetryMzdashPath;
            string telemName = _plugin.ActiveTelemetryProfileName;

            // Era is always Auto — TelemetrySender.ResolveAutoPolicy pins the
            // real era from the wheel's catalog/model at session start. Idle only:
            // a running sender's resolved policy carries the upload wire-format
            // fallback, and the next Start re-resolves anyway.
            if (sender.StateIsIdle)
                sender.Policy = EraPolicy.For(MozaWheelEra.Auto);
            // Upload/download UI is hidden while feature is in development;
            // force both off regardless of saved settings.
            sender.UploadDashboard = false;
            sender.SetDownloadEnabled(false);
            if (_plugin.Settings.EnableAutoTestOnConnect)
                sender.EnableAutoTest();
            else
                sender.DisableAutoTest();

            // Resolve raw mzdash content + name for the upload path.
            // Precedence: custom file → cached by name → builtin embedded → none.
            byte[]? mzdashContent = null;
            string mzdashName = "";

            if (!string.IsNullOrEmpty(telemPath) && File.Exists(telemPath))
            {
                mzdashContent = File.ReadAllBytes(telemPath);
                mzdashName = Path.GetFileNameWithoutExtension(telemPath);
            }
            else if (!string.IsNullOrEmpty(telemName))
            {
                MultiStreamProfile? found = null;
                if (_plugin.DashCache != null)
                {
                    found = _plugin.DashCache.TryGetByName(telemName);
                    if (found != null)
                    {
                        mzdashName = found.Name;
                        mzdashContent = _plugin.DashCache.TryGetRawContent(telemName);
                        MozaLog.Debug($"[AZOM] ApplyTelemetrySettings: found '{telemName}' in cache as '{mzdashName}'");
                    }
                    else
                    {
                        MozaLog.Debug($"[AZOM] ApplyTelemetrySettings: '{telemName}' NOT found in cache (folder={_plugin.DashCache.FolderProfileCount} wheel={_plugin.DashCache.WheelCacheCount})");
                    }
                }

                if (found == null)
                {
                    var builtins = _plugin.DashProfileStore.BuiltinProfiles;
                    if (builtins.Count > 0)
                    {
                        found = FindProfile(builtins, telemName);
                        if (found != null && mzdashContent == null)
                        {
                            mzdashName = found.Name;
                            string resourceName = $"Azom.Data.Dashes.{found.Name.Replace(" ", "_")}.mzdash";
                            var assembly = Assembly.GetExecutingAssembly();
                            using var stream = assembly.GetManifestResourceStream(resourceName);
                            if (stream != null)
                            {
                                using var ms = new MemoryStream();
                                stream.CopyTo(ms);
                                mzdashContent = ms.ToArray();
                            }
                        }
                    }
                }
            }

            // Telemetry channels ALWAYS come from the wheel's live catalog
            // (catalog-only synthesis); the sender synthesises post-preamble.
            // A parsed mzdash profile is never used to drive the subscription:
            // trusting it over the wheel's advertisement misaligned channels and
            // dropped catalog channels the wheel actually wants (e.g. the wheel's
            // "Core" page advertises Rpm at idx 4, but a local "Core" mzdash that
            // omits Rpm left the RPM widget dead). The wheel's catalog is
            // authoritative — Telemetry.json supplies compression/property/
            // test-signal per URL and the synth applies user channel mappings
            // itself (see TelemetrySender catalog synthesis). mzdashContent /
            // mzdashName resolved above are retained ONLY for the upload path.
            // FSR1 uses neither catalog nor mzdash and is driven by its own
            // emitter, so this is a no-op there.
            sender.PropertyResolver = _plugin.PropertyResolver.ResolveAsDouble;
            sender.PropertyStringResolver = _plugin.PropertyResolver.ResolveAsString;
            // Catalog-only continuity: when the sender already has a synthesised
            // catalog-only profile loaded, KEEP it. The alternative — assigning
            // null and letting MaybeSwap re-synth on the next tick — sends the
            // wheel a torn-down-and-rebuilt tier-def for no semantic gain, which
            // we've observed (2026-05-26 moza-wire-...-043633) wedge sess=0x01 in
            // a close/reopen loop when the user rapid-fires dashboard switches.
            // MaybeSwap will still pick up any genuine catalog change on a
            // future tick.
            bool keepExistingSynth =
                sender.Profile != null
                && sender.Profile.Name == TelemetrySender.CatalogProfileName;
            MozaLog.Debug(
                $"[AZOM] ApplyTelemetrySettings: setting profile=null tiers=0 channels=0 " +
                $"mzdash={mzdashName} settingName={telemName}" +
                (keepExistingSynth ? " (keeping existing synth — catalog-only mode unchanged)" : ""));
            if (!keepExistingSynth)
                sender.Profile = null;
            // Re-point the tier frame builders at the resolver we just assigned.
            // When keepExistingSynth kept the profile (so the Profile setter above
            // did NOT run), the builders still hold whatever resolver they were
            // last built with — on a plugin reload that's the dead old instance's,
            // which freezes the live dashboard at 0 while test mode (TestSignal,
            // not the resolver) keeps working. Self-guards: no-op unless the
            // resolver instance actually changed.
            sender.RebindFrameBuildersToResolver();
            sender.MzdashContent = mzdashContent;
            sender.MzdashName = mzdashName;

            // Source directory: needed so the upload bundle finds sibling PNG widget
            // assets at <dir>/Resource/MD5/<hex>.png. User-picked file → its dir;
            // library-picked → folder profile path; builtins → empty (single-file).
            string mzdashSourceDir = "";
            if (!string.IsNullOrEmpty(telemPath) && File.Exists(telemPath))
            {
                mzdashSourceDir = Path.GetDirectoryName(telemPath) ?? "";
            }
            else if (!string.IsNullOrEmpty(telemName) && _plugin.DashCache != null)
            {
                string? folderPath = _plugin.DashCache.TryGetFolderFilePath(telemName);
                if (!string.IsNullOrEmpty(folderPath))
                    mzdashSourceDir = Path.GetDirectoryName(folderPath!) ?? "";
            }
            sender.MzdashSourceDirectory = mzdashSourceDir;

            // Advertise dashboard library to the wheel on session 0x09.
            // Cache (from wheel download) wins on overlap with builtins.
            var libraryNames = new List<string>();
            if (_plugin.DashCache != null)
            {
                foreach (var name in _plugin.DashCache.CachedNames)
                    libraryNames.Add(name);
            }
            foreach (var p in _plugin.DashProfileStore.BuiltinProfiles)
            {
                if (!libraryNames.Contains(p.Name))
                    libraryNames.Add(p.Name);
            }
            if (!string.IsNullOrEmpty(mzdashName) && !libraryNames.Contains(mzdashName))
                libraryNames.Add(mzdashName);
            sender.CanonicalDashboardList = libraryNames;
        }

        private static MultiStreamProfile? FindProfile(
            IReadOnlyList<MultiStreamProfile> profiles, string name)
        {
            foreach (var p in profiles)
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                    return p;
            return null;
        }

        /// <summary>
        /// Restart the telemetry session with current settings. Used when protocol
        /// version, flag byte mode, or other send options change in the UI.
        /// </summary>
        public void RestartTelemetry()
        {
            var t = _plugin.TelemetrySender;
            if (t == null) return;
            Interlocked.Exchange(ref _plugin._telemetryStartRequested, 0);
            ApplyTelemetrySettings();
            if (!_plugin.ActiveTelemetryEnabled) return;
            // Bypass StartTelemetryIfReady's FramesSent>0 guard which rejects restarts
            // when the sender is running. StartInner's first action is Stop() — true cold-start.
            if (Interlocked.CompareExchange(ref _plugin._telemetryStartRequested, 1, 0) != 0) return;
            MozaLog.Info("[AZOM] Restarting telemetry sender (full cold-start)");
            // Same guard as StartTelemetryIfReady: an unobserved exception on a
            // ThreadPool thread can take down the SimHub host process.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { t.Start(); }
                catch (ObjectDisposedException) { /* plugin disposed mid-start */ }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] Telemetry restart failed: {ex.GetType().Name}: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Apply a device profile's <see cref="IDashboardKeyProfile.TelemetryDashboardKey"/>: resolve to a slot,
        /// route through OnDashboardSwitched to emit FF kind=4. Returns false to
        /// defer (PollStatus retries).
        /// </summary>
        public bool ApplyTelemetryDashboardFromProfile(IDashboardKeyProfile profile)
        {
            if (profile == null) return true;
            string? key = profile.TelemetryDashboardKey;
            if (string.IsNullOrEmpty(key)) return true;

            // Per-plugin-instance no-op: kind=4 already emitted for this key.
            string? lastApplied = GetLastAppliedKey();
            if (lastApplied != null
                && string.Equals(lastApplied, key, StringComparison.OrdinalIgnoreCase))
            {
                // Two profiles can use different pages of the same dashboard.
                var lane = _plugin.TelemetrySender;
                if (lane != null && lane.IsActive && _plugin.IdleDashboards?.WheelEngaged != true
                    && IsShowing(lane, DashboardKey.NameOf(key)))
                {
                    if (lane.IsInSilenceCooldown) return false;
                    RecallPage(lane, profile, DashboardKey.NameOf(key)!);
                }
                MozaLog.Debug("[AZOM] ApplyTelemetryDashboardFromProfile: already applied " +
                              key + " in this plugin instance — no-op");
                return true;
            }

            // The synthetic catalog-only profile is persisted as "builtin:WheelCatalog"
            // but is NOT a real switchable wheel dashboard — it just mirrors the wheel's
            // advertised catalog, which the pipeline already serves. Binding it is a no-op;
            // without this guard the builtin fallback below would Stop+Start the pipeline
            // (the ~11 s silence gate) on every cold start / game-switch reload.
            if (string.Equals(key, DashboardKey.Builtin(TelemetrySender.CatalogProfileName),
                              StringComparison.OrdinalIgnoreCase))
            {
                MozaLog.Debug("[AZOM] Profile dashboard is the catalog-only synthetic profile (" +
                              key + "); pipeline already serves the catalog — no switch needed");
                SetLastAppliedKey(key);
                return true;
            }

            // A wheel with no screen never activates the MAIN sender, so the
            // readiness gate below would defer forever ("sender=not-Active" retry
            // loop). The CM2 is not a fallback: it recalls its own pick from its
            // dash profile (ApplyCm2DashboardFromProfile).
            if (!_plugin.ShouldDriveDashboard())
            {
                MozaLog.Debug("[AZOM] Profile dashboard key " + key +
                              " has no wheel display lane — leaving current selection");
                return true;
            }

            // Channel-readiness gate: kind=4 before preamble reaches Active is dropped
            // silently; defer during post-emit cooldown too.
            var sender = _plugin.TelemetrySender;
            var state = _plugin.WheelStateForDiagnostics;
            if (sender == null || !sender.IsActive || sender.IsInSilenceCooldown)
            {
                string reason = $"sender={(sender == null ? "null" : (sender.IsActive ? "Active" : "not-Active"))} " +
                                $"cooldown={sender?.IsInSilenceCooldown}";
                if (RecordDeferReason(cm2: false, reason))
                    MozaLog.Debug($"[AZOM] ApplyTelemetryDashboardFromProfile deferring (key={key}): {reason}");
                return false;
            }
            if (state == null || state.ConfigJsonList == null || state.ConfigJsonList.Count == 0)
            {
                string reason = $"state={(state == null ? "null" : $"listCount={state.ConfigJsonList?.Count ?? -1}")}";
                if (RecordDeferReason(cm2: false, "wheel state not yet available — " + reason))
                    MozaLog.Debug($"[AZOM] ApplyTelemetryDashboardFromProfile deferring (key={key}): wheel state not yet available — {reason}");
                return false;
            }
            // Out of game the wheel's idle dashboard wins; this key applies when a game starts.
            var hold = _plugin.IdleDashboards?.HoldWheel() ?? IdleDashboardCoordinator.Hold.Proceed;
            if (hold == IdleDashboardCoordinator.Hold.Defer)
            {
                if (RecordDeferReason(cm2: false, "idle dashboard: game state not known yet"))
                    MozaLog.Debug($"[AZOM] ApplyTelemetryDashboardFromProfile deferring (key={key}): game state not known yet");
                return false;
            }
            ClearDeferReason(cm2: false);
            if (hold == IdleDashboardCoordinator.Hold.Held)
            {
                MozaLog.Info($"[AZOM] Profile dashboard {key} held — idle dashboard showing");
                return true;
            }
            _plugin.ChannelMapping.MigrateLegacyWheelKeys();

            // Resolve target dashboard name + branch-specific side data.
            string targetName;
            string mzdashPath = "";
            string sourceTag;

            if (WheelDashboardKey.IsWheelKey(key))
            {
                var match = WheelDashboardKey.Resolve(state, key);
                if (match == null)
                {
                    MozaLog.Info("[AZOM] Profile dashboard key not found in current wheel catalog (" +
                                 key + "); leaving current selection");
                    return true;
                }
                key = CanonicalizeWheelKey(profile, key!, match);
                targetName = match.SlotName;
                sourceTag = $"{key} (title '{match.Title}')";
            }
            else if (DashboardKey.FileName(key) is string filename)
            {
                // filename → local mzdash + bare name for slot lookup.
                string baseName = Path.GetFileNameWithoutExtension(filename);
                string? path = _plugin.DashCache?.TryGetFolderFilePath(baseName);
                bool localOk = !string.IsNullOrEmpty(path) && File.Exists(path);
                targetName = baseName;
                mzdashPath = localOk ? path! : "";
                sourceTag = $"file:{filename}" + (localOk ? $" (local: '{path}')" : " (local file missing)");
            }
            else if (DashboardKey.BuiltinName(key) is string builtinName)
            {
                targetName = builtinName;
                sourceTag = DashboardKey.Builtin(targetName);
            }
            else
            {
                MozaLog.Warn("[AZOM] Unknown TelemetryDashboardKey prefix: " + key);
                return true;
            }

            if (string.IsNullOrEmpty(targetName))
            {
                MozaLog.Warn("[AZOM] ApplyTelemetryDashboardFromProfile: empty target name for key " + key);
                return true;
            }

            // Slot lookup in the wheel's ConfigJsonList (slot = index, alphabetical library order).
            // Match by name uniformly across all three key kinds.
            int slot = DashboardKey.SlotOf(state.ConfigJsonList, targetName);

            if (slot >= 0)
            {
                // Skip kind=4 if wheel already on target (or we just emitted for it),
                // unless the catalog re-sync probe fired (forces Stop+Start to re-advertise).
                // ShowingSlot, not reported-or-emitted: a report not yet updated for our
                // last switch, or an older kind=4, can both name a slot the wheel has left.
                bool onTarget = sender.ShowingSlot == slot;
                bool wheelOnTargetSlot = onTarget && sender.WheelReportedSlot == slot;
                bool weEmittedThisSlot = onTarget && sender.LastEmittedKind4Slot == slot;
                // "Already bound" only holds once the host has emitted at least
                // one kind=4 this session — the display latches our value frames
                // (test or live) only after a host-initiated switch. At first
                // launch the wheel sits on its last slot (wheelOnTargetSlot) but
                // the host has never engaged it (LastEmittedKind4Slot < 0); the
                // old skip there left the dash blank until the user manually
                // switched to a different dashboard. Force the initial kind=4.
                bool hostEverEngaged = sender.LastEmittedKind4Slot >= 0;
                if ((wheelOnTargetSlot || weEmittedThisSlot) && hostEverEngaged)
                {
                    string bindEvidence = wheelOnTargetSlot
                        ? "wheel-reported slot"
                        : "prior host kind=4";
                    if (sender.HasCatalogResyncProbeFired)
                    {
                        MozaLog.Info($"[AZOM] Profile dashboard '{targetName}' (slot {slot}) bound ({bindEvidence}) but probe fired this instance (source: {sourceTag}); re-triggering switch to refresh binding");
                        _plugin.ActiveTelemetryProfileName = targetName;
                        _plugin.ActiveTelemetryMzdashPath = mzdashPath;
                        _plugin.PersistSettings();
                        OnDashboardSwitched((uint)slot, sender, SavedPage(profile, targetName));
                        _plugin.RaiseDashboardSelectionChangedInternal();
                        SetLastAppliedKey(key);
                        return true;
                    }
                    MozaLog.Info($"[AZOM] Profile dashboard '{targetName}' (slot {slot}) already bound ({bindEvidence}, no probe this instance, source: {sourceTag}); no wire action needed");
                    _plugin.ActiveTelemetryProfileName = targetName;
                    _plugin.ActiveTelemetryMzdashPath = mzdashPath;
                    _plugin.PersistSettings();
                    ApplyTelemetrySettings();
                    RecallPage(sender, profile, targetName);
                    _plugin.RaiseDashboardSelectionChangedInternal();
                    SetLastAppliedKey(key);
                    return true;
                }
                MozaLog.Info($"[AZOM] Applying profile dashboard '{targetName}' via wheel slot {slot} (source: {sourceTag})");
                _plugin.ActiveTelemetryProfileName = targetName;
                _plugin.ActiveTelemetryMzdashPath = mzdashPath;
                _plugin.PersistSettings();
                OnDashboardSwitched((uint)slot, sender, SavedPage(profile, targetName));
                _plugin.RaiseDashboardSelectionChangedInternal();
                SetLastAppliedKey(key);
                return true;
            }

            // No matching wheel slot: fall back per branch.
            //   - wheel: not in ConfigJsonList → stop retrying.
            //   - file: local file exists → slotless restart; wheel keeps current binding.
            //   - file: local file missing AND no slot → leave current selection.
            //   - builtin: slotless OnDashboardSwitched restarts against the named builtin.
            if (WheelDashboardKey.IsWheelKey(key))
            {
                MozaLog.Info("[AZOM] Profile dashboard '" + targetName +
                             "' missing from configJsonList; leaving current selection");
                return true;
            }

            if (DashboardKey.IsFileKey(key))
            {
                if (string.IsNullOrEmpty(mzdashPath))
                {
                    MozaLog.Info("[AZOM] Profile dashboard file not resolvable and not in wheel catalog (" +
                                 targetName + "); leaving current selection");
                    return true;
                }
                MozaLog.Info("[AZOM] Applying profile dashboard (no wheel slot, local file): " + mzdashPath);
                _plugin.ActiveTelemetryMzdashPath = mzdashPath;
                _plugin.ActiveTelemetryProfileName = "";
                _plugin.PersistSettings();
                OnDashboardSwitched();
                _plugin.RaiseDashboardSelectionChangedInternal();
                SetLastAppliedKey(key);
                return true;
            }

            // builtin: fallback.
            MozaLog.Info("[AZOM] Applying profile dashboard (builtin, no wheel slot): " + targetName);
            _plugin.ActiveTelemetryProfileName = targetName;
            _plugin.ActiveTelemetryMzdashPath = "";
            _plugin.PersistSettings();
            OnDashboardSwitched();
            _plugin.RaiseDashboardSelectionChangedInternal();
            SetLastAppliedKey(key);
            return true;
        }

        /// <summary>Legacy <c>wheel:&lt;id&gt;</c> keys break on re-upload (the wheel
        /// reissues the id); once resolved, rewrite the profile's key to the name form.</summary>
        private static string CanonicalizeWheelKey(IDashboardKeyProfile profile, string key, WheelDashboardEntry match)
        {
            string canonical = WheelDashboardKey.For(match);
            if (string.Equals(canonical, key, StringComparison.OrdinalIgnoreCase)) return key;
            if (string.Equals(profile.TelemetryDashboardKey, key, StringComparison.OrdinalIgnoreCase))
                profile.TelemetryDashboardKey = canonical;
            // A CM2 profile's mappings are keyed by this same key; carry them over.
            if (profile is MozaDashProfile dash && dash.ChannelMappings != null
                && dash.ChannelMappings.ContainsKey(key))
                dash.ChannelMappings = ChannelMappingCoordinator.MoveBucket(dash.ChannelMappings, key, canonical);
            MozaLog.Info($"[AZOM] Migrated profile dashboard key {key} → {canonical}");
            return canonical;
        }

        /// <summary>
        /// Switch the CM2 to its dash profile's recorded dashboard. Returns false to defer
        /// (PollStatus retries via <see cref="TickPendingCm2DashboardRetry"/>).
        /// </summary>
        public bool ApplyCm2DashboardFromProfile(IDashboardKeyProfile profile)
        {
            string? key = profile?.TelemetryDashboardKey;
            if (profile == null || string.IsNullOrEmpty(key)) return true;
            return ApplyProfileDashboardToCm2(profile, key!);
        }

        /// <summary>
        /// CM2-lane counterpart of <see cref="ApplyTelemetryDashboardFromProfile"/>.
        /// Resolves the profile key against the CM2's own catalog and switches via
        /// OnCm2DashboardSwitched — the same path the CM2 UI combo uses. Never
        /// touches the wheel-lane ActiveTelemetryProfileName/MzdashPath fields or
        /// the wheel's last-applied key.
        /// </summary>
        private bool ApplyProfileDashboardToCm2(IDashboardKeyProfile profile, string key)
        {
            var cm2 = _plugin.ActiveCm2Sender;
            if (cm2 == null || !cm2.IsActive || cm2.IsInSilenceCooldown)
            {
                string reason = $"cm2Sender={(cm2 == null ? "null" : (cm2.IsActive ? "Active" : "not-Active"))} " +
                                $"cooldown={cm2?.IsInSilenceCooldown}";
                if (RecordDeferReason(cm2: true, reason))
                    MozaLog.Debug($"[AZOM] ApplyTelemetryDashboardFromProfile deferring to CM2 lane (key={key}): {reason}");
                return false;
            }
            var state = cm2.WheelState;
            if (state == null || state.ConfigJsonList == null || state.ConfigJsonList.Count == 0)
            {
                if (RecordDeferReason(cm2: true, "CM2 catalog not yet advertised"))
                    MozaLog.Debug($"[AZOM] ApplyTelemetryDashboardFromProfile deferring to CM2 lane (key={key}): no CM2 catalog yet");
                return false;
            }
            var hold = _plugin.IdleDashboards?.HoldCm2() ?? IdleDashboardCoordinator.Hold.Proceed;
            if (hold == IdleDashboardCoordinator.Hold.Defer)
            {
                if (RecordDeferReason(cm2: true, "CM2 idle dashboard: game state not known yet"))
                    MozaLog.Debug($"[AZOM] ApplyTelemetryDashboardFromProfile deferring to CM2 lane (key={key}): game state not known yet");
                return false;
            }
            ClearDeferReason(cm2: true);
            if (hold == IdleDashboardCoordinator.Hold.Held)
            {
                MozaLog.Info($"[AZOM] CM2 profile dashboard {key} held — idle dashboard showing");
                return true;
            }

            // Resolve key → name against the CM2's own catalog. file: keys match by
            // bare name only — the CM2 is catalog-only, no mzdash side-load.
            string targetName;
            if (WheelDashboardKey.IsWheelKey(key))
            {
                var match = WheelDashboardKey.Resolve(state, key);
                if (match == null)
                {
                    MozaLog.Info("[AZOM] Profile dashboard key not found in CM2 catalog (" +
                                 key + "); leaving CM2 selection");
                    return true;
                }
                key = CanonicalizeWheelKey(profile, key, match);
                targetName = match.SlotName;
            }
            else if (DashboardKey.FileDashboardName(key) is string fileName)
            {
                targetName = fileName;
            }
            else if (DashboardKey.BuiltinName(key) is string builtinName)
            {
                targetName = builtinName;
            }
            else
            {
                MozaLog.Warn("[AZOM] Unknown TelemetryDashboardKey prefix: " + key);
                return true;
            }
            if (string.IsNullOrEmpty(targetName))
            {
                MozaLog.Warn("[AZOM] ApplyProfileDashboardToCm2: empty target name for key " + key);
                return true;
            }

            int slot = DashboardKey.SlotOf(state.ConfigJsonList, targetName);
            if (slot < 0)
            {
                MozaLog.Info($"[AZOM] Profile dashboard '{targetName}' not in CM2 catalog; leaving CM2 selection");
                return true;
            }

            // What the CM2 shows now: the latest of its own report and our kind=4.
            bool hostEverEngaged = cm2.LastEmittedKind4Slot >= 0;
            if (cm2.ShowingSlot == slot && hostEverEngaged)
            {
                MozaLog.Info($"[AZOM] Profile dashboard '{targetName}' (CM2 slot {slot}) already bound; no switch needed");
                _plugin.ActiveCm2DashboardName = targetName;
                _plugin.PersistSettings();
                RecallPage(cm2, profile, targetName);
                return true;
            }
            MozaLog.Info($"[AZOM] Applying profile dashboard '{targetName}' to CM2 lane (slot {slot}, key={key})");
            _plugin.ActiveCm2DashboardName = targetName;
            _plugin.PersistSettings();
            _plugin.OnCm2DashboardSwitched((uint)slot, SavedPage(profile, targetName));
            _plugin.RaiseDashboardSelectionChangedInternal();
            return true;
        }

        /// <summary>Slot-aware dashboard switch on the wheel lane: emits FF kind=4,
        /// then the hot tier-def burst (or a Stop+Start when hot re-negotiation is off).</summary>
        public bool OnDashboardSwitched(uint slot)
            => OnDashboardSwitched(slot, _plugin.TelemetrySender);

        /// <summary>
        /// A user's pick of a wheel dashboard (the Dashboard tab list, the cycle action).
        /// The pick becomes the profile's dashboard only if the switch goes out: committing
        /// it first and letting the switch be suppressed (post-switch cooldown, pipeline not
        /// Active) left the wheel showing one dashboard while the profile — and every
        /// channel mapping edited after — named another. Saves on success.
        /// </summary>
        public bool SwitchWheelDashboardTo(uint slot, string name)
        {
            var sender = _plugin.TelemetrySender;
            if (sender == null || !sender.CanSendDashboardSwitch)
            {
                MozaLog.Debug($"[AZOM] Dashboard pick '{name}' (slot {slot}) not sent: " +
                              $"state={sender?.Phase.ToString() ?? "no sender"} cooldown={sender?.IsInSilenceCooldown ?? false}");
                return false;
            }
            string prevName = _plugin.SavedTelemetryProfileName;
            string prevPath = _plugin.ActiveTelemetryMzdashPath;
            _plugin.ActiveTelemetryProfileName = name;
            _plugin.ActiveTelemetryMzdashPath = "";
            if (OnDashboardSwitched(slot, sender))
            {
                _plugin.SaveSettings();
                return true;
            }
            // Refused after staging: put the previous pick back and re-stage it.
            _plugin.ActiveTelemetryProfileName = prevName;
            _plugin.ActiveTelemetryMzdashPath = prevPath;
            ApplyTelemetrySettings();
            sender.ReResolveActiveDashboardMappings();
            MozaLog.Debug($"[AZOM] Dashboard pick '{name}' (slot {slot}) refused by the sender; kept '{prevName}'");
            return false;
        }

        /// <summary>Switch a specific sender's dashboard to <paramref name="slot"/>
        /// (FF kind=4, then the hot burst or a Stop/Start). The wheel sender and the
        /// CM2 sender each switch their own device independently.</summary>
        /// <param name="page">0-based page to open; null = its first, or the current one
        /// when the dashboard is already showing.</param>
        /// <returns><c>false</c> when the switch never reached the wire, so a caller
        /// holding a one-shot can retry rather than consume it.</returns>
        public bool OnDashboardSwitched(uint slot, TelemetrySender? sender, int? page = null)
        {
            if (sender == null || !sender.Enabled) return false;
            bool isWheel = ReferenceEquals(sender, _plugin.TelemetrySender);
            // Which follow-up runs is SwitchToProfile's call (hot burst vs Stop+Start),
            // so don't name one here — this line used to say "Stop+Start" for both and
            // read as evidence for a decision it doesn't make.
            MozaLog.Debug(
                $"[AZOM] OnDashboardSwitched(slot={slot}, target={(isWheel ? "wheel" : "cm2")}): scheduling switch");
            // Stage the target's settings first so the post-Start cold-start builds
            // tier-def from the right channels (wheel: ApplyTelemetrySettings; CM2:
            // EnsureCm2Pipeline re-applies its policy/resolver/mapping target).
            if (isWheel)
            {
                ClearPendingDashboardKey();
                ApplyTelemetrySettings();
                // Catalog-only switches between same-catalog dashboards differ only in
                // host-side channel bindings, which the Profile-swap guards ignore — so
                // keepExistingSynth leaves the live profile (and the channel-mapping UI)
                // on the prior dashboard. Rebind to the now-active dashboard in place
                // (wire-neutral) so the downstream UI repaint shows the right mappings.
                sender.ReResolveActiveDashboardMappings();
            }
            else
            {
                // Reconcile the CM2 lane's staging before the switch — but that
                // reconcile can also Stop() this very sender once its 12 s teardown
                // dwell has elapsed, and the switch below would then bail with
                // state=Idle. Re-check before committing.
                _plugin.EnsureCm2Pipeline();
                // Same keepExistingSynth gap as the wheel above: CM2 mappings are per
                // dashboard, so rebind to the newly picked one's (callers set
                // ActiveCm2DashboardName first).
                sender.ReResolveActiveDashboardMappings();
                if (!sender.Enabled)
                {
                    MozaLog.Debug(
                        $"[AZOM] OnDashboardSwitched(slot={slot}, target=cm2): CM2 pipeline " +
                        "reconcile stopped the sender — skipping switch, a later reconcile retries");
                    return false;
                }
            }
            // SwitchToProfile emits FF kind=4 then bursts or restarts; profile already
            // staged so pass null to keep current.
            return sender.SwitchToProfile(slot, null, page);
        }

        // ── Dashboard page ───────────────────────────────────────────────────

        private static bool IsShowing(TelemetrySender? sender, string? name)
        {
            var list = sender?.WheelState?.ConfigJsonList;
            int slot = sender?.ShowingSlot ?? -1;
            return list != null && slot >= 0 && slot < list.Count && !string.IsNullOrEmpty(name)
                && string.Equals(list[slot], name, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Record a profile's dashboard. A pick of another dashboard also restarts
        /// its page: the one on screen, else the first.</summary>
        internal static void SetProfileDashboard(IDashboardKeyProfile profile, string? key, TelemetrySender? sender)
        {
            string? name = DashboardKey.NameOf(key);
            if (!string.Equals(DashboardKey.NameOf(profile.TelemetryDashboardKey), name, StringComparison.OrdinalIgnoreCase))
                profile.TelemetryDashboardPage = name == null ? -1
                    : IsShowing(sender, name) ? sender!.ShowingPage : 0;
            profile.TelemetryDashboardKey = key;
        }

        /// <summary>The page to reopen <paramref name="name"/> at; null = none recorded. A
        /// page the dashboard no longer has reads as its first.</summary>
        internal int? SavedPage(IDashboardKeyProfile? profile, string name)
        {
            int page = profile?.TelemetryDashboardPage ?? -1;
            if (page < 0) return null;
            if (page == 0) return 0;
            int count = MzdashPageCount(name);
            return count > 0 && page >= count ? 0 : page;
        }

        /// <summary>Pages in the PC's copy of a dashboard; 0 = no copy, or unreadable.</summary>
        internal int MzdashPageCount(string name)
        {
            try
            {
                var bytes = global::Azom.UI.DashboardLibraryResolver.ResolveBytes(_plugin.DashCache, _plugin.DashProfileStore, name);
                if (bytes == null) return 0;
                using (var reader = new StreamReader(new MemoryStream(bytes)))
                    return (Newtonsoft.Json.Linq.JObject.Parse(reader.ReadToEnd())["children"]
                            as Newtonsoft.Json.Linq.JArray)?.Count ?? 0;
            }
            catch (Exception ex)
            {
                MozaLog.Debug($"[AZOM] Page count of '{name}' unreadable: {ex.Message}");
                return 0;
            }
        }

        // The dashboard is already showing: only its page may differ.
        private void RecallPage(TelemetrySender sender, IDashboardKeyProfile profile, string name)
        {
            if (profile.TelemetryDashboardPage == sender.ShowingPage) return;
            if (!(SavedPage(profile, name) is int page) || page == sender.ShowingPage) return;
            MozaLog.Info($"[AZOM] Profile dashboard '{name}': back to page {page + 1}");
            sender.SendDashboardSwitch((uint)sender.ShowingSlot, anchorSlotRoundTrip: false, pageIndex: page);
        }

        /// <summary>A user's pick of a page of the dashboard on screen. False when it
        /// couldn't be sent now.</summary>
        internal bool SwitchDashboardPage(TelemetrySender sender, int page)
        {
            int slot = sender.ShowingSlot;
            if (slot < 0 || !sender.SendDashboardSwitch((uint)slot, anchorSlotRoundTrip: false, pageIndex: page))
                return false;
            RecordPage(sender);
            return true;
        }

        /// <summary>Dashboard and page changes made on the device are saved to its profile.</summary>
        internal bool SavesOnDeviceChanges(Guid? page)
            => page is Guid g && _plugin.Settings?.Page(g)?.SaveOnDeviceChanges == true;

        internal void SetSaveOnDeviceChanges(Guid page, bool on)
        {
            _plugin.Settings?.EditPage(page, p => p.SaveOnDeviceChanges = on ? true : (bool?)null);
            _plugin.PersistSettings();
        }

        public void OnWheelPageChanged()
        {
            if (SavesOnDeviceChanges(_plugin.GetCurrentWheelPageGuid())) RecordPage(_plugin.TelemetrySender);
        }

        public void OnCm2PageChanged()
        {
            if (SavesOnDeviceChanges(AzomPlugin.Cm2PageGuid)) RecordPage(_plugin.ActiveCm2Sender);
        }

        // Save the page on screen to the lane's profile, while it shows the profile's own
        // dashboard: not an idle one, one browsed to on the wheel, or the previous
        // profile's while the new one's is still pending.
        private void RecordPage(TelemetrySender? sender)
        {
            if (sender == null) return;
            bool cm2 = !ReferenceEquals(sender, _plugin.TelemetrySender);
            var idle = _plugin.IdleDashboards;
            if (cm2 ? idle?.Cm2OverrideName != null : idle?.WheelEngaged == true) return;
            if (IsPendingDashboardApply(cm2)) return;
            IDashboardKeyProfile? profile = cm2
                ? _plugin.DeviceProfiles?.Cm2DashboardProfile
                : _plugin.DeviceProfiles?.WheelDashboardKeyProfile;
            if (profile == null || !IsShowing(sender, DashboardKey.NameOf(profile.TelemetryDashboardKey))) return;
            int page = sender.ShowingPage;
            if (profile.TelemetryDashboardPage == page) return;
            profile.TelemetryDashboardPage = page;
            _plugin.PersistSettings();
            MozaLog.Debug($"[AZOM] Profile '{profile.Name}': {(cm2 ? "CM2" : "wheel")} dashboard page {page + 1} saved");
        }

        /// <summary>
        /// Slot-less dashboard switch entry point. Used by file-mode, builtin-
        /// fallback paths where ConfigJsonList doesn't expose a slot, and by UI
        /// handlers that change the active dashboard without a wheel slot index
        /// (combo selection of "(none)" / a builtin name, custom-mzdash load,
        /// clear-mzdash). No FF kind=4; sender cycles Stop+Start so the new
        /// profile takes effect. The ~11s silence gate inside StartInner gives
        /// the wheel time to settle its sess=0x09 dashboard-binding state.
        /// </summary>
        public void OnDashboardSwitched()
        {
            // Manual action wins: abandon any pending profile-driven switch.
            ClearPendingDashboardKey();

            var sender = _plugin.TelemetrySender;
            if (sender != null && sender.Enabled)
            {
                MozaLog.Debug("[AZOM] OnDashboardSwitched: scheduling Stop+Start pipeline cycle (no slot)");
                ApplyTelemetrySettings();
                sender.RestartForSwitch();
            }
        }

        /// <summary>
        /// Handler for <see cref="TelemetrySender.DashboardPipelineParked"/>.
        /// Resets the telemetry-start gate so a subsequent hot-swap / user toggle
        /// can re-attempt starting.
        /// </summary>
        public void OnDashboardPipelineParked(object? sender, EventArgs e)
        {
            Interlocked.Exchange(ref _plugin._telemetryStartRequested, 0);
        }

        /// <summary>
        /// Handler for the main (wheel) sender's
        /// <see cref="TelemetrySender.WheelInitiatedSwitch"/>. Kept as a 1-arg
        /// method so it can be used directly as the event delegate.
        /// </summary>
        public void OnWheelInitiatedSwitch(int slot)
            => OnWheelInitiatedSwitch(slot, _plugin.TelemetrySender);

        /// <summary>Handler for the CM2 sender's
        /// <see cref="TelemetrySender.WheelInitiatedSwitch"/> — a switch made with
        /// the dash's own buttons.</summary>
        public void OnCm2InitiatedSwitch(int slot)
            => OnWheelInitiatedSwitch(slot, _plugin.ActiveCm2Sender);

        /// <summary>
        /// Device-initiated dashboard switch on <paramref name="sender"/>'s lane:
        /// clears the staged profile so the catalog-only synth rebuilds for the new
        /// dash. Saved to the device's profile only with
        /// <see cref="DevicePageSettings.SaveOnDeviceChanges"/>; otherwise device-side
        /// nav is transient and the profile keeps the user's pick.
        /// </summary>
        public void OnWheelInitiatedSwitch(int slot, TelemetrySender? sender)
        {
            try
            {
                if (sender == null || !sender.Enabled) return;
                bool isWheel = ReferenceEquals(sender, _plugin.TelemetrySender);
                string lane = isWheel ? "wheel" : "cm2";

                // This sender's OWN state — never WheelStateForDiagnostics, which is
                // hardwired to the main sender and would resolve a CM2 slot against
                // the wheel's dashboard list on a dual-display rig.
                var state = sender.WheelState;
                if (state == null || state.ConfigJsonList == null
                    || slot < 0 || slot >= state.ConfigJsonList.Count)
                {
                    MozaLog.Warn(
                        $"[AZOM] WheelInitiatedSwitch({lane}) slot={slot}: cannot resolve dashboard name " +
                        $"(state={(state == null ? "null" : "ok")}, " +
                        $"listCount={state?.ConfigJsonList?.Count ?? -1}). " +
                        $"Tier-def burst will use stale profile.");
                    return;
                }

                string newName = state.ConfigJsonList[slot];
                if (string.IsNullOrEmpty(newName))
                {
                    MozaLog.Warn($"[AZOM] WheelInitiatedSwitch({lane}) slot={slot}: configJsonList entry is empty");
                    return;
                }

                // Wheel-side navigation is transient and ALWAYS catalog-only:
                // rebuild the subscription from the wheel's live catalog for the
                // new dash, exactly like a host switch (ApplyTelemetrySettings
                // forces profile=null — the mzdash never drives channels). This
                // used to resolve a builtin/cache profile and stage it, which
                // (a) sent that profile's channel set instead of the wheel's —
                // an 8-channel builtin "Core" while the wheel's Core catalog has
                // 72 — and (b) stuck, because the synth tick-path refuses to
                // replace a non-synth profile (MaybeSwapProfileForCatalog
                // returns early): after a Core→Marco wheel switch the host kept
                // emitting Core's 8 channels while the wheel displayed Marco.
                //
                // Clear ANY non-synth profile (not only the CatalogProfileName
                // synth) so the tick path rebuilds for the new dash AND a
                // previously-stuck staged profile recovers on the next switch.
                // Safe because the catalog-only path never leaves a user mzdash
                // in sender.Profile (ApplyTelemetrySettings forces it null), so
                // the only non-null value here is the synth or a stale staged
                // one.
                //
                // Every branch ends the idle dashboard until the next game. Before the
                // null below: the name is also the mapping key, which the rebuild reads.
                if (SavesOnDeviceChanges(isWheel ? _plugin.GetCurrentWheelPageGuid() : AzomPlugin.Cm2PageGuid))
                    SaveDeviceSwitch(sender, isWheel, newName);
                else if (isWheel)
                    _plugin.IdleDashboards?.YieldWheel();
                else
                    _plugin.NoteCm2Browsed(newName);

                if (sender.Profile != null)
                    sender.Profile = null;

                MozaLog.Info(
                    $"[AZOM] WheelInitiatedSwitch({lane}) slot={slot} ('{newName}'): " +
                    $"catalog-only — rebuilding synthesised profile from post-switch catalog");

                // UI dropdown reads sender.WheelReportedSlot directly when building
                // the selection (not ActiveTelemetryProfileName), so the dropdown
                // reflects the device's actual current dash, saved or not.
                _plugin.RaiseDashboardSelectionChangedInternal();
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] OnWheelInitiatedSwitch handler error: {ex.Message}");
            }
        }

        // Runs on the serial read thread: PersistSettings, not SaveSettings, which would
        // also capture half-read device state into the profile.
        private void SaveDeviceSwitch(TelemetrySender sender, bool isWheel, string name)
        {
            // Manual action wins: abandon a pending profile-driven switch.
            if (isWheel)
            {
                ClearPendingDashboardKey();
                _plugin.ActiveTelemetryProfileName = name;
                _plugin.ActiveTelemetryMzdashPath = "";
                _plugin.RecordWheelDashboard();
                SetLastAppliedKey(_plugin.DeviceProfiles?.WheelDashboardKeyProfile?.TelemetryDashboardKey);
            }
            else
            {
                ClearPendingCm2DashboardKey();
                _plugin.ActiveCm2DashboardName = name;
            }
            // Back on the dashboard already saved: at whatever page it opened.
            RecordPage(sender);
            _plugin.PersistSettings();
        }

        public void SetTelemetryEnabled(bool enabled)
        {
            _plugin.ActiveTelemetryEnabled = enabled;
            _plugin.SaveSettings();
            Interlocked.Exchange(ref _telemetryDisabledSkipLogged, 0);
            if (enabled)
            {
                // Explicit user re-enable clears any prior park / restart
                // budget so the new attempt starts from a clean slate. Without
                // this, a previously-parked pipeline (e.g. sess=0x09 retry
                // exhausted) refuses subsequent recovery attempts and the
                // user toggle has no visible effect.
                _plugin.TelemetrySender?.Recovery.Reset();
                ApplyTelemetrySettings();
                StartTelemetryIfReady();
            }
            else
            {
                _plugin.TelemetrySender?.Stop();
                // Reset guards so re-enable can start a fresh session — otherwise
                // FramesSent>0 and _telemetryStartRequested==1 cause StartTelemetryIfReady
                // to bail on re-enable.
                Interlocked.Exchange(ref _plugin._telemetryStartRequested, 0);
            }
        }

        /// <summary>
        /// The dash-page equivalent of <see cref="SetTelemetryEnabled"/>: flips the
        /// CM2/CM1-scoped flag and starts/stops that pipeline. The dash lane is
        /// reachable with no wheel attached, so this must not route through the
        /// wheel-page flag (whose setter no-ops without a wheel).
        /// </summary>
        public void SetDashTelemetryEnabled(bool enabled)
        {
            _plugin.ActiveDashTelemetryEnabled = enabled;
            _plugin.SaveSettings();
            if (enabled)
            {
                // Explicit re-enable clears any prior park / restart budget, same
                // rationale as the wheel path.
                _plugin.Cm2Sender?.Recovery.Reset();
                ApplyTelemetrySettings(); // → EnsureCm2Pipeline
                _plugin.StartTelemetryIfReady();
            }
            else
            {
                // Stop directly: EnsureCm2Pipeline's teardown is debounced 12 s, so
                // an explicit off must not wait it out.
                try { _plugin.Cm2Sender?.Stop(); } catch { }
                if (_plugin._cm1Driver?.IsRunning == true) { try { _plugin._cm1Driver.Stop(); } catch { } }
            }
        }

        /// <summary>Start the telemetry sender when preconditions are met. Dispatched off the read thread.</summary>
        public void StartTelemetryIfReady()
        {
            var t = _plugin.TelemetrySender;
            if (t == null) return;
            if (!_plugin.ActiveTelemetryEnabled)
            {
                // Logged once per arm: this is the gate that leaves a healthy wheel
                // with a dark dashboard and nothing in the log to say why (bundle
                // NZW8W197). The gates below it already log their skips.
                if (Interlocked.CompareExchange(ref _telemetryDisabledSkipLogged, 1, 0) == 0)
                {
                    var pg = _plugin.GetCurrentWheelPageGuid();
                    MozaLog.Info(
                        $"[AZOM] Dashboard telemetry is OFF for wheel '{_data?.WheelModelName}' "
                        + $"(page={(pg.HasValue ? pg.Value.ToString("N").Substring(0, 8) : "unresolved")}, "
                        + $"HasDisplay={_plugin.WheelModelInfo?.HasDisplay?.ToString() ?? "unknown"}, "
                        + $"installDefault={_plugin.Settings?.TelemetryEnabledDefaultForNewWheels}) "
                        + "— skipping telemetry start until the wheel page's "
                        + "'Enable dashboard telemetry' toggle is on");
                }
                return;
            }
            // DECOUPLED: the MAIN sender drives only the wheel's own screen, so it
            // requires the wheelbase connection AND a detected wheel. A CM2 (bus or
            // USB) is driven by the dedicated _cm2Sender via EnsureCm2Pipeline (called
            // every PollStatus tick), NOT here — so there is no "standalone dashboard
            // without a wheel" start path on the main sender anymore.
            if (!_connection.IsConnected) return;
            if (!_detectionState.NewWheelDetected
                && !_detectionState.OldWheelDetected) return;

            // FSR V1 (group-0x42 display push) is driven by the standalone
            // Telemetry/Fsr1DisplayDriver (started from AzomPlugin), NOT by this
            // tier-def sender — so it is not handled here at all.

            // Capability gate: known displayless wheels never get the dashboard
            // pipeline; unknown models fall back to the runtime probe. A screenless
            // wheel (even with a bus CM2) is NOT started here — its CM2 is _cm2Sender's.
            if (!_plugin.ShouldDriveDashboard())
            {
                MozaLog.Info(
                    $"[AZOM] Wheel '{_data?.WheelModelName}' has no display " +
                    $"(HasDisplay={_plugin.WheelModelInfo?.HasDisplay?.ToString() ?? "unknown"}, " +
                    $"probe={_plugin.IsDisplayDetected}) — skipping dashboard telemetry start");
                return;
            }

            // Display-readiness gate. Even when WheelModelInfo says "has
            // display", the display sub-device boots ~18 s after the wheel
            // MCU becomes responsive on hot-attach (verified W17 capture
            // 2026-05-25). Starting the session pipeline while the display
            // is still booting means the wheel never acks our sess=0x01/0x02
            // opens and never engages the catalog push — dashboard layout
            // renders locally on the wheel but no channel data ever reaches
            // it. The display-model-name handler in DeviceProber.cs (line
            // ~512) re-calls StartTelemetryIfReady once the probe completes,
            // and PollStatus re-probes every 5 s while the wheel is
            // detected but the display isn't — so deferring here is safe
            // and self-recovering.
            if (!_plugin.IsDisplayDetected)
            {
                MozaLog.Debug(
                    $"[AZOM] Display sub-device not yet detected " +
                    $"(HasDisplay={_plugin.WheelModelInfo?.HasDisplay?.ToString() ?? "unknown"}) — " +
                    "deferring telemetry start until display probe completes");
                return;
            }

            // We're past ActiveTelemetryEnabled, so telemetry IS enabled for this
            // wheel. Sync the sender's per-profile flag here so it's correct even
            // when an earlier ApplyProfile fired before the wheel GUID resolved.
            // Done BEFORE the FramesSent short-circuit because the canonical
            // recovery scenario is: persistent sender running (FramesSent>0)
            // with ProfileTelemetryEnabled=false from a race during plugin
            // hot-reload. The old order returned at FramesSent>0 before this
            // flag flipped, leaving emission permanently suppressed until the
            // user manually re-enabled — exactly the 2026-05-27 CS-Pro bundle
            // symptom. Setting it here makes the persistent-sender path heal
            // itself on the next wheel-detect tick instead of needing user
            // intervention.
            t.ProfileTelemetryEnabled = true;

            // Already running — don't restart.
            if (t.FramesSent > 0) return;

            // Prevent duplicate dispatch.
            if (Interlocked.CompareExchange(ref _plugin._telemetryStartRequested, 1, 0) != 0) return;

            MozaLog.Info("[AZOM] Wheel detected and telemetry enabled — starting telemetry sender");
            // Top-level catch: ThreadPool callback exceptions on .NET Framework 4.8
            // can take down the SimHub host process.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { t.Start(); }
                catch (ObjectDisposedException) { /* plugin disposed mid-start */ }
                catch (Exception ex)
                {
                    MozaLog.Warn($"[AZOM] Telemetry start failed: {ex.GetType().Name}: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// PollStatus tick hook: retry a deferred profile-driven dashboard switch
        /// once the wheel catalog arrives. Stops retrying after
        /// <see cref="PendingProfileKeyTimeout"/>. Emits a Warn every
        /// <see cref="RetryWarnInterval"/> (30s) so silent multi-minute waits
        /// don't go unnoticed in the log.
        /// </summary>
        public void TickPendingDashboardRetry() => TickPendingRetry(cm2: false);

        // One lane's deferred recall: retried until the lane takes it, the lane's profile
        // pick changes, or the deadline passes. Every write re-checks the snapshot under
        // the lock: a concurrent SetPending* may have replaced it.
        private void TickPendingRetry(bool cm2)
        {
            string lane = cm2 ? "CM2" : "wheel";
            PendingApply? snap;
            lock (_stateLock) { snap = cm2 ? _pendingCm2 : _pending; }
            if (snap == null) return;

            var now = DateTime.UtcNow;
            if (now > snap.DeadlineUtc)
            {
                MozaLog.Warn($"[AZOM] Pending {lane} profile dashboard apply timed out after " +
                             $"{PendingProfileKeyTimeout.TotalMinutes:F0} min and {snap.RetryCount} retries " +
                             $"(key={snap.Key}); giving up — the {lane} did not advertise dashboards in time");
                lock (_stateLock) DropPendingIfSame(cm2, snap);
                return;
            }

            IDashboardKeyProfile? profile = cm2
                ? _plugin.DeviceProfiles?.DashProfileFor(AzomPlugin.Cm2PageGuid, seed: false)
                : _plugin.DeviceProfiles?.WheelDashboardKeyProfile;
            if (profile == null ||
                !string.Equals(profile.TelemetryDashboardKey, snap.Key, StringComparison.OrdinalIgnoreCase))
            {
                MozaLog.Debug($"[AZOM] Pending {lane} profile dashboard apply abandoned — profile/key mismatch " +
                              $"(pending={snap.Key}, current={(profile == null ? "null" : profile.TelemetryDashboardKey ?? "(empty)")})");
                lock (_stateLock) DropPendingIfSame(cm2, snap);
                return;
            }

            bool applied;
            try
            {
                applied = cm2 ? ApplyCm2DashboardFromProfile(profile) : ApplyTelemetryDashboardFromProfile(profile);
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] Pending {lane} dashboard apply retry threw: " + ex.Message);
                lock (_stateLock) DropPendingIfSame(cm2, snap);
                return;
            }

            lock (_stateLock)
            {
                if (!ReferenceEquals(cm2 ? _pendingCm2 : _pending, snap)) return;
                if (applied)
                {
                    DropPendingIfSame(cm2, snap);
                    return;
                }

                // Still deferring: count it, and warn at most every RetryWarnInterval.
                int newCount = snap.RetryCount + 1;
                bool warn = now - snap.LastRetryWarnUtc >= RetryWarnInterval;
                var next = warn
                    ? snap.With(retryCount: newCount, lastRetryWarnUtc: now)
                    : snap.With(retryCount: newCount);
                if (warn)
                    MozaLog.Warn($"[AZOM] {lane} profile dashboard apply still pending after {newCount} retries " +
                                 $"(key={snap.Key}, reason={(cm2 ? _cm2DeferReason : _wheelDeferReason) ?? "?"})");
                if (cm2) _pendingCm2 = next;
                else _pending = next;
            }
        }

        // Caller holds _stateLock.
        private void DropPendingIfSame(bool cm2, PendingApply snap)
        {
            if (cm2) { if (ReferenceEquals(_pendingCm2, snap)) _pendingCm2 = null; }
            else if (ReferenceEquals(_pending, snap)) _pending = null;
        }
    }
}
