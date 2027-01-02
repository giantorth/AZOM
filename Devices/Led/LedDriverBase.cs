using System;
using System.Collections.Generic;
using System.Drawing;
using BA63Driver.Interfaces;
using BA63Driver.Mapper;
using SerialDash;
using SimHub.Plugins.OutputPlugins.GraphicalDash.LedModules;
using SimHub.Plugins.OutputPlugins.GraphicalDash.PSE;

namespace Azom.Devices.Led
{
    /// <summary>One <see cref="ILedDeviceManager.Display"/> call's colour channels and
    /// brightness factors, already read.</summary>
    internal readonly struct LedFrame
    {
        public readonly Color[] Leds, Buttons, Encoders, Matrix, Raw, Override;
        public readonly double RpmBrightness, ButtonsBrightness, EncodersBrightness, MatrixBrightness;
        /// <summary>SimHub asks for a resend even of an unchanged frame.</summary>
        public readonly bool ForceRefresh;

        public LedFrame(Color[] leds, Color[] buttons, Color[] encoders, Color[] matrix, Color[] raw, Color[] over,
            bool forceRefresh,
            double rpmBrightness, double buttonsBrightness, double encodersBrightness, double matrixBrightness)
        {
            Leds = leds; Buttons = buttons; Encoders = encoders; Matrix = matrix; Raw = raw; Override = over;
            ForceRefresh = forceRefresh;
            RpmBrightness = rpmBrightness; ButtonsBrightness = buttonsBrightness;
            EncodersBrightness = encodersBrightness; MatrixBrightness = matrixBrightness;
        }
    }

    /// <summary>
    /// Base of the plugin's virtual <see cref="ILedDeviceManager"/>s — the wheel
    /// (<see cref="MozaLedDeviceManager"/>), the CM2/CM1 rim
    /// (<see cref="MozaDashLedDeviceManager"/>) and the mask strips
    /// (<see cref="MozaMaskLedDeviceManager"/>: wheelbase ambient, FCS): SimHub's
    /// LED-module contract, the per-frame channel read into <see cref="LastState"/>, the
    /// detection and plugin-reload edges, and the one registry the plugin's LED
    /// keepalive timer drives (<see cref="TickKeepaliveAll"/>).
    /// </summary>
    internal abstract class LedDriverBase : ILedDeviceManager
    {
        private static readonly List<LedDriverBase> s_drivers = new List<LedDriverBase>();
        private static readonly object s_driversLock = new object();

        private LedDeviceState _lastState = SimHubLedCompat.CreateState(
            Array.Empty<Color>(), Array.Empty<Color>(), Array.Empty<Color>(),
            Array.Empty<Color>(), Array.Empty<Color>(), Array.Empty<Color>(),
            1.0, 1.0, 1.0, 1.0);

        private bool _wasConnected;

        // The AzomPlugin instance last seen. SimHub's game-switch plugin reload builds a
        // new AzomPlugin while this driver (owned by the device extension) lives on, so a
        // reload is invisible to the detection edge.
        private AzomPlugin? _lastPluginInstance;

        protected LedDriverBase()
        {
            lock (s_driversLock) s_drivers.Add(this);
        }

        /// <summary>Drop this driver from the keepalive registry. Called by the owning
        /// extension's End(), never by SimHub (see <see cref="HostClosed"/>).</summary>
        internal void Release()
        {
            lock (s_driversLock) s_drivers.Remove(this);
        }

        /// <summary>Every registered driver of type <typeparamref name="T"/>, oldest first.</summary>
        internal static T[] Drivers<T>() where T : LedDriverBase
        {
            lock (s_driversLock)
            {
                var list = new List<T>(s_drivers.Count);
                foreach (var d in s_drivers)
                    if (d is T t) list.Add(t);
                return list.ToArray();
            }
        }

        /// <summary>The most recently registered driver of type <typeparamref name="T"/>, or null.</summary>
        internal static T? Newest<T>() where T : LedDriverBase
        {
            lock (s_driversLock)
            {
                for (int i = s_drivers.Count - 1; i >= 0; i--)
                    if (s_drivers[i] is T t) return t;
                return null;
            }
        }

        /// <summary>Drive every registered driver's keepalive. Called from the plugin's
        /// LED keepalive timer, so the re-feed survives SimHub's LED pipeline going quiet.</summary>
        internal static void TickKeepaliveAll()
        {
            foreach (var d in Drivers<LedDriverBase>())
            {
                try { d.TickKeepalive(); }
                catch (Exception ex) { MozaLog.Warn($"[AZOM] {d.GetType().Name} keepalive tick failed: {ex.Message}"); }
            }
        }

        // ── Subclass surface ──

        /// <summary>Drive the hardware from one frame. <see cref="LastState"/> is already set.</summary>
        protected abstract void Render(in LedFrame frame);

        /// <summary>Re-feed the last frame when due; see the subclasses' rules.</summary>
        internal abstract void TickKeepalive();

        /// <summary>Drop every cached frame, latch and keepalive stamp: detection loss
        /// and plugin reload leave them describing state the device no longer holds.</summary>
        protected abstract void ResetCachedLedState();

        public abstract bool IsConnected();
        public abstract string GetSerialNumber();
        public abstract string GetFirmwareVersion();

        // ── ILedDeviceManager ──

        public LedModuleSettings LedModuleSettings { get; set; } = null!;

        public LedDeviceState LastState => _lastState;

        public event EventHandler? BeforeDisplay;
        public event EventHandler? AfterDisplay;
        public event EventHandler? OnConnect;
#pragma warning disable CS0067 // Required by ILedDeviceManager interface
        public event EventHandler? OnError;
#pragma warning restore CS0067
        public event EventHandler? OnDisconnect;

        public object GetDriverInstance() => this;

        /// <summary>Set by SimHub's <see cref="Close"/>, cleared by the next Display().
        /// SimHub calls Close() every tick its LED module isn't running (device
        /// disabled, monitor-off suspend, primary device missing) and later resumes
        /// Display() on this same instance, so Close() pauses the keepalive rather than
        /// dropping the driver from the registry.</summary>
        protected volatile bool HostClosed;

        public void Close() { HostClosed = true; }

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
            HostClosed = false;
            try
            {
                var frame = new LedFrame(
                    leds?.Invoke() ?? Array.Empty<Color>(),
                    buttons?.Invoke() ?? Array.Empty<Color>(),
                    encoders?.Invoke() ?? Array.Empty<Color>(),
                    matrix?.Invoke() ?? Array.Empty<Color>(),
                    rawState?.Invoke() ?? Array.Empty<Color>(),
                    overrideState?.Invoke() ?? Array.Empty<Color>(),
                    forceRefresh,
                    rpmBrightness, buttonsBrightness, encodersBrightness, matrixBrightness);
                // SimHub's own LED preview reads this whether or not a hardware write
                // follows.
                _lastState = SimHubLedCompat.CreateState(
                    frame.Leds, frame.Buttons, frame.Encoders, frame.Matrix, frame.Raw, frame.Override,
                    rpmBrightness, buttonsBrightness, encodersBrightness, matrixBrightness);
                Render(frame);
            }
            finally
            {
                AfterDisplay?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// Fire OnConnect/OnDisconnect on a detection change, and treat a plugin reload
        /// like a reconnect: the outgoing End() cleared the LEDs on the still-open wire,
        /// so every cache describes a state the device no longer holds and the change
        /// checks would suppress the first re-send. Null (the window between End() and
        /// Init()) is not an edge. Called from the device extension's DataUpdate() every
        /// frame.
        /// </summary>
        internal void UpdateConnectionState()
        {
            var plugin = AzomPlugin.Instance;
            if (plugin != null && !ReferenceEquals(plugin, _lastPluginInstance))
            {
                if (_lastPluginInstance != null)
                {
                    MozaLog.Debug($"[AZOM] {GetType().Name}: plugin instance changed (reload) — re-arming LED caches");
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
    }
}
