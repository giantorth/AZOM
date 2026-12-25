using System;
using System.Linq;
using System.Reflection;

namespace UnitTests
{
    /// <summary>Runs every public static void Test* method in this assembly; non-zero
    /// exit on any failure. Optional argv filters by "Class.Method" substring.</summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            var tests = typeof(Program).Assembly.GetTypes()
                .Where(t => t.Namespace == "UnitTests" && t != typeof(Program))
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                .Where(m => m.Name.StartsWith("Test", StringComparison.Ordinal)
                            && m.GetParameters().Length == 0 && m.ReturnType == typeof(void))
                .OrderBy(m => m.DeclaringType!.Name).ThenBy(m => m.Name)
                .Where(m => args.Length == 0 || args.Any(a => $"{m.DeclaringType!.Name}.{m.Name}".Contains(a)))
                .ToList();
            int failed = 0;
            foreach (var m in tests)
            {
                string name = $"{m.DeclaringType!.Name}.{m.Name}";
                try
                {
                    m.Invoke(null, null);
                    Console.WriteLine($"PASS {name}");
                }
                catch (TargetInvocationException ex)
                {
                    failed++;
                    Console.WriteLine($"FAIL {name}: {ex.InnerException?.Message}");
                }
            }
            Console.WriteLine($"{tests.Count - failed}/{tests.Count} passed");
            return failed == 0 ? 0 : 1;
        }
    }

    internal static class Assert
    {
        public static void True(bool cond, string what)
        {
            if (!cond) throw new Exception(what);
        }

        public static void Equal<T>(T expected, T actual, string what)
        {
            if (!Equals(expected, actual)) throw new Exception($"{what}: expected {expected}, got {actual}");
        }

        public static void Bytes(byte[] expected, byte[]? actual, string what)
        {
            if (actual == null || !expected.AsSpan().SequenceEqual(actual))
                throw new Exception($"{what}: expected {Hex(expected)}, got {(actual == null ? "null" : Hex(actual))}");
        }

        public static string Hex(byte[] b) => BitConverter.ToString(b).Replace('-', ' ');
    }
}
