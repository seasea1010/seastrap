using System.Collections.ObjectModel;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;

using CommunityToolkit.Mvvm.Input;

using Seastrap.UI.Elements.Dialogs;

namespace Seastrap.UI.ViewModels.Settings
{
    public class AccountEntryViewModel : NotifyPropertyChangedViewModel
    {
        public StoredAccount Account { get; }

        public string DisplayName
        {
            get
            {
                if (!String.IsNullOrEmpty(Account.DisplayName))
                    return Account.DisplayName;

                if (!String.IsNullOrEmpty(Account.Username))
                    return Account.Username;

                // names only ever come from Roblox's authenticated user API;
                // never derive a display name from the cookie itself
                return Strings.Menu_Accounts_UnknownAccount;
            }
        }

        public string Username => Account.Username;

        public bool IsActive { get; }

        public Visibility ActiveBadgeVisibility => IsActive ? Visibility.Visible : Visibility.Collapsed;

        public Visibility SetActiveVisibility => IsActive ? Visibility.Collapsed : Visibility.Visible;

        public AccountEntryViewModel(StoredAccount account, bool isActive)
        {
            Account = account;
            IsActive = isActive;
        }
    }

    public class AccountsViewModel : NotifyPropertyChangedViewModel
    {
        public ObservableCollection<AccountEntryViewModel> Accounts { get; } = new();

        public Visibility EmptyVisibility => Accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// How the stored accounts' cookies are protected, summarized by the
        /// weakest scheme in use across all accounts (see CookieVault for the
        /// schemes and their threat model). Recomputed on every Refresh(),
        /// i.e. whenever the page loads and after accounts change.
        /// </summary>
        public string ProtectionStatusText { get; private set; } = String.Empty;

        public Visibility ProtectionStatusVisibility => Accounts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        public ICommand AddAccountCommand => new RelayCommand(AddAccount);

        public ICommand RemoveAccountCommand => new RelayCommand<AccountEntryViewModel>(RemoveAccount);

        public ICommand SetActiveAccountCommand => new RelayCommand<AccountEntryViewModel>(SetActiveAccount);

        public ICommand LaunchAccountCommand => new RelayCommand<AccountEntryViewModel>(LaunchAccount);

        public AccountsViewModel()
        {
            Refresh();
        }

        private void Refresh()
        {
            Accounts.Clear();

            long activeUserId = App.Accounts.ActiveAccount?.UserId ?? 0;

            foreach (var account in App.Accounts.RegisteredAccounts)
                Accounts.Add(new AccountEntryViewModel(account, account.UserId == activeUserId));

            ProtectionStatusText = ComputeProtectionStatusText();

            OnPropertyChanged(nameof(EmptyVisibility));
            OnPropertyChanged(nameof(ProtectionStatusText));
            OnPropertyChanged(nameof(ProtectionStatusVisibility));
        }

        private string ComputeProtectionStatusText()
        {
            // worst case wins: one weakly protected cookie is enough for the
            // summary to name that weaker scheme
            string? worstScheme = null;

            foreach (var entry in Accounts)
            {
                string scheme = CookieVault.GetProtectionScheme(entry.Account.EncryptedCookie);

                if (worstScheme is null || ProtectionRank(scheme) < ProtectionRank(worstScheme))
                    worstScheme = scheme;
            }

            return worstScheme switch
            {
                "TPM" => Strings.Menu_Accounts_Protection_Tpm,
                "DPAPI" => Strings.Menu_Accounts_Protection_Dpapi,
                "Legacy" => Strings.Menu_Accounts_Protection_Legacy,
                _ => String.Empty
            };
        }

        private static int ProtectionRank(string scheme) => scheme switch
        {
            "TPM" => 2,
            "DPAPI" => 1,
            _ => 0
        };

        private async void AddAccount()
        {
            // async void: everything, including the dialog and the final
            // Refresh(), stays inside a try/catch so a failure surfaces as
            // an error dialog instead of crashing the app
            try
            {
                var dialog = new AddAccountDialog();
                dialog.ShowDialog();

                if (dialog.Result != MessageBoxResult.OK)
                    return;

                string cookie = dialog.Cookie;

                if (String.IsNullOrWhiteSpace(cookie))
                    return;

                await AddAccountWithCookie(cookie);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountsViewModel::AddAccount", "Failed to add an account");
                App.Logger.WriteException("AccountsViewModel::AddAccount", ex);

                Frontend.ShowMessageBox(Strings.Dialog_AddAccount_InvalidCookie, MessageBoxImage.Error);
            }
        }

        private async Task AddAccountWithCookie(string cookie)
        {
            try
            {
                await App.Accounts.AddAccountAsync(cookie);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode status)
            {
                // say what Roblox actually answered; the cookie itself is never shown
                string message = status switch
                {
                    HttpStatusCode.Unauthorized => Strings.Dialog_AddAccount_ErrorUnauthorized,
                    HttpStatusCode.Forbidden => Strings.Dialog_AddAccount_ErrorForbidden,
                    HttpStatusCode.TooManyRequests => Strings.Dialog_AddAccount_ErrorRateLimited,
                    _ => Strings.Dialog_AddAccount_InvalidCookie + $" (HTTP {(int)status})",
                };

                Frontend.ShowMessageBox(message, MessageBoxImage.Error);
                return;
            }
            catch (HttpRequestException)
            {
                Frontend.ShowMessageBox(Strings.Dialog_AddAccount_ErrorNetwork, MessageBoxImage.Error);
                return;
            }
            catch (Exception)
            {
                Frontend.ShowMessageBox(Strings.Dialog_AddAccount_InvalidCookie, MessageBoxImage.Error);
                return;
            }

            Refresh();
        }

        private void RemoveAccount(AccountEntryViewModel? entry)
        {
            if (entry is null)
                return;

            var result = Frontend.ShowMessageBox(Strings.Menu_Accounts_RemoveConfirm, MessageBoxImage.Warning, MessageBoxButton.YesNo);

            if (result != MessageBoxResult.Yes)
                return;

            App.Accounts.RemoveAccount(entry.Account.UserId);

            Refresh();
        }

        private void SetActiveAccount(AccountEntryViewModel? entry)
        {
            if (entry is null)
                return;

            App.Accounts.SetActiveAccount(entry.Account.UserId);

            Refresh();
        }

        private bool _launchInProgress;

        private async void LaunchAccount(AccountEntryViewModel? entry)
        {
            if (entry is null)
                return;

            // a double-click would otherwise fetch two one-time tickets and
            // start two Tide processes for the same account
            if (_launchInProgress)
                return;

            _launchInProgress = true;

            try
            {
                await App.Accounts.LaunchAccountAsync(entry.Account);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountsViewModel::LaunchAccount", $"Failed to launch for account with user id {entry.Account.UserId}");
                App.Logger.WriteException("AccountsViewModel::LaunchAccount", ex);

                Frontend.ShowMessageBox(Strings.Menu_Accounts_LaunchFailed, MessageBoxImage.Error);
            }
            finally
            {
                _launchInProgress = false;
            }
        }
    }
}
