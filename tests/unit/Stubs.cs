using System;

namespace Azom
{
    /// <summary>Stand-in for the plugin's ring-buffer logger: warnings go to stderr
    /// only when a test asks for them, the rest is dropped.</summary>
    internal static class MozaLog
    {
        public static bool Echo = Environment.GetEnvironmentVariable("UNIT_LOG") == "1";
        public static bool WireDebugEnabled => false;
        public static void Info(string message) { if (Echo) Console.Error.WriteLine("INFO  " + message); }
        public static void Debug(string message) { if (Echo) Console.Error.WriteLine("DEBUG " + message); }
        public static void DebugIfChanged(string key, string message) => Debug(message);
        public static void Warn(string message) { if (Echo) Console.Error.WriteLine("WARN  " + message); }
        public static void Error(string message) { if (Echo) Console.Error.WriteLine("ERROR " + message); }
    }
}

// Namespaces the linked sources import for doc references only.
namespace Azom.Telemetry.Frames { internal static class _Placeholder { } }
