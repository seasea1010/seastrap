namespace Seastrap.Models.Persistable
{
    /// <summary>
    /// One finished game session, persisted to the activity history file so that
    /// play statistics and server rejoining work across Tide restarts. Mirrors the
    /// fields of <see cref="ActivityData"/> that matter after the session has ended.
    /// </summary>
    public class ActivityHistoryEntry
    {
        public long PlaceId { get; set; } = 0;

        public long UniverseId { get; set; } = 0;

        /// <summary>
        /// Roblox user id that played this session, as reported by the
        /// watcher log. 0 for sessions recorded before this field existed
        /// (or when the log did not carry it): those count as "unknown
        /// account" in per-account playtime, never guessed.
        /// </summary>
        public long UserId { get; set; } = 0;

        private string _jobId = string.Empty;

        public string JobId
        {
            get => _jobId;
            set => _jobId = value ?? string.Empty;
        }

        /// <summary>
        /// Only set if the server joined was a private server.
        /// </summary>
        private string _accessCode = string.Empty;

        public string AccessCode
        {
            get => _accessCode;
            set => _accessCode = value ?? string.Empty;
        }

        public ServerType ServerType { get; set; } = ServerType.Public;

        public DateTime TimeJoined { get; set; }

        public DateTime TimeLeft { get; set; }

        [JsonIgnore]
        public TimeSpan Duration => TimeLeft >= TimeJoined ? TimeLeft - TimeJoined : TimeSpan.Zero;

        public static ActivityHistoryEntry FromActivityData(ActivityData activity) => new()
        {
            PlaceId = activity.PlaceId,
            UniverseId = activity.UniverseId,
            UserId = activity.UserId,
            JobId = activity.JobId,
            AccessCode = activity.AccessCode,
            ServerType = activity.ServerType,
            TimeJoined = activity.TimeJoined,
            TimeLeft = activity.TimeLeft ?? DateTime.Now
        };

        public ActivityData ToActivityData() => new()
        {
            PlaceId = PlaceId,
            UniverseId = UniverseId,
            UserId = UserId,
            JobId = JobId,
            AccessCode = AccessCode,
            ServerType = ServerType,
            TimeJoined = TimeJoined,
            TimeLeft = TimeLeft
        };
    }
}
