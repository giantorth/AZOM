using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using Azom.Resources;

namespace Azom.Devices.Ui
{
    /// <summary>Asks where to delete a dashboard from: the device, the library or both,
    /// whichever it is in.</summary>
    public partial class DashboardDeleteDialog : Window
    {
        public bool FromDevice { get; private set; }
        public bool FromLibrary { get; private set; }

        private readonly bool _onDevice;
        private readonly bool _inLibrary;

        /// <param name="libraryPaths">What a library delete removes, as shown; empty = not in the library.</param>
        public DashboardDeleteDialog(string title, bool onDevice, Geometry? deviceIcon, IReadOnlyList<string> libraryPaths)
        {
            InitializeComponent();
            _onDevice = onDevice;
            _inLibrary = libraryPaths.Count > 0;
            QuestionText.Text = string.Format(Strings.Dialog_DeleteDashboard, title);
            DeviceIcon.Data = deviceIcon;
            PathsText.Text = string.Join("\n", libraryPaths);

            var both = _onDevice && _inLibrary ? Visibility.Visible : Visibility.Collapsed;
            DevicePanel.Visibility = _onDevice ? Visibility.Visible : Visibility.Collapsed;
            LibraryPanel.Visibility = _inLibrary ? Visibility.Visible : Visibility.Collapsed;
            DeviceButton.Visibility = both;
            LibraryButton.Visibility = both;
            if (both != Visibility.Visible) AllButton.Content = Strings.Button_Delete;
        }

        private void Device_Click(object sender, RoutedEventArgs e) => Close(true, false);
        private void Library_Click(object sender, RoutedEventArgs e) => Close(false, true);
        private void All_Click(object sender, RoutedEventArgs e) => Close(_onDevice, _inLibrary);

        private void Close(bool device, bool library)
        {
            FromDevice = device;
            FromLibrary = library;
            DialogResult = true;
        }
    }
}
