using System.Windows.Controls;

using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Controls
{
    /// <summary>
    /// "Security &amp; more" tab content for the accounts page. Created
    /// lazily by AccountsPage when the tab is first selected, so its
    /// authenticated loads do not run just for opening account management.
    /// </summary>
    public partial class AccountExtrasControl : UserControl
    {
        private readonly AccountExtrasViewModel _viewModel;

        public AccountExtrasControl()
        {
            _viewModel = new AccountExtrasViewModel();
            DataContext = _viewModel;
            InitializeComponent();
            Loaded += (_, _) => _viewModel.EnsureLoaded();
        }

        /// <summary>Tab selected again: refresh local data, and reload
        /// per-account sections if the active account changed.</summary>
        public void OnShown() => _viewModel.EnsureLoaded();
    }
}
