using System.Windows;

using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Settings.Pages
{
    /// <summary>
    /// Interaction logic for MediaPage.xaml
    /// </summary>
    public partial class MediaPage
    {
        private readonly MediaViewModel _viewModel;

        public MediaPage()
        {
            _viewModel = new MediaViewModel();
            DataContext = _viewModel;
            InitializeComponent();

            // the volume poll only runs while the page is on screen; the
            // desired level itself is kept applied by the background
            // watcher / persisted settings, not by this page
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => _viewModel.OnPageLoaded();

        private void OnUnloaded(object sender, RoutedEventArgs e) => _viewModel.OnPageUnloaded();
    }
}
