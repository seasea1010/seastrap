namespace Seastrap
{
    /// <summary>
    /// Persistent store for finished game sessions (ActivityHistory.json in the
    /// Tide data folder). The in-memory history kept by ActivityWatcher only
    /// lives as long as its watcher process, so completed sessions are written
    /// here to power the play statistics page and the launch menu's rejoin
    /// shortcut. All data stays on this PC; nothing is sent anywhere.
    /// </summary>
    public class ActivityHistoryManager : JsonManager<List<ActivityHistoryEntry>>
    {
        public override string ClassName => "ActivityHistory";

        public override string LOG_IDENT_CLASS => ClassName;

        private const int MaxEntries = 1000;

        /// <summary>
        /// All recorded sessions, newest first.
        /// </summary>
        public static List<ActivityHistoryEntry> GetEntries()
        {
            const string LOG_IDENT = "ActivityHistoryManager::GetEntries";

            // take the same inter-process lock Record() uses, so a read can
            // never race a write in another process and observe a torn file
            using var ipl = new InterProcessLock("ActivityHistory", TimeSpan.FromSeconds(5));

            if (!ipl.IsAcquired)
            {
                // do NOT read anyway: an unlocked read can race a writer in
                // another process, observe a torn file, and turn that into
                // a spurious .bak backup plus an empty history. An empty
                // result for this one call is the safer failure.
                App.Logger.WriteLine(LOG_IDENT, "Could not acquire the activity history lock, returning an empty history for this read");
                return new List<ActivityHistoryEntry>();
            }

            var manager = new ActivityHistoryManager();
            manager.Load(false);

            return manager.Prop.OrderByDescending(x => x.TimeJoined).ToList();
        }

        /// <summary>
        /// Record a finished session. Safe to call from any Tide process; writes
        /// are serialised with an inter-process lock, and duplicates of the same
        /// session (same server and join time) are ignored.
        /// <paramref name="isTeleport"/> must say whether this session was
        /// joined through an in-universe teleport (ActivityData.IsTeleport, as
        /// determined by the watcher); only teleport continuations are merged
        /// into the previous entry.
        /// </summary>
        public static void Record(ActivityData activity, bool isTeleport)
        {
            const string LOG_IDENT = "ActivityHistoryManager::Record";

            if (activity.PlaceId == 0 || activity.TimeLeft is null)
                return;

            var entry = ActivityHistoryEntry.FromActivityData(activity);

            using var ipl = new InterProcessLock("ActivityHistory", TimeSpan.FromSeconds(5));

            if (!ipl.IsAcquired)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not acquire the activity history lock, skipping recording");
                return;
            }

            var manager = new ActivityHistoryManager();
            manager.Load(false);

            bool duplicate = !String.IsNullOrEmpty(entry.JobId) && manager.Prop.Any(x =>
                x.JobId == entry.JobId &&
                Math.Abs((x.TimeJoined - entry.TimeJoined).TotalSeconds) < 5);

            if (duplicate)
                return;

            // teleports within a universe show up as a chain of activities. if
            // this session is an actual teleport continuation of the most
            // recent one (same universe, starting right after it ended), merge
            // them into one entry so play time is not double counted, keeping
            // the newest server details for rejoining. a manual leave followed
            // by a rejoin within the window is NOT a teleport and must start
            // its own entry, so the time spent outside the game is not counted
            var last = manager.Prop.OrderBy(x => x.TimeJoined).LastOrDefault();

            if (last is not null
                && isTeleport
                && entry.UniverseId != 0
                && last.UniverseId == entry.UniverseId
                && (entry.TimeJoined - last.TimeLeft).TotalSeconds is >= -5 and <= 120)
            {
                last.TimeLeft = entry.TimeLeft;
                last.PlaceId = entry.PlaceId;
                last.JobId = entry.JobId;
                last.AccessCode = entry.AccessCode;
                last.ServerType = entry.ServerType;

                manager.Save();

                App.Logger.WriteLine(LOG_IDENT, $"Merged session into the previous entry for place {entry.PlaceId}");
                return;
            }

            manager.Prop.Add(entry);

            // keep the file bounded, dropping the oldest sessions first
            if (manager.Prop.Count > MaxEntries)
                manager.Prop = manager.Prop.OrderBy(x => x.TimeJoined).Skip(manager.Prop.Count - MaxEntries).ToList();

            manager.Save();

            App.Logger.WriteLine(LOG_IDENT, $"Recorded session for place {entry.PlaceId}");
        }
    }
}
