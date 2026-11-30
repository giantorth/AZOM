using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Threading;

namespace MozaPlugin.Telemetry.Frames
{
    /// <summary>
    /// Coerces SimHub property values (returned as <c>object</c> from
    /// <c>PluginManager.GetPropertyValue</c>) into a double for bit-packing.
    /// </summary>
    public static class PropertyCoercion
    {
        // Tracks paths that have already emitted a null/unsupported warning so
        // a bad mapping doesn't flood the log at 20+ Hz. Bounded at MaxWarned so a
        // pathological game with thousands of distinct bad properties can't grow
        // this set indefinitely (each entry is a string heap allocation).
        private const int MaxWarned = 256;
        private static readonly ConcurrentDictionary<string, byte> _warnedPaths = new();
        // Entry count of _warnedPaths; ConcurrentDictionary.Count takes every bucket lock.
        private static int _warnedCount;

        private enum WarnKind { Null, UnsupportedType, NonNumericString }

        /// <summary>
        /// Coerce a SimHub property value to double. Handles the common numeric
        /// types, bool, TimeSpan, and string (including "R"/"N" gears).
        /// </summary>
        public static double Coerce(object? value, string propertyPath)
        {
            TryCoerce(value, propertyPath, out var result);
            return result;
        }

        /// <summary>
        /// <see cref="Coerce"/>, but returns false when the property has no value
        /// (null — the game doesn't supply it). <paramref name="result"/> is 0 then.
        /// </summary>
        public static bool TryCoerce(object? value, string propertyPath, out double result)
        {
            if (value == null)
            {
                WarnOnce(propertyPath, WarnKind.Null, null);
                result = 0.0;
                return false;
            }
            result = CoerceNonNull(value, propertyPath);
            return true;
        }

        private static double CoerceNonNull(object value, string propertyPath)
        {
            switch (value)
            {
                case double d:   return d;
                case float f:    return f;
                case int i:      return i;
                case uint ui:    return ui;
                case short s:    return s;
                case ushort us:  return us;
                case long l:     return l;
                case ulong ul:   return ul;
                case byte b:     return b;
                case sbyte sb:   return sb;
                case bool bo:    return bo ? 1.0 : 0.0;
                case TimeSpan ts: return ts.TotalSeconds;
                case string str: return ParseString(str, propertyPath);
                default:
                    WarnOnce(propertyPath, WarnKind.UnsupportedType, value);
                    return 0.0;
            }
        }

        private static double ParseString(string s, string propertyPath)
        {
            if (s.Length == 0) return 0.0;
            // Gear-style single-character values
            if (s == "R") return -1.0;
            if (s == "N") return 0.0;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                return n;
            WarnOnce(propertyPath, WarnKind.NonNumericString, s);
            return 0.0;
        }

        // Runs per resolve for a bad mapping, so the already-warned path stays
        // lock- and allocation-free: the message is built only for a new path.
        private static void WarnOnce(string path, WarnKind kind, object? value)
        {
            if (_warnedPaths.ContainsKey(path)) return;
            // Cap before TryAdd: the size guard is best-effort under contention
            // (multiple threads can race past this point), but a few extra
            // entries above the cap is acceptable. Once full, silently drop —
            // re-checking later won't help, and logging the suppression once
            // per excess path would defeat the rate-limit it exists for.
            if (Volatile.Read(ref _warnedCount) >= MaxWarned) return;
            if (!_warnedPaths.TryAdd(path, 0)) return;
            Interlocked.Increment(ref _warnedCount);

            string detail = kind switch
            {
                WarnKind.UnsupportedType => $"unsupported type {value!.GetType().Name}",
                WarnKind.NonNumericString => $"non-numeric string '{value}'",
                _ => "returned null",
            };
            try
            {
                MozaLog.Warn($"[AZOM] Property '{path}' {detail}; channel will send 0 until mapping is fixed.");
            }
            catch { /* logging may not be initialised in tests */ }
        }
    }
}
