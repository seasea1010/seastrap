using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    /// <summary>One favorite game in the insights pickers.</summary>
    public class GameInsightsGameEntryViewModel
    {
        public long PlaceId { get; }

        public string Name { get; }

        public GameInsightsGameEntryViewModel(long placeId, string name)
        {
            PlaceId = placeId;
            Name = name;
        }

        public override string ToString() => Name;
    }

    /// <summary>One row of the favorite-game event calendar (item 39).</summary>
    public class GameInsightsEventEntryViewModel
    {
        public string TitleText { get; }

        public string DetailText { get; }

        public GameInsightsEventEntryViewModel(FavoriteGameEventInfo gameEvent)
        {
            string title = String.IsNullOrWhiteSpace(gameEvent.Title)
                ? Strings.Notifications_FavoriteGameEvent_UntitledEvent
                : gameEvent.Title;

            TitleText = $"{gameEvent.GameName} • {title}";

            var now = DateTimeOffset.UtcNow;
            bool ongoing = gameEvent.StartUtc is DateTimeOffset start && start <= now
                && (gameEvent.EndUtc is null || gameEvent.EndUtc > now);

            if (ongoing)
            {
                DetailText = gameEvent.EndUtc is DateTimeOffset end
                    ? String.Format(Strings.Menu_GameInsights_Events_OngoingUntil, FormatLocal(end))
                    : Strings.Menu_GameInsights_Events_Ongoing;
            }
            else if (gameEvent.StartUtc is DateTimeOffset startsAt)
            {
                DetailText = gameEvent.EndUtc is DateTimeOffset endsAt
                    ? String.Format(Strings.Menu_GameInsights_Events_Range, FormatLocal(startsAt), FormatLocal(endsAt))
                    : String.Format(Strings.Menu_GameInsights_Events_StartsAt, FormatLocal(startsAt));
            }
            else
            {
                DetailText = Strings.Menu_GameInsights_Events_NoDate;
            }
        }

        private static string FormatLocal(DateTimeOffset value)
            => value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
    }

    /// <summary>One row of the observed update history (item 35).</summary>
    public class GameInsightsUpdateEntryViewModel
    {
        public string TitleText { get; }

        public string DetailText { get; }

        public GameInsightsUpdateEntryViewModel(GameUpdateObservation observation)
        {
            string gameName = String.IsNullOrWhiteSpace(observation.GameName)
                ? String.Format(Strings.Menu_Games_Favorites_PlaceId, observation.PlaceId)
                : observation.GameName;

            TitleText = gameName;
            DetailText = String.Format(
                observation.Baseline
                    ? Strings.Menu_GameInsights_Updates_Baseline
                    : Strings.Menu_GameInsights_Updates_Updated,
                observation.UpdatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
        }
    }

    /// <summary>
    /// Backs GameInsightsControl: favorite-game event calendar (39),
    /// observed update history (35), concurrent-player chart from
    /// Tide's own snapshots (38) and per-game memo/tags editing (36).
    /// Loading is user-triggered (refresh buttons) so opening the page
    /// never spends API quota by itself; stored history renders
    /// immediately.
    /// </summary>
    public class GameInsightsViewModel : NotifyPropertyChangedViewModel
    {
        // chart coordinate space; the XAML Viewbox scales it to the
        // available width
        private const double ChartWidth = 640;
        private const double ChartHeight = 160;
        private const double ChartPadding = 8;

        public ObservableCollection<GameInsightsGameEntryViewModel> FavoriteGames { get; } = new();

        public ObservableCollection<GameInsightsEventEntryViewModel> Events { get; } = new();

        public ObservableCollection<GameInsightsUpdateEntryViewModel> UpdateHistory { get; } = new();

        public ICommand RefreshEventsCommand { get; }

        public ICommand RefreshStatsCommand { get; }

        public ICommand SaveMemoCommand { get; }

        public ICommand ReloadFavoritesCommand { get; }

        public GameInsightsViewModel()
        {
            RefreshEventsCommand = new RelayCommand(() => _ = RefreshEventsAsync());
            RefreshStatsCommand = new RelayCommand(() => _ = RefreshStatsAsync());
            SaveMemoCommand = new RelayCommand(SaveMemo);
            ReloadFavoritesCommand = new RelayCommand(ReloadFavorites);

            ReloadFavorites();
            ReloadUpdateHistory();
        }

        public void CancelPending()
        {
            _eventsCancellation?.Cancel();
            _statsCancellation?.Cancel();
        }

        #region Favorite picker, memo and tags (36)

        private GameInsightsGameEntryViewModel? _selectedGame;
        private string _loadedMemoText = string.Empty;
        private string _loadedTagsText = string.Empty;
        private bool _revertingSelection;

        private bool HasUnsavedMemo =>
            _selectedGame is not null
            && (_memoText != _loadedMemoText || _tagsText != _loadedTagsText);

        public GameInsightsGameEntryViewModel? SelectedGame
        {
            get => _selectedGame;
            set
            {
                if (ReferenceEquals(_selectedGame, value))
                    return;

                // never silently throw away an edited memo when the
                // picker moves to another game
                if (!_revertingSelection && HasUnsavedMemo && _selectedGame is not null
                    && value?.PlaceId != _selectedGame.PlaceId)
                {
                    var answer = Frontend.ShowMessageBox(
                        String.Format(Strings.Menu_GameInsights_Memo_UnsavedConfirm, _selectedGame.Name),
                        MessageBoxImage.Warning, MessageBoxButton.YesNo, MessageBoxResult.No);

                    if (answer != MessageBoxResult.Yes)
                    {
                        _revertingSelection = true;
                        OnPropertyChanged(nameof(SelectedGame));
                        _revertingSelection = false;
                        return;
                    }
                }

                bool keepUnsavedMemo = HasUnsavedMemo
                    && value is not null
                    && _selectedGame is not null
                    && value.PlaceId == _selectedGame.PlaceId;

                _selectedGame = value;
                OnPropertyChanged(nameof(SelectedGame));
                OnPropertyChanged(nameof(MemoEditorVisibility));

                if (!keepUnsavedMemo)
                    LoadMemoForSelection();

                RebuildChart();
            }
        }

        public Visibility MemoEditorVisibility => SelectedGame is null ? Visibility.Collapsed : Visibility.Visible;

        public Visibility NoFavoritesVisibility => FavoriteGames.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        private string _memoText = string.Empty;

        public string MemoText
        {
            get => _memoText;
            set
            {
                _memoText = value ?? string.Empty;
                OnPropertyChanged(nameof(MemoText));
            }
        }

        private string _tagsText = string.Empty;

        public string TagsText
        {
            get => _tagsText;
            set
            {
                _tagsText = value ?? string.Empty;
                OnPropertyChanged(nameof(TagsText));
            }
        }

        private string _memoStatusText = string.Empty;

        public string MemoStatusText
        {
            get => _memoStatusText;
            private set
            {
                _memoStatusText = value ?? string.Empty;
                OnPropertyChanged(nameof(MemoStatusText));
            }
        }

        private void ReloadFavorites()
        {
            long? selectedPlaceId = SelectedGame?.PlaceId;

            FavoriteGames.Clear();

            try
            {
                foreach (var favorite in App.Favorites.Favorites)
                {
                    if (favorite is null || favorite.PlaceId <= 0)
                        continue;

                    string name = String.IsNullOrWhiteSpace(favorite.Name)
                        ? String.Format(Strings.Menu_Games_Favorites_PlaceId, favorite.PlaceId)
                        : favorite.Name;

                    FavoriteGames.Add(new GameInsightsGameEntryViewModel(favorite.PlaceId, name));
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("GameInsightsViewModel::ReloadFavorites", "Failed to read favorite games");
                App.Logger.WriteException("GameInsightsViewModel::ReloadFavorites", ex);
            }

            OnPropertyChanged(nameof(NoFavoritesVisibility));

            SelectedGame = FavoriteGames.FirstOrDefault(x => x.PlaceId == selectedPlaceId)
                ?? FavoriteGames.FirstOrDefault();
        }

        private void LoadMemoForSelection()
        {
            MemoStatusText = string.Empty;

            if (SelectedGame is null)
            {
                MemoText = string.Empty;
                TagsText = string.Empty;
                _loadedMemoText = string.Empty;
                _loadedTagsText = string.Empty;
                return;
            }

            var entry = GameInsightsStore.GetMemo(SelectedGame.PlaceId);
            MemoText = entry?.Memo ?? string.Empty;
            TagsText = entry is null ? string.Empty : String.Join(", ", entry.Tags);
            _loadedMemoText = _memoText;
            _loadedTagsText = _tagsText;
        }

        private void SaveMemo()
        {
            if (SelectedGame is null)
                return;

            try
            {
                // tags are comma/space separated in the editor
                var tags = TagsText.Split(new[] { ',', '、', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                GameInsightsStore.SetMemo(SelectedGame.PlaceId, MemoText, tags);

                // reflect normalisation (caps, duplicates) back
                LoadMemoForSelection();
                MemoStatusText = Strings.Menu_GameInsights_Memo_Saved;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("GameInsightsViewModel::SaveMemo", $"Failed to save the memo for place {SelectedGame.PlaceId}");
                App.Logger.WriteException("GameInsightsViewModel::SaveMemo", ex);
                MemoStatusText = Strings.Menu_GameInsights_Memo_SaveFailed;
            }
        }

        #endregion

        #region Event calendar (39)

        private bool _isLoadingEvents;

        public bool IsLoadingEvents
        {
            get => _isLoadingEvents;
            private set
            {
                _isLoadingEvents = value;
                OnPropertyChanged(nameof(IsLoadingEvents));
                OnPropertyChanged(nameof(RefreshEventsEnabled));
                OnPropertyChanged(nameof(EventsBusyVisibility));
            }
        }

        public bool RefreshEventsEnabled => !IsLoadingEvents;

        public Visibility EventsBusyVisibility => IsLoadingEvents ? Visibility.Visible : Visibility.Collapsed;

        private string _eventsStatusText = string.Empty;

        public string EventsStatusText
        {
            get => _eventsStatusText;
            private set
            {
                _eventsStatusText = value ?? string.Empty;
                OnPropertyChanged(nameof(EventsStatusText));
            }
        }

        private CancellationTokenSource? _eventsCancellation;
        private int _eventsGeneration;

        private async Task RefreshEventsAsync()
        {
            const string LOG_IDENT = "GameInsightsViewModel::RefreshEvents";

            _eventsCancellation?.Cancel();
            _eventsCancellation?.Dispose();
            _eventsCancellation = new CancellationTokenSource();
            int generation = ++_eventsGeneration;

            IsLoadingEvents = true;
            EventsStatusText = Strings.Menu_GameInsights_Events_Loading;

            try
            {
                var result = await GameInsightsService.FetchFavoriteEventsAsync(_eventsCancellation.Token);

                if (generation != _eventsGeneration)
                    return;

                Events.Clear();

                foreach (var gameEvent in result.Events)
                    Events.Add(new GameInsightsEventEntryViewModel(gameEvent));

                EventsStatusText = result.RateLimited
                    ? FormatRateLimited(result.RetryAfterSeconds)
                    : Events.Count == 0
                        ? Strings.Menu_GameInsights_Events_Empty
                        : result.Partial
                            ? Strings.Menu_GameInsights_Events_Partial
                            : string.Empty;
            }
            catch (OperationCanceledException) when (_eventsCancellation.IsCancellationRequested)
            {
                // superseded or the page unloaded
            }
            catch (Exception ex)
            {
                if (generation != _eventsGeneration)
                    return;

                App.Logger.WriteLine(LOG_IDENT, "Failed to load favorite game events");
                App.Logger.WriteException(LOG_IDENT, ex);
                EventsStatusText = Strings.Menu_GameInsights_Events_Failed;
            }
            finally
            {
                if (generation == _eventsGeneration)
                    IsLoadingEvents = false;
            }
        }

        #endregion

        #region Update history (35) and player chart (38)

        private bool _isLoadingStats;

        public bool IsLoadingStats
        {
            get => _isLoadingStats;
            private set
            {
                _isLoadingStats = value;
                OnPropertyChanged(nameof(IsLoadingStats));
                OnPropertyChanged(nameof(RefreshStatsEnabled));
                OnPropertyChanged(nameof(StatsBusyVisibility));
            }
        }

        public bool RefreshStatsEnabled => !IsLoadingStats;

        public Visibility StatsBusyVisibility => IsLoadingStats ? Visibility.Visible : Visibility.Collapsed;

        private string _statsStatusText = string.Empty;

        public string StatsStatusText
        {
            get => _statsStatusText;
            private set
            {
                _statsStatusText = value ?? string.Empty;
                OnPropertyChanged(nameof(StatsStatusText));
            }
        }

        private CancellationTokenSource? _statsCancellation;
        private int _statsGeneration;

        private async Task RefreshStatsAsync()
        {
            const string LOG_IDENT = "GameInsightsViewModel::RefreshStats";

            _statsCancellation?.Cancel();
            _statsCancellation?.Dispose();
            _statsCancellation = new CancellationTokenSource();
            int generation = ++_statsGeneration;

            IsLoadingStats = true;
            StatsStatusText = Strings.Menu_GameInsights_Stats_Loading;

            try
            {
                var result = await GameInsightsService.RefreshFavoriteStatsAsync(_statsCancellation.Token);

                if (generation != _statsGeneration)
                    return;

                ReloadUpdateHistory();
                RebuildChart();

                StatsStatusText = result.RateLimited
                    ? FormatRateLimited(result.RetryAfterSeconds)
                    : result.Failed
                        ? Strings.Menu_GameInsights_Stats_Failed
                        : String.Format(Strings.Menu_GameInsights_Stats_Checked, result.GamesChecked, result.NewUpdates);
            }
            catch (OperationCanceledException) when (_statsCancellation.IsCancellationRequested)
            {
                // superseded or the page unloaded
            }
            catch (Exception ex)
            {
                if (generation != _statsGeneration)
                    return;

                App.Logger.WriteLine(LOG_IDENT, "Failed to refresh favorite game stats");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatsStatusText = Strings.Menu_GameInsights_Stats_Failed;
            }
            finally
            {
                if (generation == _statsGeneration)
                    IsLoadingStats = false;
            }
        }

        private void ReloadUpdateHistory()
        {
            UpdateHistory.Clear();

            foreach (var observation in GameInsightsStore.GetUpdateHistory().Take(50))
                UpdateHistory.Add(new GameInsightsUpdateEntryViewModel(observation));

            OnPropertyChanged(nameof(UpdateHistoryEmptyVisibility));
        }

        public Visibility UpdateHistoryEmptyVisibility => UpdateHistory.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        private PointCollection _chartPoints = new();

        /// <summary>Hand-drawn polyline points for the selected game.</summary>
        public PointCollection ChartPoints
        {
            get => _chartPoints;
            private set
            {
                _chartPoints = value;
                OnPropertyChanged(nameof(ChartPoints));
            }
        }

        private string _chartSummaryText = string.Empty;

        public string ChartSummaryText
        {
            get => _chartSummaryText;
            private set
            {
                _chartSummaryText = value ?? String.Empty;
                OnPropertyChanged(nameof(ChartSummaryText));
            }
        }

        public Visibility ChartVisibility => ChartPoints.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;

        private void RebuildChart()
        {
            var snapshots = SelectedGame is null
                ? new List<PlayerCountSnapshot>()
                : GameInsightsStore.GetSnapshots(SelectedGame.PlaceId);

            if (snapshots.Count == 0)
            {
                ChartPoints = new PointCollection();
                ChartSummaryText = Strings.Menu_GameInsights_Chart_Empty;
                OnPropertyChanged(nameof(ChartVisibility));
                return;
            }

            long latest = snapshots[^1].Playing;
            long max = snapshots.Max(x => x.Playing);
            long min = snapshots.Min(x => x.Playing);

            ChartSummaryText = String.Format(
                Strings.Menu_GameInsights_Chart_Summary,
                latest.ToString("N0", CultureInfo.CurrentCulture),
                max.ToString("N0", CultureInfo.CurrentCulture),
                min.ToString("N0", CultureInfo.CurrentCulture),
                snapshots.Count,
                snapshots[0].AtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                snapshots[^1].AtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));

            if (snapshots.Count < 2)
            {
                ChartPoints = new PointCollection();
                OnPropertyChanged(nameof(ChartVisibility));
                return;
            }

            // x by observation time (not index) so gaps in Tide's
            // running time show as gaps in slope, not compressed data
            double startTicks = snapshots[0].AtUtc.UtcTicks;
            double spanTicks = Math.Max(1, snapshots[^1].AtUtc.UtcTicks - startTicks);
            double valueSpan = Math.Max(1, max - min);

            var points = new PointCollection();

            foreach (var snapshot in snapshots)
            {
                double x = ChartPadding + (ChartWidth - ChartPadding * 2) * (snapshot.AtUtc.UtcTicks - startTicks) / spanTicks;
                double y = ChartHeight - ChartPadding
                    - (ChartHeight - ChartPadding * 2) * (snapshot.Playing - min) / valueSpan;
                points.Add(new Point(x, y));
            }

            ChartPoints = points;
            OnPropertyChanged(nameof(ChartVisibility));
        }

        #endregion

        private static string FormatRateLimited(int? retryAfterSeconds)
            => retryAfterSeconds is int seconds && seconds > 0
                ? String.Format(Strings.Menu_GameExplorer_RateLimited, seconds)
                : Strings.Menu_GameExplorer_RateLimitedGeneric;
    }
}
