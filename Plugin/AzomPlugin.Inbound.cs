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
        // Base model-name halves (dev 0x12 group 0x07 cmd 0x01 / 0x02), stitched
        // into MozaData.BaseModelName as they arrive. Held here because this
        // handler is the only thing that composes them.
        private volatile string? _baseModelChunk1;
        private volatile string? _baseModelChunk2;
        // Raw 0x8E frames from the dash logged per session (first few only).
        private int _dash8eLogged;

        private void OnMessageReceived(byte[] data) => OnMessageReceived(data, fromDashboard: false);

        /// <summary>One complete firmware-debug log line (chunks already joined by
        /// <see cref="Diagnostics.FirmwareDebugLog.RecordFrame"/>).</summary>
        private void OnFirmwareLogLine(string text, byte rawDeviceId, bool fromWheel, bool fromDashboard)
        {
            // FSR V1 reports its current dashboard/page index via this log on
            // every switch (incl. wheel-side HID combo): "Table 7, Param 6
            // Written: <N>". Parse it so the plugin follows wheel-initiated
            // switches. See docs/protocol/devices/wheel-0x17.md § Group 0x42.
            if (fromWheel && IsFsr1DisplayWheel)
                _fsr1Cm1Mapping.TryFollowFsr1DashboardLog(text);
            // Wheel heartbeat reports the multi-mode dial word (Table 2 Param 62) and
            // each encoder's signal mode (Param 19).
            if (fromWheel)
            {
                _multiDial.FollowHeartbeat(text);
                // RotaryMode is the signal mode's only trustworthy readback, so it (not
                // the 2A read) primes the write cache.
                if (_data != null && _data.FollowRotaryModeHeartbeat(text, out int fw, out int mode))
                    _hardwareApplier.PrimeWheelCfgFromDevice($"wheel-knob-signal-mode{fw}", mode, readCommand: null);
            }
            // Logged alongside the 3f 71 08 03 calibration result handled below.
            if (fromWheel && text.Contains("Paddle Calib Success"))
                _data?.NotePaddleCalibResult(0x03);
            // A CM1 base-bridged dash reports its current page via the byte-identical
            // "Table 7, Param 6 Written: N" log on dev 0x41 (0x14 swapped). Follow it.
            if (rawDeviceId == 0x41 && DashIsCm1)
                _fsr1Cm1Mapping.TryFollowCm1DashboardLog(text);
            // CM2 meter heartbeat vocabulary identifies its firmware era (LED
            // command family) — see DetectCm2LedFirmwareEra. A base-bridged CM2
            // logs as the dash sub-device (raw 0x41) on the wheelbase pipe; a
            // standalone-USB CM2 logs as its own main MCU (raw 0x21) on the
            // dashboard pipe.
            if ((rawDeviceId == 0x41 && !DashIsCm1) || (fromDashboard && rawDeviceId == 0x21))
                DetectCm2LedFirmwareEra(text);
            // The main bridge logs steering-wheel (rim) attach/detach edges
            // here as "steer_connected <N>" / "Gpw Wheel Disconnected". A rim
            // pull is NOT a USB/serial disconnect, so the poll-miss hot-swap
            // path never fires — this is the only signal that tears down the
            // stale cached identity/catalog. See TryHandleWheelConnectionLog.
            // Wheelbase pipe only: a standalone CM2's 0x21 logs are the dash's
            // own MCU, not the main bridge.
            if (rawDeviceId == 0x21 && !fromDashboard)
                TryHandleWheelConnectionLog(text);
            if (MozaLog.WireDebugEnabled)
                // NoRing: these arrive at ~1/s per device and are already
                // retained in FirmwareDebugLog (its own ring, printed in the
                // diagnostics dump) and in the wire trace. Mirroring them into
                // MozaLog's ring as well cost 54 % of the bundle's log — the
                // connect/handshake lines were long gone by report time.
                MozaLog.DebugNoRing(
                    $"[AZOM] firmware-debug src={(fromDashboard ? "dash" : global::Azom.Diagnostics.FirmwareDebugLog.SourceNameFor(rawDeviceId))}: {text}");
        }

        // fromDashboard: frame arrived on the standalone-USB dashboard pipe (CM2 on
        // its own port) rather than the wheelbase pipe. Both pipes share this handler
        // and both tag their own main MCU as raw 0x21, so device id alone can't tell
        // the R5 base from a standalone CM2.
        private void OnMessageReceived(byte[] data, bool fromDashboard)
        {
            // Shutdown guard: serial reader may deliver frames after End() begins.
            if (IsShuttingDown) return;

            // Any reply from the dash address (0x14 → raw 0x41) on the primary pipe is
            // dash liveness for the bridged-dash poll-miss watchdog (PollStatusCore).
            if (!fromDashboard && data.Length >= 2 && data[1] == MozaProtocol.DashDeviceIdSwapped)
                _deviceManager.MarkDashAlive();

            // Firmware debug frames (raw wire group 0x0E) are unsolicited, not part
            // of the request/response protocol: subtype 0x05 carries ASCII log text
            // from the wheel-bus firmware (one line per '\n', often in several
            // chunks), subtype 0x03 a repeating error-code report. Recorded, then
            // short-circuited so MozaResponseParser doesn't try to match them.
            if (data.Length >= 1 && data[0] == MozaProtocol.FirmwareDebugGroup)
            {
                if (data.Length < 2)
                    return;
                byte rawDeviceId = data[1];
                // The wheel streams these on its own channel whenever it is physically
                // connected, faulted or not; they stop only on a real rim/link drop. A
                // wheel that keeps logging but stops answering the model-name poll (FSR1
                // after detection, a CS whose param store faulted — 81MY0VMA) must not
                // trip the poll-miss watchdog into a ~20 s re-detect loop.
                bool fromWheel = !fromDashboard && _deviceManager.IsLockedWheelRawId(rawDeviceId);
                if (fromWheel)
                    _deviceManager.MarkWheelAlive();
                // A standalone CM2 tags its own MCU 0x21 too; label it as the dash.
                var lines = _firmwareDebugLog.RecordFrame(data, fromDashboard ? "dash" : null);
                for (int i = 0; i < lines.Count; i++)
                    OnFirmwareLogLine(lines[i], rawDeviceId, fromWheel, fromDashboard);
                return;
            }

            // Filter SerialStream control frames (0xC3 / 7C/FC + 00) — session-
            // management chunks handled by TelemetrySender, not command responses.
            if (data.Length >= 4 && data[0] == MozaProtocol.SerialStreamRespGroup &&
                (data[2] == MozaProtocol.SerialStreamOpcodeData ||
                 data[2] == MozaProtocol.SerialStreamOpcodeCtrl) && data[3] == 0x00)
            {
                // Session ack from the dash (fc:00) — diagnostics-only CM2 evidence; the
                // 2-byte C3 41 ping a CM1 also answers never reaches here.
                if (data[1] == MozaProtocol.DashDeviceIdSwapped
                    && data[2] == MozaProtocol.SerialStreamOpcodeCtrl && data.Length >= 5)
                    _dualDisplay?.NoteCm2Evidence(Cm2Evidence.SessionAck);
                return;
            }

            // Filter wheel's 7c:23 dashboard-activate advertisements — informational,
            // absorbed by TelemetrySender.
            if (data.Length >= 4 && data[0] == MozaProtocol.SerialStreamRespGroup
                && data[2] == MozaProtocol.SerialStreamOpcodeData && data[3] == 0x23)
            {
                // A tier-def catalog advertisement from the dash — a CM1 never sends one.
                if (data[1] == MozaProtocol.DashDeviceIdSwapped)
                    _dualDisplay?.NoteCm2Evidence(Cm2Evidence.CatalogAdvert);
                return;
            }

            // Filter group 0x40 channel-config burst echoes (1E XX, 28 XX).
            // Wheel returns stored EEPROM values; mark wheel-alive and swallow.
            if (data.Length >= 4 && data[0] == MozaProtocol.WheelChannelCfgRespGroup
                && data[1] == MozaProtocol.WheelDeviceIdSwapped
                && (data[2] == MozaProtocol.WheelCfgOpcodeChannelEnable ||
                    data[2] == MozaProtocol.WheelCfgOpcodeMultiFunction))
            {
                // Capture raw 28:00 / 28:01 reply bytes; semantics not yet
                // decoded — stored raw for offline correlation against game state.
                if (data.Length >= 6 && data[2] == MozaProtocol.WheelCfgOpcodeMultiFunction)
                {
                    if (data[3] == 0x00 && _data != null)
                    {
                        _data.Last28x00Byte5 = data[5];
                        _data.Last28x00ByteValid = true;
                        _data.Last28xReplyTickMs = Environment.TickCount;
                    }
                    else if (data[3] == 0x01 && _data != null)
                    {
                        _data.Last28x01Byte4 = data[4];
                        _data.Last28x01Byte5 = data[5];
                        _data.Last28x01BytesValid = true;
                        _data.Last28xReplyTickMs = Environment.TickCount;
                    }
                    else if (data[3] == 0x02)
                        _multiDial.FollowRightRead(data[4], data[5]);
                }
                _deviceManager.MarkWheelResponse(MozaProtocol.SwapNibbles(data[1]));
                return;
            }

            // Unsolicited paddle-calibration result: raw group 0x3F (no reply bit), sent
            // ~2.5 s after the host's 08 05 + 08 02: 08 03 = saved, 08 04 = rejected.
            if (data.Length >= 4 && data[0] == 0x3F
                && _deviceManager.IsLockedWheelRawId(data[1]) && data[2] == 0x08)
            {
                MozaLog.Info($"[AZOM] Wheel paddle-calibration result: 0x{data[3]:X2}");
                if (data[3] == 0x03 || data[3] == 0x04)
                    _data?.NotePaddleCalibResult(data[3]);
                _deviceManager.MarkWheelAlive();
                return;
            }

            // Empty presence-probe ACK (PitHouse-style): host sent
            // `7e 00 00 dev_id chk`, device replied `7e 00 80 swap(dev_id) chk`.
            // The on-wire frame has been stripped of its 0x7e + length and
            // checksum by MozaSerialConnection, so `data` here is
            // {group=0x80, dev_id_swapped} — 2 bytes total. Route to the per-id
            // first-sight detection helper. SendPresenceProbe in PollStatus is
            // the only caller that emits empty probes today; the wheel itself
            // never spontaneously sends these.
            if (data.Length == 2 && data[0] == 0x80)
            {
                byte deviceId = MozaProtocol.SwapNibbles(data[1]);
                OnPresenceProbeAck(deviceId);
                return;
            }

            // Group-0x8E frame from the dash (dev 0x41): candidate reply to the CM1
            // discriminator probe (SendCm1ParamProbe, group 0x0E → dev 0x14). The
            // coordinator counts it only against a probe it just sent and only in the
            // documented reply shape. First few logged raw so a bundle shows what
            // produced them. Not a command-DB entry — short-circuit.
            if (data.Length >= 2 && data[0] == 0x8E && data[1] == MozaProtocol.DashDeviceIdSwapped)
            {
                if (Interlocked.Increment(ref _dash8eLogged) <= 5)
                    MozaLog.Debug($"[AZOM] dash 0x8E frame: {BitConverter.ToString(data)}");
                _dualDisplay?.NoteDashParamReadAnswered(data);
                return;
            }

            var result = MozaResponseParser.Parse(data);
            if (!result.HasValue)
            {
                // Known wheel write echoes with no command DB entry — treat as
                // keepalive from the wheel device id. See MozaProtocol.WheelEchoPrefixes.
                if (MozaProtocol.IsWheelEcho(data))
                {
                    _deviceManager.MarkWheelResponse(MozaProtocol.SwapNibbles(data[1]));
                    return;
                }

                // Any wheel-targeted response counts as "wheel is alive" even if
                // we can't decode the specific command. Prior behavior only
                // marked alive on parsed reads / known echo prefixes — wheel
                // read-responses outside those two paths (e.g. LED state poll
                // group 2 with payload prefix `1F 03 02`) were logged as
                // Unmatched and never reset PollStatus's miss counter. The
                // wheel kept answering at ~5 s cadence, but every response
                // looked like silence to the hot-swap detector, which
                // incorrectly tripped after 3 ticks (15 s) and triggered an
                // unnecessary Stop+silence-gate+restart cycle.
                if (data.Length >= 2)
                {
                    byte dev = MozaProtocol.SwapNibbles(data[1]);
                    if (dev == MozaProtocol.DeviceWheel || dev == MozaProtocol.DeviceWheel15)
                        _deviceManager.MarkWheelResponse(dev);
                }

                // Two dispatch threads (primary + dashboard pipe) reach here.
                int unmatched = System.Threading.Interlocked.Increment(ref _unmatched);
                if (unmatched <= 20 && data.Length >= 2)
                {
                    byte grp = MozaProtocol.ToggleBit7(data[0]);
                    byte dev = MozaProtocol.SwapNibbles(data[1]);
                    // BitConverter.ToString rejects startIndex == value.Length on
                    // .NET Framework even when length == 0, so guard the
                    // payload-only frames (e.g. bare `c0 71` wheel ACKs).
                    int showLen = Math.Min(data.Length - 2, 8);
                    string payload = showLen > 0
                        ? BitConverter.ToString(data, 2, showLen)
                        : "(empty)";
                    MozaLog.Debug(
                        $"[AZOM] Unmatched #{unmatched}: rawGroup=0x{data[0]:X2} group=0x{grp:X2} " +
                        $"rawDev=0x{data[1]:X2} dev={dev} len={data.Length} " +
                        $"payload={payload}");
                }
                return;
            }

            var r = result.Value;

            // Ack the tracker that owns this pipe's reads — the dashboard lane
            // keeps its own so its retransmits go out on the CM2's port.
            if (fromDashboard)
                _dashboardManager?.PendingResponses.NoteResponse(r.Name);
            else
                PendingResponses.NoteResponse(r.Name);

            // Normalize stick-mode: old firmware sends 2-byte value (0 or 256),
            // new firmware sends 1-byte enum (0=none, 1=left, 2=right, 3=both).
            int stickWire = -1;
            bool stickFirstReport = false;
            if (r.Name == "wheel-stick-mode")
            {
                bool dual = r.PayloadLength <= 1;
                // Old 2-byte format: 0x0100 (256) = left D-pad on
                if (!dual) r.IntValue = r.IntValue >= 256 ? 1 : 0;
                // An echo repeats the form we sent, so only a read says which one the wheel uses.
                if (!r.IsWriteEcho && r.PayloadLength > 0)
                {
                    stickWire = dual ? r.IntValue : r.IntValue * 256;
                    stickFirstReport = !_data.WheelStickModeKnown;
                    _data.WheelDualStickSupported = dual;
                    _data.WheelStickModeKnown = true;
                }
            }

            // Base model name (dev 0x12, group 0x07), arriving as two 16-byte
            // chunks. Needs "main"-typed commands: the parser hints every dev-0x12
            // reply as "main" and drops commands whose DeviceType differs, so the
            // wheel-typed command retargeted at 0x12 never matched and this field
            // stayed empty.
            if ((r.Name == "main-model-name" || r.Name == "main-model-name-b")
                && r.ArrayValue != null)
            {
                var chunk = MozaData.ParseNullTerminatedString(r.ArrayValue);
                if (r.Name == "main-model-name") _baseModelChunk1 = chunk;
                else _baseModelChunk2 = chunk;

                var baseName = ((_baseModelChunk1 ?? string.Empty) + (_baseModelChunk2 ?? string.Empty)).Trim();
                if (!string.IsNullOrEmpty(baseName) && _data.BaseModelName != baseName)
                {
                    _data.BaseModelName = baseName;
                    MozaLog.Debug($"[AZOM] Base identity: {baseName}");

                    // Latch the strip geometry as soon as the model is recognised.
                    // BaseModelName itself is blanked by ClearWheelIdentity on any
                    // rim swap or transient reconnect, so the emitter must not keep
                    // re-deriving from it.
                    if (Devices.BaseModelInfo.IsKnown(baseName))
                        _data.BaseAmbientLedsPerStrip = Devices.BaseModelInfo.LedsPerStrip(baseName);

                    // The ambient profile store is keyed by this model, so an apply
                    // that ran before the name landed had no store to read. Writes
                    // are change-gated against the base cfg cache.
                    if (DetectionState.BaseAmbientLedSupported)
                        _hardwareApplier?.ApplyBaseAmbientToHardware();

                    // The base's profile list is known now: with the LFE source on
                    // Device, move the Base tab's settings into it the first time
                    // (queued to the UI thread), then apply from wherever they live
                    // — a detect-time apply skipped them while the base was unnamed.
                    _baseSettingsHome?.Settle();
                    _hardwareApplier?.ApplyBaseToHardware();

                    // This string NAMES the device definition and selects its LED
                    // count, so nothing can be written until it lands. DeviceProber
                    // reads the model before the capability probes so it is normally
                    // known by then, but a dropped or reordered reply would leave the
                    // base with no definition at all — deploy once the real name
                    // arrives. Idempotent: the deployer's staleness check no-ops when
                    // the file already matches.
                    if (Devices.BaseModelInfo.IsKnown(baseName)
                        && (DetectionState.BaseAmbientLedSupported || _data.BaseSupportsLfe))
                    {
                        if (Devices.Extensions.DeviceDefinitionDeployer.DeployForBaseModel(
                                baseName, _deviceManager?.Connection?.DiscoveredPid,
                                DetectionState.BaseAmbientLedSupported,
                                _data.BaseFwVersion != 0 ? WheelbaseWantsShakeItHaptics : (bool?)null))
                            DeviceDefinitionDeployed = true;
                    }
                }
                return;
            }

            // Shifter replies share command names across HGP/SGP, so route a relayed
            // shifter's values into whichever model was detected on this pipe, and
            // prime that model's write cache from them.
            var shifterModel = DetectionState.ShifterModelForOwner(_deviceManager);
            if (_data.TryUpdateShifter(shifterModel, r.Name, r.IntValue, r.ArrayValue))
                _hardwareApplier.PrimeShifterCfgFromDevice(shifterModel, r.Name, r.IntValue, r.ArrayValue);
            else
            {
                _data.UpdateFromResponse(r);
            }

            // Persist wheel-reported sleep-bundle values so next launch reapplies them.
            _profileCoordinator.SeedSleepBundleFromResponse(r);

            // Prime the persistent-write cache from the wheel's own readback so an
            // apply whose values already match writes nothing to its flash. Only the
            // scalar flash-backed params are primed here — their write-path encoding is
            // the raw int, so device value and write value are directly comparable.
            // (idle-speed / idle-color pack mode+ms and RGB into composite keys; they
            // are left alone rather than risk a mis-encoded prime silently swallowing a
            // real user change.) See HardwareApplier.PrimeWheelCfgFromDevice.
            // Write echoes only repeat what we sent; priming from one reset the
            // re-assert cap and looped against a wheel that reads back another value.
            if (r.Name != null && r.IntValue >= 0 && !r.IsWriteEcho
                && TryPrimableWheelCfgKey(r.Name, out var primeKey))
                _hardwareApplier.PrimeWheelCfgFromDevice(primeKey, r.IntValue, r.Name);
            if (stickWire >= 0)
                _hardwareApplier.OnWheelStickModeReadback(stickWire, stickFirstReport);
            // Same for the base's settings — see HardwareApplier.PrimeBaseCfgFromDevice.
            if (r.Name != null && !r.IsWriteEcho)
                _hardwareApplier.PrimeBaseCfgFromDevice(r.Name, r.IntValue);

            // Original CS RPM colours: readback feeds the colour reconcile.
            if (r.Name != null && r.ArrayValue != null && !r.IsWriteEcho
                && r.Name.StartsWith("wheel-rpm-color", StringComparison.Ordinal))
                _hardwareApplier.PrimeWheelRpmColorFromDevice(r.Name, r.ArrayValue);

            // Extended LED group presence: any response from a group proves it exists.
            if (r.Name != null)
            {
                int g = -1;
                if (r.Name.StartsWith("wheel-single-",  StringComparison.Ordinal)) g = 2;
                else if (r.Name.StartsWith("wheel-knob-",    StringComparison.Ordinal)) g = 3;
                else if (r.Name.StartsWith("wheel-ambient-", StringComparison.Ordinal)) g = 4;
                if (g >= 2 && g <= 4 && DetectionState.TrySetWheelLedGroupPresent(g))
                {
                    MozaLog.Debug($"[AZOM] Wheel LED group {g} detected");
                    // The knob ring's brightness register is writable only from here on.
                    if (g == 3) RearmWheelLedBrightness();
                }
            }

            _deviceManager.MarkWheelResponse(r.DeviceId);
            if (r.Name != null)
                _deviceProber.DetectDevices(r.Name, r.IntValue, r.DeviceId);
        }

        /// <summary>
        /// Dispatch an empty presence-probe ACK to the first-sight detection
        /// helper for the matching sub-device. Handles devices probed via
        /// <see cref="MozaDeviceManager.SendPresenceProbe"/> from PollStatus —
        /// dash / handbrake / pedals (first-sight detection) and the locked
        /// wheel (liveness heartbeat → <see cref="MozaDeviceManager.MarkWheelAlive"/>).
        /// Other device IDs (e.g. AB9, Booster) reach this path harmlessly and
        /// are ignored.
        /// </summary>
        private void OnPresenceProbeAck(byte deviceId)
        {
            switch (deviceId)
            {
                case MozaProtocol.DeviceWheel:
                case MozaProtocol.DeviceWheel15:
                    // Presence ACK from the locked wheel — the active liveness
                    // heartbeat that replaced the per-tick model-name read. Id-matched,
                    // so a rim on the other id can't keep a stale lock alive after a swap.
                    _deviceManager.MarkWheelResponse(deviceId);
                    break;
                case MozaProtocol.DeviceDash:
                    _deviceProber.MarkDashDetected();
                    break;
                case MozaProtocol.DeviceHandbrake:
                    _deviceProber.MarkHandbrakeDetected();
                    break;
                case MozaProtocol.DevicePedals:
                    _deviceProber.MarkPedalsDetected();
                    break;
                // DeviceHPattern == DeviceSequential (0x1A). A relayed shifter has no
                // PID, so probe the model resolvers rather than latch a single flag.
                case MozaProtocol.DeviceHPattern:
                    _deviceProber.ProbeRelayedShifter();
                    break;
            }
        }

        /// <summary>
        /// Serial-message handler for the AB9 shifter's dedicated pipe. Marks the
        /// device as detected on the first parseable response, pushes saved
        /// profile settings once, and lets the AB9 settings UI snapshot the
        /// latest device-reported values via <see cref="MozaAb9DeviceManager"/>.
        /// </summary>
        private void OnAb9MessageReceived(byte[] data)
        {
            if (IsShuttingDown) return;
            // A frame still in flight when detection was switched off must not
            // re-latch the device or push the profile.
            if (_settings?.Ab9DetectionEnabled == false) return;
            if (data == null || data.Length < 2) return;

            // Filter firmware debug noise before parsing.
            if (data[0] == MozaProtocol.FirmwareDebugGroup) return;

            // Bus-hint "ab9" disambiguates from base-* commands (the AB9 main and
            // wheelbase main share device id 0x12 numerically — without the hint
            // the parser auto-tags as "base" and filters out every ab9-* match).
            var result = MozaResponseParser.Parse(data, busHint: "ab9");
            if (!result.HasValue) return;

            var r = result.Value;
            if (r.Name == null || !r.Name.StartsWith("ab9-", StringComparison.Ordinal))
                return;

            // Before the rising-edge apply, so a readback in this frame is already
            // known when the profile is diffed against the device.
            _ab9Manager.NoteReadback(r.Name, r.IntValue);

            bool rising = !DetectionState.Ab9Detected;
            _ab9Manager.MarkDetected();
            // Push the FFB session-init handshake (alloc/init/commit) before any
            // hardware apply. Not gated on `rising`: the handshake is per port
            // session (the manager no-ops within one), and the detection latch is
            // process-wide state that can already be set when a re-enumerated
            // device comes back to an empty effect table.
            try { _ab9Manager.SendFfbInitSequence(); }
            catch (Exception ex) { MozaLog.Warn($"[AZOM/AB9] FFB init failed: {ex.Message}"); }
            if (rising)
            {
                DetectionState.Ab9Detected = true;
                _hardwareApplier.ApplyAb9ToHardware(_settings?.ProfileStore?.CurrentProfile);
            }

            // Status-probe + layout read-back values. Every other ab9-* name falls
            // through the switch untouched, so this stays a no-op for the ten
            // stored-setting reads the connect burst already issues.
            _data?.UpdateFromResponse(r);

            MozaLog.Debug($"[AZOM/AB9] {r.Name} = {r.IntValue}");
        }
    }
}
