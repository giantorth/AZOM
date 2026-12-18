using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

namespace Azom
{
    /// <summary>
    /// Thin wrapper over <c>SimHub.Logging.Current</c> that mirrors every
    /// emitted line into an in-process ring buffer for the Diagnostics tab's
    /// export bundle. The wrapper is the single source of truth for [AZOM]
    /// log lines, so the export never has to read SimHub's rolling files
    /// (which buffer to disk and use varying paths/extensions per build).
    /// All call sites in the plugin should use this class instead of
    /// <c>SimHub.Logging.Current</c> directly.
    /// </summary>
    public static class MozaLog
    {
        // Gates the per-frame Debug lines (the WIRE session-chunk diag and the
        // firmware-debug echo on the serial read thread, the FSR1 gap resolve on
        // the display tick) — each pays caller string interpolation + a ring
        // insert under the global lock at frame rate. Everything else logs
        // unconditionally. Default OFF so steady-state frame traffic can't evict
        // the connect/handshake history from the ring; the wire trace carries the
        // same bytes into the same bundle. AzomPluginSettings.VerboseWireDebugLog
        // turns it back on. Applies before settings load too, so a slow cold start
        // doesn't log frames the user never asked for.
        public static volatile bool WireDebugEnabled = false;

        // Cap covers many sessions of dense [AZOM] traffic. Older lines drop
        // silently; the export pulls a chronological snapshot on demand.
        private const int MaxLines = 5000;

        private static readonly LinkedList<string> _lines = new LinkedList<string>();
        private static readonly object _gate = new object();

        public static void Info(string message)
        {
            SimHubLog.Write(SimHubLog.Info, message);
            Record("INFO", message);
        }

        public static void Debug(string message)
        {
            SimHubLog.Write(SimHubLog.Debug, message);
            Record("DEBUG", message);
        }

        /// <summary>
        /// Debug line that goes to SimHub's log but NOT the ring buffer. For
        /// high-rate output that is already captured elsewhere in the bundle
        /// (the firmware-debug echo has its own ring in <c>FirmwareDebugLog</c>
        /// plus the wire trace) — mirroring it here evicted everything else.
        /// </summary>
        public static void DebugNoRing(string message)
        {
            SimHubLog.Write(SimHubLog.Debug, message);
        }

        // Repeat-suppression state for DebugIfChanged, keyed per call site.
        private static readonly Dictionary<string, KeyValuePair<string, DateTime>> _lastByKey =
            new Dictionary<string, KeyValuePair<string, DateTime>>();
        private static readonly object _repeatGate = new object();
        // A suppressed line is re-emitted this often even when unchanged, so a
        // bundle pulled hours in still shows the current state.
        private const double RepeatRefreshMinutes = 5.0;

        /// <summary>
        /// Debug line emitted only when <paramref name="message"/> differs from the
        /// last one logged under <paramref name="key"/> (or once every
        /// <see cref="RepeatRefreshMinutes"/> minutes regardless). For steady-state
        /// poll output: the 5 s reconnect tick emitted five identical lines per tick,
        /// which filled the entire 5 000-line ring in ~40 minutes and pushed the
        /// connect/handshake history out of every bug report. Callers that run on
        /// more than one pipe must fold the pipe label into the key.
        /// </summary>
        public static void DebugIfChanged(string key, string message) =>
            DebugIfChanged(key, message, message);

        /// <summary>
        /// <see cref="DebugIfChanged(string, string)"/> that compares
        /// <paramref name="state"/> instead of the logged line, for lines that
        /// carry a per-call value (e.g. a duration) which must not defeat the
        /// suppression.
        /// </summary>
        public static void DebugIfChanged(string key, string state, string message)
        {
            if (ShouldEmit(key, state)) Debug(message);
        }

        /// <summary>Error-level <see cref="DebugIfChanged(string, string)"/>, for
        /// catch blocks on per-frame paths.</summary>
        public static void ErrorIfChanged(string key, string message)
        {
            if (ShouldEmit(key, message)) Error(message);
        }

        private static bool ShouldEmit(string key, string state)
        {
            if (string.IsNullOrEmpty(key)) return true;
            var now = DateTime.UtcNow;
            lock (_repeatGate)
            {
                if (_lastByKey.TryGetValue(key, out var prev)
                    && prev.Key == state
                    && (now - prev.Value).TotalMinutes < RepeatRefreshMinutes)
                    return false;
                _lastByKey[key] = new KeyValuePair<string, DateTime>(state, now);
            }
            return true;
        }

        public static void Warn(string message)
        {
            SimHubLog.Write(SimHubLog.Warn, message);
            Record("WARN", message);
        }

        public static void Error(string message)
        {
            SimHubLog.Write(SimHubLog.Error, message);
            Record("ERROR", message);
        }

        /// <summary>
        /// <c>SimHub.Logging.Current</c>, bound by name. It is a log4net <c>ILog</c>, and
        /// SimHub 9.13.12 moved log4net from 2.0.15 to 3.6: a direct call bakes one log4net
        /// version into our IL, and each SimHub's binding redirect stops at its own, so the
        /// other SimHub can't load it. Keep log4net out of the project references.
        /// </summary>
        private sealed class SimHubLog
        {
            internal const int Info = 0, Debug = 1, Warn = 2, Error = 3;

            // ILog.Info/Debug/Warn/Error(object), indexed by level.
            private static readonly MethodInfo[]? s_methods;
            private static volatile Func<object>? s_current;
            private static volatile SimHubLog? s_bound;

            private readonly object _logger;
            private readonly Action<object>[] _write;

            static SimHubLog()
            {
                try
                {
                    var current = typeof(SimHub.Logging).GetProperty("Current", BindingFlags.Public | BindingFlags.Static);
                    var getter = current?.GetGetMethod();
                    if (current == null || getter == null)
                        throw new MissingMemberException("SimHub.Logging", "Current");
                    var ilog = current.PropertyType;
                    var arg = new[] { typeof(object) };
                    var methods = new[]
                    {
                        ilog.GetMethod("Info", arg),
                        ilog.GetMethod("Debug", arg),
                        ilog.GetMethod("Warn", arg),
                        ilog.GetMethod("Error", arg),
                    };
                    if (Array.IndexOf(methods, null) >= 0)
                        throw new MissingMethodException($"{ilog.FullName} lacks Info/Debug/Warn/Error(object)");
                    s_methods = methods;
                    s_current = (Func<object>)Delegate.CreateDelegate(typeof(Func<object>), getter);
                }
                catch (Exception e)
                {
                    Disable(e);
                }
            }

            private SimHubLog(object logger)
            {
                _logger = logger;
                _write = new Action<object>[s_methods!.Length];
                for (int i = 0; i < _write.Length; i++)
                    _write[i] = (Action<object>)Delegate.CreateDelegate(typeof(Action<object>), logger, s_methods[i]);
            }

            internal static void Write(int level, string message)
            {
                var current = s_current;
                if (current == null) return;
                try
                {
                    var logger = current();
                    if (logger == null) return;
                    var bound = s_bound;
                    // Rebinds only if SimHub replaces its logger (Logging.Reset).
                    if (bound == null || !ReferenceEquals(bound._logger, logger))
                    {
                        try { bound = new SimHubLog(logger); }
                        catch (Exception e) { Disable(e); return; }
                        s_bound = bound;
                    }
                    bound._write[level](message);
                }
                catch { }
            }

            private static void Disable(Exception e)
            {
                s_current = null;
                Record("ERROR", $"[AZOM] SimHub log unavailable: {e.GetType().Name}: {e.Message}");
            }
        }

        private static void Record(string level, string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            // Invariant: the ':' separator and the calendar follow the OS culture
            // otherwise, and the bundle tooling parses this prefix.
            var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture)
                + " " + level.PadRight(5) + " " + message;
            lock (_gate)
            {
                _lines.AddLast(line);
                while (_lines.Count > MaxLines)
                    _lines.RemoveFirst();
            }
        }

        public static int Count
        {
            get { lock (_gate) return _lines.Count; }
        }

        /// <summary>Snapshot the buffered lines as a single newline-joined string.</summary>
        public static string Snapshot()
        {
            lock (_gate)
            {
                if (_lines.Count == 0) return string.Empty;
                var sb = new StringBuilder(_lines.Count * 80);
                foreach (var l in _lines)
                    sb.Append(l).Append('\n');
                return sb.ToString();
            }
        }

        // Number of trailing characters left visible when redacting an
        // identifier (serial number, MCU UID hex). Short enough to avoid
        // leaking the full ID, long enough to disambiguate when comparing
        // logs to a physical sticker.
        private const int RedactTailChars = 4;

        /// <summary>
        /// Redact a string identifier, leaving only the last
        /// <see cref="RedactTailChars"/> characters visible (none when
        /// <paramref name="full"/>). Returns "—" for null/empty, all-asterisks
        /// if the value is shorter than the tail.
        /// </summary>
        public static string RedactId(string s, bool full = false)
        {
            if (string.IsNullOrEmpty(s)) return "—";
            int tail = full ? 0 : RedactTailChars;
            if (s.Length <= tail) return new string('*', s.Length);
            return new string('*', s.Length - tail) + s.Substring(s.Length - tail);
        }

        /// <summary>
        /// Hex-encode a byte array and redact it as <see cref="RedactId"/> does.
        /// Returns "—" for null/empty.
        /// </summary>
        public static string RedactBytesHex(byte[] b, bool full = false)
        {
            if (b == null || b.Length == 0) return "—";
            var hex = BitConverter.ToString(b).Replace("-", "");
            return RedactId(hex, full);
        }
    }
}
