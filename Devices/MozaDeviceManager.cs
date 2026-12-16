using System;
using System.Threading;
using System.Threading.Tasks;
using MozaPlugin.Protocol;


namespace MozaPlugin.Devices
{
    /// <summary>
    /// Handles reading and writing settings to Moza devices.
    /// Includes wheel ID cycling to support different wheel models (23, 21, 19).
    /// </summary>
    public class MozaDeviceManager : IDisposable
    {
        private readonly MozaSerialConnection _connection;
        private readonly CancellationTokenSource _shutdownCts = new CancellationTokenSource();

        // Retransmit tracker for tracked reads. EVERY pipe passes its own tracker
        // at construction: a read must be re-emitted on the connection it was sent
        // on, so the hub's reads never go out on the base port and vice versa. The
        // primary passes MozaPlugin.PendingResponses (the same instance
        // OnMessageReceived calls NoteResponse on, and the retry timer ticks).
        //
        // Deliberately NOT resolved lazily through MozaPlugin.Instance. That static
        // is published at the END of Init while the reconnect + poll timers are
        // started ~150 lines earlier, so a connect that lands before Init returns
        // reaches this class with Instance still null — and Track() is a silent
        // no-op, for the one burst that issues every identity read. Reads sent then
        // are never retried and never sunset, so a single dropped reply can disable
        // a firmware-gated feature for the rest of the session with nothing in the
        // log to say so. An injected tracker cannot have that window.
        private readonly PendingResponseTracker? _pendingResponses;
        private PendingResponseTracker? Tracker => _pendingResponses;

        // When set, every command on this pipe targets this device id regardless
        // of the command's DeviceType. Used by a dedicated standalone-peripheral
        // pipe: a pedal set / handbrake plugged STRAIGHT into the PC is the root
        // ("main", 0x12) device on its OWN CDC connection, NOT the bus sub-device
        // id (pedals 0x19 / handbrake 0x1B) it would carry through a base/hub.
        // Mirrors the AB9, which is likewise a single internal device at 0x12 on
        // its own pipe. Null → normal per-DeviceType addressing.
        private readonly byte? _deviceIdOverride;

        /// <summary>
        /// The retransmit tracker this manager's reads are recorded against.
        /// The message handler calls <c>NoteResponse</c> on it when a response
        /// arrives on this manager's pipe, so acks clear retransmits on the
        /// correct connection. Null only if the global singleton is unavailable.
        /// </summary>
        public PendingResponseTracker? PendingResponses => Tracker;

        // Wheel device ID detection
        // ES wheels may be on ID 21 instead of 23; R5 ES wheels share base ID 19
        private volatile byte _wheelDeviceId = MozaProtocol.DeviceWheel; // starts at 23
        private volatile bool _wheelDetected;
        private volatile bool _wheelRespondedSinceLastPoll;

        public byte WheelDeviceId => _wheelDeviceId;
        public bool WheelRespondedSinceLastPoll => _wheelRespondedSinceLastPoll;

        /// <summary>
        /// Reset wheel detection state so ProbeWheelDetection() will probe again.
        /// Call when the serial connection is intentionally disconnected.
        /// </summary>
        public void ResetWheelDetection()
        {
            _wheelDetected = false;
            _wheelDeviceId = MozaProtocol.DeviceWheel;
            _wheelRespondedSinceLastPoll = false;
            Interlocked.Exchange(ref _wheelProbeStartTicks, 0);
        }

        public void MarkWheelResponse(byte deviceId)
        {
            // Match against the locked wheel ID once we have one; before lock,
            // match any candidate ID so probe-time responses still count as
            // "wheel is alive". The earlier _wheelDetected gate caused a race
            // during SimHub plugin reload: the persistent DetectionState says
            // the wheel is detected (and PollStatus's miss check is therefore
            // armed), but this fresh MozaDeviceManager has _wheelDetected=false
            // until ProbeWheelDetection completes, so wheel responses were
            // ignored and the miss counter ran to threshold for no good reason.
            if (_wheelDetected)
            {
                if (deviceId == _wheelDeviceId)
                    _wheelRespondedSinceLastPoll = true;
            }
            else
            {
                for (int i = 0; i < WheelIdCandidates.Length; i++)
                {
                    if (deviceId == WheelIdCandidates[i])
                    {
                        _wheelRespondedSinceLastPoll = true;
                        break;
                    }
                }
            }
        }

        /// <summary>Unconditional "the wheel is present" mark, for evidence the
        /// caller has already tied to the wheel — e.g. an unsolicited firmware-debug
        /// frame from <see cref="IsLockedWheelRawId"/>. Keeps the hot-swap poll-miss
        /// watchdog from re-detecting a wheel that is demonstrably alive but has
        /// stopped answering a specific poll.</summary>
        public void MarkWheelAlive()
        {
            _wheelRespondedSinceLastPoll = true;
        }

        /// <summary>True when a frame's raw (nibble-swapped) device byte is the locked
        /// new-protocol wheel: <c>0x71</c> for a wheel on 0x17, <c>0x51</c> for one on
        /// 0x15. Before a lock the 0x17 default applies. False for a wheel locked on the
        /// base id 0x13, whose byte the base's own frames carry (the base's replies keep
        /// that lock alive anyway). Matching the lock, not either wheel id, stops a rim
        /// swapped onto the other id from keeping a stale lock alive.</summary>
        public bool IsLockedWheelRawId(byte rawDeviceId)
        {
            byte id = _wheelDeviceId;
            return (id == MozaProtocol.DeviceWheel || id == MozaProtocol.DeviceWheel15)
                && rawDeviceId == MozaProtocol.SwapNibbles(id);
        }

        public void ResetWheelResponseFlag()
        {
            _wheelRespondedSinceLastPoll = false;
        }

        // Bridged dash (0x14) liveness for the dash poll-miss watchdog.
        private volatile bool _dashRespondedSinceLastPoll;
        public bool DashRespondedSinceLastPoll => _dashRespondedSinceLastPoll;
        public void MarkDashAlive() => _dashRespondedSinceLastPoll = true;
        public void ResetDashResponseFlag() => _dashRespondedSinceLastPoll = false;

        public MozaDeviceManager(MozaSerialConnection connection,
                                 PendingResponseTracker pendingResponses,
                                 byte? deviceIdOverride = null)
        {
            _connection = connection;
            _pendingResponses = pendingResponses;
            _deviceIdOverride = deviceIdOverride;
        }

        /// <summary>True while the underlying serial pipe is open.</summary>
        public bool IsConnected => _connection.IsConnected;

        /// <summary>The underlying serial pipe — shared with ROUTED sub-device
        /// lanes (e.g. an mBooster on this pipe's pedal port, dev 0x19), which
        /// send/subscribe on it but never manage its lifecycle.</summary>
        public MozaSerialConnection Connection => _connection;

        /// <summary>Live LED lane of this pipe.</summary>
        public LedFrameScheduler Leds => _connection.Leds;

        /// <summary>Resolve a live-LED zone layout from command names (all addressed to
        /// the colour command's device), or null if any name is unknown.</summary>
        public LedZoneLayout? BuildLedLayout(string colorCommand, byte[] ledIndex,
            string[] maskCommands, LedMaskEncoding[] maskEncodings,
            bool offViaMask, bool maskWithColors, bool sparseColors, int lapseMs)
        {
            var color = MozaCommandDatabase.Get(colorCommand);
            if (color == null) return null;
            var masks = new MozaCommand[maskCommands.Length];
            for (int i = 0; i < masks.Length; i++)
            {
                var m = MozaCommandDatabase.Get(maskCommands[i]);
                if (m == null) return null;
                masks[i] = m;
            }
            return new LedZoneLayout(color, GetDeviceId(color.DeviceType), ledIndex, masks, maskEncodings,
                offViaMask, maskWithColors, sparseColors, lapseMs);
        }

        // Valid wheel device IDs to try: 0x17 (DeviceWheel), 0x15 (DeviceWheel15)
        // and 0x13 (DeviceBase, the old-protocol / ES bus). 0x15 and 0x17 are two
        // of the three wheel-identity ids in docs/how-to-query-device-type.md.
        private static readonly byte[] WheelIdCandidates =
            { MozaProtocol.DeviceWheel, MozaProtocol.DeviceWheel15, MozaProtocol.DeviceBase };

        /// <summary>
        /// Send the PitHouse-style wheel identity probe sequence that the existing
        /// ReadSetting calls don't cover. PitHouse fires 12 identity frames on connect;
        /// "wheel-model-name"/"wheel-sw-version"/"wheel-hw-version"/"wheel-serial-a"/
        /// "wheel-serial-b" account for 5 of them. This method sends the remaining 7
        /// so the wheel sees the full PitHouse init handshake.
        /// Groups: 0x09 presence, 0x02 device-presence, 0x04 device-type,
        ///         0x05 capabilities, 0x06 hardware-id, 0x08 HW sub-version, 0x11 identity-11.
        /// </summary>
        public void SendPithouseIdentityProbe(byte deviceId)
        {
            if (!_connection.IsConnected) return;
            SendRawProbe(0x09, deviceId, null);                                   // presence/ready
            SendRawProbe(0x02, deviceId, null);                                   // device presence
            SendRawProbe(0x04, deviceId, new byte[] { 0x00, 0x00, 0x00, 0x00 }); // device type
            SendRawProbe(0x05, deviceId, new byte[] { 0x00, 0x00, 0x00, 0x00 }); // capability flags
            SendRawProbe(0x06, deviceId, null);                                   // hardware ID
            SendRawProbe(0x08, deviceId, new byte[] { 0x02 });                   // HW sub-version
            SendRawProbe(0x11, deviceId, new byte[] { 0x04 });                   // identity-11
        }

        /// <summary>Model-name (grp 0x07 cmd 01) + hw-version (grp 0x08 cmd 01) reads at an
        /// explicit device id — the two identity groups <see cref="SendPithouseIdentityProbe"/>
        /// doesn't cover. UNTRACKED on purpose: this is an exploratory probe at a relayed
        /// sub-device that may not implement the groups at all, and a tracked read
        /// retransmits for up to 60 s before sunsetting its name, so a silent device would
        /// cost a minute of retries plus a sunset log.</summary>
        public void SendNameIdentityProbe(byte deviceId)
        {
            if (!_connection.IsConnected) return;
            SendRawProbe(0x07, deviceId, new byte[] { 0x01 });   // model name
            SendRawProbe(0x08, deviceId, new byte[] { 0x01 });   // hardware version
        }

        /// <summary>
        /// Probe the wheel's Display sub-device via the group 0x43 wrapper (same
        /// frames PitHouse sends, mirrored from <see cref="Telemetry.TelemetrySender.SendDisplayProbe"/>).
        /// Responses arrive as 0xC3 / 0x71 frames and are decoded by
        /// <see cref="Protocol.MozaResponseParser.ParseDisplayIdentity"/> →
        /// <see cref="MozaData"/> (display-* command names). Runs at wheel
        /// detect so <see cref="MozaPlugin.IsDisplayDetected"/> flips independent
        /// of telemetry start — required because the UI gates the dashboard-telemetry
        /// section on detection, and the user can't pick a profile until that
        /// section is visible.
        /// </summary>
        public void SendDisplayProbe() => SendDisplayProbe(MozaProtocol.DeviceWheel);

        /// <summary>Identity cascade aimed at an explicit device id (0x12 for a
        /// CM2 wired through the wheelbase; 0x17 for a wheel-hosted display).</summary>
        public void SendDisplayProbe(byte dev)
        {
            if (!_connection.IsConnected) return;
            byte g = MozaProtocol.TelemetrySendGroup; // 0x43
            // Heartbeat
            SendRawProbe(g, dev, new byte[] { 0x00 });
            // Identity cascade
            SendRawProbe(g, dev, new byte[] { 0x09 });
            SendRawProbe(g, dev, new byte[] { 0x04, 0x00, 0x00, 0x00, 0x00 });
            SendRawProbe(g, dev, new byte[] { 0x06 });
            SendRawProbe(g, dev, new byte[] { 0x02, 0x00 });
            SendRawProbe(g, dev, new byte[] { 0x05, 0x00, 0x00, 0x00, 0x00 });
            // Version queries
            SendRawProbe(g, dev, new byte[] { 0x07, 0x01 });
            SendRawProbe(g, dev, new byte[] { 0x0F, 0x01 });
            SendRawProbe(g, dev, new byte[] { 0x11, 0x04 });
            SendRawProbe(g, dev, new byte[] { 0x08, 0x01 });
            SendRawProbe(g, dev, new byte[] { 0x10, 0x00 });
        }

        /// <summary>The 0x06 MCU-UID frame of <see cref="SendDisplayProbe()"/> on its own.
        /// Untracked like that cascade; the reply lands on <c>display-mcu-uid</c>.</summary>
        public void SendDisplayUidProbe()
        {
            if (!_connection.IsConnected) return;
            SendRawProbe(MozaProtocol.TelemetrySendGroup, MozaProtocol.DeviceWheel, new byte[] { 0x06 });
        }

        /// <summary>
        /// Zero-length form of the numeric base-firmware query
        /// (<c>7E 00 04 12 CK</c>). The tracked <c>base-fw-version</c> read sends
        /// the 4-zero-byte form PitHouse uses; some bases answer group 0x04 only in
        /// the short form (it is the shape a relayed pedal set / shifter answers).
        /// Untracked — a reply lands on the tracked read's name and clears it.
        /// </summary>
        public void SendBaseFwVersionShortProbe()
        {
            if (!_connection.IsConnected) return;
            SendRawProbe(0x04, GetDeviceId("main"), null);
        }

        /// <summary>
        /// Group-0x04 firmware query at the locked wheel id — the device-type frame of
        /// <see cref="SendPithouseIdentityProbe"/> on its own. Untracked like that
        /// cascade; the reply lands on <c>wheel-device-type</c>.
        /// </summary>
        public void SendWheelFwVersionProbe()
        {
            if (!_connection.IsConnected) return;
            SendRawProbe(0x04, WheelDeviceId, new byte[] { 0x00, 0x00, 0x00, 0x00 });
        }

        private void SendRawProbe(byte group, byte deviceId, byte[]? payload)
        {
            int payloadLen = payload?.Length ?? 0;
            var frame = new byte[4 + payloadLen + 1];
            frame[0] = MozaProtocol.MessageStart;
            frame[1] = (byte)payloadLen;
            frame[2] = group;
            frame[3] = deviceId;
            if (payload != null)
                System.Buffer.BlockCopy(payload, 0, frame, 4, payloadLen);
            frame[frame.Length - 1] = MozaProtocol.CalculateWireChecksum(frame, frame.Length - 1);
            _connection.SendDeviceCommand(frame);
        }

        /// <summary>
        /// PitHouse-style empty presence probe: <c>7e 00 00 deviceId chk</c>. The
        /// device responds with <c>7e 00 80 (deviceId&lt;&lt;swap) chk</c> if
        /// alive. Cheap (single 5-byte frame) and NOT tracked by
        /// <see cref="MozaPlugin.PendingResponses"/> — absent devices don't
        /// pile tracked retransmits on every PollStatus tick.
        ///
        /// Used for sub-device presence detection (dash / handbrake / pedals).
        /// The wheel + base are detected via their cmd-specific responses and
        /// don't go through this path.
        /// </summary>
        public void SendPresenceProbe(byte deviceId)
        {
            if (!_connection.IsConnected) return;
            SendRawProbe(0x00, deviceId, null);
        }

        /// <summary>Presence-poll target for the locked wheel: its own id on 0x15,
        /// otherwise 0x17 (an ES lock on the base id included).</summary>
        public byte WheelPresenceProbeId =>
            _wheelDeviceId == MozaProtocol.DeviceWheel15 ? MozaProtocol.DeviceWheel15 : MozaProtocol.DeviceWheel;

        /// <summary>
        /// Group-0x43 1-byte keepalive to the locked wheel
        /// (<c>7e 01 43 &lt;wheelDeviceId&gt; 00 chk</c>), the ~1 Hz keepalive
        /// PitHouse streams to hold a wheel's session subsystem up at idle.
        /// PitHouse sends this exact frame to a SCREENLESS wheel (verified on the
        /// R5 capture: 136× to 0x17, wheel stays healthy), so it is NOT gated on
        /// display capability — the documented screenless hazard is the 11-frame
        /// display PROBE (<see cref="SendDisplayProbe()"/>), not this single-byte
        /// keepalive. The FSR1 path streams its own via
        /// <see cref="Telemetry.Display.Fsr1DisplayDriver"/>; callers exclude FSR1 to
        /// avoid a double-send.
        /// </summary>
        public void SendWheelKeepalive()
        {
            if (!_connection.IsConnected) return;
            SendRawProbe(MozaProtocol.TelemetrySendGroup, _wheelDeviceId, new byte[] { 0x00 });
        }

        /// <summary>
        /// CM1-vs-CM2 discriminator probe: a group-0x0E param-manager register
        /// read to the dash (dev 0x14), <c>7E 03 0E 14 00 00 01 chk</c>. A CM1
        /// answers with a group-0x8E reply (<c>7E 07 8E 41 …</c>); a tier-def CM2
        /// does not. Cheap (8-byte frame); used by
        /// <see cref="MozaPlugin.TickCm1Discriminator"/> as a fast positive CM1
        /// signal so we don't wait out the full no-catalog timeout. See
        /// docs/protocol/devices/dash-0x14.md § "Param-manager register reads".
        /// </summary>
        public void SendCm1ParamProbe()
        {
            if (!_connection.IsConnected) return;
            SendRawProbe(MozaProtocol.FirmwareDebugGroup, MozaProtocol.DeviceDash,
                new byte[] { 0x00, 0x00, 0x01 });
        }

        // First detection probe since the last reset (UTC ticks, 0 = none yet).
        // Interlocked: the connect thread and the poll timer both probe.
        private long _wheelProbeStartTicks;
        // How long the first probes ask only telemetry-mode on the new-protocol ids.
        private static readonly long WheelProbeFullAfterTicks = TimeSpan.FromSeconds(2).Ticks;

        /// <summary>
        /// Send detection probes for all candidate wheel IDs simultaneously.
        /// Much faster than cycling through IDs one at a time (~2s vs ~12s worst case).
        /// </summary>
        public void ProbeWheelDetection()
        {
            if (_wheelDetected) return;

            // For the first ~2 s the new-protocol ids get telemetry-mode only, which
            // every healthy new-protocol wheel answers. rpm-value1 and model-name follow
            // if nothing has locked by then, in the same order as before, so a
            // legacy-firmware rim still classifies old-protocol (its rpm-value1 reply
            // lands before its model name). The original CS never answers rpm-value1
            // and Pit House sends it neither (herve069).
            long now = DateTime.UtcNow.Ticks;
            long start = Interlocked.CompareExchange(ref _wheelProbeStartTicks, now, 0);
            bool full = start != 0 && now - start >= WheelProbeFullAfterTicks;

            foreach (var id in WheelIdCandidates)
            {
                ReadSettingForDevice("wheel-telemetry-mode", id);
                if (full || id == MozaProtocol.DeviceBase)
                    ReadSettingForDevice("wheel-rpm-value1", id);
            }
            if (!full) return;

            // docs/how-to-query-device-type.md's canonical probe: the model-name
            // group (0x07). Catches a new-protocol wheel that answers the identity
            // group but not the telemetry-mode / rpm-value settings groups. Only
            // the new-protocol wheel ids (0x17, 0x15); the base (0x13) answers this
            // as base-model-name and ES (0x18) via es-wheel-model-name.
            ReadSettingForDevice("wheel-model-name", MozaProtocol.DeviceWheel);
            ReadSettingForDevice("wheel-model-name", MozaProtocol.DeviceWheel15);
        }

        /// <summary>
        /// Probe wheel IDs OTHER than the currently locked one, for hot-swap
        /// detection. Only an ES lock (base id 0x13) needs it: the base keeps
        /// answering there after the rim comes off, so the poll-miss watchdog never
        /// fires. A wheel locked on 0x15/0x17 goes silent when removed and the
        /// watchdog re-detects; Pit House sends no reads to the empty ids (herve069).
        /// </summary>
        public void ProbeOtherWheelIds()
        {
            if (!_wheelDetected || _wheelDeviceId != MozaProtocol.DeviceBase) return;

            foreach (var id in WheelIdCandidates)
            {
                if (id == _wheelDeviceId) continue;
                ReadSettingForDevice("wheel-telemetry-mode", id);
                ReadSettingForDevice("wheel-rpm-value1", id);
            }
        }

        /// <summary>
        /// Lock the wheel device ID to the one that actually responded.
        /// Called when a wheel detection probe gets a valid response.
        /// </summary>
        public void LockWheelId(byte deviceId)
        {
            if (_wheelDetected) return;
            // Publish the new id BEFORE flipping the detected flag so any thread
            // observing _wheelDetected==true also sees the matching _wheelDeviceId.
            // (Both fields are volatile; the assignment order is preserved by
            // .NET's memory model so MarkWheelResponse won't see detected=true
            // paired with a stale id.)
            _wheelDeviceId = deviceId;
            _wheelDetected = true;
            MozaLog.Info($"[AZOM] Wheel locked on device ID {_wheelDeviceId}");
        }

        // Default backoff for tracked reads. Exponential growth caps at the
        // array's last value, which PendingResponseTracker reuses:
        // {200, 400, 800, 1600, 3200, 6400, 10000} — fast catch of transient
        // drops in the first ~1.4 s, then graceful widening up to one retry
        // per 10 s. Entries are NOT dropped on attempt count; the tracker
        // re-emits until the wheel acks, the name sunsets (60 s unanswered)
        // or the connection drops.
        private static readonly int[] ReadRetryBackoffMs =
            { 200, 400, 800, 1600, 3200, 6400, 10000 };

        public bool ReadSettingForDevice(string commandName, byte deviceId)
        {
            if (!_connection.IsConnected) return false;
            var cmd = MozaCommandDatabase.Get(commandName);
            if (cmd == null) return false;
            var msg = cmd.BuildReadMessage(deviceId);
            if (msg == null) return false;
            _connection.SendDeviceCommand(msg);
            Tracker?.Track(
                cmd.Name, msg, ReadRetryBackoffMs);
            return true;
        }

        public bool ReadSetting(string commandName)
        {
            if (!_connection.IsConnected) return false;
            var cmd = MozaCommandDatabase.Get(commandName);
            if (cmd == null) return false;
            var msg = cmd.BuildReadMessage(GetDeviceId(cmd.DeviceType));
            if (msg == null) return false;
            _connection.SendDeviceCommand(msg);
            Tracker?.Track(
                cmd.Name, msg, ReadRetryBackoffMs);
            return true;
        }

        /// <summary>
        /// Send a settings read WITHOUT registering it with the retry tracker.
        /// For high-rate live polls (the live-torque sampler, 5 Hz): tracked
        /// reads are keyed by command name and retransmitted on a 200 ms-and-up
        /// backoff, so re-tracking one name faster than its own backoff piles
        /// retransmits on top of the poll. A dropped reply here should cost one
        /// graph sample, not start a retry storm — the next tick re-asks anyway.
        /// </summary>
        public bool ReadSettingUntracked(string commandName)
        {
            if (!_connection.IsConnected) return false;
            var cmd = MozaCommandDatabase.Get(commandName);
            if (cmd == null) return false;
            var msg = cmd.BuildReadMessage(GetDeviceId(cmd.DeviceType));
            if (msg == null) return false;
            _connection.SendDeviceCommand(msg);
            return true;
        }

        public bool WriteSetting(string commandName, int value)
        {
            if (!_connection.IsConnected) return false;
            var cmd = MozaCommandDatabase.Get(commandName);
            if (cmd == null) return false;
            var msg = cmd.BuildWriteInt(GetDeviceId(cmd.DeviceType), value);
            if (msg == null) return false;
            _connection.SendDeviceCommand(msg);
            return true;
        }

        public bool WriteFloat(string commandName, float value)
        {
            if (!_connection.IsConnected) return false;
            var cmd = MozaCommandDatabase.Get(commandName);
            if (cmd == null) return false;
            var msg = cmd.BuildWriteFloat(GetDeviceId(cmd.DeviceType), value);
            if (msg == null) return false;
            _connection.SendDeviceCommand(msg);
            return true;
        }

        public bool WriteArray(string commandName, byte[] payload)
        {
            if (!_connection.IsConnected) return false;
            var cmd = MozaCommandDatabase.Get(commandName);
            if (cmd == null) return false;
            var msg = cmd.BuildWriteMessage(GetDeviceId(cmd.DeviceType), payload);
            if (msg == null) return false;
            _connection.SendDeviceCommand(msg);
            return true;
        }

        public bool WriteColor(string commandName, byte r, byte g, byte b)
        {
            return WriteArray(commandName, new byte[] { r, g, b });
        }

        // ============================================================
        // Per-device-id override helpers. Used to retarget existing
        // commands at a different device (e.g. driving CM2's live RPM
        // LEDs via the wheel's `wheel-send-rpm-telemetry` /
        // `wheel-telemetry-rpm-colors` commands sent to dev=0x12 instead
        // of the wheel's default dev=0x17). Caller picks the deviceId
        // explicitly; <see cref="GetDeviceId"/> is bypassed.
        // ============================================================

        public bool WriteSettingForDevice(string commandName, byte deviceId, int value)
        {
            if (!_connection.IsConnected) return false;
            var cmd = MozaCommandDatabase.Get(commandName);
            if (cmd == null) return false;
            var msg = cmd.BuildWriteInt(deviceId, value);
            if (msg == null) return false;
            _connection.SendDeviceCommand(msg);
            return true;
        }

        public bool WriteArrayForDevice(string commandName, byte deviceId, byte[] payload)
        {
            if (!_connection.IsConnected) return false;
            var cmd = MozaCommandDatabase.Get(commandName);
            if (cmd == null) return false;
            var msg = cmd.BuildWriteMessage(deviceId, payload);
            if (msg == null) return false;
            _connection.SendDeviceCommand(msg);
            return true;
        }

        // ============================================================
        // Stream-lane variants. Identical frame construction to the Send
        // counterparts above, but enqueued via SendStream (latest-wins,
        // coalescing, unthrottled) instead of the paced/throttled one-shot
        // FIFO. Used for high-rate, idempotent LED writes so a co-resident
        // value stream on a shared bus can never starve them. The caller
        // supplies the absolute StreamKind slot (LED region). Only use for
        // end-state-idempotent writes — an intermediate frame may be
        // coalesced away; never for ordered/setup writes.
        // ============================================================

        public bool WriteSettingForDeviceStream(string commandName, byte deviceId, int value, StreamKind slot)
        {
            if (!_connection.IsConnected) return false;
            var cmd = MozaCommandDatabase.Get(commandName);
            if (cmd == null) return false;
            var msg = cmd.BuildWriteInt(deviceId, value);
            if (msg == null) return false;
            _connection.SendStream(slot, msg);
            return true;
        }

        public bool WriteArrayForDeviceStream(string commandName, byte deviceId, byte[] payload, StreamKind slot)
        {
            if (!_connection.IsConnected) return false;
            var cmd = MozaCommandDatabase.Get(commandName);
            if (cmd == null) return false;
            var msg = cmd.BuildWriteMessage(deviceId, payload);
            if (msg == null) return false;
            _connection.SendStream(slot, msg);
            return true;
        }

        // ============================================================
        // Wheelbase LFE (low-frequency effects) host-rendered streams —
        // cmd 0x2D/0x77 on the base (dev 0x13). Engine/ABS, and the gearshift
        // slot when it runs continuously (Level mode), ride their own latest-wins
        // stream lanes; the discrete gearshift burst and the disable edge go out
        // the paced one-shot FIFO. See MozaBaseLfeProtocol.
        // Only valid on the base primary connection (base == primary pipe).
        // ============================================================

        // freqHz is sent unclamped (EncodeFreq saturates the wire field at 200 Hz;
        // EncodePeriod carries higher rates). amp01 is the already-enveloped
        // amplitude (0..1) the worker computed from intensity × smoothness.
        public bool SendBaseLfeEngineStream(bool playing, double freqHz, double amp01)
        {
            if (!_connection.IsConnected) return false;
            var f = MozaBaseLfeProtocol.BuildFrame(
                MozaBaseLfeProtocol.LfeEffect.Engine, playing,
                MozaBaseLfeProtocol.EncodePeriod(MozaBaseLfeProtocol.ParamKEngine, freqHz),
                MozaMBoosterProtocol.EncodeFreq(freqHz),
                MozaMBoosterProtocol.EncodeAmp(amp01));
            _connection.SendStream(StreamKind.BaseLfeEngine, f);
            return true;
        }

        public bool SendBaseLfeAbsStream(bool playing, double freqHz, double amp01)
        {
            if (!_connection.IsConnected) return false;
            var f = MozaBaseLfeProtocol.BuildFrame(
                MozaBaseLfeProtocol.LfeEffect.Abs, playing,
                MozaBaseLfeProtocol.EncodePeriod(MozaBaseLfeProtocol.ParamKAbs, freqHz),
                MozaMBoosterProtocol.EncodeFreq(freqHz),
                MozaMBoosterProtocol.EncodeAmp(amp01));
            _connection.SendStream(StreamKind.BaseLfeAbs, f);
            return true;
        }

        // The id-0 oscillator as a CONTINUOUS tone (ShakeIt). The three LFE slots
        // are identical oscillators — plugin LFE mode drives id 0 as the gearshift
        // channel (fixed GearshiftPeriod), but nothing stops it streaming like ids 1/2.
        // Period is a timing hint on a host-modulated tone (per wheelbase-0x13.md);
        // reuse the engine ParamK so all three continuous tones encode it the same.
        public bool SendBaseLfeOsc0Stream(bool playing, double freqHz, double amp01)
        {
            if (!_connection.IsConnected) return false;
            var f = MozaBaseLfeProtocol.BuildFrame(
                MozaBaseLfeProtocol.LfeEffect.Gearshift, playing,   // wire effect id 0
                MozaBaseLfeProtocol.EncodePeriod(MozaBaseLfeProtocol.ParamKEngine, freqHz),
                MozaMBoosterProtocol.EncodeFreq(freqHz),
                MozaMBoosterProtocol.EncodeAmp(amp01));
            _connection.SendStream(StreamKind.BaseLfeOsc0, f);
            return true;
        }

        // Gearshift burst (OnChange bumps, test bumps): one-shot FIFO, not coalesced.
        public bool SendBaseLfeGearshiftBurst(double freqHz, double amp01)
        {
            if (!_connection.IsConnected) return false;
            _connection.Send(BuildBaseLfeGearshiftFrame(freqHz, amp01));
            return true;
        }

        // The same gearshift frame while the slot runs continuously (Level mode):
        // latest-wins, so a write stall can't back stale frames up in the FIFO.
        public bool SendBaseLfeGearshiftStream(double freqHz, double amp01)
        {
            if (!_connection.IsConnected) return false;
            _connection.SendStream(StreamKind.BaseLfeOsc0, BuildBaseLfeGearshiftFrame(freqHz, amp01));
            return true;
        }

        // Fixed placeholder period, freq + amplitude from the channel.
        private static byte[] BuildBaseLfeGearshiftFrame(double freqHz, double amp01)
            => MozaBaseLfeProtocol.BuildFrame(
                MozaBaseLfeProtocol.LfeEffect.Gearshift, playing: true,
                MozaBaseLfeProtocol.GearshiftPeriod,
                MozaMBoosterProtocol.EncodeFreq(freqHz),
                MozaMBoosterProtocol.EncodeAmp(amp01));

        public bool SendBaseLfeDisable(MozaBaseLfeProtocol.LfeEffect id)
        {
            if (!_connection.IsConnected) return false;
            // Drop the effect's pending stream frame first: stream slots drain after
            // the FIFO item, so it would replay the tone after the disable.
            _connection.ClearStreamSlots((int)BaseLfeStreamSlot(id), 1);
            _connection.Send(MozaBaseLfeProtocol.BuildDisable(id));
            return true;
        }

        private static StreamKind BaseLfeStreamSlot(MozaBaseLfeProtocol.LfeEffect id) => id switch
        {
            MozaBaseLfeProtocol.LfeEffect.Engine => StreamKind.BaseLfeEngine,
            MozaBaseLfeProtocol.LfeEffect.Abs => StreamKind.BaseLfeAbs,
            _ => StreamKind.BaseLfeOsc0,
        };

        public void ReadSettings(params string[] commandNames)
        {
            foreach (var name in commandNames)
                ReadSetting(name);
        }

        /// <summary>
        /// Read a batch of settings with an extra ~10ms gap between enqueues.
        /// The write thread's 4ms global pacing is tuned for 48Hz telemetry throughput;
        /// larger startup bursts (30+ reads) still get dropped by the wheel. This runs
        /// the batch on a background task so the caller (usually the read thread) is
        /// not blocked.
        /// </summary>
        public void ReadSettingsPaced(string[] commandNames, int gapMs = 10)
        {
            System.Threading.CancellationToken token;
            // Dispose() can race this call (a stale owner, a late detection reply);
            // the Token getter is the one line here that throws on a disposed CTS.
            try { token = _shutdownCts.Token; }
            catch (ObjectDisposedException) { return; }
            Task.Run(() =>
            {
                try
                {
                    foreach (var name in commandNames)
                    {
                        if (token.IsCancellationRequested) return;
                        ReadSetting(name);
                        // Cancellable sleep — Dispose() cancels the token so a
                        // mid-batch teardown unblocks immediately instead of
                        // running the remaining (commandNames * gapMs) ms.
                        if (token.WaitHandle.WaitOne(gapMs)) return;
                    }
                }
                catch (ObjectDisposedException)
                {
                    // CTS disposed while we were running — accept and exit.
                }
            }, token);
        }

        public void Dispose()
        {
            try { _shutdownCts.Cancel(); } catch { }
            try { _shutdownCts.Dispose(); } catch { }
        }

        private byte GetDeviceId(string deviceType)
        {
            // Dedicated standalone pipe: all commands address the root device.
            if (_deviceIdOverride.HasValue) return _deviceIdOverride.Value;
            switch (deviceType)
            {
                case "base":     return MozaProtocol.DeviceBase;
                case "pedals":   return MozaProtocol.DevicePedals;
                case "wheel":    return _wheelDeviceId;
                case "es-wheel": return MozaProtocol.DeviceEsWheel;
                case "dash":     return MozaProtocol.DeviceDash;
                case "hub":      return MozaProtocol.DeviceHub;
                case "main":     return MozaProtocol.DeviceMain;
                // CM2 meter-config commands (stored colours, thresholds, modes)
                // follow the dashboard target: dev=0x14 for a base-bridged CM2,
                // dev=0x12 for a standalone-USB CM2 — same as the telemetry/LED
                // stream. (A dedicated standalone pipe is handled by the override
                // above.)
                case "cm2-main":
                    return MozaPlugin.Instance?.Cm2TargetDeviceId
                        ?? MozaProtocol.DeviceMain;
                case "handbrake": return MozaProtocol.DeviceHandbrake;
                // HGP/SGP share bus dev 0x1A. On a dedicated standalone pipe the
                // override above wins; this covers a future hub/base-relayed shifter.
                case "shifter":  return MozaProtocol.DeviceHPattern;
                case "ab9":      return MozaProtocol.DeviceAb9;
                case "fcs":      return MozaProtocol.DeviceMain;
                default:         return MozaProtocol.DeviceBase;
            }
        }
    }
}
