using System.Windows;
using System.Windows.Controls;

namespace MozaPlugin.UI
{
    /// <summary>Plugin pane while AZOM 2.0 is active and this plugin is dormant.</summary>
    public partial class SuccessorDormantPanel : UserControl
    {
        private readonly MozaPlugin _plugin;

        internal SuccessorDormantPanel(MozaPlugin plugin)
        {
            _plugin = plugin;
            InitializeComponent();
        }

        private void Restart_Click(object sender, RoutedEventArgs e)
        {
            RestartButton.IsEnabled = false;
            if (!_plugin.RestartSimHub()) RestartButton.IsEnabled = true;
        }
    }
}
