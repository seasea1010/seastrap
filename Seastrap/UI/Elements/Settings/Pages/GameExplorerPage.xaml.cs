using System.Windows;
using System.Windows.Input;

using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Settings.Pages
{
    /// <summary>
    /// Interaction logic for GameExplorerPage.xaml
    /// </summary>
    public partial class GameExplorerPage
    {
        private readonly GameExplorerViewModel _viewModel;

        public GameExplorerPage()
        {
            _viewModel = new GameExplorerViewModel();
            DataContext = _viewModel;
            InitializeComponent();
        }

        private void SearchTextBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                if (_viewModel.SearchCommand.CanExecute(null))
                    _viewModel.SearchCommand.Execute(null);

                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                if (_viewModel.CancelSearchCommand.CanExecute(null))
                    _viewModel.CancelSearchCommand.Execute(null);

                e.Handled = true;
            }
        }

        private void Page_Unloaded(object sender, RoutedEventArgs e)
        {
            // stop hitting the public API for a page nobody is looking at
            _viewModel.CancelPending();
        }
    }
}
