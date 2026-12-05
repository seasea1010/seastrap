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
    }
}
