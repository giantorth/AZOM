using System;
using System.Windows;

namespace Azom.UI
{
    /// <summary>
    /// Interaction with a settings page counts as activity, so auto-standby never
    /// powers the base down mid-configuration
    /// (<see cref="Devices.StandbyCoordinator.NotifyUserActivity"/>). Every page the
    /// user configures devices from attaches this once, in its constructor.
    /// </summary>
    internal static class UserActivity
    {
        internal static void Track(UIElement page, Func<AzomPlugin?> plugin)
        {
            void Note(object s, EventArgs e) => plugin()?.Standby?.NotifyUserActivity();
            page.PreviewMouseDown += Note;
            page.PreviewKeyDown += Note;
            page.PreviewMouseWheel += Note;
        }
    }
}
