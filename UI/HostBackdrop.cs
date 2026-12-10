using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Azom.UI
{
    /// <summary>
    /// Paints a plugin window with the opaque colour SimHub itself paints behind the
    /// plugin page.
    ///
    /// <para>Every <c>Bg*</c> token in MozaTheme is a TRANSLUCENT overlay — it tints
    /// whatever the host already drew. A Window is its own HWND with nothing underneath,
    /// so those tokens composite against the system brush instead and the window never
    /// matches. Hardcoding a hex only approximates one SimHub theme and drifts when SimHub
    /// restyles, so walk up from the control that opened the window to the nearest
    /// ancestor that paints something opaque and reuse that exact brush. The window's
    /// XAML <c>SurfaceOpaqueBrush</c> stays as the fallback when nothing is opaque.</para>
    /// </summary>
    internal static class HostBackdrop
    {
        /// <summary>Resolve once the window is realized but before it first renders —
        /// <see cref="Window.Owner"/> is usually assigned after construction.</summary>
        internal static void Attach(Window window, DependencyObject? opener, string tag)
            => window.SourceInitialized += (_, __) => Apply(window, opener, tag);

        private static void Apply(Window window, DependencyObject? opener, string tag)
        {
            try
            {
                var found = Find(opener) ?? Find(window.Owner);
                if (found.HasValue)
                {
                    window.Background = found.Value.Brush;
                    MozaLog.Debug($"[AZOM] {tag} backdrop: {found.Value.Brush.Color} from {found.Value.Source}");
                }
                else
                {
                    MozaLog.Debug($"[AZOM] {tag} backdrop: no opaque ancestor found, "
                                  + "keeping the SurfaceOpaque theme fallback");
                }
            }
            catch (Exception ex)
            {
                MozaLog.Warn($"[AZOM] {tag} backdrop resolve failed: " + ex.Message);
            }
        }

        private static (SolidColorBrush Brush, string Source)? Find(DependencyObject? node)
        {
            // Bounded so a malformed tree can't spin; real depth is well under this.
            for (int guard = 0; node != null && guard < 200; guard++)
            {
                Brush? b = node switch
                {
                    Control c => c.Background,
                    Panel p => p.Background,
                    Border bd => bd.Background,
                    _ => null,
                };
                if (b is SolidColorBrush s && s.Color.A == 0xFF)
                    return (s, node.GetType().Name);

                // Visual-tree first; fall back to the logical parent for nodes the
                // visual tree doesn't chain (and never call VisualTreeHelper on a
                // non-Visual — it throws).
                DependencyObject? parent = null;
                if (node is Visual || node is System.Windows.Media.Media3D.Visual3D)
                    parent = VisualTreeHelper.GetParent(node);
                node = parent ?? LogicalTreeHelper.GetParent(node);
            }
            return null;
        }
    }
}
