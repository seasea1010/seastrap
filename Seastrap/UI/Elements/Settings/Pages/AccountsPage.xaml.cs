using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Settings.Pages
{
    /// <summary>
    /// Interaction logic for AccountsPage.xaml
    /// </summary>
    public partial class AccountsPage
    {
        public AccountsPage()
        {
            DataContext = new AccountsViewModel();
            InitializeComponent();
        }
    }
}
