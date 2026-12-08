using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;

using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    /// <summary>
    /// One row of the private-servers list. Display text only: the join
    /// credential stays inside <see cref="PrivateServerInfo"/> and is
    /// never bound to the UI.
    /// </summary>
    public class PrivateServerEntryViewModel : NotifyPropertyChangedViewModel
    {
        public PrivateServerInfo Server { get; }

        public string ServerName =>
            !String.IsNullOrEmpty(Server.Name) ? Server.Name : Strings.Menu_PrivateServers_UnnamedServer;

        public string GameName =>
            !String.IsNullOrEmpty(Server.GameName)
                ? Server.GameName
                : String.Format(Strings.Menu_PrivateServers_GameFallback, Server.PlaceId);

        public string? ThumbnailUrl => Server.ThumbnailUrl;

        public string OwnershipText =>
            Server.IsOwnedByActiveAccount
                ? Strings.Menu_PrivateServers_Owned
                : Strings.Menu_PrivateServers_Shared;

        public string OwnerText
        {
            get
            {
                if (Server.IsOwnedByActiveAccount)
                    return string.Empty;

                return !String.IsNullOrEmpty(Server.OwnerName)
                    ? String.Format(Strings.Menu_PrivateServers_Owner, Server.OwnerName)
                    : Strings.Menu_PrivateServers_OwnerUnknown;
            }
        }

        public Visibility OwnerVisibility =>
            String.IsNullOrEmpty(OwnerText) ? Visibility.Collapsed : Visibility.Visible;

        public string PlayersText =>
            Server.Playing is int playing && Server.MaxPlayers is int maxPlayers
                ? String.Format(Strings.Menu_PrivateServers_Players, playing, maxPlayers)
                : string.Empty;

        public Visibility PlayersVisibility =>
            String.IsNullOrEmpty(PlayersText) ? Visibility.Collapsed : Visibility.Visible;

        public bool CanJoin => Server.CanJoin;

        /// <summary>
        /// Subscription expiry (item 34), when Roblox reported one.
        /// Many entries carry no expiration date; those simply show
        /// nothing instead of a guessed date.
        /// </summary>
        public string ExpirationText
        {
            get
            {
                if (Server.ExpirationDate is not DateTime expiration)
                    return string.Empty;

                string dateText = expiration.ToLocalTime().ToString("d", CultureInfo.CurrentCulture);
                double daysLeft = (expiration.ToUniversalTime() - DateTime.UtcNow).TotalDays;

                if (daysLeft < 0)
                    return String.Format(Strings.Menu_PrivateServers_Expired, dateText);

                if (daysLeft <= 7)
                    return String.Format(Strings.Menu_PrivateServers_ExpiresSoon, dateText, Math.Max(0, (int)Math.Ceiling(daysLeft)));

                return String.Format(Strings.Menu_PrivateServers_Expires, dateText);
            }
        }

        public Visibility ExpirationVisibility =>
            String.IsNullOrEmpty(ExpirationText) ? Visibility.Collapsed : Visibility.Visible;

        public Visibility JoinVisibility => CanJoin ? Visibility.Visible : Visibility.Collapsed;

        public Visibility JoinUnavailableVisibility => CanJoin ? Visibility.Collapsed : Visibility.Visible;

        private bool _isJoining;

        public bool IsJoining
        {
            get => _isJoining;
            set
            {
                if (_isJoining == value)
                    return;

                _isJoining = value;
                OnPropertyChanged(nameof(IsJoining));
                OnPropertyChanged(nameof(IsJoinEnabled));
            }
        }

        public bool IsJoinEnabled => CanJoin && !IsJoining;

        public PrivateServerEntryViewModel(PrivateServerInfo server)
        {
            Server = server;
        }
    }

    /// <summary>
    /// Backs PrivateServersControl: the active account's own and shared
    /// private servers, with refresh and direct join. Loading is driven
    /// by the control's Loaded event (and the refresh button), so
    /// revisiting the page re-checks against the currently active
    /// account instead of showing a stale list.
    /// </summary>
    public class PrivateServersViewModel : NotifyPropertyChangedViewModel
    {
        public ObservableCollection<PrivateServerEntryViewModel> Servers { get; } = new();

        private bool _isLoading;

        public bool IsLoading
        {
            get => _isLoading;
            private set
            {
                if (_isLoading == value)
                    return;

                _isLoading = value;
                OnPropertyChanged(nameof(IsLoading));
                OnPropertyChanged(nameof(IsRefreshEnabled));
                OnPropertyChanged(nameof(LoadingVisibility));
                OnPropertyChanged(nameof(StatusVisibility));
            }
        }

        public bool IsRefreshEnabled => !IsLoading;

        public Visibility LoadingVisibility => IsLoading ? Visibility.Visible : Visibility.Collapsed;

        private string _statusMessage = string.Empty;

        /// <summary>
        /// Empty-state, no-account, invalid-cookie, rate-limit, failure,
        /// or partial-list message. Empty when the list loaded cleanly.
        /// </summary>
        public string StatusMessage
        {
            get => _statusMessage;
            private set
            {
                if (_statusMessage == value)
                    return;

                _statusMessage = value;
                OnPropertyChanged(nameof(StatusMessage));
                OnPropertyChanged(nameof(StatusVisibility));
            }
        }

        public Visibility StatusVisibility =>
            !IsLoading && !String.IsNullOrEmpty(StatusMessage) ? Visibility.Visible : Visibility.Collapsed;

        private string _accountText = string.Empty;

        public string AccountText
        {
            get => _accountText;
            private set
            {
                if (_accountText == value)
                    return;

                _accountText = value;
                OnPropertyChanged(nameof(AccountText));
                OnPropertyChanged(nameof(AccountVisibility));
            }
        }

        public Visibility AccountVisibility =>
            String.IsNullOrEmpty(AccountText) ? Visibility.Collapsed : Visibility.Visible;

        public ICommand RefreshCommand => new RelayCommand(Refresh);

        public ICommand JoinCommand => new RelayCommand<PrivateServerEntryViewModel>(Join);

        private CancellationTokenSource? _refreshCancellation;
        private int _refreshGeneration;

        private void Refresh()
        {
            _ = RefreshAsync();
        }

        /// <summary>
        /// (Re)load the list. Safe to call while a load is already
        /// running: the previous load is cancelled and its result, if it
        /// still arrives, is discarded by generation.
        /// </summary>
        public async Task RefreshAsync()
        {
            const string LOG_IDENT = "PrivateServersViewModel::RefreshAsync";

            int generation = ++_refreshGeneration;

            _refreshCancellation?.Cancel();
            _refreshCancellation?.Dispose();
            _refreshCancellation = new CancellationTokenSource();

            var cancellationToken = _refreshCancellation.Token;

            IsLoading = true;

            try
            {
                var result = await PrivateServerService.GetPrivateServersAsync(cancellationToken);

                if (generation != _refreshGeneration)
                    return;

                ApplyResult(result);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // superseded by a newer refresh, or the control unloaded
            }
            catch (Exception ex)
            {
                if (generation != _refreshGeneration)
                    return;

                App.Logger.WriteLine(LOG_IDENT, "Failed to load private servers");
                App.Logger.WriteException(LOG_IDENT, ex);

                StatusMessage = Strings.Menu_PrivateServers_LoadFailed;
            }
            finally
            {
                if (generation == _refreshGeneration)
                    IsLoading = false;
            }
        }

        /// <summary>Cancel an in-flight load (e.g. the control unloaded).</summary>
        public void CancelRefresh()
        {
            _refreshGeneration++;
            _refreshCancellation?.Cancel();
            IsLoading = false;
        }

        private void ApplyResult(PrivateServersLoadResult result)
        {
            AccountText = String.IsNullOrEmpty(result.AccountDisplayName)
                ? string.Empty
                : String.Format(Strings.Menu_PrivateServers_ActiveAccount, result.AccountDisplayName);

            // keep the previous list on a hard failure so a transient
            // error does not blank a list the user was looking at; a
            // successful (even empty) load always replaces it
            bool keepExisting = result.Status is PrivateServersLoadStatus.Error or PrivateServersLoadStatus.RateLimited
                && result.Servers.Count == 0
                && Servers.Count > 0;

            if (!keepExisting)
            {
                Servers.Clear();

                foreach (var server in result.Servers)
                    Servers.Add(new PrivateServerEntryViewModel(server));
            }

            NotifyExpiringServers();

            StatusMessage = result.Status switch
            {
                PrivateServersLoadStatus.NoAccount => Strings.Menu_PrivateServers_NoAccount,
                PrivateServersLoadStatus.InvalidCookie => Strings.Menu_PrivateServers_InvalidCookie,
                PrivateServersLoadStatus.RateLimited => Strings.Menu_PrivateServers_RateLimited,
                PrivateServersLoadStatus.Error => Strings.Menu_PrivateServers_LoadFailed,
                _ when Servers.Count == 0 => Strings.Menu_PrivateServers_Empty,
                _ when result.IsPartial => Strings.Menu_PrivateServers_PartialWarning,
                _ => string.Empty
            };
        }

        /// <summary>
        /// Balloon-notify once per owned server per expiry threshold
        /// (7 days, then 1 day; item 34). Marks persist in
        /// GameInsightsStore keyed by vip server id + expiration, so
        /// reopening the page does not re-notify. No join code is
        /// ever part of the message or the key.
        /// </summary>
        private void NotifyExpiringServers()
        {
            foreach (var entry in Servers)
            {
                var server = entry.Server;

                if (!server.IsOwnedByActiveAccount || server.ExpirationDate is not DateTime expiration)
                    continue;

                double daysLeft = (expiration.ToUniversalTime() - DateTime.UtcNow).TotalDays;

                if (daysLeft > 7)
                    continue;

                string threshold = daysLeft <= 1 ? "1d" : "7d";
                string key = $"vip:{server.VipServerId}:{expiration.ToUniversalTime():yyyyMMddHHmm}:{threshold}";

                if (!GameInsightsStore.TryMarkExpiryNotified(key))
                    continue;

                try
                {
                    Frontend.ShowBalloonTip(
                        Strings.Menu_PrivateServers_ExpiryNotificationTitle,
                        String.Format(
                            Strings.Menu_PrivateServers_ExpiryNotificationMessage,
                            entry.ServerName,
                            entry.GameName,
                            expiration.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)),
                        System.Windows.Forms.ToolTipIcon.Warning);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine("PrivateServersViewModel::NotifyExpiringServers", $"Failed to show the expiry notification for place {server.PlaceId}");
                    App.Logger.WriteException("PrivateServersViewModel::NotifyExpiringServers", ex);
                }
            }
        }

        private bool _joinInProgress;

        private async void Join(PrivateServerEntryViewModel? entry)
        {
            if (entry is null || !entry.CanJoin || _joinInProgress)
                return;

            _joinInProgress = true;
            entry.IsJoining = true;

            try
            {
                await PrivateServerService.JoinAsync(entry.Server);
            }
            catch (Exception ex)
            {
                // place id only: the failure must never echo the join code
                App.Logger.WriteLine("PrivateServersViewModel::Join", $"Failed to join private server in place {entry.Server.PlaceId}");
                App.Logger.WriteException("PrivateServersViewModel::Join", ex);

                Frontend.ShowMessageBox(Strings.Menu_PrivateServers_JoinFailed, MessageBoxImage.Error);
            }
            finally
            {
                entry.IsJoining = false;
                _joinInProgress = false;
            }
        }
    }
}
