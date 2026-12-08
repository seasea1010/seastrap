namespace Seastrap.Models.Persistable
{
    /// <summary>
    /// One friend Tide observed in the same server as the user, with the
    /// co-play time credited from presence polls (see CoPlayTracker).
    /// </summary>
    public class CoPlayEntry
    {
        public long UserId { get; set; } = 0;

        private string _name = string.Empty;

        public string Name
        {
            get => _name;
            set => _name = value ?? string.Empty;
        }

        /// <summary>Credited co-play seconds (poll-interval granularity).</summary>
        public long TotalSeconds { get; set; } = 0;

        /// <summary>Distinct game sessions the friend was seen in.</summary>
        public int Sessions { get; set; } = 0;

        public DateTime LastSeen { get; set; }
    }

    /// <summary>
    /// Counters that cannot be derived from the activity history (launch
    /// attempts/successes, download volume, friend co-play), persisted to
    /// Statistics.json in the Tide data folder. Recording only starts with
    /// the build that introduced this file; <see cref="RecordingSince"/>
    /// says from when, so the UI can be honest that older activity is not
    /// included. All data stays on this PC.
    /// </summary>
    public class StatisticsData
    {
        /// <summary>When these counters started being recorded.</summary>
        public DateTime? RecordingSince { get; set; }

        /// <summary>Watcher processes started for a launched player.</summary>
        public long LaunchAttempts { get; set; } = 0;

        /// <summary>Launches where a game join was confirmed in the log.</summary>
        public long LaunchSuccesses { get; set; } = 0;

        /// <summary>
        /// Estimated downloaded bytes: growth of the package download
        /// cache between samples, plus anything reported through
        /// StatisticsRecorder.RecordDownload. An estimate, not a meter:
        /// cache deletions between samples make it under-count.
        /// </summary>
        public long DownloadBytesEstimate { get; set; } = 0;

        /// <summary>Last sampled size of the download cache folder.</summary>
        public long LastDownloadCacheBytes { get; set; } = -1;

        public DateTime? LastDownloadCacheSample { get; set; }

        private List<CoPlayEntry> _coPlay = new();

        public List<CoPlayEntry> CoPlay
        {
            get => _coPlay;
            set => _coPlay = value ?? new List<CoPlayEntry>();
        }
    }

    /// <summary>
    /// Backup bundle for statistics backup/restore (item 60). Contains the
    /// full activity history — including private-server access codes, which
    /// is why the UI warns before writing it — plus the counters above.
    /// </summary>
    public class StatisticsBackup
    {
        public int Version { get; set; } = 1;

        public DateTime ExportedAt { get; set; }

        private List<ActivityHistoryEntry> _activityHistory = new();

        public List<ActivityHistoryEntry> ActivityHistory
        {
            get => _activityHistory;
            set => _activityHistory = value ?? new List<ActivityHistoryEntry>();
        }

        private StatisticsData _statistics = new();

        public StatisticsData Statistics
        {
            get => _statistics;
            set => _statistics = value ?? new StatisticsData();
        }
    }
}
