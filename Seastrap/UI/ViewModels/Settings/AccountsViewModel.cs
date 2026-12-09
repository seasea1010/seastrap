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

        /// <summary>
        /// How this account's cookie is actually stored, derived from
        /// the stored value's prefix (TPM1:/DPAPI1:/legacy), so the
        /// badge always matches the real data even for accounts added
        /// before the storage-method choice existed.
        /// </summary>
        public string ProtectionBadgeText => CookieVault.GetProtectionScheme(Account.EncryptedCookie) switch
        {
            "TPM" => Strings.Menu_Accounts_ProtectionBadge_Tpm,
            "DPAPI" => Strings.Menu_Accounts_ProtectionBadge_Dpapi,
            _ => Strings.Menu_Accounts_ProtectionBadge_Legacy
        };

        /// <summary>
        /// The method the change button would switch to, or null when
        /// no change is possible (already DPAPI and no TPM usable).
        /// Legacy values can always move to the best chosen method.
        /// </summary>
        public CookieProtectionMethod? ChangeTargetMethod
        {
            get
            {
                string scheme = CookieVault.GetProtectionScheme(Account.EncryptedCookie);

                if (scheme == "TPM")
                    return CookieProtectionMethod.Dpapi;

                if (CookieVault.IsTpmProtectionAvailable())
                    return CookieProtectionMethod.Tpm;

                // DPAPI already and no TPM: nothing to change to.
                // Legacy without TPM can still move up to DPAPI.
                return scheme == "Legacy" ? CookieProtectionMethod.Dpapi : null;
            }
        }

        public Visibility ChangeProtectionVisibility =>
            ChangeTargetMethod is null ? Visibility.Collapsed : Visibility.Visible;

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

        public ICommand ChangeProtectionCommand => new RelayCommand<AccountEntryViewModel>(ChangeProtection);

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

        private bool _addInProgress;

        private async void AddAccount()
        {
            // the dialog is modal, but the page is interactive again while
            // the cookie is being validated; a second add (or a remove /
            // set-active) racing the first would interleave store mutations
            if (_addInProgress)
                return;

            _addInProgress = true;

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
                CookieProtectionMethod protectionMethod = dialog.SelectedProtectionMethod;

                // the dialog must not keep holding the credential in
                // its password box after we have copied it out
                dialog.ClearCookie();

                if (String.IsNullOrWhiteSpace(cookie))
                    return;

                await AddAccountWithCookie(cookie, protectionMethod);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountsViewModel::AddAccount", "Failed to add an account");
                App.Logger.WriteException("AccountsViewModel::AddAccount", ex);

                Frontend.ShowMessageBox(Strings.Dialog_AddAccount_InvalidCookie, MessageBoxImage.Error);
            }
            finally
            {
                _addInProgress = false;
            }
        }

        private async Task AddAccountWithCookie(string cookie, CookieProtectionMethod protectionMethod)
        {
            // drop any downgrade notice left over from an unrelated
            // earlier Protect() (API key save etc.) so the notice
            // below only ever describes this account add
            CookieVault.ConsumeDowngradeNotice();

            try
            {
                await App.Accounts.AddAccountAsync(cookie, protectionMethod);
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
            catch (System.Security.Cryptography.CryptographicException ex)
            {
                // the chosen storage method failed strictly (no silent
                // fallback to a different method than the user picked)
                App.Logger.WriteLine("AccountsViewModel::AddAccountWithCookie", "Chosen cookie protection failed, account not added");
                App.Logger.WriteException("AccountsViewModel::AddAccountWithCookie", ex);

                Frontend.ShowMessageBox(Strings.Dialog_AddAccount_ProtectionFailed, MessageBoxImage.Error);
                Refresh();
                return;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("cookie protection", StringComparison.OrdinalIgnoreCase))
            {
                App.Logger.WriteLine("AccountsViewModel::AddAccountWithCookie", "Chosen cookie protection unavailable, account not added");
                App.Logger.WriteException("AccountsViewModel::AddAccountWithCookie", ex);

                Frontend.ShowMessageBox(Strings.Dialog_AddAccount_ProtectionFailed, MessageBoxImage.Error);
                Refresh();
                return;
            }
            catch (InvalidOperationException ex)
            {
                // the account store could not be read and was deliberately
                // left untouched; that is not a cookie problem
                App.Logger.WriteLine("AccountsViewModel::AddAccountWithCookie", "Account store unreadable, account not added");
                App.Logger.WriteException("AccountsViewModel::AddAccountWithCookie", ex);

                Frontend.ShowMessageBox(Strings.Dialog_AddAccount_ErrorStoreUnreadable, MessageBoxImage.Error);
                Refresh();
                return;
            }
            catch (IOException ex)
            {
                // JsonManager already showed the save failure; the store
                // was rolled back, so just resync the list
                App.Logger.WriteLine("AccountsViewModel::AddAccountWithCookie", "Account could not be saved");
                App.Logger.WriteException("AccountsViewModel::AddAccountWithCookie", ex);

                Refresh();
                return;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountsViewModel::AddAccountWithCookie", "Failed to add an account");
                App.Logger.WriteException("AccountsViewModel::AddAccountWithCookie", ex);

                Frontend.ShowMessageBox(Strings.Dialog_AddAccount_InvalidCookie, MessageBoxImage.Error);
                return;
            }

            Refresh();

            // the cookie was pasted from the clipboard, where it
            // would otherwise linger (including clipboard-history
            // sync to other devices); clear it if it is still there
            TryClearCookieFromClipboard(cookie);

            // a protection downgrade during the add (TPM present but
            // failing, entropy unavailable) must be shown, not only
            // logged: reuse the protection-status wording
            string? downgradedTo = CookieVault.ConsumeDowngradeNotice();

            if (downgradedTo is not null)
            {
                Frontend.ShowMessageBox(
                    downgradedTo == "Legacy"
                        ? Strings.Menu_Accounts_Protection_Legacy
                        : Strings.Menu_Accounts_Protection_Dpapi,
                    MessageBoxImage.Warning);
            }
        }

        private static void TryClearCookieFromClipboard(string cookie)
        {
            try
            {
                if (Clipboard.ContainsText()
                    && String.Equals(Clipboard.GetText().Trim(), cookie.Trim(), StringComparison.Ordinal))
                {
                    Clipboard.Clear();
                    App.Logger.WriteLine("AccountsViewModel::AddAccountWithCookie", "Cleared the pasted cookie from the clipboard after adding the account");
                }
            }
            catch (Exception ex)
            {
                // clipboard locked by another process etc.: the
                // account is added either way; log so the lingering
                // clipboard copy is at least diagnosable
                App.Logger.WriteLine("AccountsViewModel::AddAccountWithCookie", "Could not check/clear the clipboard after adding the account");
                App.Logger.WriteException("AccountsViewModel::AddAccountWithCookie", ex);
            }
        }

        private void ChangeProtection(AccountEntryViewModel? entry)
        {
            if (entry is null || _addInProgress || entry.ChangeTargetMethod is not CookieProtectionMethod target)
                return;

            string targetName = target == CookieProtectionMethod.Tpm
                ? Strings.Menu_Accounts_ProtectionBadge_Tpm
                : Strings.Menu_Accounts_ProtectionBadge_Dpapi;

            var result = Frontend.ShowMessageBox(
                String.Format(Strings.Menu_Accounts_ChangeProtectionConfirm, targetName),
                MessageBoxImage.Warning, MessageBoxButton.YesNo);

            if (result != MessageBoxResult.Yes)
                return;

            try
            {
                App.Accounts.ChangeCookieProtectionMethod(entry.Account.UserId, target);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountsViewModel::ChangeProtection", $"Failed to change cookie storage method for account with user id {entry.Account.UserId}");
                App.Logger.WriteException("AccountsViewModel::ChangeProtection", ex);

                Frontend.ShowMessageBox(Strings.Menu_Accounts_ChangeProtectionFailed, MessageBoxImage.Error);
            }

            Refresh();
        }

        private void RemoveAccount(AccountEntryViewModel? entry)
        {
            if (entry is null || _addInProgress)
                return;

            var result = Frontend.ShowMessageBox(Strings.Menu_Accounts_RemoveConfirm, MessageBoxImage.Warning, MessageBoxButton.YesNo);

            if (result != MessageBoxResult.Yes)
                return;

            try
            {
                App.Accounts.RemoveAccount(entry.Account.UserId);
            }
            catch (Exception ex)
            {
                // save failures were already reported by JsonManager and
                // rolled back; an unreadable store needs its own message
                App.Logger.WriteLine("AccountsViewModel::RemoveAccount", "Failed to remove an account");
                App.Logger.WriteException("AccountsViewModel::RemoveAccount", ex);

                if (ex is InvalidOperationException)
                    Frontend.ShowMessageBox(Strings.Dialog_AddAccount_ErrorStoreUnreadable, MessageBoxImage.Error);
            }

            Refresh();
        }

        private void SetActiveAccount(AccountEntryViewModel? entry)
        {
            if (entry is null || _addInProgress)
                return;

            try
            {
                App.Accounts.SetActiveAccount(entry.Account.UserId);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountsViewModel::SetActiveAccount", "Failed to set the active account");
                App.Logger.WriteException("AccountsViewModel::SetActiveAccount", ex);

                if (ex is InvalidOperationException)
                    Frontend.ShowMessageBox(Strings.Dialog_AddAccount_ErrorStoreUnreadable, MessageBoxImage.Error);
            }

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
