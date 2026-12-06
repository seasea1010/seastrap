using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Controls
{
    /// <summary>
    /// Robux balance and inventory of the active account, as a
    /// self-contained control the profile page can host as-is:
    ///
    ///     &lt;controls:AccountAssetsControl /&gt;
    ///
    /// The host may set DataContext to its own
    /// <see cref="AccountAssetsViewModel"/>; otherwise the control
    /// creates one (an inherited profile-page view model is not
    /// mistaken for it). Loading starts when the control appears,
    /// is cancelled when it leaves the screen, and reappearing with
    /// a different active account reloads for that account. The host
    /// page provides scrolling.
    /// </summary>
    public partial class AccountAssetsControl : UserControl
    {
        public AccountAssetsControl()
        {
            InitializeComponent();

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        /// <summary>
        /// The view model in use, creating one when the host did not
        /// supply an <see cref="AccountAssetsViewModel"/> as
        /// DataContext.
        /// </summary>
        public AccountAssetsViewModel ViewModel
        {
            get
            {
                if (DataContext is not AccountAssetsViewModel viewModel)
                {
                    viewModel = new AccountAssetsViewModel();
                    DataContext = viewModel;
                }

                return viewModel;
            }
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (DesignerProperties.GetIsInDesignMode(this))
                return;

            try
            {
                await ViewModel.EnsureLoadedAsync();
            }
            catch (Exception ex)
            {
                // EnsureLoadedAsync already turns load failures into
                // status text; this only guards the async void handler
                App.Logger.WriteLine("AccountAssetsControl::OnLoaded",
                    $"Failed to start loading account assets ({ex.GetType().Name})");
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (DataContext is AccountAssetsViewModel viewModel)
                viewModel.CancelPending();
        }
    }
}
