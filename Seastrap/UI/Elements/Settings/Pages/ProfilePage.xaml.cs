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

        // preset viewing angles for the static 3D avatar mesh
        private void PoseFrontButton_Click(object sender, RoutedEventArgs e)
            => Avatar3DViewControl.SetPose(0, 0);

        private void PoseThreeQuarterButton_Click(object sender, RoutedEventArgs e)
            => Avatar3DViewControl.SetPose(-35, 8, 5.6);

        private void PoseSideButton_Click(object sender, RoutedEventArgs e)
            => Avatar3DViewControl.SetPose(-90, 0);

        private void PoseBackButton_Click(object sender, RoutedEventArgs e)
            => Avatar3DViewControl.SetPose(180, 0);
    }
}
