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

                if (parts.Count == 0)
                    parts.Add(PlaceIdText);

                return String.Join(" • ", parts);
            }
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

        /// <summary>1-based position in the list, for the row title.</summary>
        public int Index { get; }

        public string TitleText => String.Format(Strings.Menu_GameExplorer_Servers_ServerTitle, Index);

        public bool IsFull => Server.Playing >= Server.MaxPlayers;

        public bool IsJoinable => !IsFull;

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

                if (IsFull)
                    parts.Add(Strings.Menu_GameExplorer_Servers_Full);

                return String.Join(" • ", parts);
            }
        }

        public GameExplorerServerEntryViewModel(DiscoveryServerInstance server, int index)
        {
            Server = server;
            Index = index;
        }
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

        #endregion

        #region Recently played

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

                // one row per game, most recently played first
                var recent = entries
                    .Where(x => x is not null && x.PlaceId > 0)
                    .OrderByDescending(x => x.TimeJoined)
                    .GroupBy(x => x.PlaceId)
                    .Select(g => g.First())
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
                    favoriteNames.TryGetValue(entry.PlaceId, out string? knownName);
                    RecentGames.Add(new GameExplorerGameEntryViewModel(entry, knownName));
                }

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

        private bool _serverSortDescending = true;

        public string ServerSortText => _serverSortDescending
            ? Strings.Menu_GameExplorer_Servers_SortMostPlayers
            : Strings.Menu_GameExplorer_Servers_SortFewestPlayers;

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
            Servers.Clear();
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

            _serverSortDescending = !_serverSortDescending;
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
                    _serverSortDescending,
                    firstPage ? null : _nextServerCursor,
                    cancellationToken);

                if (generation != _serversGeneration || placeId != _selectedPlaceId)
                    return;

                if (firstPage)
                {
                    // only replace the visible list once the new page
                    // is in hand, so refresh never blanks the section
                    Servers.Clear();
                    _shownServerIds.Clear();
                }

                _serverPagesLoaded++;
                _nextServerCursor = page.NextPageCursor;

                foreach (var server in page.Servers)
                {
                    // servers can repeat across pages as players move
                    if (_shownServerIds.Add(server.Id))
                        Servers.Add(new GameExplorerServerEntryViewModel(server, Servers.Count + 1));
                }

                SetHasMoreServers(!String.IsNullOrEmpty(_nextServerCursor) && _serverPagesLoaded < MaxServerPages);

                ServerStatusText = Servers.Count == 0
                    ? Strings.Menu_GameExplorer_Servers_Empty
                    : string.Empty;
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
