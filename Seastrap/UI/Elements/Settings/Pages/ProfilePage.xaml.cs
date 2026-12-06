using System.Windows;

using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Settings.Pages
{
    /// <summary>
    /// Interaction logic for ProfilePage.xaml
    /// </summary>
    public partial class ProfilePage
    {
        public ProfilePage()
        {
            DataContext = new ProfileViewModel();
            InitializeComponent();
        }

        // wired directly (not through a command binding) so the 2D/3D
        // toggle always reaches the view model
        private void Avatar2DButton_Click(object sender, RoutedEventArgs e)
            => (DataContext as ProfileViewModel)?.SetAvatarDisplayMode(use3D: false);

        private void Avatar3DButton_Click(object sender, RoutedEventArgs e)
            => (DataContext as ProfileViewModel)?.SetAvatarDisplayMode(use3D: true);
    }
}
