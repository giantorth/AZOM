# Firmware update mode

The Status tab's Update firmware button launches MOZA's standalone firmware tool from the PitHouse
install. While it runs the plugin holds **no** device handle and opens none, then reconnects
everything once the tool and its device service are gone. The Connection toggle uses the same
release.

## The tool

Observed against PitHouse **1.4.2.7** in the Proton prefix, `bin\FirmwareManager.exe`
**3.0.1.55** (31 MB, Qt/QML, 32-bit). Sources: string tables of both exes, PitHouse's embedded
QML (`tools/qt-rcc-extract.py`), and the tool's own logs from two runs (2026-11-07, 2026-11-13).

### Command line

PitHouse launches it from two QML call sites (the Upgrade page's "固件升级工具" button and
the motor-torque-policy upgrade flow), both as:

```
FirmwareManager.exe -branch=<SoftwareUpgradeService.firmwareToolBranchArgument()>
```

| Arg | Values found in the exe | Notes |
|---|---|---|
| `-branch=` | `release`, `test`, `beta`; branch list `[release, beta, test, dev]` | Value PitHouse passes for a normal (non-gray) user **not yet verified** — see Verify 1 |
| `-language=` | `zh_CN`, `en_US` | PitHouse doesn't pass it |
| `-command=upgrade` / `-upgrade` | with `hardversion`, `devid`, `forcedErase`; exits with `device_or_version_timeout` / `upgrade_start_failed` / `upgrade_failed` / `internal_error` | Headless mode. Not used by this feature |

### Who holds the port

FirmwareManager does **not** open the COM port itself. Its DeviceSDK starts
`MOZADeviceService.exe --process-name FirmwareManager.exe` from its own directory and talks to it
over ZMQ (the IPC bind fails under Wine, code 102, so it falls back to `tcp://127.0.0.1:5562`).
The service opens the serial ports and watches HID.

Shutdown timeline (2026-11-13 run, service log):

| Time | Event |
|---|---|
| 22:05:04.545 | Service sees the FirmwareManager client disconnect, stops monitoring products, arms 10 s idle exit |
| 22:05:05.123 | `COM34` closed (next serial scan) |
| 22:05:14.546 | `idle-auto-exit`, process ends |

So "update finished" = **both** `FirmwareManager.exe` and `MOZADeviceService.exe` gone. The port
is free ~0.6 s after the tool goes; the service process lingers ~10 s.

The service has no reference to `MOZA Pit House` or `HKCU\Software\MOZA\PitHouse`, and
FirmwareManager's only process scan is `findRunningDeviceServiceProcessPath`. Our CoAP stub
(running as `MOZA Pit House.exe`, registry path redirected) should therefore be invisible to both
— see Verify 2.

### What PitHouse does

`FirmwareToolProgramMonitorService` polls for `FirmwareManager.exe` **and** `hulu-zzyang.exe`,
however they were started. While either runs: `SerialPortManager::releaseAllSerialPorts()`, plus
a modal "固件升级工具正在运行，关闭后才能正常使用" (tool running, close it to continue). On exit:
`reconnectAllSerialPorts()`. `runningProgramWithQProcess` refuses a second launch while one is
running.

### Under Wine

Works. 2026-11-07: W17 display flashed 1.2.7.15 → 1.2.7.17 through the wheelbase's `COM34`.
Logs: `%LOCALAPPDATA%\MOZA Firmware Manager\FirmwareManager-<ver>-<ts>-{Common,Debug,HF_*}.log`,
service in `%LOCALAPPDATA%\MOZA Device Service\logs\`.

## Device I/O owners

| Lane | Opens | Reopened by | Release |
|---|---|---|---|
| A primary | 1 COM (probe fallback) | `_reconnectTimer` → `ConnectionCoordinator.TryConnect`, migrations | `Disconnect()` + `OnSerialDisconnected` |
| B AB9/AB6 | 1 COM (probe fallback) | `_reconnectTimer` | `Disconnect()` |
| C USB CM2 | 1 COM | `_reconnectTimer` | `Disconnect()` + `OnDashboardDisconnected` |
| D hub | 1 COM | `_reconnectTimer` | `Disconnect()` + `OnHubDisconnected` |
| E base-aux | 1 COM | `_reconnectTimer` | via `OnSerialDisconnected` |
| F HMA150 | 1 COM | own worker, 1 s, while held | `MozaMotionController.Park()` |
| G mBooster USB | N COM | registry `Refresh` | `MozaMBoosterRegistry.ReleaseUsbLanes()` |
| H S12 USB | N COM | registry `Refresh` | `MozaPedalHapticsRegistry.ReleaseUsbLanes()` |
| I pedals/HB/HGP/SGP/FCS | N COM | registry `Refresh` | `MozaStandalonePeripheralRegistry.ReleaseAll()` |
| `MozaHidReader` | N HID | own 2 s rescan | idles while the gate is held |
| `HidAxisReader`, `HidAxisDetector` | HID (any vendor) | own reopen / picker | MOZA VID refused while held |

Every serial lane opens through `MozaSerialConnection.Connect()`. Handles can outlive
`Disconnect()`: `ClosePortBounded` gives up after 2 s and leaves the port in `s_portBusy` (one
bundle: close blocked ~62 s), an abandoned open sits in `_pendingOpen`, an abandoned probe in
`_probeInFlight`, a native `stty` warm-up in `WineDevicePathMozaPort.s_warmUpInFlight`.
`MozaSerialConnection.HandlesInFlight()` lists all of them.

The SDK (CoAP 40266, UDP control 40288) keeps running; its writes go through
`HardwareApplier` and drop while the pipes are closed.

## Implementation

### Gate — `Protocol/Common/DeviceIoGate.cs`

Static, process-wide hold flags: `ConnectionDisabled`, `FirmwareUpdate`. Survives a plugin
reload. Refused while any hold is set:

- `MozaSerialConnection.Connect()`, and `CompleteOpen` closes a port whose open was already in
  flight when the gate went up.
- Registry `Refresh()` (mBooster, S12, standalone peripherals) returns early.
- `MozaHidReader.Run` closes its streams and idles; resumes on its own.
- `HidAxisReader`, `HidAxisDetector`, `HidAxisCatalog` skip MOZA-VID devices.

### Release / restore — `Plugin/AzomPlugin.DeviceIo.cs`

`SyncDeviceIoWithGate()` brings the devices in line with the gate, always off the UI thread.
Release (`ReleaseDeviceIo`): stop the reconnect timer and wait out an in-flight tick, park the
AB9 / LFE / S12 workers, send `End()`'s goodbyes (damping release, AB9 silence, LFE disable,
routed mBooster suspend, routed S12 clear, LED clear, telemetry and CM2 session close), park the
HMA150, drop the USB registry lanes, disconnect lanes A–E with their loss handlers, release
peripheral ownership. Restore (`RestoreDeviceIo`): restart the workers, resume routed mBoosters,
re-arm the wedge and hub-migration one-shots, start the reconnect timer. Everything reopens on
the hot-plug path, Wine CDC warm-up included. While held, any lane found open is released again.

`Init` sets the holds before the first open (`InitDeviceIoGate`): `ConnectionDisabled` from the
setting, `FirmwareUpdate` when FirmwareManager, hulu-zzyang or MOZADeviceService is running.

### Coordinator — `Devices/Common/FirmwareUpdateCoordinator.cs`

```
Idle ─button / tool seen─▶ Releasing ─no handles─▶ Running ─tool gone─▶ WaitingForService ─svc gone / 30 s─▶ Idle
             ▲                  │ cancel (before launch)
             └──────────────────┘
```

- Polls `GetProcessesByName` for `FirmwareManager`, `hulu-zzyang`, `MOZADeviceService`: 5 s
  idle, 1 s active. Name only (`MainModule` throws across bitness).
- Launches `<PitHouse>\bin\FirmwareManager.exe -branch=<release|beta>` detached once
  `HandlesInFlight()` is empty; skipped if one is already running. Never killed.
- Refuses to start during a dashboard upload or an mBooster calibration.
- `PitHouseInstall.FindBinFile` (shared with Dashboard Studio) resolves the exe, skipping the
  CoAP stub's registry redirect.

### UI

Status tab → Devices card, header right (`SettingsControl.FirmwareUpdate.cs`): Update firmware (YesNo
confirm), branch picker (`FirmwareUpdateBranch` setting: Stable = `release`, Beta), Cancel while
releasing, one state line above the device list. Top-bar pill reads "Firmware update"; unclaimed MOZA ports read
"Released for the firmware update". Diagnostics: `DeviceIo:` line (holds, released, phase,
handles in flight).

## Verify

1. `-branch` value PitHouse passes: launch from PitHouse's Upgrade page and read
   `Win32_Process.CommandLine`, or compare `current firmware branch list index` and the
   `branches=` query in the Common log against the 2026-11-13 run (index 5, `release,beta`).
2. A flash with the CoAP stub running (registry redirected): tool and service start normally.
3. Base flash: port name / durable id after re-enumeration, and that restore picks it up.
4. HMA150 parks before release and re-engages only through its normal hold path.
5. Connection toggle off/on with every lane type attached: all ports close, all come back.
