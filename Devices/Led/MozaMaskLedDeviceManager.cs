using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using BA63Driver.Interfaces;
using BA63Driver.Mapper;
using SerialDash;
using SimHub.Plugins.OutputPlugins.GraphicalDash.LedModules;
using SimHub.Plugins.OutputPlugins.GraphicalDash.PSE;
using Azom.Protocol;

namespace Azom.Devices.Led
{
    /// <summary>
    /// Virtual ILedDeviceManager for devices whose live LEDs are one or more strips of
    /// per-LED <c>[idx, R, G, B]</c> colour chunks plus a lit bitmask, written through the
    /// pipe's <see cref="LedFrameScheduler"/>: the wheelbase ambient strips and the FCS
    /// button LEDs. Subclasses supply the source channel, strip geometry, wire layout
    /// and gates.
    ///
    /// Bitmask keepalive from the plugin's LED timer at the wheel's cadence
    /// (<see cref="MozaLedDeviceManager.KeepaliveIntervalSeconds"/>; survives SimHub's
    /// LED pipeline going quiet). Idle handoff: when SimHub stops feeding colours (game
    /// exit delivers an empty array) one release mask goes out, then the driver stays
    /// quiet so the firmware's standby animation resumes.
    /// </summary>
    internal abstract class MozaMaskLedDeviceManager : LedDriverBase
    {

        // Per-strip last published bitmask; -1 = nothing published yet.
        private readonly int[] _lastBitmask;

        // Whether we last sent live colours. Read by the keepalive timer, written on
        // SimHub's LED thread.
        private volatile bool _wasActive;

        // Latched while standing down for a dashboard upload.
        private volatile bool _uploadPaused;

        // UTC ticks (0 = never) behind Interlocked.
        private long _lastSendUtcTicks;
        private long _lastLitUtcTicks;
        private const double KeepaliveIntervalSeconds = MozaLedDeviceManager.KeepaliveIntervalSeconds;
        // Default hold past the last lit bit when the page has no explicit
        // WheelKeepaliveTimeoutSec, matching the wheel and dash drivers.
        private const int KeepaliveHoldSeconds = 45;

        // Serialises Display() and TickKeepalive() so a replayed bitmask can't land
        // between a strip's colour chunks and the new bitmask that lights them.
        private readonly object _emitLock = new object();

        protected MozaMaskLedDeviceManager(int maxStrips)
        {
            _lastBitmask = new int[maxStrips];
            for (int i = 0; i < maxStrips; i++) _lastBitmask[i] = -1;
        }

        // ── Subclass surface ──

        /// <summary>Number of strips and LEDs per strip right now.</summary>
        protected abstract int StripCount { get; }
        protected abstract int LedsPerStrip { get; }
        protected abstract LedZone StripZone(int strip);
        /// <summary>Wire layout of a strip on <paramref name="dm"/>, or null if unknown.</summary>
        protected abstract LedZoneLayout? StripLayout(MozaDeviceManager dm, int strip, int ledsPerStrip);
        /// <summary>Pipe the strips are written to (null = not available).</summary>
        protected abstract MozaDeviceManager? Pipe(AzomPlugin plugin);
        /// <summary>Whether live frames may go out now (link up, device in live mode).</summary>
        protected abstract bool LaneReady(AzomPlugin plugin);

        /// <summary>SimHub channel that carries this device's colours.</summary>
        protected virtual Color[] SourceColors(Color[] leds, Color[] buttons) => leds;
        protected virtual double SourceBrightness(double rpmBrightness, double buttonsBrightness) => rpmBrightness;
        /// <summary>SimHub's brightness for this device, every frame it is attached and even
        /// when no colours go out: the firmware renders its own effects at it too.</summary>
        protected virtual void PublishBrightness(AzomPlugin plugin, double rpmBrightness) { }
        /// <summary>Window (ownership) mask published with the lit mask while driving.</summary>
        protected virtual int DriveWindow(int strip) => 0;
        /// <summary>Whether a dashboard upload on the wheelbase link stands this driver down.</summary>
        protected virtual bool HonorsUploadStandDown => true;


        protected override void ResetCachedLedState()
        {
            lock (_emitLock)
            {
                var plugin = AzomPlugin.Instance;
                var leds = plugin != null ? Pipe(plugin)?.Leds : null;
                for (int s = 0; s < _lastBitmask.Length; s++)
                {
                    _lastBitmask[s] = -1;
                    leds?.Drop(StripZone(s));
                }
                _wasActive = false;
                _uploadPaused = false;
                Interlocked.Exchange(ref _lastSendUtcTicks, 0L);
                Interlocked.Exchange(ref _lastLitUtcTicks, 0L);
            }
        }










        protected override void Render(in LedFrame frame)
        {
            bool emitLockHeld = false;

            try
            {
                var ledColors = frame.Leds;
                var buttonColors = frame.Buttons;
                var rawColors = frame.Raw;
                var overrideColors = frame.Override;
                double rpmBrightness = frame.RpmBrightness, buttonsBrightness = frame.ButtonsBrightness;

                int strips = StripCount;
                int ledsPerStrip = LedsPerStrip;
                int totalLeds = ledsPerStrip * strips;

                // Merge SimHub's physical-index colour layers (Individual LEDs on
                // rawState, dashboard "Device LEDs override" on overrideState) over
                // the source channel — raw first, then override on top.
                var colors = SourceColors(ledColors, buttonColors);
                if (rawColors.Length > 0)
                    colors = MozaLedDeviceManager.ApplyOverrides(colors, rawColors, 0, totalLeds);
                if (overrideColors.Length > 0)
                    colors = MozaLedDeviceManager.ApplyOverrides(colors, overrideColors, 0, totalLeds);

                var plugin = AzomPlugin.Instance;
                if (plugin == null || !LaneReady(plugin)) return;
                PublishBrightness(plugin, rpmBrightness);
                var dm = Pipe(plugin);
                if (dm == null) return;

                // Dashboard upload standing the pipeline down. On resume, drop the
                // change detection: the firmware reclaimed the strips once the 1 Hz
                // keepalive stopped, so an unchanged frame must still be re-sent.
                if (HonorsUploadStandDown && UploadProgressLedBar.IsStandDownActive)
                {
                    _uploadPaused = true;
                    return;
                }
                Monitor.Enter(_emitLock, ref emitLockHeld);

                if (_uploadPaused)
                {
                    _uploadPaused = false;
                    for (int s = 0; s < _lastBitmask.Length; s++)
                    {
                        _lastBitmask[s] = -1;
                        dm.Leds.Invalidate(StripZone(s));
                    }
                    Interlocked.Exchange(ref _lastSendUtcTicks, 0L);
                    _wasActive = false;
                }

                // No colours this frame — one release on the active→idle transition,
                // then quiet so the firmware's standby animation resumes.
                if (colors.Length == 0)
                {
                    if (_wasActive)
                    {
                        for (int s = 0; s < strips; s++)
                        {
                            ReleaseStrip(dm, s, ledsPerStrip);
                            _lastBitmask[s] = 0;
                        }
                        _wasActive = false;
                    }
                    return;
                }

                _wasActive = true;

                double brightness = SourceBrightness(rpmBrightness, buttonsBrightness);
                if (brightness < 0) brightness = 0;
                if (brightness > 1) brightness = 1;

                // A bitmask goes out here only on change; the unchanged refresh is the
                // keepalive timer's job.
                bool sent = false, lit = false;
                for (int s = 0; s < strips; s++)
                {
                    sent |= ProcessStrip(dm, colors, brightness, s, s * ledsPerStrip, ledsPerStrip);
                    lit |= _lastBitmask[s] > 0;
                }
                long nowTicks = DateTime.UtcNow.Ticks;
                if (sent)
                    Interlocked.Exchange(ref _lastSendUtcTicks, nowTicks);
                if (lit)
                    Interlocked.Exchange(ref _lastLitUtcTicks, nowTicks);
            }
            finally
            {
                if (emitLockHeld) Monitor.Exit(_emitLock);
            }
        }

        /// <summary>
        /// Re-send each strip's last bitmask from the LED keepalive timer: while
        /// a game is active, while a strip is lit, or within the hold since the last lit
        /// bit; otherwise the firmware takes the strips back. Nothing after the release.
        /// </summary>
        internal override void TickKeepalive()
        {
            if (AzomPlugin.IsShuttingDown || HostClosed) return;

            var plugin = AzomPlugin.Instance;
            if (plugin == null || !LaneReady(plugin)) return;
            if (!IsConnected()) return;
            if ((HonorsUploadStandDown && UploadProgressLedBar.IsStandDownActive) || _uploadPaused) return;
            if (!_wasActive) return;
            var dm = Pipe(plugin);
            if (dm == null) return;

            long nowTicks = DateTime.UtcNow.Ticks;
            if (!DueAfter(nowTicks, Interlocked.Read(ref _lastSendUtcTicks), KeepaliveIntervalSeconds)) return;

            bool any = false, lit = false;
            for (int s = 0; s < _lastBitmask.Length; s++)
            {
                any |= _lastBitmask[s] >= 0;
                lit |= _lastBitmask[s] > 0;
            }
            if (!any) return;
            int holdSec = plugin.Settings?.WheelKeepaliveTimeoutSec ?? KeepaliveHoldSeconds;
            if (!plugin.IsGameActive && !lit
                && !WithinHold(nowTicks, Interlocked.Read(ref _lastLitUtcTicks), holdSec))
                return;

            if (!Monitor.TryEnter(_emitLock)) return;
            try
            {
                if (!_wasActive) return;
                // Bitmask only. A no-op if the lane lost the strip; Display()
                // republishes it on its next frame.
                for (int s = 0; s < _lastBitmask.Length; s++)
                    if (_lastBitmask[s] >= 0) dm.Leds.RequestRefresh(StripZone(s), colors: false);
                Interlocked.Exchange(ref _lastSendUtcTicks, nowTicks);
            }
            finally
            {
                Monitor.Exit(_emitLock);
            }
        }

        private static bool WithinHold(long nowTicks, long stampTicks, int holdSec)
            => holdSec > 0 && stampTicks != 0
               && (nowTicks - stampTicks) < holdSec * TimeSpan.TicksPerSecond;

        private static bool DueAfter(long nowTicks, long lastTicks, double seconds)
            => lastTicks == 0 || (nowTicks - lastTicks) >= (long)(seconds * TimeSpan.TicksPerSecond);

        // Returns true if this strip's bitmask changed, so the caller can advance the
        // shared keepalive clock.
        private bool ProcessStrip(MozaDeviceManager dm, Color[] colors, double brightness,
            int strip, int sourceOffset, int ledsPerStrip)
        {
            // Pad with black so the bitmask + chunk shape is always strip-complete.
            var stripColors = new Color[ledsPerStrip];
            int available = Math.Max(0, Math.Min(ledsPerStrip, colors.Length - sourceOffset));
            for (int i = 0; i < available; i++)
            {
                var c = colors[sourceOffset + i];
                stripColors[i] = Color.FromArgb(
                    (byte)Math.Round(c.R * brightness),
                    (byte)Math.Round(c.G * brightness),
                    (byte)Math.Round(c.B * brightness));
            }

            // Bit N set = LED N is non-black.
            int bitmask = 0;
            for (int i = 0; i < ledsPerStrip; i++)
            {
                var c = stripColors[i];
                if (c.R > 0 || c.G > 0 || c.B > 0)
                    bitmask |= (1 << i);
            }

            bool bitmaskChanged = bitmask != _lastBitmask[strip];
            var layout = StripLayout(dm, strip, ledsPerStrip);
            if (layout != null)
                dm.Leds.Publish(StripZone(strip), layout,
                    MozaLedDeviceManager.ToRgb(stripColors, ledsPerStrip), bitmask, DriveWindow(strip));
            _lastBitmask[strip] = bitmask;
            return bitmaskChanged;
        }

        // Hand a strip back to the firmware: bitmask 0 (and window 0), no colour write.
        private void ReleaseStrip(MozaDeviceManager dm, int strip, int ledsPerStrip)
        {
            var layout = StripLayout(dm, strip, ledsPerStrip);
            if (layout != null)
                dm.Leds.PublishMaskOnly(StripZone(strip), layout, 0, 0);
        }
    }
}
