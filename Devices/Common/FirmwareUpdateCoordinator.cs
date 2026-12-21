using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Azom.Protocol;
using Azom.UI;

namespace Azom.Devices
{
    internal enum FirmwareUpdatePhase
    {
        Idle,
        /// <summary>Releasing the devices; the tool starts once none of our handles is left.</summary>
        Releasing,
        /// <summary>The firmware tool is running.</summary>
        Running,
        /// <summary>The tool closed; its device service may still hold the ports.</summary>
        WaitingForService,
    }

    internal enum FirmwareUpdateStart
    {
        Started,
        NotInstalled,
        AlreadyActive,
        UploadInFlight,
        CalibrationRunning,
    }

    /// <summary>
    /// Firmware update mode (docs/firmware-update.md). MOZA's FirmwareManager.exe
    /// talks to the devices through MOZADeviceService.exe, which it spawns; while
    /// either runs the plugin holds <see cref="DeviceIoHold.FirmwareUpdate"/> and
    /// owns no device. Entered from the Status tab or when the tool is started any
    /// other way (PitHouse does the same), left once both processes are gone.
    /// The tool is never killed.
    /// </summary>
    internal sealed class FirmwareUpdateCoordinator : IDisposable
    {
        public const string ToolExeFileName = "FirmwareManager.exe";
        // The process names PitHouse's FirmwareToolProgramMonitorService watches.
        private static readonly string[] ToolProcesses = { "FirmwareManager", "hulu-zzyang" };
        private const string ServiceProcess = "MOZADeviceService";

        /// <summary>Values offered for FirmwareManager's <c>-branch=</c>.</summary>
        public static readonly string[] Branches = { "release", "beta" };

        private const int IdlePollMs = 5000;
        private const int ActivePollMs = 1000;
        // The service idle-exits 10 s after its last client (2026-11-13 log).
        private static readonly TimeSpan ServiceWait = TimeSpan.FromSeconds(30);
        // The launched process may not be listed on the very next poll.
        private static readonly TimeSpan LaunchGrace = TimeSpan.FromSeconds(5);

        private readonly AzomPlugin _plugin;
        private readonly Timer _timer;
        private readonly object _lock = new object();
        private int _tickBusy;
        private volatile bool _disposed;

        private volatile FirmwareUpdatePhase _phase;
        private string? _pendingBranch;
        private DateTime _launchedAtUtc;
        private DateTime _waitingSinceUtc;
        private volatile string[] _blockingHandles = Array.Empty<string>();
        private volatile string? _lastError;

        public FirmwareUpdateCoordinator(AzomPlugin plugin)
        {
            _plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
            // The hold is static: a plugin reload mid-update picks the watch back up.
            if (DeviceIoGate.IsHeldFor(DeviceIoHold.FirmwareUpdate))
                _phase = FirmwareUpdatePhase.Running;
            _timer = new Timer(_ => Tick(), null, 0, Timeout.Infinite);
        }

        public FirmwareUpdatePhase Phase => _phase;

        public bool IsActive => _phase != FirmwareUpdatePhase.Idle;

        /// <summary>Our handles still open or closing while <see cref="FirmwareUpdatePhase.Releasing"/>.</summary>
        public string[] BlockingHandles => _blockingHandles;

        /// <summary>Why the last launch failed, or null.</summary>
        public string? LastError => _lastError;

        public static string? FindTool(bool force = false) => PitHouseInstall.FindBinFile(ToolExeFileName, force);

        /// <summary>The tool or its device service is running. Init checks this before the first open.</summary>
        public static bool ToolOrServiceRunning() => AnyRunning(ToolProcesses) || AnyRunning(ServiceProcess);

        public static string NormalizeBranch(string? branch) =>
            Array.IndexOf(Branches, branch) >= 0 ? branch! : Branches[0];

        /// <summary>Release the devices, then launch the tool on <paramref name="branch"/>.</summary>
        public FirmwareUpdateStart Start(string? branch)
        {
            string chosen = NormalizeBranch(branch);
            lock (_lock)
            {
                if (_phase != FirmwareUpdatePhase.Idle) return FirmwareUpdateStart.AlreadyActive;
                if (FindTool(force: true) == null) return FirmwareUpdateStart.NotInstalled;
                if (_plugin.IsDashboardUploadInFlight) return FirmwareUpdateStart.UploadInFlight;
                if (_plugin.MBoosterRegistry?.CalibrationRunnerOrNull?.Snapshot().IsRunning ?? false)
                    return FirmwareUpdateStart.CalibrationRunning;
                _pendingBranch = chosen;
                _lastError = null;
                EnterLocked();
            }
            MozaLog.Info($"[AZOM] Firmware update requested (branch {chosen})");
            Kick();
            return FirmwareUpdateStart.Started;
        }

        /// <summary>Back out before the tool was launched. False once it has been.</summary>
        public bool Cancel()
        {
            lock (_lock)
            {
                if (_phase != FirmwareUpdatePhase.Releasing || _pendingBranch == null) return false;
                _pendingBranch = null;
                MozaLog.Info("[AZOM] Firmware update cancelled before launch");
                FinishLocked();
            }
            _plugin.SyncDeviceIoWithGateAsync();
            return true;
        }

        private void EnterLocked()
        {
            DeviceIoGate.Hold(DeviceIoHold.FirmwareUpdate);
            _blockingHandles = Array.Empty<string>();
            _phase = FirmwareUpdatePhase.Releasing;
        }

        private void FinishLocked()
        {
            _blockingHandles = Array.Empty<string>();
            _phase = FirmwareUpdatePhase.Idle;
            DeviceIoGate.Release(DeviceIoHold.FirmwareUpdate);
        }

        private void Kick()
        {
            try { _timer.Change(0, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }

        private void Tick()
        {
            if (_disposed) return;
            if (Interlocked.Exchange(ref _tickBusy, 1) == 1) return;
            try { Step(); }
            catch (Exception ex) { MozaLog.Warn($"[AZOM] Firmware update watch failed: {ex.Message}"); }
            finally
            {
                Interlocked.Exchange(ref _tickBusy, 0);
                if (!_disposed)
                {
                    int next = _phase == FirmwareUpdatePhase.Idle ? IdlePollMs : ActivePollMs;
                    try { _timer.Change(next, Timeout.Infinite); }
                    catch (ObjectDisposedException) { }
                }
            }
        }

        private void Step()
        {
            if (AzomPlugin.IsShuttingDown) return;
            bool tool = AnyRunning(ToolProcesses);
            var now = DateTime.UtcNow;

            if (_phase == FirmwareUpdatePhase.Idle)
            {
                if (!tool) return;
                lock (_lock)
                {
                    if (_phase != FirmwareUpdatePhase.Idle) return;
                    MozaLog.Info("[AZOM] Firmware tool is running — releasing devices");
                    _lastError = null;
                    EnterLocked();
                }
            }

            if (_phase == FirmwareUpdatePhase.Releasing)
            {
                // Outside _lock: closes can block for seconds.
                _plugin.SyncDeviceIoWithGate();
                var handles = MozaSerialConnection.HandlesInFlight();
                bool finishedEarly = false;
                lock (_lock)
                {
                    if (_phase != FirmwareUpdatePhase.Releasing) return;   // cancelled
                    _blockingHandles = handles;
                    if (handles.Length > 0)
                    {
                        MozaLog.DebugIfChanged("fw-update-blocking",
                            "[AZOM] Firmware update waiting for: " + string.Join(", ", handles));
                        return;
                    }
                    var branch = _pendingBranch;
                    _pendingBranch = null;
                    if (branch == null || tool)
                    {
                        // Started outside the plugin, or one is already up — PitHouse
                        // won't start a second one either.
                        _phase = tool ? FirmwareUpdatePhase.Running : FirmwareUpdatePhase.WaitingForService;
                        _waitingSinceUtc = now;
                    }
                    else if (Launch(branch))
                    {
                        _launchedAtUtc = now;
                        _phase = FirmwareUpdatePhase.Running;
                    }
                    else
                    {
                        FinishLocked();
                        finishedEarly = true;
                    }
                }
                if (finishedEarly) _plugin.SyncDeviceIoWithGate();
                return;
            }

            if (_phase == FirmwareUpdatePhase.Running)
            {
                // Self-heal: anything that came up under the hold is closed again.
                _plugin.SyncDeviceIoWithGate();
                if (tool || now - _launchedAtUtc < LaunchGrace) return;
                lock (_lock)
                {
                    if (_phase != FirmwareUpdatePhase.Running) return;
                    MozaLog.Info("[AZOM] Firmware tool closed — waiting for MOZA Device Service to exit");
                    _phase = FirmwareUpdatePhase.WaitingForService;
                    _waitingSinceUtc = now;
                }
            }

            if (_phase == FirmwareUpdatePhase.WaitingForService)
            {
                bool service = AnyRunning(ServiceProcess);
                lock (_lock)
                {
                    if (_phase != FirmwareUpdatePhase.WaitingForService) return;
                    if (tool)
                    {
                        _phase = FirmwareUpdatePhase.Running;
                        return;
                    }
                    if (service && now - _waitingSinceUtc < ServiceWait) return;
                    if (service)
                        MozaLog.Warn($"[AZOM] MOZA Device Service still running after {ServiceWait.TotalSeconds:0} s — reconnecting anyway");
                    MozaLog.Info("[AZOM] Firmware update finished — reconnecting devices");
                    FinishLocked();
                }
                _plugin.SyncDeviceIoWithGate();
            }
        }

        private bool Launch(string branch)
        {
            string? exe = FindTool();
            if (exe == null)
            {
                _lastError = ToolExeFileName + " not found";
                return false;
            }
            try
            {
                // Detached, like Dashboard Studio: the update must outlive a plugin
                // reload or a SimHub exit, so no handle is kept and nothing kills it.
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "-branch=" + branch,
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                };
                Process.Start(psi)?.Dispose();
                MozaLog.Info($"[AZOM] Firmware tool launched: {exe} -branch={branch}");
                return true;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                MozaLog.Warn($"[AZOM] Firmware tool launch failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        private static bool AnyRunning(params string[] names)
        {
            foreach (var name in names)
            {
                Process[] procs;
                try { procs = Process.GetProcessesByName(name); }
                catch { continue; }
                bool found = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                if (found) return true;
            }
            return false;
        }

        /// <summary>Stops watching. The hold stays: a reload's next instance resumes it.</summary>
        public void Dispose()
        {
            _disposed = true;
            try { _timer.Dispose(); } catch { }
        }
    }
}
