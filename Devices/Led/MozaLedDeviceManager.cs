using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using BA63Driver.Interfaces;
using BA63Driver.Mapper;
using MozaPlugin.Protocol;
using SerialDash;
using SimHub.Plugins.OutputPlugins.GraphicalDash.LedModules;
using SimHub.Plugins.OutputPlugins.GraphicalDash.PSE;

namespace MozaPlugin.Devices.Led
{
    /// <summary>
    /// Which sub-component of the wheel LED state is being invalidated. Used to tell
    /// <see cref="MozaLedDeviceManager"/> that an out-of-band write (static settings push,
    /// UI swatch click, profile apply) has clobbered the wheel's wire state for one or
    /// more LED groups so the next live <c>Display()</c> frame must re-send instead of
    /// being deduplicated against the now-stale <c>_last*</c> cache.
    /// </summary>
    [Flags]
    internal enum LedKind
    {
        None   = 0,
        Rpm    = 1 << 0,
        Button = 1 << 1,
        Knob   = 1 << 2,
        Flag   = 1 << 3,
        All    = Rpm | Button | Knob | Flag,
    }

    /// <summary>
    /// A virtual ILedDeviceManager that always reports as connected.
    /// SimHub's effects UI requires a connected device driver to enable LED configuration.
    /// This implementation captures the computed LED colors from Display() and forwards them
    /// to MOZA hardware via the plugin's serial protocol.
    /// </summary>
    internal class MozaLedDeviceManager : ILedDeviceManager
    {
        // ===== Cross-instance LED driver registry =====
        //
        // SimHub may instantiate multiple wheel device extensions (one per known wheel
        // model the user has used); each owns its own MozaLedDeviceManager. Only one is
        // ever "live" — the one whose ExpectedModelPrefix matches the currently
        // connected wheel — but the static writers (HardwareApplier, UI handlers) need
        // to invalidate the *live* one's cache without knowing which instance that is.
        // The registry plus IsLiveAnywhere() / InvalidateLiveCacheAny() give them a
        // single chokepoint that DTRT regardless of which driver is currently
        // forwarding frames.
        private static readonly List<MozaLedDeviceManager> s_instances = new List<MozaLedDeviceManager>();
        private static readonly object s_instancesLock = new object();

        // Last UTC tick at which any live (non-keepalive) wire frame went out from any
        // MozaLedDeviceManager. Used by HardwareApplier and UI handlers to gate static
        // writes — while telemetry is actively pumping, static colour writes (cmd 0x27,
        // wheel-knob-bg-color, wheel-button-color, etc.) clobber the live frame buffer
        // and the user sees the wheel revert to its stored EEPROM colours for ~1
        // keepalive interval. Skipping those writes while live is active preserves the
        // live overlay; the next ApplyWheelToHardware run after telemetry stops will
        // push the persisted static colours.
        private static long s_lastLiveSendUtcTicks;
        // Window during which static writes are suppressed after the last live send.
        // 750 ms gives headroom over the 1 s keepalive cadence — long enough that a
        // run of unchanged frames (suppressed by the change-detection cache, only the
        // keepalive fires) still keeps the gate engaged.
        internal static readonly TimeSpan LivePathActiveWindow = TimeSpan.FromMilliseconds(750);

        // Catalog-negotiation indicator: the first RPM LED pulses over the live
        // frame during the channel catalog advertisement after a telemetry Start or dashboard
        // switch, in the user-set colour (NegotiationLedColor).
        private static readonly int[] NegotiationPulseLevels = { 24, 58, 140, 221, 255, 221, 140, 58 };
        private const int NegotiationPulseStepMs = 150;
        // Display() quiet this long = no live RPM frames; the keepalive timer draws instead.
        private const double NegotiationDisplayIdleMs = 250.0;
        // Pulse level on the wire (-1 = none). Kept out of _lastLeds so the keepalive's
        // lit/hold check never sees it. Under _emitLock.
        private int _indicatorShown = -1;

        /// <summary>
        /// True if any live LED frame went out within <see cref="LivePathActiveWindow"/>.
        /// Static writers (HardwareApplier, UI handlers) check this before touching wheel
        /// LED registers — the live pipeline owns those registers while it's active.
        /// </summary>
        internal static bool IsLiveAnywhere()
        {
            long t = Interlocked.Read(ref s_lastLiveSendUtcTicks);
            if (t == 0) return false;
            return (DateTime.UtcNow - new DateTime(t, DateTimeKind.Utc)) <= LivePathActiveWindow;
        }

        /// <summary>
        /// Invalidate the live cache on every registered LED driver instance. Forces the
        /// next Display() frame to re-send instead of dedup'ing against a now-stale
        /// <c>_last*</c>. Called by every code path that writes to the same wheel wire
        /// registers as the live pipeline (static settings push, UI swatch handlers,
        /// profile apply).
        /// </summary>
        internal static void InvalidateLiveCacheAny(LedKind kind)
        {
            lock (s_instancesLock)
            {
                foreach (var inst in s_instances)
                    inst.InvalidateLiveCache(kind);
            }
        }

        /// <summary>
        /// Drive every registered driver's keepalive. Called from the plugin's LED
        /// keepalive timer — the re-feed must survive SimHub's LED pipeline going quiet,
        /// which is the whole reason it no longer rides <c>Display()</c>. Each instance
        /// re-checks <see cref="IsConnected"/>, so the model-specific drivers that aren't
        /// the attached wheel no-op. The registry snapshot is taken under the lock and
        /// released before ticking: HardwareApplier and UI handlers take the same lock,
        /// and emitting under it would couple them to the wire.
        /// </summary>
        internal static void TickKeepaliveAll()
        {
            MozaLedDeviceManager[] snapshot;
            lock (s_instancesLock)
            {
                if (s_instances.Count == 0) return;
                snapshot = s_instances.ToArray();
            }
            foreach (var inst in snapshot)
                inst.TickKeepalive();
        }

        /// <summary>
        /// Keepalive state of the live driver for the Diagnostics tab, or null when no
        /// registered driver matches the attached wheel. Ages are seconds; -1 = never.
        /// </summary>
        internal static (int HoldSec, double SrcQuietSec, double RpmFedSec, double BtnFedSec,
                         double KnobFedSec, int Skips, int KnobActiveMask, bool RpmOwned,
                         bool BtnOwned, bool HostClosed)? LiveKeepaliveSnapshot()
        {
            MozaLedDeviceManager[] snapshot;
            lock (s_instancesLock)
            {
                if (s_instances.Count == 0) return null;
                snapshot = s_instances.ToArray();
            }
            foreach (var inst in snapshot)
            {
                if (!inst.IsConnected()) continue;
                long now = DateTime.UtcNow.Ticks;
                return (HoldSeconds(MozaPlugin.Instance),
                        AgeSeconds(now, Interlocked.Read(ref inst._lastDisplayUtcTicks)),
                        AgeSeconds(now, Interlocked.Read(ref inst._rpmFedUtcTicks)),
                        AgeSeconds(now, Interlocked.Read(ref inst._btnFedUtcTicks)),
                        AgeSeconds(now, Interlocked.Read(ref inst._knobFedUtcTicks)),
                        Volatile.Read(ref inst._keepaliveSkips),
                        Volatile.Read(ref inst._lastKnobBitmask),
                        Volatile.Read(ref inst._rpmOwned),
                        Volatile.Read(ref inst._btnOwned),
                        inst._hostClosed);
            }
            return null;
        }

        /// <summary>Seconds since a UTC-ticks stamp; -1 when the stamp was never set.</summary>
        private static double AgeSeconds(long nowTicks, long stampTicks)
            => stampTicks == 0 ? -1.0 : (nowTicks - stampTicks) / (double)TimeSpan.TicksPerSecond;

        /// <summary>Milliseconds since a UTC-ticks stamp; never-set reads as elapsed.</summary>
        private static double MsSince(long stampTicks)
            => stampTicks == 0
                ? double.MaxValue
                : (DateTime.UtcNow.Ticks - stampTicks) / (double)TimeSpan.TicksPerMillisecond;

        // "dash-flag-color1".."dash-flag-color6" — built once; these were
        // interpolated per flag LED per frame on the 60 Hz Display() path.
        private static readonly string[] s_dashFlagColorCommands = BuildDashFlagColorCommands();

        private static string[] BuildDashFlagColorCommands()
        {
            var names = new string[MozaDeviceConstants.FlagLedCount];
            for (int i = 0; i < names.Length; i++) names[i] = "dash-flag-color" + (i + 1);
            return names;
        }

        private static string DashFlagColorCommand(int i)
            => i < s_dashFlagColorCommands.Length ? s_dashFlagColorCommands[i] : "dash-flag-color" + (i + 1);

        private void RegisterInstance()
        {
            lock (s_instancesLock)
            {
                if (!s_instances.Contains(this)) s_instances.Add(this);
            }
        }

        private void UnregisterInstance()
        {
            lock (s_instancesLock)
            {
                s_instances.Remove(this);
            }
        }

        private void NoteLiveSend()
        {
            Interlocked.Exchange(ref s_lastLiveSendUtcTicks, DateTime.UtcNow.Ticks);
        }

        public MozaLedDeviceManager()
        {
            RegisterInstance();
        }

        // Set by SimHub's Close(), cleared by the next Display(). SimHub calls Close()
        // every tick its LED module isn't running (device disabled, monitor-off suspend,
        // primary device missing) and later resumes Display() on this same instance, so
        // Close() pauses the keepalive rather than dropping us from the registry.
        private volatile bool _hostClosed;

        private Color[]? _lastLeds;
        private Color[]? _lastButtons;
        private readonly Color[] _lastFlagColors = new Color[MozaDeviceConstants.FlagLedCount];
        private bool _lastFlagColorsPrimed;
        private LedDeviceState _lastState = SimHubLedCompat.CreateState(
            Array.Empty<Color>(), Array.Empty<Color>(), Array.Empty<Color>(),
            Array.Empty<Color>(), Array.Empty<Color>(), Array.Empty<Color>(),
            1.0, 1.0, 1.0, 1.0);

        private Color[]? _lastKnobs;

        // Static-hold restore tracking (WheelKnobStaticTimeoutMs). _lastKnobRawColors
        // is the last incoming (post-brightness) knob frame, used purely to detect when
        // the displayed colours actually change; _lastKnobColorChangeTime stamps that
        // change; _knobStaticHoldReleased latches once we've released ownership due to a
        // static hold and stays set (suppressing re-engagement) until the colours change.
        private Color[]? _lastKnobRawColors;
        // UTC ticks (0 = never), Interlocked: written on the data thread and zeroed
        // from the UI thread (InvalidateLiveCache); a DateTime tears on x86.
        private long _lastKnobColorChangeUtcTicks;
        private bool _knobStaticHoldReleased;

        // Per-knob ownership. The generated device.json enables LogicalExtraSection for
        // every wheel with knob LEDs, so SimHub hands back a full-length encoders array
        // whether or not anything is assigned to each knob — an unassigned knob is a
        // permanent black slot, indistinguishable on one frame from an effect in its
        // "off" state. They differ over time: an effect lights, an unassigned knob never
        // does. The Individual-LEDs layer keeps alpha, so a knob it draws is owned only
        // while its slot is opaque (see Display()). The logical encoders channel is
        // alpha-blended over black, so for it only the stream can tell: it keeps arriving
        // while an effect runs and stops when the effect ends. So a knob the logical
        // channel has lit during the current stream stays owned (in active/window, its
        // "off" rendering dark); every unowned knob renders the wheel's stored
        // per-position colours (bundles TMS4EP8B, DX44K56M, RKYDB91K, BN8GNWGG,
        // CJRWG63Z). This latch is logical-channel only and clears the moment the stream
        // ends. Touched only under _emitLock.
        private int _knobStreamLitMask;
        // How long the encoders channel may go quiet before the keepalive treats the
        // stream as ended when SimHub stops calling Display() altogether — above its
        // normal frame interval.
        private const double KnobStreamEndMs = 300.0;

        // Per-component bitmask tracking (avoid redundant bitmask sends)
        private int _lastRpmBitmask = -1;
        private int _lastButtonBitmask = -1;
        private int _lastKnobBitmask = -1;

        // The RPM strip has lit since it was last handed back, so a dark frame is held
        // black rather than sent as active=0 (see RpmWireActive). Under _emitLock.
        private bool _rpmOwned;
        // Same for the buttons, which hold every slot's bit (see ButtonWireActive).
        private bool _btnOwned;

        // Set by InvalidateLiveCache when an out-of-band write repainted a section: the
        // next Display() frame for it goes out even if unchanged. The cached frame is
        // kept, so the keepalive can repaint meanwhile. 0/1 via Volatile/Interlocked.
        private int _rpmResend;
        private int _btnResend;
        private int _knobResend;
        private int _flagResend;

        // Keepalive. _lastSendUtcTicks = last "any live send" (per-model FPS throttle).
        //
        // Every stamp below is UTC ticks (0 = never) behind Interlocked, not DateTime:
        // Display() stamps the *Changed slots on SimHub's LED thread, TickKeepalive()
        // stamps the *Fed slots on the keepalive timer, and ResetCachedLedState /
        // InvalidateLiveCache zero them from the data and UI threads. A DateTime is a
        // 64-bit struct and tears on x86.
        private long _lastSendUtcTicks;
        // Unified per-section keepalive table. *FedUtcTicks = when the keepalive last
        // re-fed a section (1 Hz pacing). The firmware renders live LEDs only WHILE the
        // bitmask is fed; stop feeding and the section reverts to its stored/idle render.
        // So each section is re-fed while it is "engaged", but engaged differs by section
        // because SimHub treats the channels differently when an effect halts:
        //   • RPM / buttons — SimHub keeps sending them (black) after a halt, so "channel
        //     present" can't detect a halt. Engaged = currently lit, OR within the hold
        //     window since the content last CHANGED (_rpm/_btnChangedUtc). A steadily-
        //     black section ages out and reverts. Until then a section that has lit
        //     renders its "off" as held black (_rpmOwned / _btnOwned).
        //   • Knobs — only knobs lit during the current stream are in the mask (their "off"
        //     renders dark), the rest show stored colours. SimHub STOPS the encoder channel
        //     when the knob effect halts, so engaged = the channel is still arriving
        //     (_knobDrivenUtc, stamped every frame it is present). Display() releases 0/0
        //     the frame the channel goes missing; the keepalive does it KnobStreamEndMs
        //     after SimHub stops calling Display() at all, unless a game is active. No hold.
        private long _rpmChangedUtcTicks;
        private long _rpmFedUtcTicks;
        private long _btnChangedUtcTicks;
        private long _btnFedUtcTicks;
        private long _knobDrivenUtcTicks;
        private long _knobFedUtcTicks;
        // Last time Display() reached the send region, i.e. the last frame SimHub's LED
        // pipeline actually handed us. Diagnostics only — it tells a bug report whether
        // the source went quiet or we did.
        private long _lastDisplayUtcTicks;
        // Keepalive ticks skipped because Display() held the emit lock. Diagnostics only.
        private int _keepaliveSkips;
        // The firmware drops live-LED ownership 1000 ms after the last feed. Scheduling
        // the feed AT 1.0 s guaranteed a late arrival once Display() sampling jitter was
        // added (+98 ms observed), reverting the knob ring to stored colours ~0.7x/s.
        // Must satisfy: interval + jitter < 1000 ms.
        private const double KeepaliveIntervalSeconds = 0.75;
        // The 1000 ms ownership lapse above, as a threshold for "the feed stopped".
        private const double LiveOwnershipTimeoutMs = 1000.0;
        // Default per-section hold (seconds) when the wheel page has no explicit
        // WheelKeepaliveTimeoutSec; the Options slider overrides it. 0 = no hold.
        private const double KeepaliveHoldSeconds = 45.0;

        // ES wheel wake-up
        private bool _ledsAwake;

        // Latched while the live pipeline is standing down for a dashboard
        // upload, so the resume edge can re-arm the caches. See the upload
        // guard in Display().
        private bool _uploadPaused;

        // Serialises the two publishers: Display() on SimHub's LED thread and
        // TickKeepalive() on the keepalive timer, so the keepalive re-feeds a colour
        // array together with the bitmask of the same frame. Display() takes it; the
        // keepalive only TryEnters and skips, so SimHub's thread is never the one
        // waiting on a replay. Critical section is publish-only — no device round trip.
        private readonly object _emitLock = new object();

        /// <summary>
        /// Expected wheel model prefix for this device instance.
        /// Null = unknown (don't connect). Empty string = generic fallback (any wheel).
        /// Specific prefix (e.g. "W17") = only connect when that model is detected.
        /// </summary>
        public string? ExpectedModelPrefix { get; set; }

        public LedModuleSettings LedModuleSettings { get; set; } = null!;

        public LedDeviceState LastState => _lastState;

        private bool _wasConnected;

        // The MozaPlugin instance this driver last saw. SimHub's game-switch plugin
        // reload builds a new MozaPlugin, but this driver is owned by the device
        // extension and survives — so a reload is invisible to _wasConnected.
        private MozaPlugin? _lastPluginInstance;

        // Shared/master LED-brightness tracking. SimHub's per-device master slider is
        // LedModuleSettings.GlobalBrightnessPreset.Brightness (0..100) — the value the
        // per-channel Display() factors are all scaled by. We publish settled changes
        // to MozaPlugin.WheelLedMasterBrightness so the data thread can write the wheel
        // firmware group brightness. The first observed value is a BASELINE (never
        // written) so connecting doesn't overwrite the wheel's device-stored brightness
        // with SimHub's default; only a subsequent change engages the firmware write.
        // Changes are debounced so a slider drag doesn't spam flash-backed writes.
        private bool _masterBriSeeded;
        private int _masterBriBaseline = -1;
        private bool _masterEngaged;
        private int _masterBriRaw = -1;
        private DateTime _masterBriRawUtc = DateTime.MinValue;
        private int _masterBriPublished = -1;
        private const double MasterBrightnessDebounceMs = 350.0;

        // Per-zone firmware-brightness tracking, one slot per wheel LED group that has
        // its own 1B [G] FF register: 0 = rpm (group 0), 1 = buttons (group 1),
        // 2 = knob rings (group 3). The value comes from the EFFECTIVE factor SimHub
        // hands Display() for that zone (globalMaster/100 x zoneBalance/100), so
        // round(factor * 100) is the firmware percentage. Same discipline as the master
        // tracker above — first observation is a baseline that is never written, a zone
        // only engages once the user moves it off that baseline, and changes are
        // debounced so a drag lands one flash write rather than one per tick.
        private const int ZoneRpm = 0;
        private const int ZoneButtons = 1;
        private const int ZoneKnob = 2;
        private const int ZoneCount = 3;
        private readonly bool[] _zoneBriSeeded = new bool[ZoneCount];
        private readonly int[] _zoneBriBaseline = { -1, -1, -1 };
        private readonly bool[] _zoneEngaged = new bool[ZoneCount];
        private readonly int[] _zoneBriRaw = { -1, -1, -1 };
        private readonly DateTime[] _zoneBriRawUtc =
            { DateTime.MinValue, DateTime.MinValue, DateTime.MinValue };
        private readonly int[] _zoneBriPublished = { -1, -1, -1 };
        // Last-seen firmware LED mode per group, for the live-cache invalidation edge.
        private int _lastButtonsLedMode = int.MinValue;
        private int _lastKnobLedMode = int.MinValue;

        public event EventHandler? BeforeDisplay;
        public event EventHandler? AfterDisplay;
        public event EventHandler? OnConnect;
#pragma warning disable CS0067 // Required by ILedDeviceManager interface
        public event EventHandler? OnError;
#pragma warning restore CS0067
        public event EventHandler? OnDisconnect;

        /// <summary>
        /// Check current detection state and fire OnConnect/OnDisconnect if it changed.
        /// Called from device extension's DataUpdate() every frame.
        /// </summary>
        internal void UpdateConnectionState()
        {
            // Plugin-reload edge. SimHub swaps in a new MozaPlugin on a game switch
            // while this driver (and its device extension) lives on, and the outgoing
            // End() blanked the wheel LEDs on the still-open wire via
            // HardwareApplier.ClearLedsOnHardware. Every cache below therefore
            // describes a state the wheel no longer holds, and the change-detection
            // guards in Display() would suppress the first re-send. Detection never
            // dropped, so _wasConnected sees no edge — key off plugin identity
            // instead and treat it exactly like a reconnect. Null (the window
            // between End() and Init()) is not an edge.
            var plugin = MozaPlugin.Instance;
            if (plugin != null && !ReferenceEquals(plugin, _lastPluginInstance))
            {
                if (_lastPluginInstance != null)
                {
                    MozaLog.Debug("[AZOM] LED driver: plugin instance changed (reload) — re-arming LED caches");
                    ResetCachedLedState();
                }
                _lastPluginInstance = plugin;
            }

            bool connected = IsConnected();
            if (connected == _wasConnected) return;
            _wasConnected = connected;

            if (connected)
            {
                OnConnect?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                ResetCachedLedState();
                OnDisconnect?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// Drop every cached LED frame / bitmask / keepalive stamp so the next
        /// <c>Display()</c> re-initializes from scratch. Also clears the ES wake
        /// latch, so the <c>0x3FF</c> → <c>0</c> live-LED-mode pulse is re-issued.
        /// Called on a detection-loss edge and on a plugin-reload edge — both leave
        /// these caches describing hardware state that no longer holds.
        /// </summary>
        private void ResetCachedLedState()
        {
            _lastLeds = null;
            _lastButtons = null;
            _lastKnobs = null;
            _lastFlagColorsPrimed = false;
            _lastRpmBitmask = -1;
            _lastButtonBitmask = -1;
            _lastKnobBitmask = -1;
            _rpmOwned = false;
            _btnOwned = false;
            _lastKnobRawColors = null;
            Interlocked.Exchange(ref _lastKnobColorChangeUtcTicks, 0L);
            _knobStaticHoldReleased = false;
            _knobStreamLitMask = 0;
            Interlocked.Exchange(ref _rpmChangedUtcTicks, 0L);
            Interlocked.Exchange(ref _rpmFedUtcTicks, 0L);
            Interlocked.Exchange(ref _btnChangedUtcTicks, 0L);
            Interlocked.Exchange(ref _btnFedUtcTicks, 0L);
            Interlocked.Exchange(ref _knobDrivenUtcTicks, 0L);
            Interlocked.Exchange(ref _knobFedUtcTicks, 0L);
            Volatile.Write(ref _rpmResend, 0);
            Volatile.Write(ref _btnResend, 0);
            Volatile.Write(ref _knobResend, 0);
            Volatile.Write(ref _flagResend, 0);
            _ledsAwake = false;
            _uploadPaused = false;
            _indicatorShown = -1;
            // The lane must not replay this state to whatever wheel attaches next.
            var leds = MozaPlugin.Instance?.DeviceManager?.Leds;
            if (leds != null)
            {
                leds.Drop(LedZone.WheelRpm);
                leds.Drop(LedZone.WheelButtons);
                leds.Drop(LedZone.WheelKnobs);
            }
        }

        public bool IsConnected() => IsModelConnected(MozaPlugin.Instance, ExpectedModelPrefix);

        /// <summary>
        /// Detection-based connection verdict for a wheel device extension whose
        /// device-type resolved to <paramref name="expectedPrefix"/>. Reads only
        /// plugin detection state (set at Init/probe), so it is valid even when no
        /// virtual LED driver has been injected yet (the injected driver is created
        /// lazily in the extension's DataUpdate). The settings-control connection
        /// gate calls this directly so the tab reflects detection rather than the
        /// LED-injection lifecycle.
        /// </summary>
        internal static bool IsModelConnected(MozaPlugin? p, string? expectedPrefix)
        {
            if (expectedPrefix == null)
                return false;

            if (p == null)
                return false;

            // Generic old-protocol fallback device — matches an old wheel only
            // when it did NOT resolve a model-specific identity (a model-less
            // rim). An ES wheel resolves model "ES" from id 0x18 and is served by
            // its own model-specific device below, so the marker device steps
            // aside for it.
            if (expectedPrefix == MozaDeviceConstants.OldProtocolMarker)
                return p.IsOldWheelDetected && string.IsNullOrEmpty(p.Data.WheelModelName);

            // Any other device requires a detected wheel — new OR old protocol.
            // (ES is an identified OLD-protocol wheel with a specific prefix, so
            // a specific prefix no longer implies new-protocol.)
            if (!p.IsNewWheelDetected && !p.IsOldWheelDetected)
                return false;

            // Empty prefix = generic new-protocol fallback, matches any
            // new-protocol wheel UNLESS a model-specific device extension is
            // active for this wheel.
            if (expectedPrefix.Length == 0)
                return p.IsNewWheelDetected
                    && !p.IsModelSpecificExtensionActive(p.Data.WheelModelName);

            // Specific model — match against the detected wheel's firmware model
            // name. Works for new-protocol (0x17) wheels and old-protocol ES
            // (@ 0x18) alike.
            var modelName = p.Data.WheelModelName;
            if (string.IsNullOrEmpty(modelName))
                return false;

            return modelName.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase);
        }

        // Surfaced on the LEDs tab's connection status. ES wheels answer no serial
        // read, so fall back to the MCU UID as the base does.
        public string GetSerialNumber()
        {
            var d = MozaPlugin.Instance?.Data;
            if (d == null) return "";
            var serial = d.WheelSerialNumber;
            if (!string.IsNullOrEmpty(serial)) return MozaPlugin.ScreenId(serial);
            var uid = d.WheelMcuUid;
            return uid == null || uid.Length == 0 ? "" : MozaPlugin.ScreenId(BitConverter.ToString(uid).Replace("-", ""));
        }

        // Wheel and display MCUs run separate firmware; SimHub has one field for both.
        public string GetFirmwareVersion()
        {
            var p = MozaPlugin.Instance;
            var d = p?.Data;
            if (p == null || d == null) return "";
            var wheel = d.WheelFwVersionText;
            // Display* fields are shared with a CM2 probe, so only claim them for a
            // wheel that can have a screen.
            if (p.WheelModelInfo?.HasDisplay == false || d.DisplayDeviceType.Length < 4)
                return wheel;
            return $"{wheel} (display {d.DisplayFwVersionText})";
        }

        public object GetDriverInstance() => this;

        public void Close() { _hostClosed = true; }

        /// <summary>Drop this driver from the keepalive registry. Called by the owning
        /// extension's End(), never by SimHub (see <see cref="_hostClosed"/>).</summary>
        internal void Release() { UnregisterInstance(); }

        // Allocation-free Color[] equality. SequenceEqual allocates two
        // enumerators per call; this runs on every Display() frame.
        private static bool ColorsEqual(Color[]? a, Color[]? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        // True if any entry is non-black. Used to keep the live LED stream quiet
        // when there's nothing lit to show — re-sending all-black frames would
        // hold the wheel in live-render mode and block its firmware sleep light.
        private static bool AnyLit(Color[]? colors)
        {
            if (colors == null) return false;
            for (int i = 0; i < colors.Length; i++)
                if (colors[i].R != 0 || colors[i].G != 0 || colors[i].B != 0) return true;
            return false;
        }

        /// <summary>
        /// Mark one or more LED groups as repainted out-of-band, so the next
        /// <see cref="Display"/> frame re-sends instead of being deduplicated against
        /// the cache, and the keepalive repaints on its next tick. Callers: anything
        /// that writes to the wheel's LED registers outside the live pipeline
        /// (HardwareApplier static colour writes, UI swatch handlers, mode switches).
        ///
        /// <para>The cached frame is kept, not dropped: it is what the keepalive
        /// replays. Without it the section goes unfed until SimHub produces a new frame,
        /// so with SimHub's LED pipeline quiet the wheel would lose live ownership and
        /// fall back to its stored palette.</para>
        /// </summary>
        internal void InvalidateLiveCache(LedKind kind)
        {
            if ((kind & LedKind.Rpm) != 0)
            {
                Volatile.Write(ref _rpmResend, 1);
                Interlocked.Exchange(ref _rpmFedUtcTicks, 0L);
            }
            if ((kind & LedKind.Button) != 0)
            {
                Volatile.Write(ref _btnResend, 1);
                Interlocked.Exchange(ref _btnFedUtcTicks, 0L);
            }
            if ((kind & LedKind.Knob) != 0)
            {
                Volatile.Write(ref _knobResend, 1);
                Interlocked.Exchange(ref _knobFedUtcTicks, 0L);
                _lastKnobRawColors = null;
                Interlocked.Exchange(ref _lastKnobColorChangeUtcTicks, 0L);
                _knobStaticHoldReleased = false;
                // Per-knob ownership deliberately survives: this runs when a STATIC
                // write just repainted the rings, which is exactly when unassigned
                // knobs must not be re-claimed with black.
                // Only ResetCachedLedState (detection loss / reload) re-opens the window.
            }
            if ((kind & LedKind.Flag) != 0)
            {
                Volatile.Write(ref _flagResend, 1);
            }
        }

        /// <summary>Record an out-of-band clear on every registered driver. See
        /// <see cref="NoteCleared"/>.</summary>
        internal static void NoteClearedAny()
        {
            MozaLedDeviceManager[] snapshot;
            lock (s_instancesLock)
                snapshot = s_instances.ToArray();
            foreach (var inst in snapshot)
                inst.NoteCleared();
        }

        /// <summary>
        /// The wheel was just cleared outside the live pipeline (RPM/buttons all-off,
        /// knobs released). Make the caches describe that, so the keepalive doesn't
        /// replay the lit frame the clear removed and a lit SimHub frame re-engages
        /// through the normal change check.
        /// </summary>
        private void NoteCleared()
        {
            lock (_emitLock)
            {
                if (_lastLeds != null) _lastLeds = new Color[_lastLeds.Length];
                if (_lastRpmBitmask >= 0) _lastRpmBitmask = 0;
                _rpmOwned = false;
                if (_lastButtons != null) _lastButtons = new Color[_lastButtons.Length];
                if (_lastButtonBitmask >= 0) _lastButtonBitmask = 0;
                _btnOwned = false;
                _lastKnobs = null;
                _lastKnobBitmask = -1;
            }
        }

        public void ResetDetection() { }

        public void SerialPortCanBeScanned(object sender, SerialDashController.ScanArgs e) { }

        public IPhysicalMapper GetPhysicalMapper() => new NeutralLedsMapper();

        public ILedDriverBase? GetLedDriver() => null;

        /// <summary>
        /// SimHub &lt;= 9.11.x <c>ILedDeviceManager.Display</c>, which has no
        /// <c>overrideState</c> channel. Declared alongside the current overload so one
        /// DLL serves both host generations — the CLR binds an implicitly-implemented
        /// interface method by name and signature at type-load time, so each SimHub
        /// build picks the overload its own interface declares. Dead code on 9.12+.
        /// Drop this once 9.11.x is no longer supported (see SimHubLedCompat).
        ///
        /// <c>virtual</c> is load-bearing, not style: the CLR fills an interface slot only
        /// from a public *virtual* method (ECMA-335 II.12.2). Roslyn marks the overload
        /// matching the compile-time interface virtual automatically, but this one matches
        /// no interface we compile against, so without the keyword it stays non-virtual and
        /// 9.11.x still fails type load with the error this whole shim exists to avoid.
        /// </summary>
        public virtual void Display(
            Func<Color[]> leds,
            Func<Color[]> buttons,
            Func<Color[]> encoders,
            Func<Color[]> matrix,
            Func<Color[]> rawState,
            bool forceRefresh,
            Func<object>? extraData = null,
            double rpmBrightness = 1.0,
            double buttonsBrightness = 1.0,
            double encodersBrightness = 1.0,
            double matrixBrightness = 1.0)
            => Display(leds, buttons, encoders, matrix, rawState, SimHubLedCompat.NoOverrides,
                forceRefresh, extraData,
                rpmBrightness, buttonsBrightness, encodersBrightness, matrixBrightness);

        public void Display(
            Func<Color[]> leds,
            Func<Color[]> buttons,
            Func<Color[]> encoders,
            Func<Color[]> matrix,
            Func<Color[]> rawState,
            Func<Color[]> overrideState,
            bool forceRefresh,
            Func<object>? extraData = null,
            double rpmBrightness = 1.0,
            double buttonsBrightness = 1.0,
            double encodersBrightness = 1.0,
            double matrixBrightness = 1.0)
        {
            BeforeDisplay?.Invoke(this, EventArgs.Empty);
            _hostClosed = false;

            // Released in the finally below. Taken just before the send region so the
            // keepalive timer can't interleave its replay between a colour chunk and the
            // bitmask that lights it. See _emitLock.
            bool emitLockHeld = false;

            try
            {
                var ledColors = leds?.Invoke() ?? Array.Empty<Color>();
                var buttonColors = buttons?.Invoke() ?? Array.Empty<Color>();
                var encoderColors = encoders?.Invoke() ?? Array.Empty<Color>();
                var matrixColors = matrix?.Invoke() ?? Array.Empty<Color>();
                var rawColors = rawState?.Invoke() ?? Array.Empty<Color>();
                var overrideColors = overrideState?.Invoke() ?? Array.Empty<Color>();

                _lastState = SimHubLedCompat.CreateState(
                    ledColors, buttonColors, encoderColors, matrixColors, rawColors, overrideColors,
                    rpmBrightness, buttonsBrightness, encodersBrightness, matrixBrightness);

                var plugin = MozaPlugin.Instance;
                if (plugin == null || !plugin.Data.IsConnected)
                    return;

                // Model-match gate: only the extension whose ExpectedModelPrefix
                // matches the currently-attached wheel writes to the hardware.
                // The existing isNewWheel / isOldWheel check below only confirms
                // SOME wheel is detected, not THIS extension's wheel — so without
                // this guard a stale extension (e.g. the W17 extension after the
                // user hot-swapped to a KS) would happily push 16-RPM-shaped
                // frames at a 10-LED wheel, painting the first 10 LEDs with the
                // wrong colours and leaving stale tail-LED state on the wire.
                // Runs AFTER _lastState assignment above so SimHub's UI preview
                // for the inactive extension still reflects whatever SimHub
                // computed for it; only the hardware write is suppressed.
                if (!IsConnected())
                    return;

                // Dashboard upload standing the pipeline down: the RPM bar
                // becomes the transfer's progress meter (UploadProgressLedBar,
                // fed from the telemetry tick). Two reasons to pause rather
                // than interleave — the upload and a 60 Hz LED stream contend
                // for the same half-duplex link (the wheel processes upload
                // rounds at a few hundred B/s), and both writers would
                // otherwise fight over the group-0 frame buffer. _lastState is
                // already captured above, so SimHub's own LED preview keeps
                // updating; only the hardware writes stop.
                //
                // The gate is IsStandDownActive, NOT the raw in-flight flag: a
                // wedged upload holds that flag for minutes before its attempt
                // terminates (bundle C4KX4GKK: 6 min 17 s with no byte
                // progress), and the LEDs must not be hostage to it. See
                // UploadProgressLedBar.StallReleaseSeconds.
                //
                // On the trailing edge every cached frame describes state the
                // wheel no longer holds — the progress bar overwrote the RPM
                // buffer and the button / knob / flag groups reverted to their
                // stored palettes once their keepalives stopped — so re-arm the
                // whole cache.
                if (UploadProgressLedBar.IsStandDownActive)
                {
                    _uploadPaused = true;
                    return;
                }
                if (_uploadPaused)
                {
                    _uploadPaused = false;
                    InvalidateLiveCache(LedKind.All);
                }

                // IsConnected() above already matched this device to the connected
                // wheel, so the global detection flag tells us its protocol. ES is
                // an identified old-protocol wheel with a specific prefix, so derive
                // old/new from the flag rather than the OldProtocolMarker prefix.
                bool isOldWheel = plugin.IsOldWheelDetected;
                bool isNewWheel = !isOldWheel && plugin.IsNewWheelDetected;
                if (!isNewWheel && !isOldWheel)
                    return;

                // Track SimHub's shared/master LED-brightness slider for this (active)
                // wheel and publish settled changes to the firmware group brightness.
                // Runs before the empty-channel / throttle early-returns below so a
                // master change is caught even while the wheel sits idle.
                TrackMasterBrightness(plugin);

                // Same for the per-zone "Brightness limiter and balance" sliders — the
                // effective factors already carry the master term, so each zone's
                // firmware register gets master x balance. Also before the early-returns:
                // a Static-mode zone sends no live frames at all, and its slider must
                // still reach the register (that is the whole point of the zone push).
                if (isNewWheel)
                    TrackZoneBrightness(plugin, rpmBrightness, buttonsBrightness, encodersBrightness);

                // A group's LED mode swaps ownership between the live pipeline (mode 1 =
                // SimHub) and the firmware's static palette (0 = Off, 2 = Static). Drop the
                // live cache on every transition so the first frame after a switch back to
                // SimHub mode actually goes out instead of dedup'ing against a frame the
                // wheel stopped showing while it was rendering its palette.
                int btnLedMode = plugin.Data.WheelButtonsLedMode;
                if (btnLedMode != _lastButtonsLedMode)
                {
                    _lastButtonsLedMode = btnLedMode;
                    InvalidateLiveCache(LedKind.Button);
                }
                int knobLedMode = plugin.Data.WheelKnobLedMode;
                if (knobLedMode != _lastKnobLedMode)
                {
                    _lastKnobLedMode = knobLedMode;
                    InvalidateLiveCache(LedKind.Knob);
                }

                // Merge SimHub's two physical-index colour layers (Individual LEDs on
                // rawState, dashboard "Device LEDs override" components on overrideState)
                // over the per-segment logical channels. Physical order per device.json:
                // [telemetry 0..telemetryPhys-1][button 0..buttonPhys-1][knob 0..knobCount-1].
                //
                // Must run BEFORE the per-channel length checks below: in SimHub's
                // "Individual LEDs Exclusive" mode the logical leds/buttons/encoders
                // callbacks return Color[0], and only rawState carries effect output
                // (see LedModuleSettings.Display: `exclusive ? new Color[0] : ...`).
                // ApplyOverrides extends a short/empty dst up to `length` when any
                // raw slot in its window is non-transparent, so an empty channel
                // becomes a populated one and the per-channel processing below fires
                // off the merged array.
                //
                // rawState is merged first and overrideState on top, matching the blend
                // order in SimHub's own PhysicalMapper.GetColor.
                var modelInfo = plugin.WheelModelInfo;

                // Per-knob source info for the knob block, read before the merge below
                // erases it. The logical encoders channel arrives blended over black, so
                // only "lit" means anything there (unscaled: SimHub passes a transient 0
                // brightness during scene transitions, which must not drop lit knobs).
                // The Individual-LEDs and override layers keep alpha: a slot nothing
                // draws to is transparent, so opaque (black included) = drawn this frame.
                int knobLogicalLen = encoderColors.Length;
                int knobLogicalLitMask = LitMask(encoderColors, 0, modelInfo?.KnobCount ?? 0);
                // Same channel with alpha kept, when SimHub delivered it this frame (-1 =
                // unavailable). In Individual-LEDs Exclusive mode it sends none on purpose.
                int knobLogicalDrawnMask = knobLogicalLen > 0
                    ? LogicalKnobOpaqueMask(modelInfo?.KnobCount ?? 0) : 0;
                int knobDrawnMask = 0;
                int knobRawOffset = -1;

                if (rawColors.Length > 0 || overrideColors.Length > 0)
                {
                    int telemetryPhys = modelInfo != null
                        ? modelInfo.RpmLedCount + (modelInfo.HasFlagLeds ? MozaDeviceConstants.FlagLedCount : 0)
                        : ledColors.Length;
                    int buttonPhys = modelInfo?.ButtonLedCount ?? buttonColors.Length;
                    int knobPhys = modelInfo?.KnobCount ?? 0;
                    int knobPhysOffset = telemetryPhys + (modelInfo?.ButtonLedCount ?? 0);
                    knobRawOffset = knobPhysOffset;
                    knobDrawnMask = OpaqueMask(rawColors, knobPhysOffset, knobPhys)
                                    | OpaqueMask(overrideColors, knobPhysOffset, knobPhys);

                    if (rawColors.Length > 0)
                    {
                        ledColors = ApplyOverrides(ledColors, rawColors, 0, telemetryPhys);
                        buttonColors = ApplyOverrides(buttonColors, rawColors, telemetryPhys, buttonPhys);
                        if (knobPhys > 0)
                            encoderColors = ApplyOverrides(encoderColors, rawColors, knobPhysOffset, knobPhys);
                    }

                    if (overrideColors.Length > 0)
                    {
                        ledColors = ApplyOverrides(ledColors, overrideColors, 0, telemetryPhys);
                        buttonColors = ApplyOverrides(buttonColors, overrideColors, telemetryPhys, buttonPhys);
                        if (knobPhys > 0)
                            encoderColors = ApplyOverrides(encoderColors, overrideColors, knobPhysOffset, knobPhys);
                    }
                }

                // After the physical-layer merges: if every channel is still empty there's
                // nothing to send this frame. Each per-channel block below has its
                // own length gate too, but this avoids walking through brightness /
                // keepalive paths when SimHub is genuinely idle (game not running,
                // no individual LEDs configured).
                if (ledColors.Length == 0 && buttonColors.Length == 0 && encoderColors.Length == 0)
                {
                    // The knob stream ended with everything else: hand the ring back now.
                    if ((_lastKnobBitmask > 0 || _knobStreamLitMask != 0) && modelInfo?.KnobCount > 0)
                    {
                        Monitor.Enter(_emitLock, ref emitLockHeld);
                        ReleaseKnobStream(plugin, modelInfo.KnobCount);
                    }
                    return;
                }

                if (!_ledsAwake && isOldWheel)
                {
                    SendEsWake(plugin);
                    MozaLog.Debug("[AZOM] ES wheel LED wake-up sent");
                }

                bool anySent = false;

                // Everything below publishes wheel LED state. Hold the emit lock for the
                // whole region so the keepalive never replays a half-updated cache.
                Monitor.Enter(_emitLock, ref emitLockHeld);

                // Per-model live LED wire-rate cap (frames/sec; 0 = unlimited).
                // SimHub drives this at 60 Hz; some rims (the wireless bare-"CS")
                // can't take the RPM stream at the full radio cadence and wedge
                // their param manager. When throttled we skip this tick's LED
                // sends WITHOUT updating _lastLeds/_lastButtons/_lastKnobs, so the
                // change is re-evaluated next tick and the latest colour state
                // still goes out — just no faster than the cap. The keepalive
                // below is seconds-scale (gated on _lastSendUtcTicks) and unaffected.
                int maxLedFps = modelInfo?.MaxLedFps ?? 0;
                double sinceSendMs = MsSince(Interlocked.Read(ref _lastSendUtcTicks));
                bool ledThrottled = maxLedFps > 0 && sinceSendMs < 1000.0 / maxLedFps;

                // Wheels with flag LEDs receive a single (rpmN + 6)-LED telemetry
                // sequence from SimHub laid out as [flag 1..3][rpm 1..N][flag 4..6].
                // Pre-detection (modelInfo null) we fall back to pure RPM handling.
                bool hasFlagLeds = isNewWheel && modelInfo?.HasFlagLeds == true;
                int rpmN = modelInfo?.RpmLedCount ?? MozaDeviceConstants.RpmLedCount;
                int flagLeft = hasFlagLeds ? 3 : 0;

                Color[] rpmColors;
                if (hasFlagLeds && ledColors.Length >= flagLeft + rpmN)
                {
                    rpmColors = new Color[rpmN];
                    Array.Copy(ledColors, flagLeft, rpmColors, 0, rpmN);
                }
                else
                {
                    rpmColors = ledColors;
                }

                // Per-frame brightness from SimHub's wheel LED-brightness slider.
                // Scales the outgoing RGB rather than writing the wheel's stored
                // firmware brightness — see ScaleColorsForBrightness for why.
                // ZoneCompensated divides the firmware value back out once this zone's
                // group brightness is tracking the slider, so the register — a hardware
                // dimmer that also scales these live frames — isn't applied twice.
                rpmColors = ScaleColorsForBrightness(
                    rpmColors,
                    ZoneCompensated(rpmBrightness,
                        plugin.WheelLedAppliedBrightnessRpm, plugin.WheelLedMasterBrightness));

                int indicator = isNewWheel && rpmN > 0 ? NegotiationIndicatorLevel(plugin) : -1;

                // --- RPM LEDs ---
                bool rpmResend = Volatile.Read(ref _rpmResend) != 0;
                bool rpmChanged = rpmResend || !ColorsEqual(rpmColors, _lastLeds)
                                  || indicator != _indicatorShown;
                // forceRefresh resends only when something is lit: an all-off frame
                // is sent once via rpmChanged (lit->off) and then left quiet, so
                // forceRefresh can't re-flood the wheel with all-black frames at idle.
                bool shouldSendRpm = !ledThrottled && (rpmChanged || (forceRefresh && AnyLit(rpmColors)));

                if (shouldSendRpm)
                {
                    if (rpmResend) Volatile.Write(ref _rpmResend, 0);
                    _lastLeds = (Color[])rpmColors.Clone();
                    Interlocked.Exchange(ref _rpmChangedUtcTicks, DateTime.UtcNow.Ticks);
                    // The mask alone leaves the pulse colour lit (bundle 25ZJMM08), so the
                    // end edge rewrites LED 0's real colour.
                    bool indicatorEnded = indicator < 0 && _indicatorShown >= 0;
                    _indicatorShown = indicator;
                    var wire = WithIndicator(plugin, rpmColors, rpmN, indicator);
                    if (indicatorEnded && wire.Length < rpmN)
                    {
                        var padded = new Color[rpmN];
                        Array.Copy(wire, padded, wire.Length);
                        wire = padded;
                    }

                    int count = Math.Min(wire.Length, rpmN);

                    // Build bitmask: bit i set if LED i has any color
                    int bitmask = 0;
                    for (int i = 0; i < count; i++)
                    {
                        if (wire[i].R > 0 || wire[i].G > 0 || wire[i].B > 0)
                            bitmask |= (1 << i);
                    }

                    // New-protocol rims publish to the paced LED lane, which writes only
                    // what the wheel doesn't already show, colours before the bitmask.
                    // Bitmask: 8-byte active+window form, window = the full RPM set (the
                    // old 2-byte form left CS V2.1's first LED stuck lit). The bare "CS"
                    // also gets the old-protocol 0x41 FD DE bitmask PitHouse streams to it.
                    if (isNewWheel)
                    {
                        bool legacy = modelInfo?.UsesLegacyRpmTelemetry == true;
                        var layout = RpmLayout(plugin, count, legacy);
                        if (layout != null)
                        {
                            // Ownership follows SimHub's content, not the negotiation pulse.
                            int active = RpmWireActive(plugin, bitmask,
                                LitMask(rpmColors, 0, count) != 0, count, legacy);
                            plugin.DeviceManager.Leds.Publish(LedZone.WheelRpm, layout,
                                ToRgb(wire, count), active, (1 << rpmN) - 1,
                                forceColors: rpmResend || indicatorEnded, forceMask: rpmResend);
                            _lastRpmBitmask = active;
                        }
                        anySent = true;
                    }
                    else if (isOldWheel)
                    {
                        // ES wheels: can't set colors per-frame, just send the bitmask.
                        // Stays on the one-shot lane (same as the ES wake pulse above):
                        // an ES rim is single-display, so it needs no stream-lane
                        // protection, and lane parity keeps the wake-pulse OFF from
                        // landing after the lit bitmask and blanking the rim.
                        //
                        // A feed that lapsed past the ownership window may have dropped the
                        // rim out of telemetry mode, and only the wake pulse re-enters it —
                        // so repeat it before the next lit frame. Unverified on ES firmware:
                        // the lapse threshold is the one measured on new-protocol rims.
                        if (bitmask != 0 && MsSince(Interlocked.Read(ref _lastSendUtcTicks)) > LiveOwnershipTimeoutMs)
                        {
                            SendEsWake(plugin);
                            _lastRpmBitmask = -1;
                        }
                        if (rpmResend || bitmask != _lastRpmBitmask)
                        {
                            _lastRpmBitmask = bitmask;
                            plugin.DeviceManager.WriteSetting("wheel-old-send-telemetry", bitmask);
                            anySent = true;
                        }
                    }
                }

                // --- Flag LEDs ---
                // Wheels with 3/N/3 flag layout: SimHub indices 0..2 drive flag 1..3,
                // indices rpmN+3..rpmN+5 drive flag 4..6. Per-LED static color writes
                // with change detection keep wire traffic low.
                // Flag LEDs live on the Meter sub-device (device 0x14) per RS21 DB;
                // gate on dash detection so writes only fire once that sub-device answers.
                if (hasFlagLeds && plugin.IsDashDetected && ledColors.Length >= flagLeft + rpmN + 3)
                {
                    bool flagResend = Volatile.Read(ref _flagResend) != 0;
                    if (flagResend) Volatile.Write(ref _flagResend, 0);
                    for (int i = 0; i < MozaDeviceConstants.FlagLedCount; i++)
                    {
                        int srcIdx = i < 3 ? i : rpmN + i;  // 0,1,2, rpmN+3, rpmN+4, rpmN+5
                        var c = ledColors[srcIdx];
                        bool changed = !_lastFlagColorsPrimed || flagResend || _lastFlagColors[i] != c;
                        if (changed || (forceRefresh && (c.R | c.G | c.B) != 0))
                        {
                            _lastFlagColors[i] = c;
                            // flags ride the RPM keepalive row
                            Interlocked.Exchange(ref _rpmChangedUtcTicks, DateTime.UtcNow.Ticks);
                            plugin.DeviceManager.WriteArray(
                                DashFlagColorCommand(i),
                                new byte[] { c.R, c.G, c.B });
                            anySent = true;
                        }
                    }
                    _lastFlagColorsPrimed = true;
                }

                // --- Button LEDs (new-protocol wheels only) ---
                // Gate on WheelModelInfo being known: sending with the fallback mapping
                // before the model-name response arrives would push wrong-index state that
                // the cache then treats as current, leaving the wheel misaligned until a
                // power cycle or forced color change.
                if (isNewWheel && buttonColors.Length > 0 && modelInfo != null
                    && GroupRendersLiveFrames(btnLedMode))
                {
                    // "Default during telemetry" override: per-button flags (Data.WheelButtonDefaultDuringTelemetry)
                    // replace 'off' (0,0,0) in the incoming SimHub frame with the button's configured static color.
                    // Runs unconditionally while SimHub is feeding button colors — the frame itself IS the telemetry
                    // signal, so no extra "is telemetry running" gate is needed.
                    var defaultFlags = plugin.Data.WheelButtonDefaultDuringTelemetry;
                    var staticColors = plugin.Data.WheelButtonColors;
                    bool anyOverride = false;
                    for (int i = 0; i < defaultFlags.Length; i++)
                    {
                        if (defaultFlags[i]) { anyOverride = true; break; }
                    }
                    if (anyOverride)
                    {
                        var overridden = (Color[])buttonColors.Clone();
                        // overridden is SimHub-logical (0..ButtonLedCount-1); the static
                        // arrays are protocol-indexed (14 slots). Map logical → protocol
                        // via ButtonLedMap so a non-contiguous wheel (CS V2.1 → 0,1,3,6,8,9)
                        // reads each button's own flag/colour instead of the wrong slot.
                        var buttonMap = modelInfo.ButtonLedMap;
                        int lim = Math.Min(overridden.Length, modelInfo.ButtonLedCount);
                        // B4: read every static-colour triplet under the colour lock —
                        // UI handlers may be writing concurrently and a torn read
                        // would push a 1-frame wrong-colour to the wheel.
                        lock (plugin.Data.LedColorLock)
                        {
                            for (int i = 0; i < lim; i++)
                            {
                                int p = buttonMap != null ? buttonMap[i] : i;
                                if (p < 0 || p >= defaultFlags.Length || p >= staticColors.Length) continue;
                                if (!defaultFlags[p]) continue;
                                var c = overridden[i];
                                if (c.R != 0 || c.G != 0 || c.B != 0) continue;
                                var sc = staticColors[p];
                                overridden[i] = Color.FromArgb(sc[0], sc[1], sc[2]);
                            }
                        }
                        buttonColors = overridden;
                    }

                    // Per-frame brightness (SimHub's buttons LED-brightness
                    // slider). Applied after the default-during-telemetry
                    // override so the static fallback colours dim too.
                    buttonColors = ScaleColorsForBrightness(
                        buttonColors,
                        ZoneCompensated(buttonsBrightness,
                            plugin.WheelLedAppliedBrightnessButtons, plugin.WheelLedMasterBrightness));

                    bool btnResend = Volatile.Read(ref _btnResend) != 0;
                    bool buttonsChanged = btnResend || !ColorsEqual(buttonColors, _lastButtons);
                    bool shouldSendButtons = !ledThrottled && (buttonsChanged || (forceRefresh && AnyLit(buttonColors)));

                    if (shouldSendButtons)
                    {
                        if (btnResend) Volatile.Write(ref _btnResend, 0);
                        _lastButtons = (Color[])buttonColors.Clone();
                        Interlocked.Exchange(ref _btnChangedUtcTicks, DateTime.UtcNow.Ticks);

                        int buttonCount = Math.Min(buttonColors.Length, modelInfo.ButtonLedCount);
                        var buttonMap = modelInfo.ButtonLedMap;

                        int buttonLit = 0, buttonSlots = 0;
                        for (int i = 0; i < buttonCount; i++)
                        {
                            int bit = 1 << (buttonMap != null ? buttonMap[i] : i);
                            buttonSlots |= bit;
                            if (buttonColors[i].R > 0 || buttonColors[i].G > 0 || buttonColors[i].B > 0)
                                buttonLit |= bit;
                        }
                        int buttonBitmask = ButtonWireActive(plugin, buttonLit, buttonSlots,
                            modelInfo.ButtonLedsDimmingOnly);

                        // Window = the wheel's full button set; see WheelModelInfo.ButtonWindowMask.
                        var layout = ButtonLayout(plugin, buttonCount, buttonMap);
                        if (layout != null)
                        {
                            plugin.DeviceManager.Leds.Publish(LedZone.WheelButtons, layout,
                                ToRgb(buttonColors, buttonCount), buttonBitmask, modelInfo.ButtonWindowMask,
                                forceColors: btnResend, forceMask: btnResend);
                            _lastButtonBitmask = buttonBitmask;
                        }
                        anySent = true;
                    }
                }

                // --- Knob indicator LEDs (new-protocol wheels with knob ring LEDs) ---
                // SimHub feeds knob colors via the Extra/encoders channel (SourceRole 3).
                // Only send knob frames when at least one knob has color — sending the
                // window mask with all-black active wakes up the knob LED controller.
                //
                // The `encoderColors.Length > 0` gate is intentionally checked AFTER
                // the rawState merge above (which extends encoderColors up to
                // KnobCount when any raw slot in the knob window is non-transparent),
                // so SimHub's "Individual LEDs Exclusive" mode — which passes Color[0]
                // on the encoders callback — still drives knob LEDs through the
                // merged array.
                if (isNewWheel && modelInfo != null && modelInfo.KnobCount > 0 && encoderColors.Length > 0
                    && GroupRendersLiveFrames(knobLedMode))
                {
                    // SimHub is feeding the knob channel this frame (lit or black) — stamp
                    // it so the keepalive re-feeds while the stream runs and releases the
                    // ring once SimHub stops sending the channel.
                    Interlocked.Exchange(ref _knobDrivenUtcTicks, DateTime.UtcNow.Ticks);

                    int knobCount = modelInfo.KnobCount;
                    Color[] knobColors;
                    if (encoderColors.Length >= knobCount)
                    {
                        knobColors = new Color[knobCount];
                        Array.Copy(encoderColors, 0, knobColors, 0, knobCount);
                    }
                    else
                    {
                        knobColors = encoderColors;
                    }

                    // Per-frame brightness (SimHub's encoders/knob LED-brightness slider).
                    knobColors = ScaleColorsForBrightness(
                        knobColors,
                        ZoneCompensated(encodersBrightness,
                            plugin.WheelLedAppliedBrightnessKnob, plugin.WheelLedMasterBrightness));

                    int count = Math.Min(knobColors.Length, knobCount);
                    int knobBitmask = 0;
                    for (int i = 0; i < count; i++)
                    {
                        if (knobColors[i].R > 0 || knobColors[i].G > 0 || knobColors[i].B > 0)
                            knobBitmask |= (1 << i);
                    }

                    // Static-hold restore (WheelKnobStaticTimeoutMs): when the live knob
                    // colours stay unchanged for longer than the timeout, release telemetry
                    // ownership so the wheel shows its native per-position colours — lets a
                    // colour held a long time be ignored. 0 = off. The release stays latched
                    // (_knobStaticHoldReleased) until the colours actually change, so we
                    // don't immediately re-engage on the very next identical frame.
                    var nowUtc = DateTime.UtcNow;

                    // Owned knobs: drawn (opaque) this frame by any layer — an explicit black
                    // "off" stays dark, a transparent slot punches through at once. Without
                    // the logical channel's alpha, fall back to the knobs it has lit during
                    // this stream (see _knobStreamLitMask).
                    int knobLogicalOwned;
                    if (knobLogicalDrawnMask >= 0)
                    {
                        _knobStreamLitMask = 0;
                        knobLogicalOwned = knobLogicalDrawnMask;
                    }
                    else
                    {
                        _knobStreamLitMask |= knobLogicalLitMask;
                        knobLogicalOwned = _knobStreamLitMask;
                    }
                    int knobOwnedMask = knobLogicalOwned | knobDrawnMask;
                    LogKnobSourceDiag(rawColors, knobRawOffset, knobCount, knobLogicalLen,
                        knobLogicalLitMask, knobLogicalDrawnMask, knobDrawnMask, knobOwnedMask);

                    int knobStaticTimeoutMs = plugin.Data.WheelKnobStaticTimeoutMs;
                    if (!ColorsEqual(knobColors, _lastKnobRawColors))
                    {
                        _lastKnobRawColors = (Color[])knobColors.Clone();
                        Interlocked.Exchange(ref _lastKnobColorChangeUtcTicks, nowUtc.Ticks);
                        _knobStaticHoldReleased = false;
                    }
                    bool knobStaticTimedOut = knobStaticTimeoutMs > 0
                        && (nowUtc.Ticks - Interlocked.Read(ref _lastKnobColorChangeUtcTicks)) / TimeSpan.TicksPerMillisecond >= knobStaticTimeoutMs;

                    // Release telemetry ownership of the knobs (active_mask=0 AND
                    // window_mask=0 — exactly the form PitHouse uses; 286/286 knob writes
                    // are active=0/window=0) so the firmware renders the native per-position
                    // colours. Three independent triggers:
                    //   • "Default during telemetry" toggle + the frame is fully off.
                    //   • Static-hold timeout above.
                    //   • No knob has lit yet in this stream — driving would pin the rings dark.
                    // These knobs store a separate colour per rotation position, so the only
                    // correct "show original" is to stop driving them entirely. A non-zero
                    // window leaves telemetry owning the knobs (all-off → dark), and sending
                    // any colour overrides the per-position state — both wrong. Reset
                    // _lastKnobs/_lastKnobBitmask so the keepalive below doesn't re-claim the
                    // knobs; a returning (or changed) frame re-engages through the normal path.
                    bool releaseForOff = plugin.Data.WheelKnobDefaultDuringTelemetry && knobBitmask == 0;
                    if (releaseForOff || knobStaticTimedOut || knobOwnedMask == 0)
                    {
                        // Hand the ring back to its stored colours. Only emit the release
                        // frame (active=0/window=0) if we currently OWN the knobs; if we
                        // never claimed them the firmware is already showing static, so we
                        // just don't drive. Crucially, taking THIS branch (not the drive
                        // else-if) for every off frame — even after _lastKnobBitmask was
                        // reset to -1 by the release — is what stops the release ↔ re-drive
                        // flicker that driving every frame would otherwise cause.
                        if (_lastKnobBitmask > 0 && !ledThrottled)
                        {
                            var layout = KnobLayout(plugin, count);
                            if (layout != null)
                                plugin.DeviceManager.Leds.PublishMaskOnly(LedZone.WheelKnobs, layout, 0, 0);
                            _lastKnobBitmask = -1;
                            _lastKnobs = null;
                            anySent = true;
                        }
                        if (knobStaticTimedOut) _knobStaticHoldReleased = true;
                    }
                    else if (!_knobStaticHoldReleased)
                    {
                        // SimHub is feeding the knob channel, so drive the owned knobs every
                        // frame; the release branch above hands the ring back to its stored
                        // colours.
                        bool knobResend = Volatile.Read(ref _knobResend) != 0;
                        bool knobsChanged = knobResend || !ColorsEqual(knobColors, _lastKnobs);
                        bool shouldSendKnobs = !ledThrottled
                            && (knobsChanged || knobOwnedMask != _lastKnobBitmask || (forceRefresh && AnyLit(knobColors)));

                        if (shouldSendKnobs)
                        {
                            if (knobResend) Volatile.Write(ref _knobResend, 0);
                            // Null = first frame since the ring was handed back: every colour goes.
                            bool knobFull = knobResend || _lastKnobs == null;
                            _lastKnobs = (Color[])knobColors.Clone();

                            // The CS Pro re-renders the knob ring ONLY on a bitmask write — a
                            // colour-only frame updates the buffer but is never shown (verified
                            // across three bundles: the animation's all-black "off" carries no
                            // bitmask change, so without this it's silently dropped and the ring
                            // keeps the last lit frame). The knob layout therefore sends the mask
                            // after EVERY colour write. active = window = the OWNED knobs: an owned
                            // knob's on/off is carried by its colour (black = dark). An un-owned
                            // knob must leave the window too — clearing only its active bit renders
                            // it dark on the W17 (bundle K72KZZ44: 07/0F held knob 4 black).
                            var layout = KnobLayout(plugin, count);
                            if (layout != null)
                                plugin.DeviceManager.Leds.Publish(LedZone.WheelKnobs, layout,
                                    ToRgb(knobColors, count), knobOwnedMask, knobOwnedMask,
                                    forceColors: knobFull, forceMask: knobFull);
                            _lastKnobBitmask = knobOwnedMask;
                            anySent = true;
                        }
                    }
                }
                else if (encoderColors.Length == 0 && (_lastKnobBitmask > 0 || _knobStreamLitMask != 0) && modelInfo?.KnobCount > 0)
                {
                    // SimHub is still running the pipeline but stopped sending the knob
                    // channel: the effect ended, so hand the ring back now.
                    ReleaseKnobStream(plugin, modelInfo.KnobCount);
                    anySent = true;
                }

                // Two distinct "brightness" concepts apply to these channels:
                //
                //  1. The wheel's PERSISTENT firmware brightness setting
                //     (wheel-rpm-brightness / wheel-buttons-brightness). This is
                //     stored config — written via the plugin's UI sliders and
                //     re-applied on connect through ApplyWheelToHardware /
                //     WriteKnobRingColors. It is deliberately NOT driven per-frame:
                //     SimHub passes 0 during scene transitions / no-game states /
                //     plugin-disabled idles, and writing that into EEPROM left the
                //     LEDs dark until SimHub recovered (the "randomly went to 0"
                //     symptom that motivated removing the old per-frame setting write).
                //
                //  2. SimHub's per-frame LED-brightness sliders (rpmBrightness /
                //     buttonsBrightness / encodersBrightness Display params). These
                //     ARE honoured, but as RGB scaling on the outgoing colour frame
                //     (applied at each channel's send site above via
                //     ScaleColorsForBrightness) — the same approach the base-LED
                //     pipeline uses. A transient 0 just sends a black frame; nothing
                //     persists, so the stuck-dark bug can't recur.

                if (anySent)
                {
                    Interlocked.Exchange(ref _lastSendUtcTicks, DateTime.UtcNow.Ticks);
                    // Mark the live-path active for the cross-instance gate that
                    // suppresses static writes (HardwareApplier, UI handlers).
                    NoteLiveSend();
                }

                // The keepalive itself runs on the plugin's LED keepalive timer, not
                // here — see TickKeepalive(). Stamp the source clock so it (and the
                // Diagnostics tab) can tell a quiet SimHub from a quiet plugin.
                Interlocked.Exchange(ref _lastDisplayUtcTicks, DateTime.UtcNow.Ticks);
            }
            finally
            {
                if (emitLockHeld) Monitor.Exit(_emitLock);
                AfterDisplay?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// Unified per-section keepalive, driven by the plugin's LED keepalive timer.
        ///
        /// <para>The firmware renders live LEDs only WHILE their bitmask is fed; stop
        /// feeding and the group reverts to its stored/idle render. So re-feed each
        /// section's last frame (colour + bitmask) at ~1 Hz while it's CURRENTLY LIT
        /// (hold the lit frame indefinitely) OR within the hold window since it last
        /// CHANGED (render an "off" — owned knobs and held RPM / buttons stay in active so
        /// they go dark — for the hold, then let it revert). Keying on content (lit /
        /// recent change) rather than "SimHub is sending the channel" is what lets a
        /// steadily-black section time out: after an effect halt SimHub keeps sending black RPM/buttons but
        /// stops the knob channel, and a channel-presence key held the RPM/buttons off
        /// forever while knobs reverted. 0 = no hold. *FedUtcTicks paces each section
        /// independently.</para>
        ///
        /// <para>This deliberately does NOT ride <c>Display()</c>. SimHub owns when that
        /// runs, and when its LED pipeline goes quiet the re-feed used to stop with it —
        /// the firmware then dropped LED ownership ~1 s later and the wheel reverted to
        /// its idle effect no matter what the user's timeout said (bundle 2X7HPMMS: an
        /// 8 s stall mid-race against a 100 s setting). Every guard Display() applies
        /// above its old keepalive block is therefore re-evaluated here.</para>
        /// </summary>
        internal void TickKeepalive()
        {
            if (MozaPlugin.IsShuttingDown || _hostClosed) return;

            var plugin = MozaPlugin.Instance;
            if (plugin == null || !plugin.Data.IsConnected) return;
            // Model-match gate: only the extension whose ExpectedModelPrefix matches the
            // attached wheel may write. Without it every registered driver would re-feed.
            if (!IsConnected()) return;

            // Upload stand-down. The timer never clears _uploadPaused and never feeds
            // while it is set: on the trailing edge the progress bar has overwritten the
            // RPM frame buffer, and only Display() re-arms the caches. Staying dark until
            // it does is the safe direction.
            if (UploadProgressLedBar.IsStandDownActive || _uploadPaused) return;

            // Catalog negotiation saturates the half-duplex link, so re-feed with the
            // bitmask alone — it is what holds ownership, at a few bytes a second.
            // Going silent would let a steady frame lapse for the whole negotiation,
            // which can run for tens of seconds after a dashboard switch.
            bool bitmaskOnly = plugin.TelemetrySender?.WheelInCatalogNegotiation == true;

            bool isOldWheel = plugin.IsOldWheelDetected;
            bool isNewWheel = !isOldWheel && plugin.IsNewWheelDetected;
            if (!isNewWheel && !isOldWheel) return;

            if (isNewWheel) TickNegotiationIndicator(plugin);

            // Cheap pre-check outside the lock, so a tick with nothing due never contends
            // with SimHub's LED thread. The authoritative snapshot is retaken under the
            // lock below. Display() assigns fresh clones, so a reference read is either
            // the whole old array or the whole new one, never a torn one.
            var leds = _lastLeds;
            var buttons = _lastButtons;
            var knobs = _lastKnobs;
            if (leds == null && buttons == null && knobs == null) return;

            // Read live, not from the transition cache: a mode change while Display() is
            // quiet must still park the group.
            var modelInfo = plugin.WheelModelInfo;
            int btnLedMode = plugin.Data.WheelButtonsLedMode;
            int knobLedMode = plugin.Data.WheelKnobLedMode;

            long kaNow = DateTime.UtcNow.Ticks;
            int holdSec = HoldSeconds(plugin);
            // While a game is actively feeding telemetry, NEVER pause the keepalive —
            // the wheel must stay live for the whole session (incl. menus/pauses) and
            // only sleep once the game is closed. The lit/hold gate (which lets a
            // steadily-black section time out) applies only when no game is active.
            bool gameActive = plugin.IsGameActive;

            bool rpmLit = leds != null && AnyLit(leds);
            bool rpmHeld = SectionHeld(gameActive, kaNow, Interlocked.Read(ref _rpmChangedUtcTicks), holdSec);
            bool rpmDue = leds != null && (rpmHeld || rpmLit)
                && DueAfter(kaNow, Interlocked.Read(ref _rpmFedUtcTicks), KeepaliveIntervalSeconds);
            // A strip held black (RpmWireActive) is handed back once its hold ends.
            bool rpmRelease = leds != null && !rpmLit && !rpmHeld && Volatile.Read(ref _rpmOwned);
            // Mode predicate here too: a group in Off/Static renders its stored palette
            // and discards live frames, so re-feeding them is pure wire traffic.
            bool btnLit = buttons != null && AnyLit(buttons);
            bool btnHeld = SectionHeld(gameActive, kaNow, Interlocked.Read(ref _btnChangedUtcTicks), holdSec);
            bool btnDue = isNewWheel && buttons != null && GroupRendersLiveFrames(btnLedMode)
                && (btnLit || btnHeld)
                && DueAfter(kaNow, Interlocked.Read(ref _btnFedUtcTicks), KeepaliveIntervalSeconds);
            // Buttons held black (ButtonWireActive) are handed back once their hold ends.
            bool btnRelease = isNewWheel && buttons != null && !btnLit && !btnHeld && Volatile.Read(ref _btnOwned);
            // Knobs take neither the lit bypass nor the hold: effects punch through, so once
            // SimHub stops sending the encoders channel the ring is handed straight back to
            // its stored colours with an explicit 0/0. Display() does that itself when the
            // channel goes missing from a frame. The release here covers Display() going
            // silent altogether, which mid-game is a stalled LED pipeline, not an ended
            // effect — so while a game is active keep re-feeding instead.
            bool knobLive = isNewWheel && knobs != null && modelInfo?.KnobCount > 0
                && GroupRendersLiveFrames(knobLedMode);
            long knobDriven = Interlocked.Read(ref _knobDrivenUtcTicks);
            long knobReleaseTicks = (long)(KnobStreamEndMs * TimeSpan.TicksPerMillisecond);
            bool knobRelease = knobLive && !gameActive && knobDriven != 0 && kaNow - knobDriven >= knobReleaseTicks;
            bool knobDue = knobLive && !knobRelease
                && DueAfter(kaNow, Interlocked.Read(ref _knobFedUtcTicks), KeepaliveIntervalSeconds);
            if (!rpmDue && !rpmRelease && !btnDue && !btnRelease && !knobDue && !knobRelease) return;

            // TryEnter, never Enter: if Display() is mid-frame it is already feeding the
            // wire, so a skipped re-feed is redundant rather than lost. Blocking here
            // would put the keepalive timer in front of SimHub's LED thread.
            if (!Monitor.TryEnter(_emitLock))
            {
                Interlocked.Increment(ref _keepaliveSkips);
                return;
            }
            try
            {
                // Retake the caches now that Display() provably isn't inside its send
                // region: this pairs each colour array with the bitmask of the same
                // frame, which a read taken before the lock could not guarantee.
                leds = _lastLeds;
                buttons = _lastButtons;
                knobs = _lastKnobs;

                if (rpmRelease)
                {
                    ReleaseRpmHold(plugin);
                }
                else if (rpmDue && leds != null)
                {
                    // Read before the stamp below: an ES rim whose feed lapsed needs the
                    // wake pulse again (see the old-wheel branch in Display()).
                    bool esLapsed = isOldWheel
                        && MsSince(Interlocked.Read(ref _lastSendUtcTicks)) > LiveOwnershipTimeoutMs;
                    Interlocked.Exchange(ref _rpmFedUtcTicks, kaNow);
                    Interlocked.Exchange(ref _lastSendUtcTicks, kaNow);
                    ResendRpmFlags(plugin, leds, isNewWheel, isOldWheel, bitmaskOnly, esLapsed);
                    NoteLiveSend();
                }
                if (btnRelease)
                {
                    ReleaseButtonHold(plugin);
                }
                else if (btnDue && buttons != null)
                {
                    Interlocked.Exchange(ref _btnFedUtcTicks, kaNow);
                    Interlocked.Exchange(ref _lastSendUtcTicks, kaNow);
                    ResendButtons(plugin, buttons, bitmaskOnly);
                    NoteLiveSend();
                }
                if (knobRelease && knobs != null && modelInfo != null)
                {
                    // Same hand-back as Display()'s release branch. Re-check the stamp: a
                    // frame that landed while we waited for the lock re-engaged the zone.
                    if (DateTime.UtcNow.Ticks - Interlocked.Read(ref _knobDrivenUtcTicks) >= knobReleaseTicks)
                        ReleaseKnobStream(plugin, modelInfo.KnobCount);
                }
                else if (knobDue && knobs != null && modelInfo != null)
                {
                    Interlocked.Exchange(ref _knobFedUtcTicks, kaNow);
                    Interlocked.Exchange(ref _lastSendUtcTicks, kaNow);
                    ResendKnobs(plugin, knobs, modelInfo, bitmaskOnly);
                    NoteLiveSend();
                }
            }
            finally
            {
                Monitor.Exit(_emitLock);
            }
        }

        /// <summary>Level (0..255) of the negotiation pulse right now, or -1 when the
        /// initial catalog negotiation isn't running or the indicator is disabled.</summary>
        private static int NegotiationIndicatorLevel(MozaPlugin plugin)
        {
            if (plugin.Settings?.NegotiationLedEnabled == false) return -1;
            if (plugin.TelemetrySender?.WheelInInitialCatalogNegotiation != true) return -1;
            int step = (Environment.TickCount & int.MaxValue) / NegotiationPulseStepMs;
            return NegotiationPulseLevels[step % NegotiationPulseLevels.Length];
        }

        /// <summary>The RPM frame as sent: with <paramref name="level"/> &gt;= 0, a copy
        /// padded to <paramref name="rpmN"/> with the first LED replaced by the pulse.</summary>
        private static Color[] WithIndicator(MozaPlugin plugin, Color[] rpm, int rpmN, int level)
        {
            if (level < 0) return rpm;
            var o = new Color[Math.Max(rpm.Length, rpmN)];
            Array.Copy(rpm, o, rpm.Length);
            int packed = plugin.Settings?.NegotiationLedColor ?? 0x0000FF;
            o[0] = Color.FromArgb(PulseChannel(packed >> 16, level),
                                  PulseChannel(packed >> 8, level),
                                  PulseChannel(packed, level));
            return o;
        }

        // Scales one channel by the pulse level; a lit channel never drops to 0 so the
        // LED stays in the bitmask through the dim steps.
        private static int PulseChannel(int c, int level)
        {
            c &= 0xFF;
            return c == 0 ? 0 : Math.Max(1, c * level / 255);
        }

        /// <summary>
        /// Steps the negotiation indicator while Display() isn't feeding the RPM strip
        /// (no game, SimHub idle), over the last live frame, and puts that frame back
        /// once negotiation ends. While Display() runs, it draws the pulse itself.
        /// </summary>
        private void TickNegotiationIndicator(MozaPlugin plugin)
        {
            var modelInfo = plugin.WheelModelInfo;
            int rpmN = modelInfo?.RpmLedCount ?? 0;
            if (rpmN <= 0) return;
            int want = NegotiationIndicatorLevel(plugin);
            if (want == Volatile.Read(ref _indicatorShown)) return;
            if (MsSince(Interlocked.Read(ref _lastDisplayUtcTicks)) <= NegotiationDisplayIdleMs) return;

            if (!Monitor.TryEnter(_emitLock)) return;
            try
            {
                if (want == _indicatorShown) return;
                var layout = RpmLayout(plugin, rpmN, modelInfo!.UsesLegacyRpmTelemetry);
                if (layout == null) return;
                var wire = WithIndicator(plugin, _lastLeds ?? Array.Empty<Color>(), rpmN, want);
                int mask = RpmWireActive(plugin, LitMask(wire, 0, rpmN), false, rpmN,
                    modelInfo.UsesLegacyRpmTelemetry);
                // Full colour rewrite on the engage and release edges only.
                bool edge = _indicatorShown < 0 || want < 0;
                plugin.DeviceManager.Leds.Publish(LedZone.WheelRpm, layout, ToRgb(wire, rpmN),
                    mask, (1 << rpmN) - 1, forceColors: edge, forceMask: true);
                _indicatorShown = want;
                // The keepalive replays _lastLeds with this mask.
                _lastRpmBitmask = mask;
                Interlocked.Exchange(ref _rpmFedUtcTicks, DateTime.UtcNow.Ticks);
                NoteLiveSend();
            }
            finally
            {
                Monitor.Exit(_emitLock);
            }
        }

        // True while a section is still inside its keepalive hold window measured from
        // its last change. holdSec 0 (UI: pause immediately) or a never-changed section
        // (0 ticks) → not held.
        private static bool WithinHold(long nowTicks, long changedTicks, int holdSec)
            => holdSec > 0 && changedTicks != 0
               && (nowTicks - changedTicks) < holdSec * TimeSpan.TicksPerSecond;

        // Per-section keepalive hold in seconds: the Options slider, else the default.
        private static int HoldSeconds(MozaPlugin? plugin)
            => plugin?.Settings?.WheelKeepaliveTimeoutSec ?? (int)KeepaliveHoldSeconds;

        // A section stays live for the whole game, else for the hold since its last change.
        private static bool SectionHeld(bool gameActive, long nowTicks, long changedTicks, int holdSec)
            => gameActive || WithinHold(nowTicks, changedTicks, holdSec);

        /// <summary>
        /// RPM active mask as sent. Once SimHub has lit the strip, an all-dark frame goes
        /// out as black with every slot's bit set while the strip is held: on <c>active=0</c>
        /// the wheel played its RPM idle effect in every gap between shifts (bug report
        /// D6XPZWVK, idle effect Breathing). Outside the hold dark stays <c>active=0</c> and
        /// the strip is handed back. The bare "CS" is left alone: its old-protocol bitmask
        /// would carry the held bits too. Caller holds <see cref="_emitLock"/>.
        /// </summary>
        private int RpmWireActive(MozaPlugin plugin, int wireMask, bool contentLit, int slots, bool legacy)
        {
            if (legacy) return wireMask;
            if (contentLit) _rpmOwned = true;
            if (wireMask != 0) return wireMask;
            if (_rpmOwned && slots > 0
                && SectionHeld(plugin.IsGameActive, DateTime.UtcNow.Ticks,
                    Interlocked.Read(ref _rpmChangedUtcTicks), HoldSeconds(plugin)))
                return (1 << slots) - 1;
            _rpmOwned = false;
            return 0;
        }

        /// <summary>
        /// Button active mask as sent: every driven slot while the zone is owned, with a
        /// dark button carried as black. PitHouse holds every button bit in the older
        /// captures (KS Pro <c>0x3FF</c>, VGS <c>0xFF</c>, CS V2.1 <c>0x34B</c>); a KS Pro fed
        /// the lit subset didn't show a SimHub button wave (bug report N8K70Q3B). Past the hold a
        /// dark frame goes out as <c>active=0</c>. Dimming-only buttons ignore the colour,
        /// so they keep the lit subset. Caller holds <see cref="_emitLock"/>.
        /// </summary>
        private int ButtonWireActive(MozaPlugin plugin, int litMask, int slotMask, bool dimmingOnly)
        {
            if (dimmingOnly) return litMask;
            if (litMask != 0) _btnOwned = true;
            else if (!_btnOwned || !SectionHeld(plugin.IsGameActive, DateTime.UtcNow.Ticks,
                         Interlocked.Read(ref _btnChangedUtcTicks), HoldSeconds(plugin)))
            {
                _btnOwned = false;
                return 0;
            }
            return slotMask;
        }

        /// <summary>The hold on a dark RPM strip ended: hand it back with <c>active=0</c>.
        /// Re-checked under <see cref="_emitLock"/>, since a lit frame may have landed
        /// meanwhile; a running negotiation pulse hands it back on its own end edge.</summary>
        private void ReleaseRpmHold(MozaPlugin plugin)
        {
            var leds = _lastLeds;
            if (!_rpmOwned || _indicatorShown >= 0 || AnyLit(leds)) return;
            if (leds != null && SectionHeld(plugin.IsGameActive, DateTime.UtcNow.Ticks,
                    Interlocked.Read(ref _rpmChangedUtcTicks), HoldSeconds(plugin)))
                return;
            _rpmOwned = false;
            var modelInfo = plugin.WheelModelInfo;
            if (leds == null || modelInfo == null || _lastRpmBitmask <= 0) return;
            int rpmN = modelInfo.RpmLedCount;
            // Same slot count as Display() and the keepalive, so the lane keeps its state.
            var layout = RpmLayout(plugin, Math.Min(leds.Length, rpmN), modelInfo.UsesLegacyRpmTelemetry);
            if (layout != null)
                plugin.DeviceManager.Leds.PublishMaskOnly(LedZone.WheelRpm, layout, 0, (1 << rpmN) - 1);
            _lastRpmBitmask = 0;
        }

        /// <summary>The hold on dark buttons ended: hand them back with <c>active=0</c>.
        /// Re-checked under <see cref="_emitLock"/>, since a lit frame may have landed
        /// meanwhile.</summary>
        private void ReleaseButtonHold(MozaPlugin plugin)
        {
            var buttons = _lastButtons;
            if (!_btnOwned || AnyLit(buttons)) return;
            if (buttons != null && SectionHeld(plugin.IsGameActive, DateTime.UtcNow.Ticks,
                    Interlocked.Read(ref _btnChangedUtcTicks), HoldSeconds(plugin)))
                return;
            _btnOwned = false;
            var modelInfo = plugin.WheelModelInfo;
            if (buttons == null || modelInfo == null || _lastButtonBitmask <= 0) return;
            // Same slot count as Display() and the keepalive, so the lane keeps its state.
            var layout = ButtonLayout(plugin, Math.Min(buttons.Length, modelInfo.ButtonLedCount),
                modelInfo.ButtonLedMap);
            if (layout != null)
                plugin.DeviceManager.Leds.PublishMaskOnly(LedZone.WheelButtons, layout, 0,
                    modelInfo.ButtonWindowMask);
            _lastButtonBitmask = 0;
        }

        // True once `seconds` have elapsed since a stamp. Never-fed (0 ticks) is due.
        private static bool DueAfter(long nowTicks, long lastTicks, double seconds)
            => lastTicks == 0 || (nowTicks - lastTicks) >= (long)(seconds * TimeSpan.TicksPerSecond);

        /// <summary>Re-feed the last RPM (and flag) frame — colour + bitmask — to keep
        /// the firmware rendering it. <paramref name="leds"/> is the caller's cache
        /// snapshot, so a concurrent Display() re-assignment can't null it mid-call.
        /// <paramref name="bitmaskOnly"/> skips the colour writes (the frame buffer still
        /// holds them); <paramref name="esLapsed"/> repeats the ES wake pulse.</summary>
        private void ResendRpmFlags(MozaPlugin plugin, Color[] leds, bool isNewWheel, bool isOldWheel,
                                    bool bitmaskOnly, bool esLapsed)
        {
            var modelInfo = plugin.WheelModelInfo;
            int rpmN = modelInfo?.RpmLedCount ?? MozaDeviceConstants.RpmLedCount;
            int count = Math.Min(leds.Length, rpmN);

            if (isNewWheel)
            {
                // Publishing (not just flagging a refresh) also restores the lane's
                // state after a flush or reset dropped it.
                var wire = WithIndicator(plugin, leds, rpmN, _indicatorShown);
                count = Math.Min(wire.Length, rpmN);
                var layout = RpmLayout(plugin, count, modelInfo?.UsesLegacyRpmTelemetry == true);
                if (layout != null && _lastRpmBitmask >= 0)
                    plugin.DeviceManager.Leds.Publish(LedZone.WheelRpm, layout, ToRgb(wire, count),
                        _lastRpmBitmask, (1 << rpmN) - 1, forceColors: !bitmaskOnly, forceMask: true);

                // Flag colours stay on the one-shot lane (low-rate, change-gated, and
                // also driven by MozaDashLedDeviceManager — keep a single lane to avoid
                // a two-driver desync).
                if (!bitmaskOnly && modelInfo?.HasFlagLeds == true && plugin.IsDashDetected && _lastFlagColorsPrimed)
                    for (int i = 0; i < MozaDeviceConstants.FlagLedCount; i++)
                    {
                        var c = _lastFlagColors[i];
                        plugin.DeviceManager.WriteArray(DashFlagColorCommand(i), new byte[] { c.R, c.G, c.B });
                    }
            }
            else if (isOldWheel)
            {
                if (esLapsed && _lastRpmBitmask > 0)
                    SendEsWake(plugin);
                if (_lastRpmBitmask >= 0)
                    plugin.DeviceManager.WriteSetting("wheel-old-send-telemetry", _lastRpmBitmask);
            }
        }

        /// <summary>Re-feed the last button frame — colour + bitmask (new-protocol wheels).</summary>
        private void ResendButtons(MozaPlugin plugin, Color[] buttons, bool bitmaskOnly)
        {
            var modelInfo = plugin.WheelModelInfo;
            if (modelInfo == null) return;
            int count = Math.Min(buttons.Length, modelInfo.ButtonLedCount);
            var layout = ButtonLayout(plugin, count, modelInfo.ButtonLedMap);
            if (layout != null && _lastButtonBitmask >= 0)
                plugin.DeviceManager.Leds.Publish(LedZone.WheelButtons, layout, ToRgb(buttons, count),
                    _lastButtonBitmask, modelInfo.ButtonWindowMask, forceColors: !bitmaskOnly, forceMask: true);
        }

        /// <summary>The knob stream ended: hand the ring back to its stored colours (0/0,
        /// only if we own it) and clear the stream's ownership latch so the next stream
        /// claims only the knobs it lights. Caller holds <see cref="_emitLock"/>.</summary>
        private void ReleaseKnobStream(MozaPlugin plugin, int knobCount)
        {
            if (_lastKnobBitmask > 0)
            {
                var layout = KnobLayout(plugin, knobCount);
                if (layout != null)
                    plugin.DeviceManager.Leds.PublishMaskOnly(LedZone.WheelKnobs, layout, 0, 0);
            }
            _lastKnobBitmask = -1;
            _lastKnobs = null;
            _knobStreamLitMask = 0;
        }

        /// <summary>Re-feed the last knob frame — colour + bitmask (active = window = owned knobs, so
        /// an owned knob's black "off" renders dark instead of reverting to EEPROM).</summary>
        private void ResendKnobs(MozaPlugin plugin, Color[] knobs, WheelModelInfo modelInfo, bool bitmaskOnly)
        {
            int count = Math.Min(knobs.Length, modelInfo.KnobCount);
            var layout = KnobLayout(plugin, count);
            if (layout != null && _lastKnobBitmask >= 0)
                plugin.DeviceManager.Leds.Publish(LedZone.WheelKnobs, layout, ToRgb(knobs, count),
                    _lastKnobBitmask, _lastKnobBitmask, forceColors: !bitmaskOnly, forceMask: true);
        }

        /// <summary>ES rims enter telemetry mode on an all-on→off pulse of the old
        /// bitmask. Stamps the send clock so the lapse checks don't re-fire at once.</summary>
        private void SendEsWake(MozaPlugin plugin)
        {
            _ledsAwake = true;
            plugin.DeviceManager.WriteSetting("wheel-old-send-telemetry", 0x3FF);
            plugin.DeviceManager.WriteSetting("wheel-old-send-telemetry", 0);
            Interlocked.Exchange(ref _lastSendUtcTicks, DateTime.UtcNow.Ticks);
        }

        /// <summary>
        /// Build the 8-byte active+window LED bitmask payload:
        /// active_mask(u32 LE) + window_mask(u32 LE). This is the form PitHouse
        /// sends on every wheel captured — for the RPM strip (group 0), button
        /// matrix (group 1) and knob rings (group 3) alike. <paramref name="windowMask"/>
        /// is the set of LED indices the firmware should treat as addressable
        /// (e.g. 0x03FF = 10 RPM LEDs, 0x034B = CS V2.1's six mapped buttons);
        /// <paramref name="activeMask"/> is the lit subset.
        /// </summary>
        internal static byte[] BuildWindowedBitmaskBytes(int activeMask, int windowMask)
        {
            return new byte[] {
                (byte)(activeMask & 0xFF),
                (byte)((activeMask >> 8) & 0xFF),
                (byte)((activeMask >> 16) & 0xFF),
                (byte)((activeMask >> 24) & 0xFF),
                (byte)(windowMask & 0xFF),
                (byte)((windowMask >> 8) & 0xFF),
                (byte)((windowMask >> 16) & 0xFF),
                (byte)((windowMask >> 24) & 0xFF),
            };
        }

        /// <summary>
        /// Observe SimHub's shared/master LED-brightness slider for this wheel and
        /// publish settled changes to <see cref="MozaPlugin.WheelLedMasterBrightness"/>
        /// so the data thread can push it to the firmware group brightness. The master
        /// is <c>GlobalBrightnessPreset.Brightness</c> (0..100) — the value SimHub scales
        /// every per-channel Display() factor by, distinct from the per-frame factors
        /// (which transiently drop to 0 and must never reach EEPROM — see
        /// <see cref="ScaleColorsForBrightness"/>). The first observation seeds a baseline
        /// and is never written, so connecting leaves the wheel's device-stored brightness
        /// alone; only a later change engages the firmware write. Debounced so a drag
        /// doesn't spam flash writes. Full 0..100 is honoured (SimHub brightness-mode
        /// automation that dims to 0 is written through as chosen).
        /// </summary>
        private void TrackMasterBrightness(MozaPlugin plugin)
        {
            int cur;
            try
            {
                var preset = LedModuleSettings?.GlobalBrightnessPreset;
                if (preset == null) return;
                cur = (int)Math.Round(preset.Brightness);
            }
            catch { return; }
            if (cur < 0) cur = 0; else if (cur > 100) cur = 100;

            if (!_masterBriSeeded)
            {
                // First sample = baseline; do not write (preserve device brightness).
                _masterBriSeeded = true;
                _masterBriBaseline = cur;
                _masterBriRaw = cur;
                _masterBriPublished = cur;
                return;
            }
            // Stay silent until the user actually moves the slider off its baseline,
            // so connecting never overwrites the wheel's device-stored brightness.
            if (!_masterEngaged)
            {
                if (cur == _masterBriBaseline) return;
                _masterEngaged = true;
            }

            // Old-protocol wheels (ES/ESX): dimming is possible ONLY via the firmware
            // brightness register, and this Display() path fires in bursts at idle —
            // too sparse to time a trailing-edge settle here (that lagged the applied
            // value a whole gesture behind, issue #113). Publish the LIVE value; the
            // steady 250 ms poll timer in MozaPlugin debounces and writes it, so it
            // can't depend on Display()/DataUpdate cadence.
            if (plugin.IsOldWheelDetected)
            {
                plugin.WheelLedMasterBrightnessRaw = cur;
                return;
            }

            // New-protocol wheels: firmware group brightness is a secondary refinement
            // (per-frame colour scaling already dims live), so the debounced settled
            // publish on this thread is sufficient. DataUpdate applies it.
            var now = DateTime.UtcNow;
            if (cur != _masterBriRaw)
            {
                _masterBriRaw = cur;
                _masterBriRawUtc = now;
            }
            if (cur != _masterBriPublished
                && (now - _masterBriRawUtc).TotalMilliseconds >= MasterBrightnessDebounceMs)
            {
                _masterBriPublished = cur;
                plugin.WheelLedMasterBrightness = cur;
            }
        }

        /// <summary>
        /// Observe SimHub's per-zone "Brightness limiter and balance" sliders and publish
        /// settled changes to <see cref="MozaPlugin.WheelLedBrightnessRpm"/> /
        /// <c>…Buttons</c> / <c>…Knob</c> so the data thread can write each zone's own
        /// firmware register (<c>1B [G] FF</c>, G = 0/1/3). The factors arrive already
        /// multiplied by the global master (<c>GetEffectiveButtonsBrightness()</c> etc.),
        /// so <c>round(factor * 100)</c> is the firmware percentage for that zone and the
        /// global slider keeps working through the same path.
        ///
        /// Why this exists: before it, the per-zone sliders were consumed ONLY as
        /// per-frame RGB scaling of live colour frames, so a zone the firmware renders
        /// from its static palette (Button / Knob LED mode = Static) had no reachable
        /// dimmer at all — its slider looked dead while the live-driven RPM zone's worked.
        ///
        /// Discipline mirrors <see cref="TrackMasterBrightness"/>: the first observation
        /// per zone is a BASELINE that is never written (connecting must not overwrite the
        /// wheel's device-stored brightness), a zone stays silent until the user moves it
        /// off that baseline, and publishes are debounced so a drag costs one flash write.
        /// New-protocol wheels only — ES/ESX have a single legacy brightness register and
        /// ride <see cref="MozaPlugin.WheelLedMasterBrightnessRaw"/> instead.
        /// </summary>
        private void TrackZoneBrightness(
            MozaPlugin plugin, double rpmFactor, double buttonsFactor, double encodersFactor)
        {
            if (TrackOneZone(ZoneRpm, rpmFactor, out int rpm)) plugin.WheelLedBrightnessRpm = rpm;
            if (TrackOneZone(ZoneButtons, buttonsFactor, out int btn)) plugin.WheelLedBrightnessButtons = btn;
            if (TrackOneZone(ZoneKnob, encodersFactor, out int knob)) plugin.WheelLedBrightnessKnob = knob;
        }

        /// <summary>True (with the value to publish) when this zone's settled brightness
        /// changed. See <see cref="TrackZoneBrightness"/> for the baseline/engage rules.</summary>
        private bool TrackOneZone(int zone, double factor, out int value)
        {
            value = -1;
            if (double.IsNaN(factor) || double.IsInfinity(factor)) return false;
            int cur = (int)Math.Round(factor * 100.0);
            if (cur < 0) cur = 0; else if (cur > 100) cur = 100;

            if (!_zoneBriSeeded[zone])
            {
                _zoneBriSeeded[zone] = true;
                _zoneBriBaseline[zone] = cur;
                _zoneBriRaw[zone] = cur;
                _zoneBriPublished[zone] = cur;
                return false;
            }
            if (!_zoneEngaged[zone])
            {
                if (cur == _zoneBriBaseline[zone]) return false;
                _zoneEngaged[zone] = true;
            }

            var now = DateTime.UtcNow;
            if (cur != _zoneBriRaw[zone])
            {
                _zoneBriRaw[zone] = cur;
                _zoneBriRawUtc[zone] = now;
            }
            if (cur == _zoneBriPublished[zone]
                || (now - _zoneBriRawUtc[zone]).TotalMilliseconds < MasterBrightnessDebounceMs)
                return false;

            _zoneBriPublished[zone] = cur;
            value = cur;
            return true;
        }

        /// <summary>
        /// Per-frame factor for one zone with the firmware's own dimming divided back out.
        /// Once <see cref="TrackZoneBrightness"/> has this zone's register tracking its
        /// slider, the firmware applies that percentage to the live frame buffer AND the
        /// static palette, so applying it in software too would dim twice.
        /// <paramref name="zoneApplied"/> is what the applier actually wrote for THIS zone
        /// (-1 = never written, or the zone has no writable register on this wheel); in
        /// that case we fall back to <see cref="MasterCompensated"/> so the pre-feature
        /// master-only behaviour is preserved. Result is clamped downstream in
        /// <see cref="ScaleColorsForBrightness"/>.
        /// </summary>
        private static double ZoneCompensated(double effectiveFactor, int zoneApplied, int master)
        {
            if (zoneApplied < 0) return MasterCompensated(effectiveFactor, master);
            if (zoneApplied > 0) return effectiveFactor * 100.0 / zoneApplied;
            return effectiveFactor;
        }

        /// <summary>
        /// Does this group's firmware LED mode render the LIVE frame buffer? Modes are
        /// 0 = Off, 1 = SimHub, 2 = Static (see the wheel page's Button/Knob LED Mode
        /// selector); only mode 1 consumes the <c>19 [G]</c>/<c>1A [G]</c> live frames —
        /// in Off/Static the firmware renders its stored palette and discards them.
        ///
        /// <c>-1</c> (mode not yet read back from the wheel, the state at every cold
        /// connect) must return TRUE: treating unknown as "not SimHub" would blank
        /// button and knob LEDs for every user until the readback lands.
        /// </summary>
        private static bool GroupRendersLiveFrames(int groupMode) => groupMode != 0 && groupMode != 2;

        /// <summary>
        /// Compensate SimHub's per-frame LED-brightness factor for the wheel firmware
        /// master control. SimHub hands us <c>effective = (globalMaster/100) ×
        /// (perChannel/100)</c>. When the firmware group brightness is tracking the
        /// master (<paramref name="master"/> >= 0 — the value we pushed via
        /// <c>1B [G] FF</c>), the firmware already applies that master to these live
        /// frames, so software must apply only the per-channel term — otherwise the
        /// master dims the wheel twice. Dividing by the PUBLISHED master (not the live
        /// global) keeps software and firmware referencing the same value, so the
        /// hand-off across the debounce window is smooth. <paramref name="master"/> &lt; 0
        /// (user hasn't engaged the master) or 0 (firmware already fully dark) → apply
        /// the factor unchanged, matching the pre-feature behaviour. The result is
        /// clamped downstream in <see cref="ScaleColorsForBrightness"/>.
        /// </summary>
        private static double MasterCompensated(double effectiveFactor, int master)
        {
            if (master > 0) return effectiveFactor * 100.0 / master;
            return effectiveFactor;
        }

        /// <summary>
        /// Scale a per-frame colour array by SimHub's 0..1 LED-brightness factor
        /// (the wheel's SimHub LED-brightness sliders feed this via the
        /// rpmBrightness / buttonsBrightness / encodersBrightness Display params).
        /// Returns the source array unchanged when brightness is full (1.0 — the
        /// untouched-slider default and hot path, so no allocation), otherwise a
        /// new scaled array (SimHub's source array is never mutated).
        ///
        /// This is the per-frame RGB-scaling approach the base-LED pipeline uses
        /// (MozaBaseLedDeviceManager.ProcessStrip). It deliberately does NOT touch
        /// the wheel's persistent firmware brightness setting (wheel-rpm-brightness):
        /// SimHub passes 0 during scene transitions / no-game states, and writing
        /// that into EEPROM left the LEDs stuck dark until SimHub recovered. A
        /// transient 0 here just produces a black frame.
        ///
        /// Because the scaled result feeds both the change-detection compare
        /// (ColorsEqual against the last scaled frame) and the bitmask, dragging
        /// the slider re-sends correctly and an LED scaled to black drops out of
        /// the bitmask — matching the base pipeline's behaviour exactly.
        /// </summary>
        private static Color[] ScaleColorsForBrightness(Color[] colors, double brightness)
        {
            if (brightness < 0) brightness = 0;
            if (brightness > 1) brightness = 1;
            if (brightness >= 1.0) return colors;

            var result = new Color[colors.Length];
            for (int i = 0; i < colors.Length; i++)
            {
                var c = colors[i];
                byte r = (byte)Math.Round(c.R * brightness);
                byte g = (byte)Math.Round(c.G * brightness);
                byte b = (byte)Math.Round(c.B * brightness);
                result[i] = Color.FromArgb(r, g, b);
            }
            return result;
        }

        // ── Live LED lane layouts ──
        //
        // Colour writes are [idx, R, G, B] entries, up to 5 per frame, and the wheel frames
        // on the length byte: a chunk carries ONLY real LEDs, never padding. A trailing
        // index-0xFF filler corrupts the button-input matrix on stricter firmware (issue
        // #100: TSW on FW U-V01) and zero padding reads as "LED 0 black" (button 0
        // flicker). PitHouse emits neither.

        private static readonly string[] s_rpmMask = { "wheel-send-rpm-telemetry" };
        private static readonly string[] s_rpmLegacyMask = { "wheel-send-rpm-telemetry", "wheel-old-send-telemetry" };
        private static readonly string[] s_buttonMask = { "wheel-send-buttons-telemetry" };
        private static readonly string[] s_knobMask = { "wheel-send-knob-telemetry" };
        private static readonly LedMaskEncoding[] s_windowed = { LedMaskEncoding.ActiveWindowLe8 };
        private static readonly LedMaskEncoding[] s_windowedAndOld =
            { LedMaskEncoding.ActiveWindowLe8, LedMaskEncoding.ActiveInt };
        private const int OwnershipLapseMs = (int)LiveOwnershipTimeoutMs;
        private static readonly byte[][] s_identityIndex = BuildIdentityIndex(32);

        private static byte[][] BuildIdentityIndex(int max)
        {
            var all = new byte[max + 1][];
            for (int n = 0; n <= max; n++)
            {
                all[n] = new byte[n];
                for (int i = 0; i < n; i++) all[n][i] = (byte)i;
            }
            return all;
        }

        private static byte[] IdentityIndex(int count)
        {
            if (count < s_identityIndex.Length) return s_identityIndex[count];
            var idx = new byte[count];
            for (int i = 0; i < count; i++) idx[i] = (byte)i;
            return idx;
        }

        /// <summary>RPM zone. A dark LED rides the bitmask alone and only changed colours
        /// are written — how PitHouse drives this group (KS Pro capture: 36 colour frames
        /// against 285 bitmasks), except a held all-dark frame (<see cref="RpmWireActive"/>).
        /// The bare "CS" keeps full-set colour writes plus the old-protocol bitmask.</summary>
        internal static LedZoneLayout? RpmLayout(MozaPlugin plugin, int count, bool legacy)
            => legacy
                ? plugin.DeviceManager.BuildLedLayout("wheel-telemetry-rpm-colors", IdentityIndex(count),
                    s_rpmLegacyMask, s_windowedAndOld, offViaMask: false, maskWithColors: false, sparseColors: false, lapseMs: OwnershipLapseMs)
                : plugin.DeviceManager.BuildLedLayout("wheel-telemetry-rpm-colors", IdentityIndex(count),
                    s_rpmMask, s_windowed, offViaMask: true, maskWithColors: false, sparseColors: true, lapseMs: OwnershipLapseMs);

        /// <summary>Button zone. A dark button goes out as black; its bit is
        /// <see cref="ButtonWireActive"/>'s call.</summary>
        private static LedZoneLayout? ButtonLayout(MozaPlugin plugin, int count, int[]? map)
        {
            byte[] idx;
            if (map == null) idx = IdentityIndex(count);
            else
            {
                idx = new byte[count];
                for (int i = 0; i < count; i++) idx[i] = (byte)map[i];
            }
            return plugin.DeviceManager.BuildLedLayout("wheel-telemetry-button-colors", idx,
                s_buttonMask, s_windowed, offViaMask: false, maskWithColors: false, sparseColors: true, lapseMs: OwnershipLapseMs);
        }

        /// <summary>Knob zone: black carries "off", and the ring only re-renders on a
        /// bitmask write, so the mask follows every colour write.</summary>
        private static LedZoneLayout? KnobLayout(MozaPlugin plugin, int count)
            => plugin.DeviceManager.BuildLedLayout("wheel-telemetry-knob-colors", IdentityIndex(count),
                s_knobMask, s_windowed, offViaMask: false, maskWithColors: true, sparseColors: true, lapseMs: OwnershipLapseMs);

        /// <summary>First <paramref name="count"/> colours as 0xRRGGBB.</summary>
        internal static int[] ToRgb(Color[] colors, int count)
        {
            var rgb = new int[count];
            int n = Math.Min(count, colors.Length);
            for (int i = 0; i < n; i++)
                rgb[i] = (colors[i].R << 16) | (colors[i].G << 8) | colors[i].B;
            return rgb;
        }

        // Bit i set when colors[offset + i] is lit (any of R/G/B non-zero).
        private static int LitMask(Color[] colors, int offset, int count)
        {
            int mask = 0;
            for (int i = 0; i < count && offset + i < colors.Length; i++)
            {
                var c = colors[offset + i];
                if (c.R != 0 || c.G != 0 || c.B != 0) mask |= 1 << i;
            }
            return mask;
        }

        // Bit i set when colors[offset + i] is opaque (alpha != 0), i.e. drawn — black included.
        private static int OpaqueMask(Color[] colors, int offset, int count)
        {
            int mask = 0;
            for (int i = 0; i < count && offset + i < colors.Length; i++)
                if (colors[offset + i].A != 0) mask |= 1 << i;
            return mask;
        }

        // The encoders channel with alpha kept. SimHub's callback blends it over black,
        // but RGBLedsDriver.GetResult takes the blend colour: over Transparent a slot no
        // effect draws comes back with alpha 0 — how SimHub builds rawState. -1 when the
        // driver isn't reachable; a SimHub without this API latches it off for good.
        private bool _logicalAlphaUnavailable;
        private int LogicalKnobOpaqueMask(int knobCount)
        {
            if (_logicalAlphaUnavailable || knobCount <= 0) return -1;
            try
            {
                return LogicalKnobOpaqueMaskCore(knobCount);
            }
            catch (Exception ex)
            {
                _logicalAlphaUnavailable = true;
                MozaLog.Warn($"[AZOM] Encoders alpha unavailable, knobs fall back to the stream latch: {ex.Message}");
                return -1;
            }
        }

        // Separate, non-inlined: a missing SimHub member fails when THIS method is
        // JIT-compiled, which the caller's try/catch can then catch.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private int LogicalKnobOpaqueMaskCore(int knobCount)
        {
            var driver = LedModuleSettings?.EncodersDriver;
            if (driver == null) return -1;
            return OpaqueMask(driver.GetResult(100.0, Color.Transparent), 0, knobCount);
        }

        // Per-knob source pattern, logged once per change: T = transparent raw slot,
        // K = opaque black, L = opaque lit, - = outside rawState. Answers whether an
        // Individual-LEDs effect in its "off" phase arrives transparent or black.
        private string? _lastKnobDiagKey;
        private void LogKnobSourceDiag(Color[] rawColors, int rawOffset, int knobCount,
            int logicalLen, int logicalLit, int logicalDrawn, int drawn, int owned)
        {
            var sb = new System.Text.StringBuilder(64);
            sb.Append("raw=");
            for (int i = 0; i < knobCount; i++)
            {
                int idx = rawOffset + i;
                if (rawOffset < 0 || idx >= rawColors.Length) { sb.Append('-'); continue; }
                var c = rawColors[idx];
                sb.Append(c.A == 0 ? 'T' : (c.R | c.G | c.B) == 0 ? 'K' : 'L');
            }
            sb.Append($" logicalLen={logicalLen} logicalLit=0x{logicalLit:X2} "
                      + $"logicalDrawn={(logicalDrawn < 0 ? "n/a" : $"0x{logicalDrawn:X2}")} "
                      + $"drawn=0x{drawn:X2} owned=0x{owned:X2}");
            string key = sb.ToString();
            if (key == _lastKnobDiagKey) return;
            _lastKnobDiagKey = key;
            MozaLog.Debug($"[AZOM] Knob source {key}");
        }

        // Merge physical-layer Individual-LED overrides onto a logical-channel array.
        // A raw slot with Alpha != 0 replaces the corresponding dst slot.
        //
        // rawColors.Length is SimHub's max-end-position across Individual-LED
        // entries, not the declared physical LED count — clip to the available
        // window so short rawColors still apply overrides to the slots it covers.
        //
        // **Critical invariant for the bitmask + chunk encoder downstream:** the
        // returned array MUST have at least `length` slots, and EVERY slot in
        // [0, length) must be initialised to a deterministic value (the SimHub
        // logical-channel value from `dst` if present, otherwise Color.Black). The
        // bitmask loop in Display() iterates `i < count = Min(buttons.Length, ButtonLedCount)`,
        // so a tail slot left as default Color.Empty looks like "off" (R=G=B=0) on the
        // wire but came from uninitialised memory. The chunk encoder writes [idx, 0, 0, 0]
        // for those slots, which is correct *if* the user actually wanted them off —
        // but if their Individual-LED effect covers a window shorter than the physical
        // count (very common when an effect was authored for a lower-button-count wheel
        // like CS Pro and then loaded on KS Pro), they expected those tail slots to
        // either retain the prior frame's colours or render the effect's "off" output.
        // The current implementation silently drops them; we make the off explicit so
        // (a) the bitmask is deterministic and (b) the chunk encoder always writes a
        // full physical-count frame, never a truncated one that leaves stale LED state
        // on the wheel.
        internal static Color[] ApplyOverrides(Color[] dst, Color[] rawColors, int offset, int length)
        {
            if (length <= 0 || offset >= rawColors.Length) return dst;
            int available = Math.Min(length, rawColors.Length - offset);

            bool anyOverride = false;
            for (int i = 0; i < available; i++)
            {
                if (rawColors[offset + i].A != 0) { anyOverride = true; break; }
            }
            // Honour "nothing is driving this channel right now" — don't manufacture an
            // empty frame and wake the wheel into thinking telemetry started.
            if (!anyOverride) return dst;

            int outLen = Math.Max(dst.Length, length);
            var merged = new Color[outLen];
            Array.Copy(dst, merged, Math.Min(dst.Length, outLen));
            // **A1 fix**: fill the tail slots [dst.Length, length) with explicit black.
            // In exclusive mode dst is Color[0], so without this step the bitmask loop
            // in Display() sees default Color.Empty (alpha=0, R=G=B=0) for every slot
            // past `available` — same wire output (off) but produced from uninitialised
            // memory rather than a deliberate choice. The chunk encoder iterates `count
            // = Min(colors.Length, ButtonLedCount)`, so a short return here makes the
            // wheel never receive entries for the tail LEDs; if a previous frame had
            // lit them, the wheel retains that stale state until something drives them
            // explicitly. Color.Black writes [idx, 0, 0, 0] in the chunk (same as
            // Color.Empty would) but clears any prior live state in the wheel's frame
            // buffer.
            for (int i = dst.Length; i < length; i++)
                merged[i] = Color.Black;
            for (int i = 0; i < available; i++)
            {
                var r = rawColors[offset + i];
                if (r.A != 0) merged[i] = Color.FromArgb(r.R, r.G, r.B);
            }
            return merged;
        }
    }
}
