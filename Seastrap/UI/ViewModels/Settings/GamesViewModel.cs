using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

using CommunityToolkit.Mvvm.Input;

using Seastrap.UI.Elements.Dialogs;

namespace Seastrap.UI.ViewModels.Settings
{
    public class FavoriteGameEntryViewModel : NotifyPropertyChangedViewModel
    {
        public FavoriteGame Favorite { get; }

        // a stored favorite can have an empty name (hand-edited or
        // corrupt store); never render a blank row title
        public string Name => String.IsNullOrWhiteSpace(Favorite.Name)
            ? String.Format(Strings.Menu_Games_Favorites_PlaceId, Favorite.PlaceId)
            : Favorite.Name;

        public long PlaceId => Favorite.PlaceId;

        public string PlaceIdText => String.Format(Strings.Menu_Games_Favorites_PlaceId, Favorite.PlaceId);

        /// <summary>
        /// Place id plus the user's tags/memo (item 36), composed
        /// here so an unset memo leaves no dangling separator.
        /// </summary>
        public string SubtitleText { get; }

        /// <summary>Lower-cased name/tags/memo haystack for filtering.</summary>
        internal string FilterHaystack { get; }

        public FavoriteGameEntryViewModel(FavoriteGame favorite)
        {
            Favorite = favorite;

            var parts = new List<string> { PlaceIdText };
            var haystack = new List<string> { Name };

            try
            {
                var entry = GameInsightsStore.GetMemo(favorite.PlaceId);

                if (entry is not null)
                {
                    if (entry.Tags.Count > 0)
                    {
                        parts.Add(String.Join(" ", entry.Tags.Select(x => "#" + x)));
                        haystack.AddRange(entry.Tags);
                    }

                    string memoFirstLine = entry.Memo.Split('\n')[0].Trim();

                    if (memoFirstLine.Length > 0)
                        parts.Add(memoFirstLine);

                    haystack.Add(entry.Memo);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("GamesViewModel::FavoriteEntry", $"Failed to read the memo for place {favorite.PlaceId}");
                App.Logger.WriteException("GamesViewModel::FavoriteEntry", ex);
            }

            SubtitleText = String.Join(" • ", parts);
            FilterHaystack = String.Join(" ", haystack).ToLower(CultureInfo.CurrentCulture);
        }
    }

    public class InGameFriendEntryViewModel : NotifyPropertyChangedViewModel
    {
        public InGameFriend Friend { get; }

        // never render a blank row title, even if name resolution
        // failed entirely
        public string DisplayName => String.IsNullOrEmpty(Friend.FriendDisplayName)
            ? String.Format(Strings.Menu_Games_Friends_UnknownUser, Friend.UserId)
            : Friend.FriendDisplayName;

        public string Username => Friend.Username;

        public string GameName => Friend.GameName;

        // second row line, composed here so a missing username does
        // not leave a dangling "• GameName"
        public string SubtitleText => String.IsNullOrEmpty(Friend.Username)
            ? Friend.GameName
            : $"{Friend.Username} • {Friend.GameName}";

        private ImageSource? _avatarImage;

        /// <summary>
        /// The friend's avatar picture, following the shared 2D/3D
        /// display setting from the profile page: 3D shows the
        /// full-body render (headshot fallback), 2D shows the flat
        /// headshot image. Null until loaded; the row keeps a
        /// fixed-size placeholder in the meantime so the layout never
        /// jumps.
        /// </summary>
        public ImageSource? AvatarImage
        {
            get => _avatarImage;
            private set
            {
                _avatarImage = value;
                OnPropertyChanged(nameof(AvatarImage));
            }
        }

        public InGameFriendEntryViewModel(InGameFriend friend, bool forceAvatarRefresh = false)
        {
            Friend = friend;
            _ = LoadAvatarAsync(forceAvatarRefresh);
        }

        private async Task LoadAvatarAsync(bool forceRefresh)
        {
            try
            {
                AvatarImage = App.Settings.Prop.AvatarDisplayUse3D
                    ? await RobloxRemoteImageCache.GetAvatarImageAsync(Friend.UserId, 150, forceRefresh)
                    : await RobloxRemoteImageCache.GetHeadshotImageAsync(Friend.UserId, 150, forceRefresh);
            }
            catch (Exception ex)
            {
                // the placeholder stays; a missing picture must never
                // break the friends list
                App.Logger.WriteLine("GamesViewModel::LoadAvatar", $"Failed to load the avatar for friend {Friend.UserId}");
                App.Logger.WriteException("GamesViewModel::LoadAvatar", ex);
            }
        }
    }

    public class GamesViewModel : NotifyPropertyChangedViewModel
    {
        public ObservableCollection<FavoriteGameEntryViewModel> Favorites { get; } = new();

        public ObservableCollection<InGameFriendEntryViewModel> InGameFriends { get; } = new();

        private List<InGameFriendEntryViewModel> _allInGameFriends = new();

        private string _friendSearchText = string.Empty;

        public string FriendSearchText
        {
            get => _friendSearchText;
            set
            {
                value ??= string.Empty;

                if (_friendSearchText == value)
                    return;
                _friendSearchText = value ?? string.Empty;
                OnPropertyChanged(nameof(FriendSearchText));
                ApplyFriendFilter();
            }
        }

        // 0 = game name, 1 = display name, 2 = username
        private int _friendSortIndex;

        public int FriendSortIndex
        {
            get => _friendSortIndex;
            set
            {
                if (_friendSortIndex == value)
                    return;
                _friendSortIndex = value;
                OnPropertyChanged(nameof(FriendSortIndex));
                ApplyFriendFilter();
            }
        }

        public string FriendsCountText => _allInGameFriends.Count == 0
            ? string.Empty
            : String.Format(Strings.Menu_Games_Friends_CountText, InGameFriends.Count, _allInGameFriends.Count);

        private void ApplyFriendFilter()
        {
            string search = _friendSearchText.Trim();
            var shown = _allInGameFriends.Where(entry =>
                search.Length == 0
                || entry.DisplayName.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0
                || entry.Username.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0
                || entry.GameName.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0);

            shown = _friendSortIndex switch
            {
                1 => shown.OrderBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                          .ThenBy(x => x.Username, StringComparer.CurrentCultureIgnoreCase),
                2 => shown.OrderBy(x => x.Username, StringComparer.CurrentCultureIgnoreCase)
                          .ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase),
                _ => shown.OrderBy(x => x.GameName, StringComparer.CurrentCultureIgnoreCase)
                          .ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            };

            InGameFriends.Clear();
            foreach (var entry in shown)
                InGameFriends.Add(entry);

            FriendsListVisibility = InGameFriends.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            OnPropertyChanged(nameof(FriendsCountText));
            OnPropertyChanged(nameof(FriendsListVisibility));
        }

        public Visibility FavoritesEmptyVisibility => _totalFavorites == 0 ? Visibility.Visible : Visibility.Collapsed;

        public Visibility FavoritesFilterEmptyVisibility =>
            _totalFavorites > 0 && Favorites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        private int _totalFavorites;

        private string _favoriteFilterQuery = string.Empty;

        /// <summary>Filter favorites by name, tag or memo (item 36).</summary>
        public string FavoriteFilterQuery
        {
            get => _favoriteFilterQuery;
            set
            {
                _favoriteFilterQuery = value ?? string.Empty;
                OnPropertyChanged(nameof(FavoriteFilterQuery));
                RefreshFavorites();
            }
        }

        public Visibility FriendsListVisibility { get; private set; } = Visibility.Collapsed;

        public string FriendsStatusText { get; private set; } = string.Empty;

        public Visibility FriendsStatusVisibility => String.IsNullOrEmpty(FriendsStatusText) ? Visibility.Collapsed : Visibility.Visible;

        public ICommand AddFavoriteCommand => new RelayCommand(AddFavorite);

        public ICommand RemoveFavoriteCommand => new RelayCommand<FavoriteGameEntryViewModel>(RemoveFavorite);

        public ICommand JoinFavoriteCommand => new RelayCommand<FavoriteGameEntryViewModel>(JoinFavorite);

        public ICommand CreateShortcutCommand => new RelayCommand<FavoriteGameEntryViewModel>(CreateShortcut);

        public ICommand RefreshFriendsCommand => new RelayCommand(() => RefreshFriends(forceAvatarRefresh: true));

        public ICommand JoinFriendCommand => new RelayCommand<InGameFriendEntryViewModel>(JoinFriend);

        public ICommand FindPlayerCommand => new RelayCommand(FindPlayer);

        public ICommand CancelFindPlayerCommand => new RelayCommand(CancelFindPlayer);

        public ICommand JoinFoundPlayerCommand => new RelayCommand(JoinFoundPlayer);

        private string _finderUsername = string.Empty;

        public string FinderUsername
        {
            get => _finderUsername;
            set
            {
                _finderUsername = value ?? string.Empty;
                OnPropertyChanged(nameof(FinderUsername));
            }
        }

        private string _finderGameInput = string.Empty;

        public string FinderGameInput
        {
            get => _finderGameInput;
            set
            {
                _finderGameInput = value ?? string.Empty;
                OnPropertyChanged(nameof(FinderGameInput));
            }
        }

        public bool FinderIsSearching { get; private set; }

        public bool FinderInputsEnabled => !FinderIsSearching;

        public Visibility FinderCancelVisibility => FinderIsSearching ? Visibility.Visible : Visibility.Collapsed;

        public string FinderStatusText { get; private set; } = string.Empty;

        public Visibility FinderStatusVisibility => String.IsNullOrEmpty(FinderStatusText) ? Visibility.Collapsed : Visibility.Visible;

        public string FinderResultText { get; private set; } = string.Empty;

        public Visibility FinderResultVisibility { get; private set; } = Visibility.Collapsed;

        private CancellationTokenSource? _finderCancellation;

        private PlayerFinderResult? _finderResult;

        public GamesViewModel()
        {
            RefreshFavorites();
            RefreshFriends();
        }

        #region Favorites

        private void RefreshFavorites()
        {
            Favorites.Clear();

            string filter = _favoriteFilterQuery.Trim().TrimStart('#').ToLower(CultureInfo.CurrentCulture);
            _totalFavorites = 0;

            foreach (var favorite in App.Favorites.Favorites)
            {
                if (favorite is null || favorite.PlaceId <= 0)
                    continue;

                _totalFavorites++;
                var entry = new FavoriteGameEntryViewModel(favorite);

                if (filter.Length == 0 || entry.FilterHaystack.Contains(filter))
                    Favorites.Add(entry);
            }

            OnPropertyChanged(nameof(FavoritesEmptyVisibility));
            OnPropertyChanged(nameof(FavoritesFilterEmptyVisibility));
        }

        private bool _addingFavorite;

        private async void AddFavorite()
        {
            const string LOG_IDENT = "GamesViewModel::AddFavorite";

            if (_addingFavorite)
                return;

            _addingFavorite = true;

            // async void: the dialog, parsing and refresh all stay inside
            // try/catch so a failure surfaces as a message, not a crash
            try
            {
                var dialog = new AddFavoriteDialog();
                dialog.ShowDialog();

                if (dialog.Result != MessageBoxResult.OK)
                    return;

                var (parsed, placeId, parseFailure) = await RobloxPlaceInfo.ParsePlaceIdAsync(dialog.Input);

                if (!parsed)
                {
                    Frontend.ShowMessageBox(
                        parseFailure == RobloxPlaceInfo.PlaceIdParseFailure.UnresolvableShareLink
                            ? Strings.Menu_Games_ShareLinkUnresolved
                            : Strings.Menu_Games_Favorites_InvalidInput,
                        MessageBoxImage.Error);
                    return;
                }

                if (App.Favorites.Contains(placeId))
                {
                    Frontend.ShowMessageBox(Strings.Menu_Games_Favorites_AlreadyExists, MessageBoxImage.Information);
                    return;
                }

                var info = await RobloxPlaceInfo.ResolveAsync(placeId);

                // re-check right before adding: the same game may
                // have been added while resolving (another window,
                // a second click that slipped past the guard)
                if (App.Favorites.Contains(placeId))
                {
                    Frontend.ShowMessageBox(Strings.Menu_Games_Favorites_AlreadyExists, MessageBoxImage.Information);
                    RefreshFavorites();
                    return;
                }

                App.Favorites.Add(placeId, info.Name);

                RefreshFavorites();
            }
            catch (IOException ex)
            {
                // JsonManager already showed the save failure and the store
                // was rolled back; just resync the list
                App.Logger.WriteLine(LOG_IDENT, "Favorite could not be saved");
                App.Logger.WriteException(LOG_IDENT, ex);

                RefreshFavorites();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to add a favorite");
                App.Logger.WriteException(LOG_IDENT, ex);

                Frontend.ShowMessageBox(Strings.Menu_Games_Favorites_AddFailed, MessageBoxImage.Error);
            }
            finally
            {
                _addingFavorite = false;
            }
        }

        private void RemoveFavorite(FavoriteGameEntryViewModel? entry)
        {
            if (entry is null)
                return;

            try
            {
                App.Favorites.Remove(entry.PlaceId);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("GamesViewModel::RemoveFavorite", $"Failed to remove favorite place {entry.PlaceId}");
                App.Logger.WriteException("GamesViewModel::RemoveFavorite", ex);

                if (ex is not IOException)
                    Frontend.ShowMessageBox(Strings.Menu_Games_Favorites_RemoveFailed, MessageBoxImage.Error);
            }

            RefreshFavorites();
        }

        // a double-click (or clicking join on two rows) while the
        // best-server query is still running would start two Tide
        // processes; only one join at a time
        private bool _joinInProgress;

        private async Task<bool> TryJoinAsync(long placeId, string? gameInstanceId, string logIdent)
        {
            if (_joinInProgress)
                return false;

            _joinInProgress = true;

            try
            {
                await GameLauncher.LaunchGameAsync(placeId, gameInstanceId);
                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(logIdent, $"Failed to launch place {placeId}");
                App.Logger.WriteException(logIdent, ex);

                Frontend.ShowMessageBox(Strings.Menu_Games_JoinFailed, MessageBoxImage.Error);
                return false;
            }
            finally
            {
                _joinInProgress = false;
            }
        }

        private async void JoinFavorite(FavoriteGameEntryViewModel? entry)
        {
            if (entry is null)
                return;

            await TryJoinAsync(entry.PlaceId, null, "GamesViewModel::JoinFavorite");
        }

        private void CreateShortcut(FavoriteGameEntryViewModel? entry)
        {
            if (entry is null)
                return;

            try
            {
                GameLauncher.CreateDesktopShortcut(entry.Favorite);

                Frontend.ShowMessageBox(String.Format(Strings.Menu_Games_Favorites_ShortcutCreated, entry.Name), MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("GamesViewModel::CreateShortcut", $"Failed to create a shortcut for place {entry.PlaceId}");
                App.Logger.WriteException("GamesViewModel::CreateShortcut", ex);

                Frontend.ShowMessageBox(Strings.Menu_Games_Favorites_ShortcutFailed, MessageBoxImage.Error);
            }
        }

        #endregion

        #region Friends

        private bool _refreshingFriends;

        private async void RefreshFriends(bool forceAvatarRefresh = false)
        {
            // the constructor and the refresh command can both call this;
            // concurrent runs would interleave the clear/add below and
            // corrupt the displayed list and status
            if (_refreshingFriends)
                return;

            _refreshingFriends = true;

            try
            {
                FriendsStatusText = Strings.Menu_Games_Friends_Loading;
                FriendsListVisibility = Visibility.Collapsed;
                NotifyFriendsChanged();

                var (status, friends) = await FriendsService.GetInGameFriendsAsync();

                _allInGameFriends = friends
                    .Select(friend => new InGameFriendEntryViewModel(friend, forceAvatarRefresh))
                    .ToList();
                ApplyFriendFilter();

                FriendsStatusText = status switch
                {
                    FriendsLoadStatus.NoAccount => Strings.Menu_Games_Friends_NoAccount,
                    FriendsLoadStatus.InvalidCookie => Strings.Menu_Games_Friends_InvalidCookie,
                    FriendsLoadStatus.Error => Strings.Menu_Games_Friends_LoadFailed,
                    _ => friends.Count == 0 ? Strings.Menu_Games_Friends_NoneInGame : string.Empty
                };

                NotifyFriendsChanged();
            }
            catch (Exception ex)
            {
                // async void: an unexpected failure must show as a load
                // error, not crash the settings window
                App.Logger.WriteLine("GamesViewModel::RefreshFriends", "Failed to load in-game friends");
                App.Logger.WriteException("GamesViewModel::RefreshFriends", ex);

                FriendsStatusText = Strings.Menu_Games_Friends_LoadFailed;
                FriendsListVisibility = Visibility.Collapsed;
                NotifyFriendsChanged();
            }
            finally
            {
                _refreshingFriends = false;
            }
        }

        private void NotifyFriendsChanged()
        {
            OnPropertyChanged(nameof(FriendsStatusText));
            OnPropertyChanged(nameof(FriendsStatusVisibility));
            OnPropertyChanged(nameof(FriendsListVisibility));
            OnPropertyChanged(nameof(FriendsCountText));
        }

        private async void JoinFriend(InGameFriendEntryViewModel? entry)
        {
            if (entry is null)
                return;

            // join the exact server the friend is on; when presence did
            // not report an instance id this is a normal place join
            await TryJoinAsync(entry.Friend.PlaceId, entry.Friend.GameInstanceId, "GamesViewModel::JoinFriend");
        }

        #endregion

        #region Player finder

        private async void FindPlayer()
        {
            if (FinderIsSearching)
                return;

            string username = FinderUsername.Trim();

            if (String.IsNullOrEmpty(username))
            {
                SetFinderStatus(Strings.Menu_Games_Finder_EnterUsername);
                return;
            }

            long placeId;

            // the cancellation source exists from the start so the
            // cancel button also works while the game input is
            // still being parsed/resolved, not only during the scan
            _finderCancellation?.Cancel();
            _finderCancellation?.Dispose();
            _finderCancellation = new CancellationTokenSource();
            var cancellationToken = _finderCancellation.Token;

            FinderIsSearching = true;
            NotifyFinderChanged();

            try
            {
                var (parsed, parsedPlaceId, parseFailure) = await RobloxPlaceInfo.ParsePlaceIdAsync(FinderGameInput, cancellationToken);
                placeId = parsedPlaceId;

                if (cancellationToken.IsCancellationRequested)
                {
                    FinderIsSearching = false;
                    NotifyFinderChanged();
                    SetFinderStatus(Strings.Menu_Games_Finder_Cancelled);
                    return;
                }

                if (!parsed)
                {
                    FinderIsSearching = false;
                    NotifyFinderChanged();

                    SetFinderStatus(parseFailure == RobloxPlaceInfo.PlaceIdParseFailure.UnresolvableShareLink
                        ? Strings.Menu_Games_ShareLinkUnresolved
                        : Strings.Menu_Games_Finder_InvalidGame);
                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                FinderIsSearching = false;
                NotifyFinderChanged();
                SetFinderStatus(Strings.Menu_Games_Finder_Cancelled);
                return;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("GamesViewModel::FindPlayer", "Failed to parse the finder game input");
                App.Logger.WriteException("GamesViewModel::FindPlayer", ex);

                FinderIsSearching = false;
                NotifyFinderChanged();

                SetFinderStatus(Strings.Menu_Games_Finder_InvalidGame);
                return;
            }

            _finderResult = null;
            FinderResultText = string.Empty;
            FinderResultVisibility = Visibility.Collapsed;

            SetFinderStatus(String.Format(Strings.Menu_Games_Finder_Searching, 0));

            var progress = new Progress<int>(checkedCount =>
                SetFinderStatus(String.Format(Strings.Menu_Games_Finder_Searching, checkedCount)));

            PlayerFinderResult result;

            try
            {
                result = await PlayerFinderService.FindPlayerAsync(username, placeId, progress, cancellationToken);
            }
            catch (Exception ex)
            {
                // async void: an unexpected finder failure shows as a
                // failed search, not a crash
                App.Logger.WriteLine("GamesViewModel::FindPlayer", "Player search failed unexpectedly");
                App.Logger.WriteException("GamesViewModel::FindPlayer", ex);

                FinderIsSearching = false;
                NotifyFinderChanged();
                SetFinderStatus(Strings.Menu_Games_Finder_Failed);
                return;
            }
            finally
            {
                FinderIsSearching = false;
                NotifyFinderChanged();
            }

            _finderResult = result;

            switch (result.Status)
            {
                case PlayerFinderStatus.Found:
                    FinderResultText = String.Format(Strings.Menu_Games_Finder_Found, result.Username, result.Playing, result.MaxPlayers);
                    FinderResultVisibility = Visibility.Visible;
                    SetFinderStatus(string.Empty);
                    break;

                case PlayerFinderStatus.UserNotFound:
                    SetFinderStatus(String.Format(Strings.Menu_Games_Finder_UserNotFound, username));
                    break;

                case PlayerFinderStatus.NotFound:
                    SetFinderStatus(result.ScanIncomplete
                        ? Strings.Menu_Games_Finder_IncompleteScan
                        : Strings.Menu_Games_Finder_NotFound);
                    break;

                case PlayerFinderStatus.TooManyServers:
                    SetFinderStatus(Strings.Menu_Games_Finder_TooManyServers);
                    break;

                case PlayerFinderStatus.Cancelled:
                    SetFinderStatus(Strings.Menu_Games_Finder_Cancelled);
                    break;

                default:
                    SetFinderStatus(Strings.Menu_Games_Finder_Failed);
                    break;
            }

            NotifyFinderChanged();
        }

        private void CancelFindPlayer()
        {
            _finderCancellation?.Cancel();
        }

        private async void JoinFoundPlayer()
        {
            if (_finderResult is null || _finderResult.Status != PlayerFinderStatus.Found)
                return;

            // join the exact server the found player is on
            await TryJoinAsync(_finderResult.PlaceId, _finderResult.GameInstanceId, "GamesViewModel::JoinFoundPlayer");
        }

        private void SetFinderStatus(string text)
        {
            FinderStatusText = text;
            OnPropertyChanged(nameof(FinderStatusText));
            OnPropertyChanged(nameof(FinderStatusVisibility));
        }

        private void NotifyFinderChanged()
        {
            OnPropertyChanged(nameof(FinderIsSearching));
            OnPropertyChanged(nameof(FinderInputsEnabled));
            OnPropertyChanged(nameof(FinderCancelVisibility));
            OnPropertyChanged(nameof(FinderResultText));
            OnPropertyChanged(nameof(FinderResultVisibility));
            OnPropertyChanged(nameof(FinderStatusText));
            OnPropertyChanged(nameof(FinderStatusVisibility));
        }

        #endregion
    }
}
