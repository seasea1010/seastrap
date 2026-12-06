using System.Collections.ObjectModel;
using System.Windows;

namespace Seastrap.UI.ViewModels.Settings
{
    public class PlayHistoryEntryViewModel : NotifyPropertyChangedViewModel
    {
        public string GameName { get; set; } = string.Empty;

        public string? ThumbnailUrl { get; set; }

        public string DurationText { get; set; } = string.Empty;

        public string DetailText { get; set; } = string.Empty;
    }

    public class StatisticsViewModel : NotifyPropertyChangedViewModel
    {
        public string TotalPlayTimeText { get; private set; } = string.Empty;

        public string TotalSessionsText { get; private set; } = string.Empty;

        public ObservableCollection<PlayHistoryEntryViewModel> TopGames { get; } = new();

        public ObservableCollection<PlayHistoryEntryViewModel> RecentPlays { get; } = new();

        public Visibility EmptyVisibility { get; private set; } = Visibility.Visible;

        public Visibility ContentVisibility { get; private set; } = Visibility.Collapsed;

        public StatisticsViewModel()
        {
            _ = LoadAsync();
        }

        public static string FormatDuration(TimeSpan duration)
        {
            if (duration.TotalHours >= 1)
                return String.Format(Strings.Menu_Statistics_DurationHoursMinutes, (int)duration.TotalHours, duration.Minutes);

            return String.Format(Strings.Menu_Statistics_DurationMinutes, (int)duration.TotalMinutes);
        }

        private async Task LoadAsync()
        {
            const string LOG_IDENT = "StatisticsViewModel::LoadAsync";

            try
            {
                await LoadCoreAsync();
            }
            catch (Exception ex)
            {
                // fire-and-forget from the constructor: a failure must show
                // as an empty statistics page, not an unobserved exception
                App.Logger.WriteLine(LOG_IDENT, "Failed to load play statistics");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private async Task LoadCoreAsync()
        {
            const string LOG_IDENT = "StatisticsViewModel::LoadAsync";

            // GetEntries takes an inter-process lock (up to 5s) and reads
            // the history file; keep that off the UI thread. The awaits in
            // this method capture the UI context, so collection updates
            // below still happen on it.
            var entries = await Task.Run(ActivityHistoryManager.GetEntries);

            if (entries.Count == 0)
            {
                OnPropertyChanged(nameof(EmptyVisibility));
                OnPropertyChanged(nameof(ContentVisibility));
                return;
            }

            EmptyVisibility = Visibility.Collapsed;
            ContentVisibility = Visibility.Visible;
            OnPropertyChanged(nameof(EmptyVisibility));
            OnPropertyChanged(nameof(ContentVisibility));

            var totalPlayTime = entries.Aggregate(TimeSpan.Zero, (sum, x) => sum + x.Duration);

            TotalPlayTimeText = FormatDuration(totalPlayTime);
            TotalSessionsText = entries.Count.ToString();

            // aggregate play time per game, most played first
            var topGames = entries
                .GroupBy(x => x.UniverseId != 0 ? x.UniverseId : -x.PlaceId)
                .Select(g => new
                {
                    UniverseId = g.First().UniverseId,
                    PlaceId = g.First().PlaceId,
                    Duration = g.Aggregate(TimeSpan.Zero, (sum, x) => sum + x.Duration),
                    Sessions = g.Count()
                })
                .OrderByDescending(x => x.Duration)
                .Take(5)
                .ToList();

            var recentPlays = entries.Take(10).ToList();

            // resolve game names and icons for everything we're about to show
            var universeIds = topGames.Select(x => x.UniverseId)
                .Concat(recentPlays.Select(x => x.UniverseId))
                .Where(x => x != 0)
                .Distinct()
                .ToList();

            if (universeIds.Any())
            {
                try
                {
                    await UniverseDetails.FetchBulk(String.Join(',', universeIds));
                }
                catch (Exception ex)
                {
                    // names/icons are decorative here; fall back to place ids
                    App.Logger.WriteLine(LOG_IDENT, "Failed to fetch game details for statistics");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            string ResolveName(long universeId, long placeId)
            {
                var details = universeId != 0 ? UniverseDetails.LoadFromCache(universeId) : null;

                if (details?.Data?.Name is string name && !String.IsNullOrEmpty(name))
                    return name;

                return $"Place {placeId}";
            }

            string? ResolveThumbnail(long universeId)
            {
                if (universeId == 0)
                    return null;

                return UniverseDetails.LoadFromCache(universeId)?.Thumbnail?.ImageUrl;
            }

            foreach (var game in topGames)
            {
                TopGames.Add(new PlayHistoryEntryViewModel
                {
                    GameName = ResolveName(game.UniverseId, game.PlaceId),
                    ThumbnailUrl = ResolveThumbnail(game.UniverseId),
                    DurationText = FormatDuration(game.Duration),
                    DetailText = String.Format(Strings.Menu_Statistics_SessionCount, game.Sessions)
                });
            }

            foreach (var entry in recentPlays)
            {
                RecentPlays.Add(new PlayHistoryEntryViewModel
                {
                    GameName = ResolveName(entry.UniverseId, entry.PlaceId),
                    ThumbnailUrl = ResolveThumbnail(entry.UniverseId),
                    DurationText = FormatDuration(entry.Duration),
                    DetailText = entry.TimeJoined.ToString("g")
                });
            }

            OnPropertyChanged(nameof(TotalPlayTimeText));
            OnPropertyChanged(nameof(TotalSessionsText));
            OnPropertyChanged(nameof(EmptyVisibility));
            OnPropertyChanged(nameof(ContentVisibility));
        }
    }
}
