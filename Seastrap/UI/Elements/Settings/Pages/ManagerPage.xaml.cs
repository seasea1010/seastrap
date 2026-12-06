using System.Windows;

using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Settings.Pages
{
    /// <summary>
    /// Interaction logic for ManagerPage.xaml
    /// </summary>
    public partial class ManagerPage
    {
        public ManagerPage()
        {
            DataContext = new ManagerViewModel();
            InitializeComponent();
        }

        private void SaveGithubApiToken_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not ManagerViewModel viewModel)
                return;

            string token = GithubApiTokenBox.Password.Trim();

            if (String.IsNullOrEmpty(token))
                return;

            try
            {
                viewModel.SaveGithubApiToken(token);
                GithubApiTokenBox.Clear();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("ManagerPage", "Failed to save the GitHub API key");
                App.Logger.WriteException("ManagerPage", ex);
                Frontend.ShowMessageBox(ex.Message, MessageBoxImage.Error);
            }
        }
    }
}
