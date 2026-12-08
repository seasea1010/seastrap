using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;

using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    /// <summary>One account row in the extras tab: group label (editable),
    /// per-account playtime, account age/anniversary and cookie age.</summary>
    public class AccountExtrasRowViewModel : NotifyPropertyChangedViewModel
    {
        public StoredAccount Account { get; }
        public bool IsActive { get; }
        public string DisplayName => !String.IsNullOrEmpty(Account.DisplayName)
            ? Account.DisplayName
            : !String.IsNullOrEmpty(Account.Username) ? Account.Username : Strings.Menu_Accounts_UnknownAccount;
        public string Username => Account.Username;
        public Visibility ActiveBadgeVisibility => IsActive ? Visibility.Visible : Visibility.Collapsed;

        private string _groupName;
        public string GroupName
        {
            get => _groupName;
            set { _groupName = value ?? string.Empty; OnPropertyChanged(nameof(GroupName)); }
        }

        private string _detailText = string.Empty;
        /// <summary>Playtime / age / anniversary / cookie-age lines.</summary>
        public string DetailText
        {
            get => _detailText;
            set { _detailText = value; OnPropertyChanged(nameof(DetailText)); }
        }

        public AccountExtrasRowViewModel(StoredAccount account, bool isActive, string groupName)
        {
            Account = account;
            IsActive = isActive;
            _groupName = groupName;
        }
    }

    public class OutfitPresetRowViewModel
    {
        public OutfitPreset Preset { get; }
        public string Name => Preset.Name;
        public string DetailText => String.Format(
            Strings.Menu_Accounts_Extras_PresetDetail, Preset.Assets.Count, Preset.SavedAt.ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture));
        public OutfitPresetRowViewModel(OutfitPreset preset) => Preset = preset;
    }

    public class FriendRequestRowViewModel
    {
        public FriendRequestInfo Request { get; }
        public string DisplayName => !String.IsNullOrWhiteSpace(Request.SenderDisplayName)
            ? Request.SenderDisplayName
            : String.Format(Strings.Menu_Games_Friends_UnknownUser, Request.SenderId);
        public string Username => Request.Username;
        public FriendRequestRowViewModel(FriendRequestInfo request) => Request = request;
    }

    public class BlockedUserRowViewModel
    {
        public BlockedUserInfo Blocked { get; }
        public string DisplayName => !String.IsNullOrWhiteSpace(Blocked.Username)
            ? Blocked.Username
            : String.Format(Strings.Menu_Games_Friends_UnknownUser, Blocked.UserId);
        public BlockedUserRowViewModel(BlockedUserInfo blocked) => Blocked = blocked;
    }

    /// <summary>
    /// Backs the "security &amp; more" tab on the accounts page (items
    /// 21-30). Everything account-specific except the overview rows acts
    /// on the active account and says so in the UI. Loads are explicit
    /// (tab opened / refresh button) so opening account management does
    /// not fire a burst of authenticated requests.
    /// </summary>
    public class AccountExtrasViewModel : NotifyPropertyChangedViewModel
    {
        public ObservableCollection<AccountExtrasRowViewModel> Accounts { get; } = new();
        public ObservableCollection<string> Sessions { get; } = new();
        public ObservableCollection<OutfitPresetRowViewModel> Presets { get; } = new();
        public ObservableCollection<FriendRequestRowViewModel> FriendRequests { get; } = new();
        public ObservableCollection<BlockedUserRowViewModel> BlockedUsers { get; } = new();

        private bool _isBusy;
        public bool IsBusy
        {
            get => _isBusy;
            private set { _isBusy = value; OnPropertyChanged(nameof(IsBusy)); OnPropertyChanged(nameof(IsNotBusy)); }
        }
        public bool IsNotBusy => !_isBusy;

        private string _statusText = string.Empty;
        public string StatusText
        {
            get => _statusText;
            private set { _statusText = value; OnPropertyChanged(nameof(StatusText)); }
        }

        private string _activeAccountText = string.Empty;
        public string ActiveAccountText
        {
            get => _activeAccountText;
            private set { _activeAccountText = value; OnPropertyChanged(nameof(ActiveAccountText)); }
        }

        private string _securityText = string.Empty;
        public string SecurityText
        {
            get => _securityText;
            private set { _securityText = value; OnPropertyChanged(nameof(SecurityText)); }
        }

        private string _sessionsText = string.Empty;
        public string SessionsText
        {
            get => _sessionsText;
            private set { _sessionsText = value; OnPropertyChanged(nameof(SessionsText)); }
        }

        private string _friendRequestsText = string.Empty;
        public string FriendRequestsText
        {
            get => _friendRequestsText;
            private set { _friendRequestsText = value; OnPropertyChanged(nameof(FriendRequestsText)); }
        }

        private string _blockedText = string.Empty;
        public string BlockedText
        {
            get => _blockedText;
            private set { _blockedText = value; OnPropertyChanged(nameof(BlockedText)); }
        }

        private string _presetName = string.Empty;
        public string PresetName
        {
            get => _presetName;
            set { _presetName = value ?? string.Empty; OnPropertyChanged(nameof(PresetName)); }
        }

        private string _blockUsername = string.Empty;
        public string BlockUsername
        {
            get => _blockUsername;
            set { _blockUsername = value ?? string.Empty; OnPropertyChanged(nameof(BlockUsername)); }
        }

        // settings-backed toggles; setters persist + reconfigure services
        public bool FriendRequestNotificationsEnabled
        {
            get => App.Settings.Prop.FriendRequestNotificationsEnabled;
            set
            {
                if (App.Settings.Prop.FriendRequestNotificationsEnabled == value)
                    return;
                App.Settings.Prop.FriendRequestNotificationsEnabled = value;
                App.Settings.Save();
                FriendRequestNotificationService.Configure(value);
                OnPropertyChanged(nameof(FriendRequestNotificationsEnabled));
            }
        }

        public bool HotkeyEnabled
        {
            get => App.Settings.Prop.AccountSwitchHotkeyEnabled;
            set
            {
                if (App.Settings.Prop.AccountSwitchHotkeyEnabled == value)
                    return;
                App.Settings.Prop.AccountSwitchHotkeyEnabled = value;
                App.Settings.Save();
                AccountSwitchHotkeyService.Configure();
                OnPropertyChanged(nameof(HotkeyEnabled));
                UpdateHotkeyStatus();
            }
        }

        private string _hotkeySpec = string.Empty;
        public string HotkeySpec
        {
            get => _hotkeySpec;
            set { _hotkeySpec = value ?? string.Empty; OnPropertyChanged(nameof(HotkeySpec)); }
        }

        private string _hotkeyStatusText = string.Empty;
        public string HotkeyStatusText
        {
            get => _hotkeyStatusText;
            private set { _hotkeyStatusText = value; OnPropertyChanged(nameof(HotkeyStatusText)); }
        }

        public ICommand RefreshCommand => new RelayCommand(() => _ = RefreshAsync());
        public ICommand SaveGroupsCommand => new RelayCommand(SaveGroups);
        public ICommand CheckCookiesCommand => new RelayCommand(() => _ = CheckCookiesAsync());
        public ICommand ApplyHotkeyCommand => new RelayCommand(ApplyHotkey);
        public ICommand SavePresetCommand => new RelayCommand(() => _ = SavePresetAsync());
        public ICommand ApplyPresetCommand => new RelayCommand<OutfitPresetRowViewModel>(row => _ = ApplyPresetAsync(row));
        public ICommand DeletePresetCommand => new RelayCommand<OutfitPresetRowViewModel>(DeletePreset);
        public ICommand AcceptFriendRequestCommand => new RelayCommand<FriendRequestRowViewModel>(row => _ = RespondFriendRequestAsync(row, true));
        public ICommand DeclineFriendRequestCommand => new RelayCommand<FriendRequestRowViewModel>(row => _ = RespondFriendRequestAsync(row, false));
        public ICommand BlockUserCommand => new RelayCommand(() => _ = BlockUserAsync());
        public ICommand UnblockUserCommand => new RelayCommand<BlockedUserRowViewModel>(row => _ = UnblockUserAsync(row));
        public ICommand OpenSecuritySettingsCommand => new RelayCommand(() => OpenRobloxPage("https://www.roblox.com/my/account#!/security"));
        public ICommand OpenPrivacySettingsCommand => new RelayCommand(() => OpenRobloxPage("https://www.roblox.com/my/account#!/privacy"));

        private bool _loadedOnce;
        private long _loadedActiveUserId = -1;
        private readonly Dictionary<long, DateTimeOffset?> _createdCache = new();
        private readonly Dictionary<long, bool?> _cookieValidCache = new();

        public AccountExtrasViewModel()
        {
            _hotkeySpec = App.Settings.Prop.AccountSwitchHotkey ?? string.Empty;
            RefreshLocal();
            UpdateHotkeyStatus();
        }

        /// <summary>Called every time the tab is shown. First show loads
        /// everything; later shows only re-read local data, unless the
        /// active account changed underneath us (management tab / hotkey),
        /// in which case the per-account sections must not stay stale.</summary>
        public void EnsureLoaded()
        {
            long activeId = ActiveAccount?.UserId ?? 0;

            if (_loadedOnce && activeId == _loadedActiveUserId)
            {
                RefreshLocal();
                return;
            }

            _loadedOnce = true;
            _loadedActiveUserId = activeId;
            _ = RefreshAsync();
        }

        private StoredAccount? ActiveAccount
        {
            get
            {
                try { return App.Accounts.ActiveAccount; }
                catch (Exception ex)
                {
                    App.Logger.WriteLine("AccountExtrasViewModel", "Failed to read the active account");
                    App.Logger.WriteException("AccountExtrasViewModel", ex);
                    return null;
                }
            }
        }

        /// <summary>Local data only (groups, playtime, cookie age): no network.</summary>
        private void RefreshLocal()
        {
            var extras = AccountExtrasManager.Shared;
            long activeId = ActiveAccount?.UserId ?? 0;
            var ordered = extras.OrderAccounts(App.Accounts.RegisteredAccounts);

            // keep unsaved group edits when the tab is revisited
            var edits = Accounts.ToDictionary(x => x.Account.UserId, x => x.GroupName);

            Accounts.Clear();
            foreach (var account in ordered)
            {
                string group = edits.TryGetValue(account.UserId, out string? edited)
                    ? edited
                    : extras.GetGroup(account.UserId);
                Accounts.Add(new AccountExtrasRowViewModel(account, account.UserId == activeId, group));
            }

            var active = ActiveAccount;
            ActiveAccountText = active is null
                ? Strings.Menu_Accounts_Extras_NoActiveAccount
                : String.Format(Strings.Menu_Accounts_Extras_ActiveAccountFormat,
                    !String.IsNullOrEmpty(active.DisplayName) ? active.DisplayName : active.Username);

            UpdateRowDetails();
            RefreshPresets();
        }

        private void UpdateRowDetails()
        {
            // per-account playtime from the local session history; sessions
            // recorded before user ids were stored stay in the unknown
            // bucket and are reported as such, never attributed by guess
            var entries = ActivityHistoryManager.GetEntries();
            var playtime = entries
                .GroupBy(x => x.UserId)
                .ToDictionary(g => g.Key, g => TimeSpan.FromTicks(g.Sum(x => x.Duration.Ticks)));
            var sessionCounts = entries.GroupBy(x => x.UserId).ToDictionary(g => g.Key, g => g.Count());

            foreach (var row in Accounts)
            {
                var lines = new List<string>();

                TimeSpan played = playtime.TryGetValue(row.Account.UserId, out var value) ? value : TimeSpan.Zero;
                int sessions = sessionCounts.TryGetValue(row.Account.UserId, out int count) ? count : 0;
                lines.Add(String.Format(Strings.Menu_Accounts_Extras_PlaytimeFormat, FormatDuration(played), sessions));

                if (_createdCache.TryGetValue(row.Account.UserId, out DateTimeOffset? created) && created is not null)
                    lines.Add(FormatAgeAndAnniversary(created.Value));

                lines.Add(FormatCookieAge(row.Account));

                if (_cookieValidCache.TryGetValue(row.Account.UserId, out bool? valid))
                {
                    lines.Add(valid switch
                    {
                        true => Strings.Menu_Accounts_Extras_CookieValid,
                        false => Strings.Menu_Accounts_Extras_CookieInvalid,
                        null => Strings.Menu_Accounts_Extras_CookieCheckUnknown
                    });
                }

                row.DetailText = String.Join("\n", lines);
            }

            TimeSpan unknown = playtime.TryGetValue(0, out var unknownValue) ? unknownValue : TimeSpan.Zero;
            if (unknown > TimeSpan.Zero)
            {
                StatusText = String.Format(Strings.Menu_Accounts_Extras_PlaytimeUnknownFormat, FormatDuration(unknown));
            }
        }

        private static string FormatDuration(TimeSpan duration)
        {
            if (duration.TotalHours >= 1)
                return String.Format(Strings.Menu_Accounts_Extras_DurationHours, (int)duration.TotalHours, duration.Minutes);
            return String.Format(Strings.Menu_Accounts_Extras_DurationMinutes, (int)duration.TotalMinutes);
        }

        private static string FormatAgeAndAnniversary(DateTimeOffset created)
        {
            DateTime today = DateTime.Today;
            DateTime createdDate = created.ToLocalTime().Date;
            int ageDays = Math.Max(0, (today - createdDate).Days);
            int years = ageDays / 365;
            int remainder = ageDays % 365;

            string age = years > 0
                ? String.Format(Strings.Menu_Profile_AccountAgeYearsDays, years, remainder, ageDays)
                : String.Format(Strings.Menu_Profile_AccountAgeDays, ageDays);

            // next anniversary of the creation date (Feb 29 -> Feb 28)
            DateTime anniversary;
            try { anniversary = new DateTime(today.Year, createdDate.Month, createdDate.Day); }
            catch (ArgumentOutOfRangeException) { anniversary = new DateTime(today.Year, createdDate.Month, 28); }

            if (anniversary < today)
            {
                try { anniversary = new DateTime(today.Year + 1, createdDate.Month, createdDate.Day); }
                catch (ArgumentOutOfRangeException) { anniversary = new DateTime(today.Year + 1, createdDate.Month, 28); }
            }

            int until = (anniversary - today).Days;
            string anniversaryText = until == 0
                ? Strings.Menu_Accounts_Extras_AnniversaryToday
                : String.Format(Strings.Menu_Accounts_Extras_AnniversaryFormat,
                    anniversary.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture), until);

            return String.Format(Strings.Menu_Accounts_Extras_AgeFormat,
                createdDate.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture), age, anniversaryText);
        }

        private static string FormatCookieAge(StoredAccount account)
        {
            // Roblox does not publish a cookie expiry and can invalidate a
            // cookie at any time (sign-out, password change, rotation), so
            // this is an age + rough risk band, never an expiry date
            DateTime savedAt = account.CookieUpdatedAt != default ? account.CookieUpdatedAt : account.DateAdded;
            if (savedAt == default)
                return Strings.Menu_Accounts_Extras_CookieAgeUnknown;

            int days = Math.Max(0, (DateTime.Today - savedAt.Date).Days);
            string band = days switch
            {
                < 14 => Strings.Menu_Accounts_Extras_CookieAgeFresh,
                < 30 => Strings.Menu_Accounts_Extras_CookieAgeAging,
                _ => Strings.Menu_Accounts_Extras_CookieAgeOld
            };

            return String.Format(Strings.Menu_Accounts_Extras_CookieAgeFormat, days, band);
        }

        private async Task RefreshAsync()
        {
            if (IsBusy)
                return;

            IsBusy = true;
            try
            {
                _loadedActiveUserId = ActiveAccount?.UserId ?? 0;
                RefreshLocal();

                // account ages (public endpoint, no cookie)
                foreach (var row in Accounts.ToList())
                {
                    if (!_createdCache.ContainsKey(row.Account.UserId))
                        _createdCache[row.Account.UserId] = await AccountSecurityService.GetAccountCreatedAsync(row.Account.UserId);
                }
                UpdateRowDetails();

                var active = ActiveAccount;
                if (active is null)
                {
                    SecurityText = Strings.Menu_Accounts_Extras_NoActiveAccount;
                    SessionsText = string.Empty;
                    Sessions.Clear();
                    FriendRequestsText = string.Empty;
                    FriendRequests.Clear();
                    BlockedText = string.Empty;
                    BlockedUsers.Clear();
                    return;
                }

                await LoadSecurityAsync(active);
                await LoadSessionsAsync(active);
                await LoadFriendRequestsAsync(active);
                await LoadBlockedAsync(active);
                RefreshPresets();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountExtrasViewModel::Refresh", "Refresh failed");
                App.Logger.WriteException("AccountExtrasViewModel::Refresh", ex);
                StatusText = Strings.Menu_Accounts_Extras_LoadFailed;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task LoadSecurityAsync(StoredAccount active)
        {
            try
            {
                var status = await AccountSecurityService.GetSecurityStatusAsync(active);

                if (!status.AnyAnswer)
                {
                    SecurityText = Strings.Menu_Accounts_Extras_SecurityUnknown;
                    return;
                }

                var lines = new List<string>
                {
                    String.Format(Strings.Menu_Accounts_Extras_TwoStepFormat,
                        status.TwoStepEnabled switch
                        {
                            AccountFactState.Yes => status.TwoStepMethods.Count > 0
                                ? String.Format(Strings.Menu_Accounts_Extras_TwoStepOnFormat, String.Join(", ", status.TwoStepMethods))
                                : Strings.Menu_Accounts_Extras_On,
                            AccountFactState.No => Strings.Menu_Accounts_Extras_Off,
                            _ => Strings.Menu_Accounts_Extras_Unknown
                        }),
                    String.Format(Strings.Menu_Accounts_Extras_EmailFormat, DescribeSetVerified(status.EmailSet, status.EmailVerified)),
                    String.Format(Strings.Menu_Accounts_Extras_PhoneFormat, DescribeSetVerified(status.PhoneSet, status.PhoneVerified))
                };

                SecurityText = String.Join("\n", lines);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountExtrasViewModel::LoadSecurity", "Security status load failed");
                App.Logger.WriteException("AccountExtrasViewModel::LoadSecurity", ex);
                SecurityText = Strings.Menu_Accounts_Extras_SecurityUnknown;
            }
        }

        private static string DescribeSetVerified(AccountFactState set, AccountFactState verified)
        {
            if (set == AccountFactState.No)
                return Strings.Menu_Accounts_Extras_NotSet;
            if (set == AccountFactState.Unknown)
                return Strings.Menu_Accounts_Extras_Unknown;
            return verified switch
            {
                AccountFactState.Yes => Strings.Menu_Accounts_Extras_SetVerified,
                AccountFactState.No => Strings.Menu_Accounts_Extras_SetUnverified,
                _ => Strings.Menu_Accounts_Extras_SetUnknownVerified
            };
        }

        private async Task LoadSessionsAsync(StoredAccount active)
        {
            Sessions.Clear();
            try
            {
                var sessions = await AccountSecurityService.GetSessionsAsync(active);
                if (sessions is null)
                {
                    SessionsText = Strings.Menu_Accounts_Extras_SessionsUnknown;
                    return;
                }

                SessionsText = String.Format(Strings.Menu_Accounts_Extras_SessionsFormat, sessions.Count);
                foreach (var session in sessions)
                {
                    string text = String.IsNullOrEmpty(session.Description)
                        ? Strings.Menu_Accounts_Extras_SessionUnknownDevice
                        : session.Description;
                    if (session.IsCurrent)
                        text += " " + Strings.Menu_Accounts_Extras_SessionCurrent;
                    Sessions.Add(text);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountExtrasViewModel::LoadSessions", "Session list load failed");
                App.Logger.WriteException("AccountExtrasViewModel::LoadSessions", ex);
                SessionsText = Strings.Menu_Accounts_Extras_SessionsUnknown;
            }
        }

        private async Task LoadFriendRequestsAsync(StoredAccount active)
        {
            FriendRequests.Clear();
            try
            {
                var requests = await AccountSecurityService.GetFriendRequestsAsync(active);
                if (requests is null)
                {
                    FriendRequestsText = Strings.Menu_Accounts_Extras_FriendRequestsUnknown;
                    return;
                }

                FriendRequestsText = requests.Count == 0
                    ? Strings.Menu_Accounts_Extras_FriendRequestsNone
                    : String.Format(Strings.Menu_Accounts_Extras_FriendRequestsFormat, requests.Count);

                foreach (var request in requests)
                    FriendRequests.Add(new FriendRequestRowViewModel(request));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountExtrasViewModel::LoadFriendRequests", "Friend request load failed");
                App.Logger.WriteException("AccountExtrasViewModel::LoadFriendRequests", ex);
                FriendRequestsText = Strings.Menu_Accounts_Extras_FriendRequestsUnknown;
            }
        }

        private async Task LoadBlockedAsync(StoredAccount active)
        {
            BlockedUsers.Clear();
            try
            {
                var blocked = await AccountSecurityService.GetBlockedUsersAsync(active);
                if (blocked is null)
                {
                    BlockedText = Strings.Menu_Accounts_Extras_BlockedUnknown;
                    return;
                }

                BlockedText = blocked.Count == 0
                    ? Strings.Menu_Accounts_Extras_BlockedNone
                    : String.Format(Strings.Menu_Accounts_Extras_BlockedFormat, blocked.Count);

                foreach (var user in blocked.OrderBy(x => x.Username, StringComparer.CurrentCultureIgnoreCase))
                    BlockedUsers.Add(new BlockedUserRowViewModel(user));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountExtrasViewModel::LoadBlocked", "Blocked list load failed");
                App.Logger.WriteException("AccountExtrasViewModel::LoadBlocked", ex);
                BlockedText = Strings.Menu_Accounts_Extras_BlockedUnknown;
            }
        }

        private void RefreshPresets()
        {
            Presets.Clear();
            var active = ActiveAccount;
            if (active is null)
                return;

            foreach (var preset in AccountExtrasManager.Shared.GetPresets(active.UserId))
                Presets.Add(new OutfitPresetRowViewModel(preset));
        }

        private void SaveGroups()
        {
            try
            {
                AccountExtrasManager.Shared.SetGroups(
                    Accounts.ToDictionary(x => x.Account.UserId, x => x.GroupName));
                StatusText = Strings.Menu_Accounts_Extras_GroupsSaved;
                RefreshLocal();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountExtrasViewModel::SaveGroups", "Failed to save account groups");
                App.Logger.WriteException("AccountExtrasViewModel::SaveGroups", ex);
                Frontend.ShowMessageBox(Strings.Menu_Accounts_Extras_SaveFailed, MessageBoxImage.Error);
            }
        }

        private async Task CheckCookiesAsync()
        {
            if (IsBusy)
                return;

            IsBusy = true;
            try
            {
                foreach (var row in Accounts.ToList())
                    _cookieValidCache[row.Account.UserId] = await AccountSecurityService.CheckCookieValidAsync(row.Account);

                UpdateRowDetails();
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void ApplyHotkey()
        {
            string spec = HotkeySpec.Trim();
            if (!AccountSwitchHotkeyService.TryParse(spec, out _, out _))
            {
                HotkeyStatusText = Strings.Menu_Accounts_Extras_HotkeyInvalid;
                return;
            }

            App.Settings.Prop.AccountSwitchHotkey = spec;
            App.Settings.Save();
            AccountSwitchHotkeyService.Configure();

            // registration happens on the UI thread; give it a beat, then report
            _ = Task.Run(async () =>
            {
                await Task.Delay(300);
                Application.Current?.Dispatcher.BeginInvoke(new Action(UpdateHotkeyStatus));
            });
        }

        private void UpdateHotkeyStatus()
        {
            if (!App.Settings.Prop.AccountSwitchHotkeyEnabled)
            {
                HotkeyStatusText = Strings.Menu_Accounts_Extras_HotkeyDisabled;
                return;
            }

            HotkeyStatusText = AccountSwitchHotkeyService.IsRegistered
                ? String.Format(Strings.Menu_Accounts_Extras_HotkeyActiveFormat, App.Settings.Prop.AccountSwitchHotkey)
                : !String.IsNullOrEmpty(AccountSwitchHotkeyService.LastError)
                    ? AccountSwitchHotkeyService.LastError
                    : Strings.Menu_Accounts_Extras_HotkeyNotRegistered;
        }

        private async Task SavePresetAsync()
        {
            var active = ActiveAccount;
            if (active is null || IsBusy)
                return;

            string name = PresetName.Trim();
            if (String.IsNullOrEmpty(name))
                name = String.Format(Strings.Menu_Accounts_Extras_PresetDefaultName,
                    DateTime.Now.ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture));
            if (name.Length > AccountExtrasManager.MaxPresetNameLength)
                name = name[..AccountExtrasManager.MaxPresetNameLength];

            IsBusy = true;
            try
            {
                var preset = await AccountSecurityService.CaptureCurrentOutfitAsync(active, name);
                AccountExtrasManager.Shared.AddPreset(preset);
                PresetName = string.Empty;
                RefreshPresets();
                StatusText = String.Format(Strings.Menu_Accounts_Extras_PresetSavedFormat, name, preset.Assets.Count);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountExtrasViewModel::SavePreset", "Failed to save outfit preset");
                App.Logger.WriteException("AccountExtrasViewModel::SavePreset", ex);
                Frontend.ShowMessageBox(Strings.Menu_Accounts_Extras_PresetSaveFailed, MessageBoxImage.Error);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task ApplyPresetAsync(OutfitPresetRowViewModel? row)
        {
            var active = ActiveAccount;
            if (row is null || active is null || IsBusy)
                return;

            if (row.Preset.UserId != active.UserId)
            {
                Frontend.ShowMessageBox(Strings.Menu_Accounts_Extras_PresetWrongAccount, MessageBoxImage.Warning);
                return;
            }

            var result = Frontend.ShowMessageBox(
                String.Format(Strings.Menu_Accounts_Extras_PresetApplyConfirm, row.Preset.Name),
                MessageBoxImage.Warning, MessageBoxButton.YesNo);
            if (result != MessageBoxResult.Yes)
                return;

            IsBusy = true;
            try
            {
                var invalid = await AccountSecurityService.ApplyOutfitPresetAsync(active, row.Preset);
                StatusText = invalid.Count == 0
                    ? String.Format(Strings.Menu_Accounts_Extras_PresetAppliedFormat, row.Preset.Name)
                    : String.Format(Strings.Menu_Accounts_Extras_PresetAppliedInvalidFormat, row.Preset.Name, invalid.Count);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountExtrasViewModel::ApplyPreset", "Failed to apply outfit preset");
                App.Logger.WriteException("AccountExtrasViewModel::ApplyPreset", ex);
                Frontend.ShowMessageBox(Strings.Menu_Accounts_Extras_PresetApplyFailed, MessageBoxImage.Error);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void DeletePreset(OutfitPresetRowViewModel? row)
        {
            if (row is null)
                return;

            try
            {
                AccountExtrasManager.Shared.RemovePreset(row.Preset.Id);
                RefreshPresets();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountExtrasViewModel::DeletePreset", "Failed to delete outfit preset");
                App.Logger.WriteException("AccountExtrasViewModel::DeletePreset", ex);
                Frontend.ShowMessageBox(Strings.Menu_Accounts_Extras_SaveFailed, MessageBoxImage.Error);
            }
        }

        private async Task RespondFriendRequestAsync(FriendRequestRowViewModel? row, bool accept)
        {
            var active = ActiveAccount;
            if (row is null || active is null || IsBusy)
                return;

            IsBusy = true;
            try
            {
                if (accept)
                    await AccountSecurityService.AcceptFriendRequestAsync(active, row.Request.SenderId);
                else
                    await AccountSecurityService.DeclineFriendRequestAsync(active, row.Request.SenderId);

                await LoadFriendRequestsAsync(active);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountExtrasViewModel::RespondFriendRequest", "Failed to respond to a friend request");
                App.Logger.WriteException("AccountExtrasViewModel::RespondFriendRequest", ex);
                Frontend.ShowMessageBox(Strings.Menu_Accounts_Extras_ActionFailed, MessageBoxImage.Error);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task BlockUserAsync()
        {
            var active = ActiveAccount;
            if (active is null || IsBusy || String.IsNullOrWhiteSpace(BlockUsername))
                return;

            IsBusy = true;
            try
            {
                var resolved = await AccountSecurityService.ResolveUsernameAsync(BlockUsername);
                if (resolved is null)
                {
                    Frontend.ShowMessageBox(Strings.Menu_Accounts_Extras_BlockUserNotFound, MessageBoxImage.Warning);
                    return;
                }

                if (resolved.Value.UserId == active.UserId)
                {
                    Frontend.ShowMessageBox(Strings.Menu_Accounts_Extras_BlockSelf, MessageBoxImage.Warning);
                    return;
                }

                var result = Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Accounts_Extras_BlockConfirm, resolved.Value.Username),
                    MessageBoxImage.Warning, MessageBoxButton.YesNo);
                if (result != MessageBoxResult.Yes)
                    return;

                await AccountSecurityService.BlockUserAsync(active, resolved.Value.UserId);
                BlockUsername = string.Empty;
                await LoadBlockedAsync(active);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountExtrasViewModel::BlockUser", "Failed to block a user");
                App.Logger.WriteException("AccountExtrasViewModel::BlockUser", ex);
                Frontend.ShowMessageBox(Strings.Menu_Accounts_Extras_ActionFailed, MessageBoxImage.Error);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task UnblockUserAsync(BlockedUserRowViewModel? row)
        {
            var active = ActiveAccount;
            if (row is null || active is null || IsBusy)
                return;

            var result = Frontend.ShowMessageBox(
                String.Format(Strings.Menu_Accounts_Extras_UnblockConfirm, row.DisplayName),
                MessageBoxImage.Warning, MessageBoxButton.YesNo);
            if (result != MessageBoxResult.Yes)
                return;

            IsBusy = true;
            try
            {
                await AccountSecurityService.UnblockUserAsync(active, row.Blocked.UserId);
                await LoadBlockedAsync(active);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountExtrasViewModel::UnblockUser", "Failed to unblock a user");
                App.Logger.WriteException("AccountExtrasViewModel::UnblockUser", ex);
                Frontend.ShowMessageBox(Strings.Menu_Accounts_Extras_ActionFailed, MessageBoxImage.Error);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private static void OpenRobloxPage(string url)
        {
            try
            {
                // fixed roblox.com settings URLs only; no cookie or account
                // data ever goes into a launched URL
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountExtrasViewModel::OpenRobloxPage", "Failed to open the Roblox settings page");
                App.Logger.WriteException("AccountExtrasViewModel::OpenRobloxPage", ex);
            }
        }
    }
}
