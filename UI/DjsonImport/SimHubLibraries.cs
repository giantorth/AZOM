using System;
using System.Reflection;

namespace Azom.UI.DjsonImport
{
    /// <summary>
    /// Lets code use the libraries that SimHub ships in whatever version it ships them: the
    /// JavaScript engine and the SVG drawing. Around a call to a method of its own, as a method's
    /// types are loaded before it runs.
    /// </summary>
    internal sealed class SimHubLibraries : IDisposable
    {
        private static readonly string[] s_names = { "Jint", "Acornima", "SkiaSharp", "Svg.Skia", "Svg.Model", "Svg.Custom", "ShimSkiaSharp" };

        public SimHubLibraries() => AppDomain.CurrentDomain.AssemblyResolve += Resolve;

        public void Dispose() => AppDomain.CurrentDomain.AssemblyResolve -= Resolve;

        private static Assembly? Resolve(object? sender, ResolveEventArgs e)
        {
            var wanted = new AssemblyName(e.Name);
            return wanted.Name != null && wanted.Version != null && Array.IndexOf(s_names, wanted.Name) >= 0 ? Assembly.Load(wanted.Name) : null;
        }
    }
}
