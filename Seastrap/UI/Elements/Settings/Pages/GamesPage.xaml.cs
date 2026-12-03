using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Settings.Pages
{
    /// <summary>
    /// Interaction logic for GamesPage.xaml
    /// </summary>
    public partial class GamesPage
    {
        public GamesPage()
        {
            DataContext = new GamesViewModel();
            InitializeComponent();
        }
    }
}
