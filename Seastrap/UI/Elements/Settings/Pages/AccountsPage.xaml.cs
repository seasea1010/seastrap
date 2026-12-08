using System.Windows.Controls;

using Seastrap.UI.Elements.Controls;
using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Settings.Pages
{
    /// <summary>
    /// Interaction logic for AccountsPage.xaml. This is the single
    /// consolidated account page: account management in the first
    /// tab, with the existing profile and account-assets pages
    /// hosted unchanged in the other two tabs.
    ///
    /// The hosted pages are created lazily, when their tab is first
    /// selected, so opening account management does not start the
    /// profile/assets network loads. The profile page is recreated
    /// when the active account changed since it was loaded (its
    /// view model loads in its constructor); the assets control
    /// already reloads itself when it reappears under a different
    /// active account, so it is created only once.
    /// </summary>
    public partial class AccountsPage
    {
        private long? _profileLoadedUserId;

        public AccountsPage()
        {
            DataContext = new AccountsViewModel();
            InitializeComponent();
        }

        private void AccountTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // SelectionChanged bubbles up from controls inside the
            // tabs (combo boxes, lists); only react to the tab
            // control's own selection.
            if (e.Source != AccountTabs)
                return;

            if (ProfileTab?.IsSelected == true)
            {
                long activeUserId = App.Accounts.ActiveAccount?.UserId ?? 0;

                if (ProfileFrame.Content is null || _profileLoadedUserId != activeUserId)
                {
                    ProfileFrame.Content = new ProfilePage();
                    _profileLoadedUserId = activeUserId;
                }
            }
            else if (AssetsTab?.IsSelected == true && AssetsFrame.Content is null)
            {
                AssetsFrame.Content = new AssetsPage();
            }
            else if (ExtrasTab?.IsSelected == true)
            {
                // created once, lazily: its authenticated loads run on
                // first show; later shows refresh local data and reload
                // per-account sections only if the active account changed
                if (ExtrasHost.Content is null)
                    ExtrasHost.Content = new AccountExtrasControl();
                else if (ExtrasHost.Content is AccountExtrasControl extras)
                    extras.OnShown();
            }
        }
    }
}
