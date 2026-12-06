using System.Windows;
using System.Windows.Controls;

using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Settings.Pages
{
    /// <summary>
    /// Interaction logic for IntegrationsPage.xaml
    /// </summary>
    public partial class IntegrationsPage
    {
        public IntegrationsPage()
        {
            DataContext = new IntegrationsViewModel();
            InitializeComponent();
        }

        private void SaveIpGeolocationKey_Click(object sender, RoutedEventArgs e)
        {
            var viewModel = (IntegrationsViewModel)DataContext;
            string key = IpGeolocationKeyBox.Password.Trim();

            if (String.IsNullOrEmpty(key))
                return;

            try
            {
                viewModel.SaveIpGeolocationKey(key);
                IpGeolocationKeyBox.Clear();
            }
            catch (ArgumentException)
            {
                Frontend.ShowMessageBox(Strings.Menu_Integrations_ServerLocationKey_Invalid, MessageBoxImage.Warning);
            }
        }

        public void CustomIntegrationSelection(object sender, SelectionChangedEventArgs e)
        {
            IntegrationsViewModel viewModel = (IntegrationsViewModel)DataContext;
            viewModel.SelectedCustomIntegration = (CustomIntegration)((ListBox)sender).SelectedItem;
            viewModel.OnPropertyChanged(nameof(viewModel.SelectedCustomIntegration));
        }
    }
}
