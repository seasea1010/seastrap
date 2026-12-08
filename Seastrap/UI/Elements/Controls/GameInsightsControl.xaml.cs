using System.Windows;
using System.Windows.Controls;

using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Controls
{
    /// <summary>
    /// Favorite-game insights (event calendar, update history, player
    /// chart, memo/tags). Self-contained like PrivateServersControl:
    /// it creates its own <see cref="GameInsightsViewModel"/> unless
    /// the host page supplied one, and cancels in-flight requests
    /// when unloaded. Nothing is fetched automatically on load;
    /// stored history renders immediately and refreshes are explicit
    /// so opening the page spends no API quota.
    /// </summary>
    public partial class GameInsightsControl : UserControl
    {
        public GameInsightsViewModel ViewModel { get; private set; } = null!;

        public GameInsightsControl()
        {
            InitializeComponent();

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (DataContext is GameInsightsViewModel viewModel)
            {
                ViewModel = viewModel;
            }
            else if (ViewModel is null)
            {
                ViewModel = new GameInsightsViewModel();
                DataContext = ViewModel;
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            ViewModel?.CancelPending();
        }
    }
}
