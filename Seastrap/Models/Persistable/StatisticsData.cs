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
        private long _totalSeconds;
        public long TotalSeconds { get => _totalSeconds; set => _totalSeconds = Math.Max(0, value); }

        /// <summary>Distinct game sessions the friend was seen in.</summary>
        private int _sessions;
        public int Sessions { get => _sessions; set => _sessions = Math.Max(0, value); }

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
        private long _launchAttempts;
        public long LaunchAttempts { get => _launchAttempts; set => _launchAttempts = Math.Max(0, value); }

        /// <summary>Launches where a game join was confirmed in the log.</summary>
        private long _launchSuccesses;
        public long LaunchSuccesses { get => _launchSuccesses; set => _launchSuccesses = Math.Max(0, value); }

        /// <summary>
        /// Estimated downloaded bytes: growth of the package download
        /// cache between samples, plus anything reported through
        /// StatisticsRecorder.RecordDownload. An estimate, not a meter:
        /// cache deletions between samples make it under-count.
        /// </summary>
        private long _downloadBytesEstimate;
        public long DownloadBytesEstimate
        {
            get => _downloadBytesEstimate;
            set => _downloadBytesEstimate = Math.Max(0, value);
        }

        /// <summary>Last sampled size of the download cache folder.</summary>
        private long _lastDownloadCacheBytes = -1;
        public long LastDownloadCacheBytes
        {
            get => _lastDownloadCacheBytes;
            set => _lastDownloadCacheBytes = Math.Max(-1, value);
        }

        public DateTime? LastDownloadCacheSample { get; set; }

        private List<CoPlayEntry> _coPlay = new();

        public List<CoPlayEntry> CoPlay
        {
            get => _coPlay;
            set => _coPlay = value is null
                ? new List<CoPlayEntry>()
                : value.Where(x => x is not null).ToList();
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
            set => _activityHistory = value is null
                ? new List<ActivityHistoryEntry>()
                : value.Where(x => x is not null).ToList();
        }

        private StatisticsData _statistics = new();

        public StatisticsData Statistics
        {
            get => _statistics;
            set => _statistics = value ?? new StatisticsData();
        }
    }
}
