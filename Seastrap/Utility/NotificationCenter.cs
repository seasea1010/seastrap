namespace Seastrap.Utility
{
    /// <summary>One entry in the in-app notification center (item 96).</summary>
    internal sealed class NotificationEntry
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public DateTimeOffset Time { get; set; } = DateTimeOffset.Now;
        public string Category { get; set; } = "general";
        public string Title { get; set; } = "";
        public string Message { get; set; } = "";
        public bool Read { get; set; }
    }

    /// <summary>
    /// In-app notification center: aggregates the balloon-tip style
    /// notifications Tide already shows (friend/favorite alerts, update
    /// notices, plugin messages) into a persistent, capped list the user
    /// can review later instead of missing a 5-second balloon.
    ///
    /// Storage is a plain JSON file under the Tide data folder. Entries
    /// are truncated, the list is capped, and a corrupt file is treated
    /// as empty rather than crashing startup. Nothing here sends data
    /// anywhere; it only records what was already shown locally.
    /// </summary>
    internal static class NotificationCenter
    {
        private const string LOG_IDENT = "NotificationCenter";
        private const int MaxEntries = 200;
        private const int MaxTitleLength = 120;
        private const int MaxMessageLength = 500;
        private const long MaxFileBytes = 1024 * 1024;

        private static readonly object Lock = new();
        private static List<NotificationEntry>? _entries;

        public static event Action? Changed;

        private static string StorePath => Path.Combine(Paths.Base, "Notifications.json");

        private static List<NotificationEntry> Entries
        {
            get
            {
                lock (Lock)
                {
                    _entries ??= LoadLocked();
                    return _entries;
                }
            }
        }

        public static IReadOnlyList<NotificationEntry> List()
        {
            lock (Lock)
                return Entries.OrderByDescending(e => e.Time).ToList();
        }

        public static int UnreadCount
        {
            get { lock (Lock) return Entries.Count(e => !e.Read); }
        }

        public static void Add(string category, string title, string message)
        {
            if (!Paths.Initialized)
                return;

            try
            {
                lock (Lock)
                {
                    Entries.Insert(0, new NotificationEntry
                    {
                        Category = Truncate(category, 32),
                        Title = Truncate(title, MaxTitleLength),
                        Message = Truncate(message, MaxMessageLength)
                    });

                    if (Entries.Count > MaxEntries)
                        Entries.RemoveRange(MaxEntries, Entries.Count - MaxEntries);

                    SaveLocked();
                }

                Changed?.Invoke();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to record a notification");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public static void MarkAllRead()
        {
            lock (Lock)
            {
                foreach (var entry in Entries)
                    entry.Read = true;
                SaveLocked();
            }
            Changed?.Invoke();
        }

        public static void Clear()
        {
            lock (Lock)
            {
                Entries.Clear();
                SaveLocked();
            }
            Changed?.Invoke();
        }

        private static string Truncate(string? value, int max)
        {
            value = (value ?? "").Trim();
            return value.Length <= max ? value : value[..max] + "…";
        }

        private static List<NotificationEntry> LoadLocked()
        {
            try
            {
                if (!Paths.Initialized || !File.Exists(StorePath))
                    return new List<NotificationEntry>();

                if (new FileInfo(StorePath).Length > MaxFileBytes)
                    return new List<NotificationEntry>();

                var entries = JsonSerializer.Deserialize<List<NotificationEntry>>(File.ReadAllText(StorePath));
                if (entries is null)
                    return new List<NotificationEntry>();

                return entries
                    .Where(e => e is not null)
                    .Take(MaxEntries)
                    .Select(e => new NotificationEntry
                    {
                        Id = String.IsNullOrEmpty(e.Id) ? Guid.NewGuid().ToString("N") : e.Id,
                        Time = e.Time,
                        Category = Truncate(e.Category, 32),
                        Title = Truncate(e.Title, MaxTitleLength),
                        Message = Truncate(e.Message, MaxMessageLength),
                        Read = e.Read
                    })
                    .ToList();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Notification store unreadable, starting empty");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new List<NotificationEntry>();
            }
        }

        private static void SaveLocked()
        {
            try
            {
                if (!Paths.Initialized)
                    return;

                Directory.CreateDirectory(Paths.Base);
                string temp = StorePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(_entries ?? new List<NotificationEntry>()));
                File.Move(temp, StorePath, overwrite: true);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to save the notification store");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }
    }
}
