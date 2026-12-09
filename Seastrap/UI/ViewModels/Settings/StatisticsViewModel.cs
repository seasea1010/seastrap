using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;

using Microsoft.Win32;

using CommunityToolkit.Mvvm.Input;

using Seastrap.Utility;

namespace Seastrap.UI.ViewModels.Settings
{
    public class PlayHistoryEntryViewModel : NotifyPropertyChangedViewModel
    {
        public string GameName { get; set; } = string.Empty;

        public string? ThumbnailUrl { get; set; }

        public string DurationText { get; set; } = string.Empty;

        public string DetailText { get; set; } = string.Empty;

        /// <summary>Ranking position ("1", "2", ...), ranking rows only.</summary>
        public string RankText { get; set; } = string.Empty;

        /// <summary>Share of total play time, ranking rows only.</summary>
        public string ShareText { get; set; } = string.Empty;

        /// <summary>Share bar width in px (0-180), ranking rows only.</summary>
        public double ShareBarWidth { get; set; } = 0;
    }

    /// <summary>One bar of the play-time graph (item 51).</summary>
    public class PlayTimeBarViewModel : NotifyPropertyChangedViewModel
    {
        public string Label { get; set; } = string.Empty;

        public string ValueText { get; set; } = string.Empty;

        /// <summary>Bar height in px, scaled to the tallest bucket.</summary>
        public double BarHeight { get; set; } = 2;
    }

    /// <summary>A label/value row used by the summary sections.</summary>
    public class StatRowViewModel : NotifyPropertyChangedViewModel
    {
        public string Label { get; set; } = string.Empty;

        public string Value { get; set; } = string.Empty;
    }

    public class StatisticsViewModel : NotifyPropertyChangedViewModel
    {
        private int _loadGeneration;
        private bool _backupBusy;

        private List<ActivityHistoryEntry> _entries = new();

        private StatisticsData _statistics = new();

        private Func<long, long, string> _resolveName = (_, placeId) => $"Place {placeId}";

        private Func<long, string?> _resolveThumbnail = _ => null;

        public string TotalPlayTimeText { get; private set; } = string.Empty;

        public string TotalSessionsText { get; private set; } = string.Empty;

        public ObservableCollection<PlayHistoryEntryViewModel> TopGames { get; } = new();

        /// <summary>Every game played, most play time first (item 52).</summary>
        public ObservableCollection<PlayHistoryEntryViewModel> Ranking { get; } = new();

        public ObservableCollection<PlayHistoryEntryViewModel> RecentPlays { get; } = new();

        /// <summary>Play-time graph bars for the selected range (item 51).</summary>
        public ObservableCollection<PlayTimeBarViewModel> GraphBars { get; } = new();

        public string[] RangeOptions { get; } =
        {
            Strings.Menu_Statistics_RangeDay,
            Strings.Menu_Statistics_RangeWeek,
            Strings.Menu_Statistics_RangeMonth
        };

        private int _selectedRangeIndex = 0;

        public int SelectedRangeIndex
        {
            get => _selectedRangeIndex;
            set
            {
                if (_selectedRangeIndex == value)
                    return;

                _selectedRangeIndex = value;
                OnPropertyChanged(nameof(SelectedRangeIndex));
                RebuildGraph();
            }
        }

        private string _searchText = string.Empty;

        public string SearchText
        {
            get => _searchText;
            set
            {
                if (_searchText == value)
                    return;

                _searchText = value ?? string.Empty;
                OnPropertyChanged(nameof(SearchText));
                RebuildSearchResults();
            }
        }

        /// <summary>Session history search results (item 53).</summary>
        public ObservableCollection<PlayHistoryEntryViewModel> SearchResults { get; } = new();

        public string SearchCountText { get; private set; } = string.Empty;

        public Visibility SearchNoResultsVisibility { get; private set; } = Visibility.Collapsed;

        /// <summary>Years with recorded sessions, for Wrapped (item 55).</summary>
        public ObservableCollection<int> WrappedYears { get; } = new();

        private int _selectedWrappedYear = DateTime.Now.Year;

        public int SelectedWrappedYear
        {
            get => _selectedWrappedYear;
            set
            {
                if (_selectedWrappedYear == value)
                    return;

                _selectedWrappedYear = value;
                OnPropertyChanged(nameof(SelectedWrappedYear));
                RebuildWrapped();
            }
        }

        public ObservableCollection<StatRowViewModel> WrappedRows { get; } = new();

        public Visibility WrappedEmptyVisibility { get; private set; } = Visibility.Collapsed;

        /// <summary>Friend co-play ranking (item 56).</summary>
        public ObservableCollection<PlayHistoryEntryViewModel> CoPlay { get; } = new();

        public Visibility CoPlayEmptyVisibility { get; private set; } = Visibility.Visible;

        /// <summary>Server join statistics rows (item 57).</summary>
        public ObservableCollection<StatRowViewModel> ServerRows { get; } = new();

        /// <summary>Launch count / success rate rows (item 58).</summary>
        public ObservableCollection<StatRowViewModel> LaunchRows { get; } = new();

        /// <summary>Download volume rows (item 59).</summary>
        public ObservableCollection<StatRowViewModel> DownloadRows { get; } = new();

        /// <summary>
        /// Honest note about when launch/download/co-play recording began;
        /// there is no data from before that.
        /// </summary>
        public string RecordingNoteText { get; private set; } = string.Empty;

        public Visibility EmptyVisibility { get; private set; } = Visibility.Visible;

        public Visibility ContentVisibility { get; private set; } = Visibility.Collapsed;

        public ICommand ExportCsvCommand => new RelayCommand(ExportCsv);

        public ICommand CopyWrappedCommand => new RelayCommand(CopyWrapped);

        public ICommand ExportBackupCommand => new RelayCommand(ExportBackup);

        public ICommand RestoreBackupCommand => new RelayCommand(RestoreBackup);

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

        public static string FormatBytes(long bytes)
        {
            if (bytes < 0)
                return "-";

            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            int unit = 0;

            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }

            return unit == 0
                ? $"{bytes} B"
                : $"{value.ToString("0.0", CultureInfo.InvariantCulture)} {units[unit]}";
        }

        private async Task LoadAsync()
        {
            const string LOG_IDENT = "StatisticsViewModel::LoadAsync";
            int generation = ++_loadGeneration;

            try
            {
                await LoadCoreAsync(generation);
            }
            catch (Exception ex)
            {
                // fire-and-forget from the constructor: a failure must show
                // as an empty statistics page, not an unobserved exception
                App.Logger.WriteLine(LOG_IDENT, "Failed to load play statistics");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private async Task LoadCoreAsync(int generation)
        {
            const string LOG_IDENT = "StatisticsViewModel::LoadAsync";

            // GetEntries takes an inter-process lock (up to 5s) and reads
            // the history file; keep that off the UI thread. The awaits in
            // this method capture the UI context, so collection updates
            // below still happen on it. Sampling the download cache here
            // also credits downloads made since the last launch (item 59).
            var loaded = await Task.Run(() =>
            {
                var entries = ActivityHistoryManager.GetEntries();
                var cache = StatisticsRecorder.SampleDownloadCache();
                var statistics = StatisticsRecorder.GetSnapshot();
                return (entries, statistics, cache);
            });

            if (generation != _loadGeneration)
                return;

            _entries = loaded.entries;
            _statistics = loaded.statistics;

            bool hasContent = _entries.Count > 0 || _statistics.RecordingSince is not null;
            EmptyVisibility = hasContent ? Visibility.Collapsed : Visibility.Visible;
            ContentVisibility = hasContent ? Visibility.Visible : Visibility.Collapsed;

            var totalPlayTime = _entries.Aggregate(TimeSpan.Zero, (sum, x) => sum + x.Duration);
            TotalPlayTimeText = FormatDuration(totalPlayTime);
            TotalSessionsText = _entries.Count.ToString();

            // resolve game names and icons for every recorded game, so
            // ranking/search/wrapped can all show real names; chunked so
            // one request never carries hundreds of ids
            var universeIds = _entries
                .Select(x => x.UniverseId)
                .Where(x => x != 0)
                .Distinct()
                .ToList();

            for (int i = 0; i < universeIds.Count; i += 50)
            {
                try
                {
                    await UniverseDetails.FetchBulk(String.Join(',', universeIds.Skip(i).Take(50)));

                    if (generation != _loadGeneration)
                        return;
                }
                catch (Exception ex)
                {
                    // names/icons are decorative here; fall back to place ids
                    App.Logger.WriteLine(LOG_IDENT, "Failed to fetch game details for statistics");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    break;
                }
            }

            _resolveName = (universeId, placeId) =>
            {
                var details = universeId != 0 ? UniverseDetails.LoadFromCache(universeId) : null;

                if (details?.Data?.Name is string name && !String.IsNullOrEmpty(name))
                    return name;

                return $"Place {placeId}";
            };

            _resolveThumbnail = universeId => universeId == 0
                ? null
                : UniverseDetails.LoadFromCache(universeId)?.Thumbnail?.ImageUrl;

            // ranking (item 52); TopGames keeps the old top-5 view of it
            Ranking.Clear();
            TopGames.Clear();

            var ranking = StatisticsCalculator.Ranking(_entries);

            for (int i = 0; i < ranking.Count; i++)
            {
                var game = ranking[i];
                double share = totalPlayTime > TimeSpan.Zero
                    ? game.Duration.TotalSeconds / totalPlayTime.TotalSeconds
                    : 0;

                var row = new PlayHistoryEntryViewModel
                {
                    RankText = (i + 1).ToString(),
                    GameName = _resolveName(game.UniverseId, game.PlaceId),
                    ThumbnailUrl = _resolveThumbnail(game.UniverseId),
                    DurationText = FormatDuration(game.Duration),
                    DetailText = String.Format(Strings.Menu_Statistics_SessionCount, game.Sessions)
                        + " · " + String.Format(Strings.Menu_Statistics_RankingLastPlayed, game.LastPlayed.ToString("d")),
                    ShareText = $"{share * 100:0}%",
                    ShareBarWidth = Math.Round(share * 180)
                };

                Ranking.Add(row);

                if (i < 5)
                    TopGames.Add(row);
            }

            RecentPlays.Clear();

            foreach (var entry in _entries.Take(10))
            {
                RecentPlays.Add(new PlayHistoryEntryViewModel
                {
                    GameName = _resolveName(entry.UniverseId, entry.PlaceId),
                    ThumbnailUrl = _resolveThumbnail(entry.UniverseId),
                    DurationText = FormatDuration(entry.Duration),
                    DetailText = entry.TimeJoined.ToString("g")
                });
            }

            RebuildGraph();
            RebuildSearchResults();

            // Wrapped years (item 55); default to the newest year with data
            WrappedYears.Clear();

            foreach (int year in StatisticsCalculator.Years(_entries))
                WrappedYears.Add(year);

            if (WrappedYears.Count > 0 && !WrappedYears.Contains(_selectedWrappedYear))
                _selectedWrappedYear = WrappedYears[0];

            OnPropertyChanged(nameof(SelectedWrappedYear));
            RebuildWrapped();

            RebuildCoPlay();
            RebuildServerRows();
            RebuildLaunchAndDownloadRows(loaded.cache);

            OnPropertyChanged(nameof(TotalPlayTimeText));
            OnPropertyChanged(nameof(TotalSessionsText));
            OnPropertyChanged(nameof(RecordingNoteText));
            OnPropertyChanged(nameof(EmptyVisibility));
            OnPropertyChanged(nameof(ContentVisibility));
        }

        private void RebuildGraph()
        {
            var range = _selectedRangeIndex switch
            {
                1 => StatisticsRange.Week,
                2 => StatisticsRange.Month,
                _ => StatisticsRange.Day
            };

            var buckets = StatisticsCalculator.Buckets(_entries, range, DateTime.Now);
            double maxSeconds = buckets.Max(x => x.Duration.TotalSeconds);

            GraphBars.Clear();

            foreach (var bucket in buckets)
            {
                string label = range switch
                {
                    StatisticsRange.Month => bucket.Start.ToString("MMM"),
                    _ => bucket.Start.ToString("M/d")
                };

                GraphBars.Add(new PlayTimeBarViewModel
                {
                    Label = label,
                    ValueText = bucket.Duration > TimeSpan.Zero ? FormatDuration(bucket.Duration) : string.Empty,
                    // 2px baseline so empty buckets still read as zero,
                    // not as missing data
                    BarHeight = maxSeconds > 0
                        ? Math.Max(2, Math.Round(bucket.Duration.TotalSeconds / maxSeconds * 110))
                        : 2
                });
            }
        }

        private void RebuildSearchResults()
        {
            string query = _searchText.Trim();

            var matches = _entries.Where(entry =>
            {
                if (query.Length == 0)
                    return true;

                return _resolveName(entry.UniverseId, entry.PlaceId).Contains(query, StringComparison.OrdinalIgnoreCase)
                    || entry.PlaceId.ToString().Contains(query)
                    || entry.UniverseId.ToString().Contains(query)
                    || entry.JobId.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || entry.TimeJoined.ToString("g").Contains(query, StringComparison.OrdinalIgnoreCase)
                    || entry.TimeJoined.ToString("yyyy-MM-dd").Contains(query);
            }).ToList();

            SearchResults.Clear();

            // the full history can hold 1000 sessions; render the newest
            // 100 matches and say how many there are in total
            foreach (var entry in matches.Take(100))
            {
                SearchResults.Add(new PlayHistoryEntryViewModel
                {
                    GameName = _resolveName(entry.UniverseId, entry.PlaceId),
                    ThumbnailUrl = _resolveThumbnail(entry.UniverseId),
                    DurationText = FormatDuration(entry.Duration),
                    DetailText = entry.TimeJoined.ToString("g")
                        + " · " + entry.ServerType.ToTranslatedString()
                        + (String.IsNullOrEmpty(entry.JobId) ? string.Empty : $" · {entry.JobId}")
                });
            }

            SearchCountText = String.Format(Strings.Menu_Statistics_SearchShowing, SearchResults.Count, matches.Count);
            SearchNoResultsVisibility = matches.Count == 0 && _entries.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            OnPropertyChanged(nameof(SearchCountText));
            OnPropertyChanged(nameof(SearchNoResultsVisibility));
        }

        private void RebuildWrapped()
        {
            var summary = StatisticsCalculator.Wrapped(_entries, _selectedWrappedYear);

            WrappedRows.Clear();
            WrappedEmptyVisibility = summary.Sessions == 0 ? Visibility.Visible : Visibility.Collapsed;
            OnPropertyChanged(nameof(WrappedEmptyVisibility));

            if (summary.Sessions == 0)
                return;

            void Add(string label, string value)
                => WrappedRows.Add(new StatRowViewModel { Label = label, Value = value });

            Add(Strings.Menu_Statistics_TotalPlayTime, FormatDuration(summary.TotalPlayTime));
            Add(Strings.Menu_Statistics_TotalSessions, summary.Sessions.ToString());

            if (summary.TopGame is not null)
            {
                Add(Strings.Menu_Statistics_WrappedTopGame,
                    $"{_resolveName(summary.TopGame.UniverseId, summary.TopGame.PlaceId)} ({FormatDuration(summary.TopGame.Duration)})");
            }

            if (summary.MostActiveMonth >= 1)
            {
                string monthName = new DateTime(summary.Year, summary.MostActiveMonth, 1).ToString("MMMM");
                Add(Strings.Menu_Statistics_WrappedMostActiveMonth,
                    $"{monthName} ({FormatDuration(summary.MostActiveMonthTime)})");
            }

            Add(Strings.Menu_Statistics_WrappedLongestSession, FormatDuration(summary.LongestSession));
            Add(Strings.Menu_Statistics_WrappedDistinctGames, summary.DistinctGames.ToString());
            Add(Strings.Menu_Statistics_WrappedDistinctServers, summary.DistinctServers.ToString());

            if (summary.BusiestDay is DateTime busiest)
            {
                Add(Strings.Menu_Statistics_WrappedBusiestDay,
                    $"{busiest.ToString("d")} ({FormatDuration(summary.BusiestDayTime)})");
            }
        }

        private void RebuildCoPlay()
        {
            CoPlay.Clear();

            foreach (var entry in _statistics.CoPlay.OrderByDescending(x => x.TotalSeconds))
            {
                CoPlay.Add(new PlayHistoryEntryViewModel
                {
                    GameName = String.IsNullOrEmpty(entry.Name) ? entry.UserId.ToString() : entry.Name,
                    DurationText = FormatDuration(TimeSpan.FromSeconds(entry.TotalSeconds)),
                    DetailText = String.Format(Strings.Menu_Statistics_CoPlayDetail,
                        entry.Sessions, entry.LastSeen.ToString("d"))
                });
            }

            CoPlayEmptyVisibility = CoPlay.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            OnPropertyChanged(nameof(CoPlayEmptyVisibility));
        }

        private void RebuildServerRows()
        {
            var stats = StatisticsCalculator.ServerJoins(_entries);

            ServerRows.Clear();

            void Add(string label, string value)
                => ServerRows.Add(new StatRowViewModel { Label = label, Value = value });

            Add(Strings.Menu_Statistics_ServerTotalJoins, stats.TotalJoins.ToString());
            Add(Strings.Menu_Statistics_ServerDistinctServers, stats.DistinctServers.ToString());
            Add(Strings.Menu_Statistics_ServerDistinctPlaces, stats.DistinctPlaces.ToString());

            foreach (var (type, joins) in stats.ByType)
                Add(type.ToTranslatedString(), joins.ToString());

            Add(Strings.Menu_Statistics_ServerRepeatRate, $"{stats.RepeatJoinRate * 100:0}%");

            if (stats.MostJoinedServer is { } most)
            {
                Add(Strings.Menu_Statistics_ServerMostJoined,
                    $"{_resolveName(most.UniverseId, most.PlaceId)} · {String.Format(Strings.Menu_Statistics_SessionCount, most.Joins)} · {most.JobId}");
            }
        }

        private void RebuildLaunchAndDownloadRows((long Bytes, int Files) cache)
        {
            LaunchRows.Clear();
            DownloadRows.Clear();

            void AddLaunch(string label, string value)
                => LaunchRows.Add(new StatRowViewModel { Label = label, Value = value });

            void AddDownload(string label, string value)
                => DownloadRows.Add(new StatRowViewModel { Label = label, Value = value });

            AddLaunch(Strings.Menu_Statistics_LaunchAttempts, _statistics.LaunchAttempts.ToString());
            AddLaunch(Strings.Menu_Statistics_LaunchSuccesses, _statistics.LaunchSuccesses.ToString());
            AddLaunch(Strings.Menu_Statistics_LaunchSuccessRate,
                _statistics.LaunchAttempts > 0
                    ? $"{Math.Min(100, (double)_statistics.LaunchSuccesses / _statistics.LaunchAttempts * 100):0}%"
                    : "-");

            AddDownload(Strings.Menu_Statistics_DownloadEstimate, FormatBytes(_statistics.DownloadBytesEstimate));
            AddDownload(Strings.Menu_Statistics_DownloadCacheNow,
                cache.Bytes >= 0
                    ? String.Format(Strings.Menu_Statistics_DownloadCacheDetail, FormatBytes(cache.Bytes), cache.Files)
                    : "-");

            RecordingNoteText = _statistics.RecordingSince is DateTime since
                ? String.Format(Strings.Menu_Statistics_RecordingSinceNote, since.ToString("d"))
                : Strings.Menu_Statistics_RecordingNotStartedNote;
        }

        // ---- item 54: CSV export ----

        private void ExportCsv()
        {
            const string LOG_IDENT = "StatisticsViewModel::ExportCsv";

            var dialog = new SaveFileDialog
            {
                FileName = $"tide-statistics-{DateTime.Now:yyyyMMdd}.csv",
                Filter = "CSV (*.csv)|*.csv|All files (*.*)|*.*",
                DefaultExt = ".csv"
            };

            if (dialog.ShowDialog() != true)
                return;

            try
            {
                string csv = StatisticsCalculator.SessionsToCsv(_entries,
                    entry => _resolveName(entry.UniverseId, entry.PlaceId));

                // BOM so spreadsheet apps read Japanese game names correctly
                File.WriteAllText(dialog.FileName, csv, new UTF8Encoding(true));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to export statistics CSV");
                App.Logger.WriteException(LOG_IDENT, ex);
                Frontend.ShowMessageBox(Strings.Menu_Statistics_ExportCsvFailed, MessageBoxImage.Error);
            }
        }

        // ---- item 55: copy the Wrapped summary as text ----

        private void CopyWrapped()
        {
            const string LOG_IDENT = "StatisticsViewModel::CopyWrapped";

            try
            {
                var lines = new List<string>
                {
                    String.Format(Strings.Menu_Statistics_WrappedSummaryTitle, _selectedWrappedYear)
                };

                lines.AddRange(WrappedRows.Select(x => $"{x.Label}: {x.Value}"));

                Clipboard.SetText(String.Join(Environment.NewLine, lines));
                Frontend.ShowMessageBox(Strings.Menu_Statistics_WrappedCopied, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                // the clipboard is a shared resource; failing to copy must
                // not crash the settings window
                App.Logger.WriteLine(LOG_IDENT, "Failed to copy the Wrapped summary");
                App.Logger.WriteException(LOG_IDENT, ex);
                Frontend.ShowMessageBox(Strings.Menu_Statistics_WrappedCopyFailed, MessageBoxImage.Error);
            }
        }

        // ---- item 60: backup / restore ----

        private async void ExportBackup()
        {
            const string LOG_IDENT = "StatisticsViewModel::ExportBackup";

            if (_backupBusy)
                return;

            var dialog = new SaveFileDialog
            {
                FileName = $"tide-statistics-backup-{DateTime.Now:yyyyMMdd}.json",
                Filter = "JSON (*.json)|*.json|All files (*.*)|*.*",
                DefaultExt = ".json"
            };

            if (dialog.ShowDialog() != true)
                return;

            _backupBusy = true;

            try
            {
                string path = dialog.FileName;

                await Task.Run(() =>
                {
                    var backup = new StatisticsBackup
                    {
                        Version = 1,
                        ExportedAt = DateTime.Now,
                        ActivityHistory = ActivityHistoryManager.GetEntries(),
                        Statistics = StatisticsRecorder.GetSnapshot()
                    };

                    File.WriteAllText(path,
                        JsonSerializer.Serialize(backup, new JsonSerializerOptions { WriteIndented = true }));
                });
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to export the statistics backup");
                App.Logger.WriteException(LOG_IDENT, ex);
                Frontend.ShowMessageBox(Strings.Menu_Statistics_BackupExportFailed, MessageBoxImage.Error);
            }
            finally
            {
                _backupBusy = false;
            }
        }

        private async void RestoreBackup()
        {
            const string LOG_IDENT = "StatisticsViewModel::RestoreBackup";

            if (_backupBusy)
                return;

            var dialog = new OpenFileDialog
            {
                Filter = "JSON (*.json)|*.json|All files (*.*)|*.*",
                DefaultExt = ".json"
            };

            if (dialog.ShowDialog() != true)
                return;

            _backupBusy = true;

            try
            {
                StatisticsBackup? backup;
                string path = dialog.FileName;

                try
                {
                    backup = await Task.Run(() =>
                    {
                        // a real backup is well under this; anything bigger is not one
                        if (new FileInfo(path).Length > 16 * 1024 * 1024)
                            throw new InvalidDataException("Backup file is too large");

                        return JsonSerializer.Deserialize<StatisticsBackup>(File.ReadAllText(path));
                    });
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to read the statistics backup");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    Frontend.ShowMessageBox(Strings.Menu_Statistics_BackupInvalid, MessageBoxImage.Error);
                    return;
                }

                if (backup is null || backup.Version != 1 || backup.ActivityHistory.Count > 10000)
                {
                    Frontend.ShowMessageBox(Strings.Menu_Statistics_BackupInvalid, MessageBoxImage.Error);
                    return;
                }

                var confirm = Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Statistics_BackupRestoreConfirm, backup.ActivityHistory.Count),
                    MessageBoxImage.Warning, MessageBoxButton.YesNo, MessageBoxResult.No);

                if (confirm != MessageBoxResult.Yes)
                    return;

                var (historyOk, statisticsOk) = await Task.Run(() =>
                {
                    bool history = ActivityHistoryManager.ReplaceEntries(backup.ActivityHistory);
                    bool statistics = history && StatisticsRecorder.ReplaceAll(backup.Statistics);
                    return (history, statistics);
                });

                if (!historyOk || !statisticsOk)
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Statistics restore incomplete (history={historyOk}, counters={statisticsOk})");
                    Frontend.ShowMessageBox(Strings.Menu_Statistics_BackupRestoreFailed, MessageBoxImage.Error);
                    return;
                }

                Frontend.ShowMessageBox(Strings.Menu_Statistics_BackupRestoreDone, MessageBoxImage.Information);
                _ = LoadAsync();
            }
            finally
            {
                _backupBusy = false;
            }
        }
    }
}
