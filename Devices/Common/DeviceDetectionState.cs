using System.Threading;

namespace Azom.Devices
{
    /// <summary>Positively-identified passive-shifter model. <c>Unknown</c> until a
    /// probe resolves it: the standalone-USB lane resolves it from the PID at connect
    /// (instant); a base/hub-relayed shifter resolves SGP from its LED-read answer and
    /// HGP from the generic device-type identity probe.</summary>
    public enum ShifterModelKind
    {
        Unknown = 0,
        Hgp,
        Sgp,
    }

    /// <summary>
    /// Mutable detection-state bag shared by serial-reader, poll timer, UI, and
    /// telemetry threads. All fields are <c>volatile</c> or accessed via
    /// <see cref="Interlocked"/>/<see cref="Volatile"/> for cross-thread visibility.
    /// </summary>
    internal sealed class DeviceDetectionState
    {
        public volatile bool BaseDetected;
        public volatile bool DashDetected;
        public volatile bool NewWheelDetected;
        public volatile bool OldWheelDetected;
        // Latched when a detected wheel goes away (AzomPlugin.ResetWheelDetection);
        // only ResetAll clears it. Tells "removed" from "never detected" in WheelRemoved.
        public volatile bool WheelEverLost;
        public volatile bool HandbrakeDetected;
        public volatile bool PedalsDetected;
        public volatile bool HubDetected;
        public volatile bool Ab9Detected;
        // HGP (H-pattern) and SGP (sequential) are INDEPENDENT devices — a user can
        // run both at once, each on its own USB port (own PID), so they get their own
        // detection flag + owner + settings. A base/hub relay carries at most one
        // (single 0x1A bus), resolved to whichever flag by a positive probe answer
        // (SGP: LED read; HGP: device-type identity probe) — never a timeout.
        public volatile bool HgpDetected;
        public volatile bool SgpDetected;
        // MOZA FCS on its own USB port (always a dedicated pipe).
        public volatile bool FcsDetected;

        // Which MozaDeviceManager owns each routable peripheral — i.e. the pipe
        // it was detected on. Null = no opinion → callers fall back to the
        // primary manager. Pedals/handbrake can live on the base pipe OR on a
        // dedicated Universal Hub pipe (a base model with no pedal port + a hub),
        // so settings reads AND calibration writes must target the owning pipe.
        // Set (owner first, then the *Detected flag) by DeviceProber.Mark*Detected;
        // read (flag first, then owner) by HardwareApplier. Volatile for
        // cross-thread visibility between the two serial read threads and the UI.
        public volatile MozaDeviceManager? PedalsOwner;
        public volatile MozaDeviceManager? HandbrakeOwner;
        public volatile MozaDeviceManager? HgpOwner;
        public volatile MozaDeviceManager? SgpOwner;
        public volatile MozaDeviceManager? FcsOwner;

        /// <summary>Which shifter model was detected on the given pipe, so relayed
        /// shifter replies (shared <c>shifter-*</c> command names) route to the right
        /// device's settings. Unknown before the model resolves.</summary>
        public ShifterModelKind ShifterModelForOwner(MozaDeviceManager dm) =>
            ReferenceEquals(HgpOwner, dm) ? ShifterModelKind.Hgp :
            ReferenceEquals(SgpOwner, dm) ? ShifterModelKind.Sgp : ShifterModelKind.Unknown;

        // Which MozaDeviceManager owns the base (wheelbase main/motor controller)
        // — the pipe that answered the base-mcu-temp detection cascade. Normally
        // the primary pipe (base is the primary connection). After a base→hub
        // primary migration (broken base, wheel on hub) the base is detected on a
        // dedicated base-aux pipe instead, so its FFB/ambient WRITES must target
        // that pipe rather than the hub-bound primary. Null = no opinion →
        // HardwareApplier falls back to the primary manager (today's behavior).
        // Set owner-first (then BaseDetected) by DeviceProber; read flag-first by
        // HardwareApplier. Volatile for cross-thread visibility.
        public volatile MozaDeviceManager? BaseOwner;

        // Flips true on the first base-ambient-brightness response (Ultras, the only bases with a strip).
        public volatile bool BaseAmbientLedSupported;
        // Edge guard: fire the ambient probe at most once per base detect.
        public volatile bool BaseAmbientProbed;
        // Edge guard: apply+read equalizer7-10 at most once per base detect
        // (deferred until the base-fw-version reply confirms 10-band support).
        public volatile bool BaseEq10Probed;
        // Edge guard: apply+read the FFB style register at most once per base detect
        // (deferred until firmware, model and hardware code all confirm support).
        public volatile bool BaseFfbStyleProbed;
        // Edge guard: log the resolved base firmware once per base detect (three
        // probes race for the answer — see DeviceProber's base-fw-version case).
        public volatile bool BaseFwVersionLogged;
        // Retry budget for the base-fw-version burst on the 5 s poll tick, spent
        // only while the version is still unknown. The detect-time burst rides the
        // BaseAmbientProbed latch, so a base that drops all three replies would
        // otherwise stay LFE-dead for the session. Not volatile: the only
        // incrementing writer is the poll timer (via Interlocked.Increment, which
        // needs a by-ref field), and the connect/detect reset paths store 0. A
        // stale read costs at most one extra probe round, which is why no stronger
        // ordering is bought here.
        public int BaseFwVersionProbeRetries;

        public volatile bool Group3ColorsRead;
        public volatile string LastKnownWheelModel = "";
        // LastKnownWheelModel came from AzomPluginSettings.KnownWheelModels (the
        // wheel answered its MCU UID but never the model name), not a live reply.
        public volatile bool WheelModelFromUidCache;
        // The attached wheel's WheelIdentity key, "" until WheelIdentityResolver
        // settles it for this detection. Rides a persistent-wire reload, where
        // MozaData starts blank. Tail first, key last: a reader that sees the key
        // sees its tail.
        public volatile string WheelIdentityKey = "";
        // Display tail of the serial / UID the key came from ("" when neither).
        public volatile string WheelIdentityTail = "";
        // Set once the attached wheel's page work (definition, profile apply, telemetry)
        // has run for this detection — see DeviceProber.TryCompleteWheelPage. Rides a
        // reload so it runs once per detection, not once per plugin instance.
        private int _wheelPageApplied;
        public bool TryMarkWheelPageApplied() => Interlocked.CompareExchange(ref _wheelPageApplied, 1, 0) == 0;
        public bool WheelPageApplied => Volatile.Read(ref _wheelPageApplied) != 0;
        // The device number that page work ran for; a binding change that moves the
        // attached wheel elsewhere re-detects it (WheelDeviceBindings.Reconcile).
        private int _wheelPageNumber;
        public int WheelPageNumber
        {
            get => Volatile.Read(ref _wheelPageNumber);
            set => Volatile.Write(ref _wheelPageNumber, value);
        }
        // Wheel bus address the prober locked (0 = never locked). MozaDeviceManager's
        // _wheelDeviceId is per-instance and defaults to 0x17, but the detected flags
        // above ride this bag across a persistent-wire plugin reload — so the id has
        // to ride with them, or the reload's fresh manager silently addresses every
        // "wheel" command at 0x17 (dead LEDs on ES, which locks 0x13).
        public volatile byte LastKnownWheelDeviceId;
        // Interlocked: PollStatus increments it, the UI thread (connection toggle)
        // and Init reset it.
        private int _wheelPollMisses;
        public int WheelPollMisses => Volatile.Read(ref _wheelPollMisses);
        public int IncrementWheelPollMisses() => Interlocked.Increment(ref _wheelPollMisses);
        public void ResetWheelPollMisses() => Interlocked.Exchange(ref _wheelPollMisses, 0);

        // Bridged-dash liveness (0x14 replies on the primary pipe); same pattern as the wheel.
        private int _dashPollMisses;
        public int DashPollMisses => Volatile.Read(ref _dashPollMisses);
        public int IncrementDashPollMisses() => Interlocked.Increment(ref _dashPollMisses);
        public void ResetDashPollMisses() => Interlocked.Exchange(ref _dashPollMisses, 0);

        // Flips true when a wheel on a new-protocol-only id (0x17/0x15) ends up
        // classified old-protocol — a current-generation wheel answering like a
        // legacy one, which points at outdated firmware. Drives the
        // firmware-update banner (StatusHintKind.WheelFirmwareOutdated).
        public volatile bool NewWheelActingOldProtocol;
        // Model name behind the advisory once a valid group-0x07 reply names it
        // (e.g. "W13"). Empty until then; the banner falls back to generic wording.
        public volatile string NewWheelActingOldModel = "";

        // Bit g set => wheel LED group g present. Accessed via Interlocked.
        private int _wheelLedGroupMask;

        public int WheelLedGroupMask => Volatile.Read(ref _wheelLedGroupMask);

        public bool IsWheelLedGroupPresent(int group)
        {
            if (group < 2 || group > 4) return false;
            return (Volatile.Read(ref _wheelLedGroupMask) & (1 << group)) != 0;
        }

        /// <summary>
        /// Atomically set bit <paramref name="group"/>. Returns true if the bit
        /// transitioned 0→1 (caller may want to log the detection edge).
        /// </summary>
        public bool TrySetWheelLedGroupPresent(int group)
        {
            int bit = 1 << group;
            int prev;
            do
            {
                prev = _wheelLedGroupMask;
                if ((prev & bit) != 0) return false;
            } while (Interlocked.CompareExchange(ref _wheelLedGroupMask, prev | bit, prev) != prev);
            return true;
        }

        public void ResetWheelLedGroupMask() => Interlocked.Exchange(ref _wheelLedGroupMask, 0);

        /// <summary>A wheel was detected and is gone now. False for a rim the plugin
        /// never detected, so one it can't see never reads as removed.</summary>
        public bool WheelRemoved => WheelEverLost && !NewWheelDetected && !OldWheelDetected;

        /// <summary>
        /// Clear all device-detection flags. Called on plugin reload teardown so
        /// a load → unload → reload doesn't carry over stale detected state.
        /// </summary>
        public void ResetAll()
        {
            // Also picks up BaseFwVersionLogged / BaseFwVersionProbeRetries, which
            // this method used to leave latched across a reload.
            ResetBase();
            ResetWheel();
            WheelEverLost = false;
            HandbrakeDetected = false;
            PedalsDetected = false;
            HubDetected = false;
            Ab9Detected = false;
            HgpDetected = false;
            SgpDetected = false;
            FcsDetected = false;
            ClearOwners();
        }

        /// <summary>
        /// Drop the per-pipe owner refs but keep the *Detected flags. The owners
        /// are per-plugin-instance managers that End() disposes, so a bag carried
        /// across a persistent-wire reload must not hand them to the next
        /// instance; the next Mark*Detected re-points a null owner.
        /// </summary>
        public void ClearOwners()
        {
            PedalsOwner = null;
            HandbrakeOwner = null;
            HgpOwner = null;
            SgpOwner = null;
            FcsOwner = null;
            BaseOwner = null;
        }

        /// <summary>
        /// Drop detection AND ownership of every routable peripheral (pedals,
        /// handbrake, HGP, SGP) owned by <paramref name="dm"/>. Call when that pipe
        /// goes away or now reaches a different device, so the peripheral
        /// re-detects on whichever pipe answers next — Mark*Detected only claims
        /// ownership while the flag is clear or the owner null. A null
        /// <paramref name="dm"/> drops the flags no pipe has claimed yet (e.g. ones
        /// carried across a persistent-wire reload).
        /// </summary>
        public void ClearPeripheralsOwnedBy(MozaDeviceManager? dm)
        {
            if (ReferenceEquals(PedalsOwner, dm))
            {
                PedalsDetected = false;
                PedalsOwner = null;
            }
            if (ReferenceEquals(HandbrakeOwner, dm))
            {
                HandbrakeDetected = false;
                HandbrakeOwner = null;
            }
            if (ReferenceEquals(HgpOwner, dm))
            {
                HgpDetected = false;
                HgpOwner = null;
            }
            if (ReferenceEquals(SgpOwner, dm))
            {
                SgpDetected = false;
                SgpOwner = null;
            }
            if (ReferenceEquals(FcsOwner, dm))
            {
                FcsDetected = false;
                FcsOwner = null;
            }
        }

        /// <summary>
        /// Clear wheel-scoped flags for hot-swap recovery. Preserves
        /// base/hub/handbrake/pedals state.
        /// </summary>
        public void ResetWheel()
        {
            NewWheelDetected = false;
            OldWheelDetected = false;
            DashDetected = false;
            ResetDashPollMisses();
            ResetWheelLedGroupMask();
            Group3ColorsRead = false;
            ResetWheelPollMisses();
            LastKnownWheelModel = "";
            WheelModelFromUidCache = false;
            WheelIdentityKey = "";
            WheelIdentityTail = "";
            Interlocked.Exchange(ref _wheelPageApplied, 0);
            WheelPageNumber = 0;
            LastKnownWheelDeviceId = 0;
            NewWheelActingOldProtocol = false;
            NewWheelActingOldModel = "";
        }

        /// <summary>
        /// Clear the base-detection latches so the prober re-runs the wheelbase
        /// detect cascade and re-issues its identity probes.
        /// <para>
        /// MUST be paired with <see cref="MozaData.ClearBaseIdentity"/>: DeviceProber
        /// gates the base identity reads (incl. <c>base-mcu-uid</c>) on BOTH
        /// <see cref="BaseDetected"/> and <see cref="BaseAmbientProbed"/>, so clearing
        /// the identity without clearing both latches leaves it blank for the rest of
        /// the session — which empties the SDK <c>DeviceCatalog</c> and makes every
        /// device-scoped CoAP URI answer 4.04.
        /// </para>
        /// <para>
        /// <see cref="BaseOwner"/> is deliberately NOT cleared here: ownership is
        /// pipe-specific, so each caller decides whether the pipe that dropped was
        /// the owning one.
        /// </para>
        /// </summary>
        public void ResetBase()
        {
            BaseDetected = false;
            BaseAmbientLedSupported = false;
            BaseAmbientProbed = false;
            BaseEq10Probed = false;
            BaseFfbStyleProbed = false;
            BaseFwVersionLogged = false;
            BaseFwVersionProbeRetries = 0;
        }
    }
}
