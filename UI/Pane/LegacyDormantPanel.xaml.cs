using System.Windows;
using System.Windows.Controls;

namespace Azom.UI
{
    /// <summary>Plugin pane while AZOM 1.x is active and this plugin is dormant.</summary>
    public partial class LegacyDormantPanel : UserControl
    {
        private readonly AzomPlugin _plugin;

        internal LegacyDormantPanel(AzomPlugin plugin)
        {
            _plugin = plugin;
            InitializeComponent();
            if (Integration.LegacyPlugin.RetireError != null)
                RetireErrorText.Visibility = Visibility.Visible;
        }

        private void Restart_Click(object sender, RoutedEventArgs e)
        {
            RestartButton.IsEnabled = false;
            if (!_plugin.RestartSimHub()) RestartButton.IsEnabled = true;
        }
    }
}
