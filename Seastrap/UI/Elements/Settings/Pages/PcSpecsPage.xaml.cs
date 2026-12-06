using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Settings.Pages
{
    /// <summary>
    /// Interaction logic for PcSpecsPage.xaml
    /// </summary>
    public partial class PcSpecsPage
    {
        public PcSpecsPage()
        {
            DataContext = new PcSpecsViewModel();
            InitializeComponent();
        }
    }
}
