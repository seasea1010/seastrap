using System.Windows;
using System.Windows.Controls;

using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Controls
{
    /// <summary>
    /// Editor control for per-game FastFlag profiles. Drop it into a
    /// settings page as-is: it creates its own
    /// <see cref="PerGameFastFlagsViewModel"/> on load unless the host
    /// page supplies one through DataContext. A self-created view
    /// model is disposed when the control is unloaded (and recreated
    /// if the control is loaded again).
    /// </summary>
    public partial class PerGameFastFlagsControl : UserControl
    {
        private PerGameFastFlagsViewModel? _ownedViewModel;

        /// <summary>The view model in use, whoever created it.</summary>
        public PerGameFastFlagsViewModel? ViewModel => DataContext as PerGameFastFlagsViewModel;

        public PerGameFastFlagsControl()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (DataContext is null)
            {
                _ownedViewModel = new PerGameFastFlagsViewModel();
                DataContext = _ownedViewModel;
            }

            // favorites/history and any pending recovery may have
            // changed while the page was not shown
            ViewModel?.Refresh();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (_ownedViewModel is not null)
            {
                if (ReferenceEquals(DataContext, _ownedViewModel))
                    DataContext = null;

                _ownedViewModel.Dispose();
                _ownedViewModel = null;
            }
        }
    }
}
