using System.Windows;
using System.Windows.Controls;

using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Controls
{
    /// <summary>
    /// The active account's private servers (own and shared), with
    /// refresh and direct join. Self-contained: it creates its own
    /// <see cref="PrivateServersViewModel"/> unless the host page already
    /// supplied one as the DataContext, and (re)loads whenever it becomes
    /// visible so the list always matches the currently active account.
    /// </summary>
    public partial class PrivateServersControl : UserControl
    {
        public PrivateServersViewModel ViewModel { get; private set; } = null!;

        public PrivateServersControl()
        {
            InitializeComponent();

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (DataContext is PrivateServersViewModel viewModel)
            {
                ViewModel = viewModel;
            }
            else
            {
                ViewModel = new PrivateServersViewModel();
                DataContext = ViewModel;
            }

            _ = RefreshSafelyAsync();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            ViewModel?.CancelRefresh();
        }

        private async Task RefreshSafelyAsync()
        {
            try
            {
                await ViewModel.RefreshAsync();
            }
            catch (Exception ex)
            {
                // RefreshAsync already reports load failures in the UI;
                // this only guards the fire-and-forget from Loaded
                App.Logger.WriteLine("PrivateServersControl::OnLoaded", "Failed to refresh private servers");
                App.Logger.WriteException("PrivateServersControl::OnLoaded", ex);
            }
        }
    }
}
