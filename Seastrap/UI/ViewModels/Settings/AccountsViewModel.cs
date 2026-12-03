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

            OnPropertyChanged(nameof(EmptyVisibility));
        }

        private async void AddAccount()
        {
            var dialog = new AddAccountDialog();
            dialog.ShowDialog();

            if (dialog.Result != MessageBoxResult.OK)
                return;

            string cookie = dialog.Cookie;

            if (String.IsNullOrWhiteSpace(cookie))
                return;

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

        private async void LaunchAccount(AccountEntryViewModel? entry)
        {
            if (entry is null)
                return;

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
        }
    }
}
