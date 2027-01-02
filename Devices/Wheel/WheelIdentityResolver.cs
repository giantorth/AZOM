using System;
using System.Collections.Generic;
using System.Threading;

namespace Azom.Devices
{
    /// <summary>
    /// Settles the attached wheel's <see cref="WheelIdentity"/> once per detection: its
    /// serial when it reports a usable one, else the serial last seen with its MCU UID,
    /// else the UID, else <see cref="WheelIdentity.None"/>. Kept in
    /// <see cref="DeviceDetectionState.WheelIdentityKey"/>, so a persistent-wire reload
    /// keeps it. Fed by the primary pipe's prober and the 250 ms retry tick.
    /// </summary>
    internal sealed class WheelIdentityResolver
    {
        // Counted from the first tick that sees the wheel unsettled. Serial and UID are
        // read at detection, so a healthy wheel answers both well inside it.
        private static readonly long SettleDeadlineTicks = TimeSpan.FromSeconds(3).Ticks;

        private readonly AzomPlugin _plugin;
        private readonly MozaData _data;
        private readonly DeviceDetectionState _detection;
        private readonly object _gate = new object();
        // UTC ticks; 0 = not armed. Interlocked: retry tick and detection reset.
        private long _deadlineTicks;

        internal WheelIdentityResolver(AzomPlugin plugin, MozaData data, DeviceDetectionState detection)
        {
            _plugin = plugin;
            _data = data;
            _detection = detection;
        }

        /// <summary>Wheel detection was reset: the next wheel gets a fresh deadline.</summary>
        internal void Reset() => Interlocked.Exchange(ref _deadlineTicks, 0);

        /// <summary>250 ms retry tick: arms the deadline, then settles on what answered.</summary>
        internal void Tick()
        {
            if (!_detection.NewWheelDetected && !_detection.OldWheelDetected)
            {
                Reset();
                return;
            }
            if (_detection.WheelIdentityKey.Length != 0) return;

            long now = DateTime.UtcNow.Ticks;
            long deadline = Interlocked.Read(ref _deadlineTicks);
            if (deadline == 0)
            {
                Interlocked.CompareExchange(ref _deadlineTicks, now + SettleDeadlineTicks, 0);
                TrySettle(final: false);
                return;
            }
            TrySettle(final: now >= deadline);
        }

        internal void OnModelResolved() => TrySettle(final: false);

        /// <summary>A wheel (or ES module) MCU UID reply.</summary>
        internal void OnUidReply()
        {
            TrySettle(final: false);
            RememberForUid();
        }

        /// <summary>
        /// A wheel-serial-a/-b reply from the locked wheel. Settles an unsettled wheel.
        /// On one settled from its serial, a complete and different serial is another
        /// rim of the same model (a swap the detach log didn't catch): with multiple
        /// wheels per model that resets detection so the rim lands on its own device;
        /// otherwise every rim of the model shares one, so only the identity is corrected.
        /// </summary>
        internal void OnSerialReply()
        {
            var settled = _detection.WheelIdentityKey;
            if (settled.Length == 0)
            {
                TrySettle(final: false);
                RememberForUid();
                return;
            }
            if (!WheelIdentity.IsSerial(settled) || !_data.WheelSerialComplete) return;
            var serial = _data.WheelSerialNumber;
            var key = WheelIdentity.SerialKey(serial);
            if (key == null || key == settled) return;

            if (_plugin.Settings?.MultipleWheelsPerModel == true)
            {
                _plugin.ResetWheelDetection(
                    $"Wheel serial changed to {MozaLog.RedactId(serial.Trim())} — hot-swap detected");
                return;
            }
            lock (_gate)
            {
                if (_detection.WheelIdentityKey != settled) return;
                _detection.WheelIdentityTail = WheelIdentity.SerialTail(serial);
                _detection.WheelIdentityKey = key;
            }
            MozaLog.Info($"[AZOM] Wheel identity changed: serial {MozaLog.RedactId(serial.Trim())}");
            _plugin.HardwareApplier?.OnWheelIdentitySettled();
        }

        private void TrySettle(bool final)
        {
            if (!_detection.NewWheelDetected && !_detection.OldWheelDetected) return;

            string key, tail, source;
            lock (_gate)
            {
                if (_detection.WheelIdentityKey.Length != 0) return;

                var serialKey = _data.WheelSerialComplete ? WheelIdentity.SerialKey(_data.WheelSerialNumber) : null;
                if (serialKey != null)
                {
                    key = serialKey;
                    tail = WheelIdentity.SerialTail(_data.WheelSerialNumber);
                    source = "serial " + MozaLog.RedactId(_data.WheelSerialNumber.Trim());
                }
                else if (_data.IsFsr1DisplayWheel)
                {
                    key = WheelIdentity.None;
                    tail = "";
                    source = "none (FSR V1 reports no serial or MCU UID)";
                }
                else if (WheelIdentity.UidHash(_data.WheelMcuUid) is string uidHash
                         && (final || _data.WheelSerialComplete))
                {
                    // The serial answered unusable, or never answered in time.
                    var known = _plugin.Settings?.KnownWheelIdentities;
                    if (known != null && known.TryGetValue(uidHash, out var remembered)
                        && WheelIdentity.IsSerial(remembered))
                    {
                        key = remembered;
                        tail = "";
                        source = "serial last seen with MCU UID " + MozaLog.RedactBytesHex(_data.WheelMcuUid);
                    }
                    else
                    {
                        key = WheelIdentity.UidKey(_data.WheelMcuUid)!;
                        tail = WheelIdentity.UidTail(_data.WheelMcuUid);
                        source = "MCU UID " + MozaLog.RedactBytesHex(_data.WheelMcuUid);
                    }
                }
                else if (final)
                {
                    key = WheelIdentity.None;
                    tail = "";
                    source = "none (no usable serial or MCU UID)";
                }
                else
                {
                    return;
                }

                _detection.WheelIdentityTail = tail;
                _detection.WheelIdentityKey = key;
            }

            MozaLog.Info($"[AZOM] Wheel identity settled: {source}");
            _plugin.HardwareApplier?.OnWheelIdentitySettled();
            RememberForUid();
            // With wheels told apart, the page waited on this.
            _plugin.DeviceProber?.RequestWheelPage();
        }

        /// <summary>Record the serial identity against the wheel's MCU UID, so a later
        /// detection whose serial read fails lands on the same identity. Only while
        /// multiple wheels per model is on.</summary>
        private void RememberForUid()
        {
            var settings = _plugin.Settings;
            if (settings == null || !settings.MultipleWheelsPerModel) return;
            var key = _detection.WheelIdentityKey;
            if (!WheelIdentity.IsSerial(key)) return;
            var uidHash = WheelIdentity.UidHash(_data.WheelMcuUid);
            if (uidHash == null) return;

            var known = settings.KnownWheelIdentities;
            if (known != null && known.TryGetValue(uidHash, out var prev) && prev == key) return;
            var next = known != null
                ? new Dictionary<string, string>(known, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            next[uidHash] = key;
            settings.KnownWheelIdentities = next;
            _plugin.PersistSettings();
        }
    }
}
