using System;
using System.Threading;
using Azom.Devices;
using Azom.Protocol;

namespace Azom
{
    /// <summary>
    /// Releasing and restoring every MOZA device in step with <see cref="DeviceIoGate"/>.
    /// The gate refuses new opens; this closes what is already open, with the same
    /// goodbye frames <see cref="End"/> sends, and on restore hands everything back to
    /// the hot-plug path. Used by the Connection toggle and firmware update mode.
    /// </summary>
    public partial class AzomPlugin
    {
        private readonly object _deviceIoLock = new object();
        private bool _deviceIoReleased;
        private bool _effectWorkersParked;
        private FirmwareUpdateCoordinator? _firmwareUpdate;

        internal FirmwareUpdateCoordinator? FirmwareUpdate => _firmwareUpdate;

        /// <summary>Init, before the first open: the gate's holds from settings and running MOZA tools.</summary>
        private void InitDeviceIoGate()
        {
            if (_settings.ConnectionEnabled) DeviceIoGate.Release(DeviceIoHold.ConnectionDisabled);
            else DeviceIoGate.Hold(DeviceIoHold.ConnectionDisabled);
            // A SimHub start mid-update must not take the port back.
            if (!DeviceIoGate.IsHeldFor(DeviceIoHold.FirmwareUpdate) && FirmwareUpdateCoordinator.ToolOrServiceRunning())
            {
                MozaLog.Info("[AZOM] MOZA firmware tool or device service is running — not opening devices");
                DeviceIoGate.Hold(DeviceIoHold.FirmwareUpdate);
            }
        }

        /// <summary>End of Init: watch for the firmware tool and settle anything opened under a hold.</summary>
        private void StartDeviceIoWatch()
        {
            _firmwareUpdate = new FirmwareUpdateCoordinator(this);
            if (DeviceIoGate.IsHeld) SyncDeviceIoWithGateAsync();
        }

        /// <summary>True while the devices are released for a gate hold.</summary>
        internal bool DeviceIoReleased => Volatile.Read(ref _deviceIoReleased);

        /// <summary>Add a hold and release the devices in the background.</summary>
        internal void HoldDeviceIo(DeviceIoHold hold)
        {
            DeviceIoGate.Hold(hold);
            SyncDeviceIoWithGateAsync();
        }

        /// <summary>Drop a hold; the last one restores the devices in the background.</summary>
        internal void ReleaseDeviceIoHold(DeviceIoHold hold)
        {
            DeviceIoGate.Release(hold);
            SyncDeviceIoWithGateAsync();
        }

        internal void SyncDeviceIoWithGateAsync()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { SyncDeviceIoWithGate(); }
                catch (Exception ex) { MozaLog.Warn($"[AZOM] Device I/O sync failed: {ex.Message}"); }
            });
        }

        /// <summary>
        /// Release when held, restore when the gate opens, and close any lane that
        /// is up while held. Blocking (port closes, thread joins): not for the UI
        /// thread.
        /// </summary>
        internal void SyncDeviceIoWithGate()
        {
            if (IsShuttingDown || _connection == null) return;
            lock (_deviceIoLock)
            {
                if (DeviceIoGate.IsHeld)
                {
                    if (_deviceIoReleased && MozaSerialConnection.LivePortCount == 0) return;
                    ReleaseDeviceIo();
                    Volatile.Write(ref _deviceIoReleased, true);
                }
                else if (_deviceIoReleased)
                {
                    RestoreDeviceIo();
                    Volatile.Write(ref _deviceIoReleased, false);
                }
            }
        }

        private void ReleaseDeviceIo()
        {
            MozaLog.Info($"[AZOM] Releasing devices ({DeviceIoGate.Holds})");
            _reconnectTimer?.Stop();
            // A tick already inside Connect can still be opening; CompleteOpen closes
            // what it opens under the gate, but its lane must not be torn down mid-open.
            WaitForReconnectTickIdle();

            // Workers first, as in End(), so nothing refills a slot behind the goodbyes.
            if (!_effectWorkersParked)
            {
                Teardown("AB9 worker park", () => _ab9Worker?.Stop());
                Teardown("base LFE worker park", () => _baseLfeWorker?.Stop());
                Teardown("pedal-haptics worker park", () => _pedalHapticsWorker?.Stop());
                _effectWorkersParked = true;
            }

            Teardown("high speed damping release", () => _highSpeedDamping?.Release());
            Teardown("AB9 engine silence", () =>
            {
                DetectionState.Ab9Detected = false;
                _ab9Manager?.SendEngineSilence();
            });
            Teardown("base LFE disable", () =>
            {
                _deviceManager?.SendBaseLfeDisable(MozaBaseLfeProtocol.LfeEffect.Engine);
                _deviceManager?.SendBaseLfeDisable(MozaBaseLfeProtocol.LfeEffect.Abs);
                _deviceManager?.SendBaseLfeDisable(MozaBaseLfeProtocol.LfeEffect.Gearshift);
            });
            Teardown("routed mBooster suspend", () => _mboosterRegistry?.SetRoutedEffectsSuspended(true));
            Teardown("routed S12 clear", () =>
            {
                for (int p = 0; p < MozaPedalHapticsProtocol.PedalCount; p++)
                    _pedalHapticsRegistry?.ClearPedal(p);
            });
            Teardown("LED clear", () => _hardwareApplier?.ClearLedsOnHardware());
            // Session closes while the pipes are still up.
            Teardown("telemetry sender stop", () => _telemetrySender?.Stop());
            Teardown("CM2 sender stop", () =>
            {
                _dualDisplay?.OnConnectionLost(_connection);
                _dualDisplay?.OnConnectionLost(_dashboardManager?.Connection);
            });
            // Let the write threads drain the goodbyes; Disconnect discards what is queued.
            Thread.Sleep(150);

            Teardown("motion park", () => _motionController?.Park());
            Teardown("mBooster USB lanes", () => _mboosterRegistry?.ReleaseUsbLanes());
            Teardown("S12 USB lanes", () => _pedalHapticsRegistry?.ReleaseUsbLanes());
            Teardown("standalone peripherals", () => _peripheralRegistry?.ReleaseAll());

            Teardown("primary connection", () =>
            {
                _connection?.Disconnect();
                // Deliberate: no "port in use" banner for a port we let go of.
                _connection?.ResetFailureState();
                // A manual Disconnect() raises no Disconnected event, so run the
                // handlers each pipe's loss would have.
                OnSerialDisconnected();
            });
            Teardown("AB9 connection", () =>
            {
                _ab9Manager?.Disconnect();
                _data?.ResetAb9Probe();
            });
            Teardown("hub connection", () =>
            {
                _hubManager?.Disconnect();
                OnHubDisconnected();
            });
            Teardown("base-aux connection", OnBaseDisconnected);
            Teardown("dashboard connection", () =>
            {
                _dashboardManager?.Disconnect();
                OnDashboardDisconnected();
            });
            // After the disconnects (they join the dispatch threads), so no in-flight
            // ACK can re-claim an owner.
            Teardown("peripheral ownership", () =>
            {
                _deviceProber?.ReleasePeripheralOwnership();
                DetectionState.ClearPeripheralsOwnedBy(null);
                // A rim reset keeps a standalone-USB dash; a release drops it too.
                DetectionState.DashDetected = false;
                _data.DashDisplay.Clear();
                DetectionState.Ab9Detected = false;
            });
            MozaLog.Info("[AZOM] Devices released");
        }

        private void RestoreDeviceIo()
        {
            MozaLog.Info("[AZOM] Restoring devices");
            Teardown("routed mBooster resume", () => _mboosterRegistry?.SetRoutedEffectsSuspended(false));
            if (_effectWorkersParked)
            {
                Teardown("AB9 worker start", () => _ab9Worker?.Start());
                Teardown("base LFE worker start", () => _baseLfeWorker?.Start());
                Teardown("pedal-haptics worker start", () => _pedalHapticsWorker?.Start());
                _effectWorkersParked = false;
            }
            // Fresh attempts for the one-shot recoveries, as after a replug.
            DisplayWedgeRecoveryFired = false;
            _connectionCoordinator?.ResetHubWheelMigrationState();
            // Everything else reopens on the hot-plug path: the reconnect tick, the
            // registries' Refresh, the HID rescan and the motion worker.
            if (_settings?.ConnectionEnabled != false) _reconnectTimer?.Start();
        }

        private void WaitForReconnectTickIdle()
        {
            // Bounded by the per-lane open timeout; a tick past that is abandoning anyway.
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (Volatile.Read(ref _reconnectTickInProgress) != 0 && DateTime.UtcNow < deadline)
                Thread.Sleep(50);
        }
    }
}
