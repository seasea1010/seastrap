using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    /// <summary>
    /// One game row, used for both search results and recently played
    /// games. History rows additionally carry the last-played time and
    /// (for public servers) the instance to rejoin.
    /// </summary>
    public class GameExplorerGameEntryViewModel : NotifyPropertyChangedViewModel
    {
        public long PlaceId { get; }

        public bool IsHistory { get; }

        public Visibility RejoinVisibility => IsHistory ? Visibility.Visible : Visibility.Collapsed;

        public Visibility JoinVisibility => IsHistory ? Visibility.Collapsed : Visibility.Visible;

        private long _universeId;

        public long UniverseId
        {
            get => _universeId;
            set
            {
                if (_universeId == value)
                    return;

                _universeId = value;
                OnPropertyChanged(nameof(UniverseId));

                // history entries can start without a universe id; the
                // icon can only load once resolution fills it in
                if (value > 0)
                    _ = LoadIconAsync();
            }
        }

        private string _name = string.Empty;

        // never render a blank row title: history entries start with a
        // place-id fallback until name resolution fills the real name in
        public string Name
        {
            get => String.IsNullOrWhiteSpace(_name)
                ? String.Format(Strings.Menu_Games_Favorites_PlaceId, PlaceId)
                : _name;
            set
            {
                _name = value ?? string.Empty;
                OnPropertyChanged(nameof(Name));
            }
        }

        public string? CreatorName { get; }

        public long? PlayerCount { get; }

        public DateTime? LastPlayed { get; }

        /// <summary>Recorded sessions for this game (history rows).</summary>
        public int PlayCount { get; set; }

        /// <summary>Total recorded play time (history rows).</summary>
        public TimeSpan TotalPlayTime { get; set; }

        /// <summary>
        /// The user's tags and memo for this game (item 36), read once
        /// when the row is created. Empty when neither is set.
        /// </summary>
        public string MemoTagsText { get; private set; } = string.Empty;

        public Visibility MemoTagsVisibility => String.IsNullOrEmpty(MemoTagsText) ? Visibility.Collapsed : Visibility.Visible;

        private void LoadMemoTags()
        {
            try
            {
                var entry = GameInsightsStore.GetMemo(PlaceId);

                if (entry is null)
                    return;

                var parts = new List<string>();

                if (entry.Tags.Count > 0)
                    parts.Add(String.Join(" ", entry.Tags.Select(x => "#" + x)));

                string memoFirstLine = entry.Memo.Split('\n')[0].Trim();

                if (memoFirstLine.Length > 0)
                    parts.Add(memoFirstLine);

                MemoTagsText = String.Join(" • ", parts);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("GameExplorerViewModel::LoadMemoTags", $"Failed to read the memo for place {PlaceId}");
                App.Logger.WriteException("GameExplorerViewModel::LoadMemoTags", ex);
            }
        }

        /// <summary>
        /// Server type of the last session (history rows only). Shown
        /// in the subtitle for private/reserved servers so a rejoin
        /// that falls back to a normal join is not a surprise.
        /// </summary>
        public ServerType? LastServerType { get; }

        /// <summary>
        /// The public-server instance to rejoin, when the last session
        /// has a usable one. Never bound in the UI. Private/reserved
        /// sessions deliberately get null here: rejoining those needs
        /// an access code, which GameLauncher cannot carry and which
        /// must never be shown or logged, so they rejoin as a normal
        /// launch instead.
        /// </summary>
        public string? RejoinInstanceId { get; }

        public string PlaceIdText => String.Format(Strings.Menu_Games_Favorites_PlaceId, PlaceId);

        /// <summary>
        /// Second row line, composed here so missing pieces do not
        /// leave dangling separators.
        /// </summary>
        public string SubtitleText
        {
            get
            {
                var parts = new List<string>();

                if (PlayerCount is long playerCount)
                    parts.Add(String.Format(Strings.Menu_GameExplorer_PlayersOnline, playerCount.ToString("N0", CultureInfo.CurrentCulture)));

                if (!String.IsNullOrEmpty(CreatorName))
                    parts.Add(String.Format(Strings.Menu_GameExplorer_Creator, CreatorName));

                if (LastPlayed is DateTime lastPlayed)
                    parts.Add(String.Format(Strings.Menu_GameExplorer_Recent_LastPlayed, lastPlayed.ToString("g", CultureInfo.CurrentCulture)));

                if (LastServerType is ServerType serverType && serverType != ServerType.Public)
                    parts.Add(serverType.ToTranslatedString());

                if (IsHistory && PlayCount > 0)
                    parts.Add(String.Format(Strings.Menu_GameExplorer_Recent_PlayStats, PlayCount, FormatDuration(TotalPlayTime)));

                if (parts.Count == 0)
                    parts.Add(PlaceIdText);

                return String.Join(" • ", parts);
            }
        }

        internal static string FormatDuration(TimeSpan duration)
        {
            if (duration.TotalHours >= 1)
                return String.Format(Strings.Menu_GameExplorer_Recent_DurationHours, (int)duration.TotalHours, duration.Minutes);

            return String.Format(Strings.Menu_GameExplorer_Recent_DurationMinutes, Math.Max(1, (int)Math.Ceiling(duration.TotalMinutes)));
        }

        private ImageSource? _iconImage;

        /// <summary>
        /// The game icon. Null until loaded; the row keeps a fixed-size
        /// placeholder in the meantime so the layout never jumps.
        /// </summary>
        public ImageSource? IconImage
        {
            get => _iconImage;
            private set
            {
                _iconImage = value;
                OnPropertyChanged(nameof(IconImage));
            }
        }

        private bool _iconLoadStarted;

        public GameExplorerGameEntryViewModel(DiscoveredGame game)
        {
            PlaceId = game.PlaceId;
            IsHistory = false;
            CreatorName = game.CreatorName;
            PlayerCount = game.PlayerCount;
            _name = game.Name;
            UniverseId = game.UniverseId;
            LoadMemoTags();
        }

        public GameExplorerGameEntryViewModel(ActivityHistoryEntry entry, string? knownName)
        {
            PlaceId = entry.PlaceId;
            IsHistory = true;
            LastPlayed = entry.TimeLeft >= entry.TimeJoined ? entry.TimeLeft : entry.TimeJoined;
            LastServerType = entry.ServerType;

            // same instance only for public servers with a valid
            // instance id; anything else rejoins as a normal launch
            RejoinInstanceId = entry.ServerType == ServerType.Public && Guid.TryParse(entry.JobId, out _)
                ? entry.JobId
                : null;

            _name = knownName ?? string.Empty;
            UniverseId = entry.UniverseId;
            LoadMemoTags();
        }

        private async Task LoadIconAsync()
        {
            if (_iconLoadStarted || UniverseId <= 0)
                return;

            _iconLoadStarted = true;

            try
            {
                IconImage = await RobloxRemoteImageCache.GetThumbnailImageAsync("GameIcon", UniverseId, 150);
            }
            catch (Exception ex)
            {
                // the placeholder stays; a missing icon must never
                // break the list
                App.Logger.WriteLine("GameExplorerViewModel::LoadIcon", $"Failed to load the icon for place {PlaceId}");
                App.Logger.WriteException("GameExplorerViewModel::LoadIcon", ex);
            }
        }
    }

    /// <summary>
    /// One public server row in the server browser.
    /// </summary>
    public class GameExplorerServerEntryViewModel : NotifyPropertyChangedViewModel
    {
        public DiscoveryServerInstance Server { get; }

        private int _index;

        /// <summary>1-based position in the displayed list, for the row
        /// title. Renumbered when sorting/filtering reorders rows.</summary>
        public int Index
        {
            get => _index;
            set
            {
                _index = value;
                OnPropertyChanged(nameof(Index));
                OnPropertyChanged(nameof(TitleText));
            }
        }

        public string TitleText => String.Format(Strings.Menu_GameExplorer_Servers_ServerTitle, Index);

        public bool IsFull => Server.Playing >= Server.MaxPlayers;

        public bool IsJoinable => !IsFull;

        /// <summary>Wait-for-a-slot button (item 33): only a full
        /// server needs waiting; a joinable one joins directly.</summary>
        public Visibility WaitVisibility => IsFull ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// Region of this server when Tide knows it (item 32): only
        /// servers the user has joined before can have one, because
        /// the public server list exposes neither IP nor region.
        /// Null means unknown, which is the common case.
        /// </summary>
        public string? KnownRegion { get; }

        public GameExplorerServerEntryViewModel(DiscoveryServerInstance server, int index, string? knownRegion)
            : this(server, index)
        {
            KnownRegion = knownRegion;
        }

        /// <summary>
        /// Players, FPS and ping on one line. Ping is omitted when the
        /// API did not report it.
        /// </summary>
        public string DetailText
        {
            get
            {
                var parts = new List<string>
                {
                    String.Format(Strings.Menu_GameExplorer_Servers_Players, Server.Playing, Server.MaxPlayers),
                    String.Format(Strings.Menu_GameExplorer_Servers_Fps, Server.Fps.ToString("0", CultureInfo.CurrentCulture))
                };

                if (Server.Ping is int ping)
                    parts.Add(String.Format(Strings.Menu_GameExplorer_Servers_Ping, ping));

                if (!String.IsNullOrEmpty(KnownRegion))
                    parts.Add(String.Format(Strings.Menu_GameExplorer_Servers_RegionKnown, KnownRegion));

                if (IsFull)
                    parts.Add(Strings.Menu_GameExplorer_Servers_Full);

                return String.Join(" • ", parts);
            }
        }

        public GameExplorerServerEntryViewModel(DiscoveryServerInstance server, int index)
        {
            Server = server;
            _index = index;
        }
    }

    /// <summary>One saved search condition row (item 40).</summary>
    public class GameExplorerSavedSearchEntryViewModel
    {
        public string Query { get; }

        public GameExplorerSavedSearchEntryViewModel(string query)
        {
            Query = query;
        }
    }

    /// <summary>Recent-games sort modes (item 37), persisted by name.</summary>
    public enum RecentGamesSortMode
    {
        LastPlayed,
        Name,
        PlayTime,
        PlayCount
    }

    /// <summary>
    /// Server-browser sort modes (item 31). Ping is the value Roblox
    /// itself reports per server in the list response; Tide cannot
    /// measure a listed server directly because the list exposes no
    /// address to measure against.
    /// </summary>
    public enum ServerBrowserSortMode
    {
        MostPlayers,
        FewestPlayers,
        LowestPing
    }

    public class GameExplorerViewModel : NotifyPropertyChangedViewModel
    {
        // how many recently played games to show
        private const int MaxRecentGames = 20;

        // hard caps so "load more" cannot page forever (and burn the
        // public API rate limit) on a huge result set
        private const int MaxSearchPages = 20;
        private const int MaxServerPages = 10;

        public ObservableCollection<GameExplorerGameEntryViewModel> SearchResults { get; } = new();

        public ObservableCollection<GameExplorerGameEntryViewModel> RecentGames { get; } = new();

        public ObservableCollection<GameExplorerServerEntryViewModel> Servers { get; } = new();

        public ObservableCollection<GameExplorerSavedSearchEntryViewModel> SavedSearches { get; } = new();

        public Visibility SavedSearchesVisibility => SavedSearches.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        public ICommand SearchCommand { get; }

        public ICommand CancelSearchCommand { get; }

        public ICommand LoadMoreSearchCommand { get; }

        public ICommand RefreshHistoryCommand { get; }

        public ICommand JoinGameCommand { get; }

        public ICommand RejoinGameCommand { get; }

        public ICommand ShowServersCommand { get; }

        public ICommand RefreshServersCommand { get; }

        public ICommand LoadMoreServersCommand { get; }

        public ICommand ToggleServerSortCommand { get; }

        public ICommand CloseServersCommand { get; }

        public ICommand JoinServerCommand { get; }

        public ICommand CreateShortcutCommand { get; }

        public ICommand SaveSearchCommand { get; }

        public ICommand ApplySavedSearchCommand { get; }

        public ICommand DeleteSavedSearchCommand { get; }

        public ICommand ToggleRecentSortCommand { get; }

        public ICommand WaitForSlotCommand { get; }

        public ICommand CancelWaitCommand { get; }

        public GameExplorerViewModel()
        {
            SearchCommand = new RelayCommand(Search);
            CancelSearchCommand = new RelayCommand(CancelSearch);
            LoadMoreSearchCommand = new RelayCommand(LoadMoreSearch);
            RefreshHistoryCommand = new RelayCommand(() => _ = LoadHistoryAsync());
            JoinGameCommand = new RelayCommand<GameExplorerGameEntryViewModel>(entry => _ = JoinGameAsync(entry));
            RejoinGameCommand = new RelayCommand<GameExplorerGameEntryViewModel>(entry => _ = RejoinGameAsync(entry));
            ShowServersCommand = new RelayCommand<GameExplorerGameEntryViewModel>(ShowServers);
            RefreshServersCommand = new RelayCommand(() => _ = LoadServersAsync(firstPage: true));
            LoadMoreServersCommand = new RelayCommand(() => _ = LoadServersAsync(firstPage: false));
            ToggleServerSortCommand = new RelayCommand(ToggleServerSort);
            CloseServersCommand = new RelayCommand(CloseServers);
            JoinServerCommand = new RelayCommand<GameExplorerServerEntryViewModel>(entry => _ = JoinServerAsync(entry));
            CreateShortcutCommand = new RelayCommand<GameExplorerGameEntryViewModel>(CreateDesktopShortcut);
            SaveSearchCommand = new RelayCommand(SaveCurrentSearch);
            ApplySavedSearchCommand = new RelayCommand<GameExplorerSavedSearchEntryViewModel>(ApplySavedSearch);
            DeleteSavedSearchCommand = new RelayCommand<GameExplorerSavedSearchEntryViewModel>(DeleteSavedSearch);
            ToggleRecentSortCommand = new RelayCommand(ToggleRecentSort);
            WaitForSlotCommand = new RelayCommand<GameExplorerServerEntryViewModel>(entry => _ = WaitForSlotAsync(entry));
            CancelWaitCommand = new RelayCommand(CancelWait);

            // restore the persisted sort choices (item 37)
            if (Enum.TryParse(GameInsightsStore.RecentSort, out RecentGamesSortMode recentSort))
                _recentSortMode = recentSort;

            if (Enum.TryParse(GameInsightsStore.ServerSort, out ServerBrowserSortMode serverSort))
                _serverSortMode = serverSort;

            ReloadSavedSearches();

            _ = LoadHistoryAsync();
        }

        /// <summary>
        /// Cancel every in-flight request. Called when the page is
        /// unloaded so a navigated-away page stops hitting the API.
        /// </summary>
        public void CancelPending()
        {
            _searchCancellation?.Cancel();
            _historyCancellation?.Cancel();
            _serversCancellation?.Cancel();
            CancelWait();
        }

        #region Joining

        private string _joinStatusText = string.Empty;

        public string JoinStatusText
        {
            get => _joinStatusText;
            private set
            {
                _joinStatusText = value;
                OnPropertyChanged(nameof(JoinStatusText));
            }
        }

        // a double-click (or clicking join on two rows) while the
        // best-server query is still running would start two Tide
        // processes; only one join at a time
        private bool _joinInProgress;

        private async Task TryJoinAsync(long placeId, string? gameInstanceId, string logIdent)
        {
            if (_joinInProgress || placeId <= 0)
                return;

            _joinInProgress = true;
            JoinStatusText = Strings.Menu_GameExplorer_Joining;

            try
            {
                await GameLauncher.LaunchGameAsync(placeId, gameInstanceId);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(logIdent, $"Failed to launch place {placeId}");
                App.Logger.WriteException(logIdent, ex);

                Frontend.ShowMessageBox(Strings.Menu_Games_JoinFailed, MessageBoxImage.Error);
            }
            finally
            {
                _joinInProgress = false;
                JoinStatusText = string.Empty;
            }
        }

        private async Task JoinGameAsync(GameExplorerGameEntryViewModel? entry)
        {
            if (entry is null)
                return;

            await TryJoinAsync(entry.PlaceId, null, "GameExplorerViewModel::JoinGame");
        }

        private async Task RejoinGameAsync(GameExplorerGameEntryViewModel? entry)
        {
            if (entry is null)
                return;

            // same public-server instance when the history entry has a
            // usable one; otherwise a normal launch
            await TryJoinAsync(entry.PlaceId, entry.RejoinInstanceId, "GameExplorerViewModel::RejoinGame");
        }

        private async Task JoinServerAsync(GameExplorerServerEntryViewModel? entry)
        {
            if (entry is null || entry.IsFull || _selectedPlaceId <= 0)
                return;

            // joining a specific instance bypasses best-server
            // selection inside GameLauncher, as it should
            await TryJoinAsync(_selectedPlaceId, entry.Server.Id, "GameExplorerViewModel::JoinServer");
        }

        private void CreateDesktopShortcut(GameExplorerGameEntryViewModel? entry)
        {
            if (entry is null || entry.PlaceId <= 0)
                return;

            try
            {
                var result = GameShortcutService.CreateDesktopShortcut(entry.PlaceId, entry.Name);

                if (result.Status == GameShortcutCreateStatus.AlreadyExists)
                {
                    string fileName = GameShortcutService.GetShortcutFileName(entry.PlaceId, entry.Name);

                    var answer = Frontend.ShowMessageBox(
                        String.Format(Strings.Menu_Games_DesktopShortcut_OverwriteConfirm, fileName),
                        MessageBoxImage.Question,
                        MessageBoxButton.YesNo);

                    if (answer != MessageBoxResult.Yes)
                        return;

                    result = GameShortcutService.CreateDesktopShortcut(entry.PlaceId, entry.Name, overwrite: true);
                }

                if (result.Created)
                {
                    Frontend.ShowMessageBox(
                        String.Format(Strings.Menu_Games_DesktopShortcut_Created, entry.Name),
                        MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("GameExplorerViewModel::CreateDesktopShortcut", $"Failed to create a desktop shortcut for place {entry.PlaceId}");
                App.Logger.WriteException("GameExplorerViewModel::CreateDesktopShortcut", ex);
                Frontend.ShowMessageBox(Strings.Menu_Games_DesktopShortcut_Failed, MessageBoxImage.Error);
            }
        }

        #endregion

        #region Search

        private string _searchQuery = string.Empty;

        public string SearchQuery
        {
            get => _searchQuery;
            set
            {
                _searchQuery = value;
                OnPropertyChanged(nameof(SearchQuery));
            }
        }

        private bool _isSearching;

        public bool IsSearching
        {
            get => _isSearching;
            private set
            {
                _isSearching = value;
                NotifySearchStateChanged();
            }
        }

        private bool _isLoadingMoreSearch;

        public bool IsLoadingMoreSearch
        {
            get => _isLoadingMoreSearch;
            private set
            {
                _isLoadingMoreSearch = value;
                NotifySearchStateChanged();
            }
        }

        public bool SearchButtonEnabled => !IsSearching && !IsLoadingMoreSearch;

        public Visibility SearchBusyVisibility => IsSearching || IsLoadingMoreSearch ? Visibility.Visible : Visibility.Collapsed;

        public Visibility CancelSearchVisibility => IsSearching || IsLoadingMoreSearch ? Visibility.Visible : Visibility.Collapsed;

        private string _searchStatusText = string.Empty;

        public string SearchStatusText
        {
            get => _searchStatusText;
            private set
            {
                _searchStatusText = value;
                OnPropertyChanged(nameof(SearchStatusText));
            }
        }

        private bool _hasMoreSearchResults;

        public Visibility LoadMoreSearchVisibility => _hasMoreSearchResults ? Visibility.Visible : Visibility.Collapsed;

        public bool LoadMoreSearchEnabled => !IsSearching && !IsLoadingMoreSearch;

        private CancellationTokenSource? _searchCancellation;

        // bumped on every new search/cancel so a late response from a
        // superseded search can never overwrite newer results
        private int _searchGeneration;

        private string _activeSearchQuery = string.Empty;
        private string _activeSearchSessionId = string.Empty;
        private string? _nextSearchPageToken;
        private int _searchPagesLoaded;
        private readonly HashSet<long> _shownSearchPlaceIds = new();

        private void NotifySearchStateChanged()
        {
            OnPropertyChanged(nameof(IsSearching));
            OnPropertyChanged(nameof(IsLoadingMoreSearch));
            OnPropertyChanged(nameof(SearchButtonEnabled));
            OnPropertyChanged(nameof(SearchBusyVisibility));
            OnPropertyChanged(nameof(CancelSearchVisibility));
            OnPropertyChanged(nameof(LoadMoreSearchEnabled));
        }

        private void SetHasMoreSearchResults(bool value)
        {
            _hasMoreSearchResults = value;
            OnPropertyChanged(nameof(LoadMoreSearchVisibility));
        }

        private void Search()
        {
            string query = SearchQuery.Trim();

            if (String.IsNullOrEmpty(query))
            {
                SearchStatusText = Strings.Menu_GameExplorer_Search_EnterQuery;
                return;
            }

            // a new search supersedes any in-flight one
            _searchCancellation?.Cancel();
            _searchCancellation?.Dispose();
            _searchCancellation = new CancellationTokenSource();

            int generation = ++_searchGeneration;

            _activeSearchQuery = query;
            _activeSearchSessionId = Guid.NewGuid().ToString();
            _nextSearchPageToken = null;
            _searchPagesLoaded = 0;
            _shownSearchPlaceIds.Clear();

            SearchResults.Clear();
            SetHasMoreSearchResults(false);
            SearchStatusText = Strings.Menu_GameExplorer_Search_Searching;
            IsLoadingMoreSearch = false;
            IsSearching = true;

            _ = SearchPageAsync(firstPage: true, generation, _searchCancellation.Token);
        }

        private void LoadMoreSearch()
        {
            if (IsSearching || IsLoadingMoreSearch || String.IsNullOrEmpty(_nextSearchPageToken))
                return;

            // cancelling a page load kills the token, but the results
            // and page token are still good; page on with a fresh one
            if (_searchCancellation is null || _searchCancellation.IsCancellationRequested)
            {
                _searchCancellation?.Dispose();
                _searchCancellation = new CancellationTokenSource();
            }

            IsLoadingMoreSearch = true;
            SearchStatusText = Strings.Menu_GameExplorer_Search_Searching;

            _ = SearchPageAsync(firstPage: false, _searchGeneration, _searchCancellation?.Token ?? CancellationToken.None);
        }

        private void CancelSearch()
        {
            if (!IsSearching && !IsLoadingMoreSearch)
                return;

            _searchGeneration++;
            _searchCancellation?.Cancel();
            IsSearching = false;
            IsLoadingMoreSearch = false;
            SearchStatusText = Strings.Menu_Games_Finder_Cancelled;
        }

        private async Task SearchPageAsync(bool firstPage, int generation, CancellationToken cancellationToken)
        {
            const string LOG_IDENT = "GameExplorerViewModel::SearchPage";

            try
            {
                var page = await GameDiscoveryService.SearchGamesAsync(
                    _activeSearchQuery,
                    _activeSearchSessionId,
                    firstPage ? null : _nextSearchPageToken,
                    cancellationToken);

                if (generation != _searchGeneration)
                    return;

                _searchPagesLoaded++;
                _nextSearchPageToken = page.NextPageToken;

                // feed the concurrent-player history (item 38) in one
                // batched write; the store throttles repeats itself
                GameInsightsStore.RecordSnapshots(page.Games
                    .Where(x => x.PlayerCount is not null)
                    .Select(x => (x.PlaceId, x.PlayerCount!.Value)));

                foreach (var game in page.Games)
                {
                    // omni-search can repeat a game on later pages
                    if (_shownSearchPlaceIds.Add(game.PlaceId))
                        SearchResults.Add(new GameExplorerGameEntryViewModel(game));
                }

                SetHasMoreSearchResults(!String.IsNullOrEmpty(_nextSearchPageToken) && _searchPagesLoaded < MaxSearchPages);

                SearchStatusText = SearchResults.Count == 0
                    ? Strings.Menu_GameExplorer_Search_NoResults
                    : string.Empty;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // superseded or cancelled by the user; the newer search
                // (or CancelSearch) owns the status text now
            }
            catch (Exception ex)
            {
                if (generation != _searchGeneration)
                    return;

                App.Logger.WriteLine(LOG_IDENT, "Game search failed");
                App.Logger.WriteException(LOG_IDENT, ex);

                // results already shown stay shown; only the status
                // line reports the failure
                SearchStatusText = FormatDiscoveryError(ex, Strings.Menu_GameExplorer_Search_Failed);
            }
            finally
            {
                if (generation == _searchGeneration)
                {
                    IsSearching = false;
                    IsLoadingMoreSearch = false;
                }
            }
        }

        #region Saved searches (40)

        private void ReloadSavedSearches()
        {
            SavedSearches.Clear();

            foreach (var saved in GameInsightsStore.GetSavedSearches())
                SavedSearches.Add(new GameExplorerSavedSearchEntryViewModel(saved.Query));

            OnPropertyChanged(nameof(SavedSearchesVisibility));
        }

        private void SaveCurrentSearch()
        {
            string query = SearchQuery.Trim();

            if (String.IsNullOrEmpty(query))
            {
                SearchStatusText = Strings.Menu_GameExplorer_Search_EnterQuery;
                return;
            }

            if (GameInsightsStore.AddSavedSearch(query))
            {
                ReloadSavedSearches();
                SearchStatusText = Strings.Menu_GameExplorer_SavedSearches_Saved;
            }
        }

        private void ApplySavedSearch(GameExplorerSavedSearchEntryViewModel? entry)
        {
            if (entry is null)
                return;

            SearchQuery = entry.Query;
            Search();
        }

        private void DeleteSavedSearch(GameExplorerSavedSearchEntryViewModel? entry)
        {
            if (entry is null)
                return;

            GameInsightsStore.RemoveSavedSearch(entry.Query);
            ReloadSavedSearches();
        }

        #endregion

        #endregion

        #region Recently played

        private RecentGamesSortMode _recentSortMode = RecentGamesSortMode.LastPlayed;

        public string RecentSortText => _recentSortMode switch
        {
            RecentGamesSortMode.Name => Strings.Menu_GameExplorer_Recent_SortName,
            RecentGamesSortMode.PlayTime => Strings.Menu_GameExplorer_Recent_SortPlayTime,
            RecentGamesSortMode.PlayCount => Strings.Menu_GameExplorer_Recent_SortPlayCount,
            _ => Strings.Menu_GameExplorer_Recent_SortLastPlayed
        };

        private void ToggleRecentSort()
        {
            _recentSortMode = _recentSortMode switch
            {
                RecentGamesSortMode.LastPlayed => RecentGamesSortMode.Name,
                RecentGamesSortMode.Name => RecentGamesSortMode.PlayTime,
                RecentGamesSortMode.PlayTime => RecentGamesSortMode.PlayCount,
                _ => RecentGamesSortMode.LastPlayed
            };

            // persisted so the choice survives restarts (item 37)
            GameInsightsStore.RecentSort = _recentSortMode.ToString();
            OnPropertyChanged(nameof(RecentSortText));
            ApplyRecentSort();
        }

        private void ApplyRecentSort()
        {
            if (RecentGames.Count < 2)
                return;

            var sorted = _recentSortMode switch
            {
                RecentGamesSortMode.Name => RecentGames
                    .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToList(),
                RecentGamesSortMode.PlayTime => RecentGames
                    .OrderByDescending(x => x.TotalPlayTime)
                    .ThenByDescending(x => x.LastPlayed)
                    .ToList(),
                RecentGamesSortMode.PlayCount => RecentGames
                    .OrderByDescending(x => x.PlayCount)
                    .ThenByDescending(x => x.LastPlayed)
                    .ToList(),
                _ => RecentGames
                    .OrderByDescending(x => x.LastPlayed)
                    .ToList()
            };

            RecentGames.Clear();

            foreach (var row in sorted)
                RecentGames.Add(row);
        }

        private bool _isLoadingHistory;

        public bool IsLoadingHistory
        {
            get => _isLoadingHistory;
            private set
            {
                _isLoadingHistory = value;
                OnPropertyChanged(nameof(IsLoadingHistory));
                OnPropertyChanged(nameof(RefreshHistoryEnabled));
                OnPropertyChanged(nameof(HistoryBusyVisibility));
            }
        }

        public bool RefreshHistoryEnabled => !IsLoadingHistory;

        public Visibility HistoryBusyVisibility => IsLoadingHistory ? Visibility.Visible : Visibility.Collapsed;

        private string _historyStatusText = string.Empty;

        public string HistoryStatusText
        {
            get => _historyStatusText;
            private set
            {
                _historyStatusText = value;
                OnPropertyChanged(nameof(HistoryStatusText));
            }
        }

        private CancellationTokenSource? _historyCancellation;
        private int _historyGeneration;

        private async Task LoadHistoryAsync()
        {
            const string LOG_IDENT = "GameExplorerViewModel::LoadHistory";

            _historyCancellation?.Cancel();
            _historyCancellation?.Dispose();
            _historyCancellation = new CancellationTokenSource();
            CancellationToken cancellationToken = _historyCancellation.Token;

            int generation = ++_historyGeneration;

            IsLoadingHistory = true;
            HistoryStatusText = Strings.Menu_GameExplorer_Recent_Loading;

            try
            {
                // GetEntries takes an inter-process lock (up to 5s) and
                // reads the history file; keep that off the UI thread.
                // The awaits here capture the UI context, so collection
                // updates below still happen on it.
                var entries = await Task.Run(ActivityHistoryManager.GetEntries, cancellationToken);

                if (generation != _historyGeneration)
                    return;

                // one row per game, most recently played first, with
                // session count and total play time aggregated for the
                // sort modes (item 37)
                var recent = entries
                    .Where(x => x is not null && x.PlaceId > 0)
                    .GroupBy(x => x.PlaceId)
                    .Select(g => new
                    {
                        Latest = g.OrderByDescending(x => x.TimeJoined).First(),
                        PlayCount = g.Count(),
                        TotalPlayTime = TimeSpan.FromTicks(g.Sum(x => x.Duration.Ticks))
                    })
                    .OrderByDescending(x => x.Latest.TimeJoined)
                    .Take(MaxRecentGames)
                    .ToList();

                // names the user already saved as favorites are known
                // locally; no need to wait on the API for those rows
                var favoriteNames = new Dictionary<long, string>();

                try
                {
                    foreach (var favorite in App.Favorites.Favorites)
                    {
                        if (favorite is not null && favorite.PlaceId > 0 && !String.IsNullOrWhiteSpace(favorite.Name))
                            favoriteNames[favorite.PlaceId] = favorite.Name;
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to read favorite names for the history list");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }

                RecentGames.Clear();

                foreach (var entry in recent)
                {
                    favoriteNames.TryGetValue(entry.Latest.PlaceId, out string? knownName);
                    RecentGames.Add(new GameExplorerGameEntryViewModel(entry.Latest, knownName)
                    {
                        PlayCount = entry.PlayCount,
                        TotalPlayTime = entry.TotalPlayTime
                    });
                }

                ApplyRecentSort();

                HistoryStatusText = RecentGames.Count == 0
                    ? Strings.Menu_GameExplorer_Recent_Empty
                    : string.Empty;

                if (RecentGames.Count == 0)
                    return;

                // rows are on screen; name resolution below is
                // decorative and must not block refreshing
                IsLoadingHistory = false;

                // resolve real names/universe ids best-effort; rows keep
                // their fallback labels if this fails
                var details = await GameDiscoveryService.ResolvePlacesAsync(
                    RecentGames.Select(x => x.PlaceId).ToList(),
                    cancellationToken);

                if (generation != _historyGeneration)
                    return;

                foreach (var row in RecentGames)
                {
                    if (!details.TryGetValue(row.PlaceId, out var detail))
                        continue;

                    if (!String.IsNullOrWhiteSpace(detail.Name))
                        row.Name = detail.Name.Trim();

                    if (detail.UniverseId > 0)
                        row.UniverseId = detail.UniverseId;
                }

                // names may have changed under the name sort
                if (_recentSortMode == RecentGamesSortMode.Name)
                    ApplyRecentSort();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // superseded by a refresh or page unload
            }
            catch (Exception ex)
            {
                if (generation != _historyGeneration)
                    return;

                // history is a convenience section; a failure shows as
                // an empty list, never a crash
                App.Logger.WriteLine(LOG_IDENT, "Failed to load recently played games");
                App.Logger.WriteException(LOG_IDENT, ex);

                RecentGames.Clear();
                HistoryStatusText = Strings.Menu_GameExplorer_Recent_Empty;
            }
            finally
            {
                if (generation == _historyGeneration)
                    IsLoadingHistory = false;
            }
        }

        #endregion

        #region Server browser

        private long _selectedPlaceId;

        private string _selectedGameName = string.Empty;

        public string SelectedGameName
        {
            get => _selectedGameName;
            private set
            {
                _selectedGameName = value;
                OnPropertyChanged(nameof(SelectedGameName));
            }
        }

        private string _selectedGamePlaceIdText = string.Empty;

        public string SelectedGamePlaceIdText
        {
            get => _selectedGamePlaceIdText;
            private set
            {
                _selectedGamePlaceIdText = value;
                OnPropertyChanged(nameof(SelectedGamePlaceIdText));
            }
        }

        public Visibility ServersSectionVisibility => _selectedPlaceId > 0 ? Visibility.Visible : Visibility.Collapsed;

        private ServerBrowserSortMode _serverSortMode = ServerBrowserSortMode.MostPlayers;

        public string ServerSortText => _serverSortMode switch
        {
            ServerBrowserSortMode.FewestPlayers => Strings.Menu_GameExplorer_Servers_SortFewestPlayers,
            ServerBrowserSortMode.LowestPing => Strings.Menu_GameExplorer_Servers_SortLowestPing,
            _ => Strings.Menu_GameExplorer_Servers_SortMostPlayers
        };

        // every loaded server, before region filtering / ping sorting;
        // Servers is the displayed projection of this list
        private readonly List<GameExplorerServerEntryViewModel> _allServers = new();

        private string _regionFilterQuery = string.Empty;

        /// <summary>
        /// Region filter (item 32). Matches only servers whose region
        /// Tide actually knows (joined before); unknown-region servers
        /// are hidden while a filter is typed, which the note under
        /// the box states plainly.
        /// </summary>
        public string RegionFilterQuery
        {
            get => _regionFilterQuery;
            set
            {
                _regionFilterQuery = value ?? string.Empty;
                OnPropertyChanged(nameof(RegionFilterQuery));
                RebuildServerList();
            }
        }

        private void RebuildServerList(bool forceStatus = false)
        {
            string filter = _regionFilterQuery.Trim();

            IEnumerable<GameExplorerServerEntryViewModel> rows = _allServers;

            if (filter.Length > 0)
            {
                rows = rows.Where(x => x.KnownRegion is not null
                    && x.KnownRegion.Contains(filter, StringComparison.CurrentCultureIgnoreCase));
            }

            // ping ordering is client-side over the loaded pages: the
            // API sorts by player count only. Servers that did not
            // report a ping go last instead of pretending to be fast.
            if (_serverSortMode == ServerBrowserSortMode.LowestPing)
            {
                rows = rows
                    .OrderBy(x => x.Server.Ping is null)
                    .ThenBy(x => x.Server.Ping ?? Int32.MaxValue)
                    .ThenByDescending(x => x.Server.Playing);
            }

            var list = rows.ToList();

            Servers.Clear();

            for (int i = 0; i < list.Count; i++)
            {
                list[i].Index = i + 1;
                Servers.Add(list[i]);
            }

            if (_selectedPlaceId > 0 && (forceStatus || (!IsLoadingServers && !IsLoadingMoreServers)))
            {
                ServerStatusText = _allServers.Count == 0
                    ? Strings.Menu_GameExplorer_Servers_Empty
                    : filter.Length > 0
                        ? String.Format(Strings.Menu_GameExplorer_Servers_FilteredCount, Servers.Count, _allServers.Count)
                        : string.Empty;
            }
        }

        private bool _isLoadingServers;

        public bool IsLoadingServers
        {
            get => _isLoadingServers;
            private set
            {
                _isLoadingServers = value;
                NotifyServerStateChanged();
            }
        }

        private bool _isLoadingMoreServers;

        public bool IsLoadingMoreServers
        {
            get => _isLoadingMoreServers;
            private set
            {
                _isLoadingMoreServers = value;
                NotifyServerStateChanged();
            }
        }

        public Visibility ServersBusyVisibility => IsLoadingServers || IsLoadingMoreServers ? Visibility.Visible : Visibility.Collapsed;

        public bool RefreshServersEnabled => !IsLoadingServers && !IsLoadingMoreServers;

        private string _serverStatusText = string.Empty;

        public string ServerStatusText
        {
            get => _serverStatusText;
            private set
            {
                _serverStatusText = value;
                OnPropertyChanged(nameof(ServerStatusText));
            }
        }

        private bool _hasMoreServers;

        public Visibility LoadMoreServersVisibility => _hasMoreServers ? Visibility.Visible : Visibility.Collapsed;

        public bool LoadMoreServersEnabled => !IsLoadingServers && !IsLoadingMoreServers;

        private CancellationTokenSource? _serversCancellation;
        private int _serversGeneration;
        private string? _nextServerCursor;
        private int _serverPagesLoaded;
        private readonly HashSet<string> _shownServerIds = new(StringComparer.OrdinalIgnoreCase);

        private void NotifyServerStateChanged()
        {
            OnPropertyChanged(nameof(IsLoadingServers));
            OnPropertyChanged(nameof(IsLoadingMoreServers));
            OnPropertyChanged(nameof(ServersBusyVisibility));
            OnPropertyChanged(nameof(RefreshServersEnabled));
            OnPropertyChanged(nameof(LoadMoreServersEnabled));
        }

        private void SetHasMoreServers(bool value)
        {
            _hasMoreServers = value;
            OnPropertyChanged(nameof(LoadMoreServersVisibility));
        }

        private void ShowServers(GameExplorerGameEntryViewModel? entry)
        {
            if (entry is null)
                return;

            CancelWait();
            WaitStatusText = string.Empty;
            _selectedPlaceId = entry.PlaceId;
            SelectedGameName = entry.Name;
            SelectedGamePlaceIdText = entry.PlaceIdText;
            OnPropertyChanged(nameof(ServersSectionVisibility));

            _ = LoadServersAsync(firstPage: true);
        }

        private void CloseServers()
        {
            _serversGeneration++;
            _serversCancellation?.Cancel();

            _selectedPlaceId = 0;
            SelectedGameName = string.Empty;
            SelectedGamePlaceIdText = string.Empty;
            CancelWait();
            Servers.Clear();
            _allServers.Clear();
            _shownServerIds.Clear();
            _nextServerCursor = null;
            SetHasMoreServers(false);
            ServerStatusText = string.Empty;
            IsLoadingServers = false;
            IsLoadingMoreServers = false;

            OnPropertyChanged(nameof(ServersSectionVisibility));
        }

        private void ToggleServerSort()
        {
            if (_selectedPlaceId <= 0)
                return;

            _serverSortMode = _serverSortMode switch
            {
                ServerBrowserSortMode.MostPlayers => ServerBrowserSortMode.FewestPlayers,
                ServerBrowserSortMode.FewestPlayers => ServerBrowserSortMode.LowestPing,
                _ => ServerBrowserSortMode.MostPlayers
            };

            GameInsightsStore.ServerSort = _serverSortMode.ToString();
            OnPropertyChanged(nameof(ServerSortText));

            _ = LoadServersAsync(firstPage: true);
        }

        private async Task LoadServersAsync(bool firstPage)
        {
            const string LOG_IDENT = "GameExplorerViewModel::LoadServers";

            if (_selectedPlaceId <= 0)
                return;

            if (!firstPage && (IsLoadingServers || IsLoadingMoreServers || String.IsNullOrEmpty(_nextServerCursor)))
                return;

            if (firstPage)
            {
                // a fresh list (new game, refresh, sort change)
                // supersedes any in-flight server request
                _serversCancellation?.Cancel();
                _serversCancellation?.Dispose();
                _serversCancellation = new CancellationTokenSource();
                _nextServerCursor = null;
                _serverPagesLoaded = 0;

                IsLoadingMoreServers = false;
                IsLoadingServers = true;
            }
            else
            {
                IsLoadingMoreServers = true;
            }

            int generation = firstPage ? ++_serversGeneration : _serversGeneration;
            long placeId = _selectedPlaceId;
            CancellationToken cancellationToken = _serversCancellation?.Token ?? CancellationToken.None;

            ServerStatusText = Strings.Menu_GameExplorer_Servers_Loading;

            try
            {
                var page = await GameDiscoveryService.GetServersAsync(
                    placeId,
                    _serverSortMode != ServerBrowserSortMode.FewestPlayers,
                    firstPage ? null : _nextServerCursor,
                    cancellationToken);

                if (generation != _serversGeneration || placeId != _selectedPlaceId)
                    return;

                if (firstPage)
                {
                    // only replace the visible list once the new page
                    // is in hand, so refresh never blanks the section
                    _allServers.Clear();
                    _shownServerIds.Clear();
                }

                _serverPagesLoaded++;
                _nextServerCursor = page.NextPageCursor;

                foreach (var server in page.Servers)
                {
                    // servers can repeat across pages as players move
                    if (_shownServerIds.Add(server.Id))
                    {
                        _allServers.Add(new GameExplorerServerEntryViewModel(
                            server,
                            _allServers.Count + 1,
                            GameInsightsStore.GetKnownRegion(server.Id)));
                    }
                }

                SetHasMoreServers(!String.IsNullOrEmpty(_nextServerCursor) && _serverPagesLoaded < MaxServerPages);

                // the loading flags clear in finally, after this;
                // force the status line to its post-load text now
                RebuildServerList(forceStatus: true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // superseded by a newer selection/refresh or closed
            }
            catch (Exception ex)
            {
                if (generation != _serversGeneration || placeId != _selectedPlaceId)
                    return;

                App.Logger.WriteLine(LOG_IDENT, $"Failed to load servers for place {placeId}");
                App.Logger.WriteException(LOG_IDENT, ex);

                // the previous list stays visible on a refresh failure
                ServerStatusText = FormatDiscoveryError(ex, Strings.Menu_GameExplorer_Servers_Failed);
            }
            finally
            {
                if (generation == _serversGeneration)
                {
                    IsLoadingServers = false;
                    IsLoadingMoreServers = false;
                }
            }
        }

        #region Wait for a slot (33)

        // poll cadence and caps: one server-list request every 20s,
        // at most 30 polls (~10 minutes), so waiting never turns into
        // hammering the public API
        private static readonly TimeSpan WaitPollInterval = TimeSpan.FromSeconds(20);
        private const int MaxWaitPolls = 30;
        private const int MaxWaitPagesPerPoll = 3;
        private const int MaxWaitMisses = 3;

        private CancellationTokenSource? _waitCancellation;

        private string _waitStatusText = string.Empty;

        public string WaitStatusText
        {
            get => _waitStatusText;
            private set
            {
                _waitStatusText = value;
                OnPropertyChanged(nameof(WaitStatusText));
                OnPropertyChanged(nameof(WaitStatusVisibility));
            }
        }

        public Visibility WaitStatusVisibility => String.IsNullOrEmpty(WaitStatusText) ? Visibility.Collapsed : Visibility.Visible;

        public Visibility CancelWaitVisibility => _waitCancellation is null ? Visibility.Collapsed : Visibility.Visible;

        private void CancelWait()
        {
            if (_waitCancellation is null)
                return;

            // not disposed: the waiting loop may still be observing
            // the token, and disposing under it can fault the delay
            _waitCancellation.Cancel();
            _waitCancellation = null;
            OnPropertyChanged(nameof(CancelWaitVisibility));
        }

        /// <summary>
        /// Watch a full server and join automatically as soon as a
        /// slot opens (item 33). The instance is looked up in the
        /// first pages of the server list; if it cannot be found
        /// repeatedly it has closed (or filled beyond the scanned
        /// pages) and waiting stops with that said plainly. A 429
        /// pauses for the reported retry time instead of retrying
        /// into the limit.
        /// </summary>
        private async Task WaitForSlotAsync(GameExplorerServerEntryViewModel? entry)
        {
            const string LOG_IDENT = "GameExplorerViewModel::WaitForSlot";

            if (entry is null || _selectedPlaceId <= 0 || _waitCancellation is not null)
                return;

            long placeId = _selectedPlaceId;
            string instanceId = entry.Server.Id;

            _waitCancellation = new CancellationTokenSource();
            CancellationToken cancellationToken = _waitCancellation.Token;
            OnPropertyChanged(nameof(CancelWaitVisibility));

            int misses = 0;

            try
            {
                for (int poll = 1; poll <= MaxWaitPolls; poll++)
                {
                    WaitStatusText = String.Format(Strings.Menu_GameExplorer_Servers_Waiting, poll, MaxWaitPolls);

                    DiscoveryServerInstance? found = null;
                    string? cursor = null;

                    try
                    {
                        for (int pageIndex = 0; pageIndex < MaxWaitPagesPerPoll; pageIndex++)
                        {
                            var page = await GameDiscoveryService.GetServersAsync(
                                placeId, sortDescending: true, cursor, cancellationToken);

                            found = page.Servers.FirstOrDefault(x =>
                                String.Equals(x.Id, instanceId, StringComparison.OrdinalIgnoreCase));

                            if (found is not null || String.IsNullOrEmpty(page.NextPageCursor))
                                break;

                            cursor = page.NextPageCursor;
                        }
                    }
                    catch (GameDiscoveryException ex) when (ex.Kind == GameDiscoveryErrorKind.RateLimited)
                    {
                        int waitSeconds = Math.Clamp(ex.RetryAfterSeconds ?? 60, 5, 600);
                        WaitStatusText = String.Format(Strings.Menu_GameExplorer_Servers_WaitRateLimited, waitSeconds);
                        await Task.Delay(TimeSpan.FromSeconds(waitSeconds), cancellationToken);
                        continue;
                    }

                    if (found is not null && found.Playing < found.MaxPlayers)
                    {
                        WaitStatusText = Strings.Menu_GameExplorer_Servers_WaitJoined;
                        CancelWait();
                        await TryJoinAsync(placeId, instanceId, LOG_IDENT);
                        return;
                    }

                    misses = found is null ? misses + 1 : 0;

                    if (misses >= MaxWaitMisses)
                    {
                        WaitStatusText = Strings.Menu_GameExplorer_Servers_WaitNotFound;
                        return;
                    }

                    if (poll < MaxWaitPolls)
                        await Task.Delay(WaitPollInterval, cancellationToken);
                }

                WaitStatusText = Strings.Menu_GameExplorer_Servers_WaitGaveUp;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                WaitStatusText = Strings.Menu_GameExplorer_Servers_WaitCancelled;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Waiting for a slot in place {placeId} failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                WaitStatusText = Strings.Menu_GameExplorer_Servers_WaitFailed;
            }
            finally
            {
                // CancelWait may already have run (slot found); only
                // clear state that is still ours
                if (_waitCancellation is not null && _waitCancellation.Token == cancellationToken)
                    CancelWait();
            }
        }

        #endregion

        #endregion

        /// <summary>
        /// Map a discovery failure to a status line: rate limiting gets
        /// its own message (with the wait, when Roblox reported one),
        /// everything else the section's generic failure text.
        /// </summary>
        private static string FormatDiscoveryError(Exception ex, string fallback)
        {
            if (ex is GameDiscoveryException discovery && discovery.Kind == GameDiscoveryErrorKind.RateLimited)
            {
                return discovery.RetryAfterSeconds is int seconds && seconds > 0
                    ? String.Format(Strings.Menu_GameExplorer_RateLimited, seconds)
                    : Strings.Menu_GameExplorer_RateLimitedGeneric;
            }

            return fallback;
        }
    }
}
