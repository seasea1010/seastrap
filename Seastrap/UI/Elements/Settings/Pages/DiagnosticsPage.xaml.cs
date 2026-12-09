using System.Windows;

using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Settings.Pages
{
    /// <summary>
    /// Interaction logic for DiagnosticsPage.xaml
    /// </summary>
    public partial class DiagnosticsPage
    {
        private readonly DiagnosticsViewModel _viewModel;

        public DiagnosticsPage()
        {
            _viewModel = new DiagnosticsViewModel();
            DataContext = _viewModel;
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // navigation may reuse this page after Unloaded disposed
            // the view model; revive its timer on re-show
            _viewModel.Resume();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            // Stop the follow-tail / due-check timer so navigating
            // away does not keep reading logs in the background.
            _viewModel.Dispose();
        }
    }
}
