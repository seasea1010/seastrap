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
    ///
    /// Because the file is plaintext and long-lived (and travels with
    /// a portable TideData folder), entry text is sanitized before it
    /// is stored: control/bidi characters are stripped and anything
    /// shaped like a credential (Roblox cookie, auth ticket, bearer
    /// token, password/token assignment) is redacted, so a caller
    /// that accidentally passes a secret cannot persist it here.
    ///
    /// Several Tide processes share the store (settings, tray,
    /// watcher), so mutations reload the file under a cross-process
    /// lock and merge by entry id instead of overwriting it from a
    /// stale in-memory copy, which would lose other processes'
    /// notifications and resurrect cleared/read ones.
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
        private static (long Ticks, long Length) _loadedFileStamp;

        public static event Action? Changed;

        private static string StorePath => Path.Combine(Paths.Base, "Notifications.json");

        public static IReadOnlyList<NotificationEntry> List()
        {
            lock (Lock)
            {
                RefreshLocked();
                // Copies, not the live entries: a caller mutating a
                // returned entry would otherwise change the store
                // without saving (or resurrect it on the next save).
                return EntriesLocked()
                    .OrderByDescending(e => e.Time)
                    .Select(e => new NotificationEntry
                    {
                        Id = e.Id,
                        Time = e.Time,
                        Category = e.Category,
                        Title = e.Title,
                        Message = e.Message,
                        Read = e.Read
                    })
                    .ToList();
            }
        }

        public static int UnreadCount
        {
            get
            {
                lock (Lock)
                {
                    RefreshLocked();
                    return EntriesLocked().Count(e => !e.Read);
                }
            }
        }

        public static void Add(string category, string title, string message)
        {
            if (!Paths.Initialized)
                return;

            try
            {
                lock (Lock)
                {
                    using var storeLock = AcquireStoreLock();
                    RefreshLocked(force: true);

                    EntriesLocked().Insert(0, new NotificationEntry
                    {
                        Category = Truncate(Sanitize(category), 32),
                        Title = Truncate(Sanitize(title), MaxTitleLength),
                        Message = Truncate(Sanitize(message), MaxMessageLength)
                    });

                    TrimLocked();
                    SaveLocked();
                }

                RaiseChanged();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to record a notification");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public static void MarkAllRead()
        {
            try
            {
                lock (Lock)
                {
                    using var storeLock = AcquireStoreLock();
                    RefreshLocked(force: true);
                    foreach (var entry in EntriesLocked())
                        entry.Read = true;
                    SaveLocked();
                }
                RaiseChanged();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to mark notifications read");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public static void Clear()
        {
            try
            {
                lock (Lock)
                {
                    using var storeLock = AcquireStoreLock();
                    _entries = new List<NotificationEntry>();
                    SaveLocked();
                }
                RaiseChanged();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to clear notifications");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>Notify subscribers one by one: a throwing
        /// subscriber must neither fail the (already saved)
        /// mutation nor starve the remaining subscribers.</summary>
        private static void RaiseChanged()
        {
            var handlers = Changed;
            if (handlers is null)
                return;

            foreach (var handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action)handler)();
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "A notification-center subscriber threw");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }
        }

        private static List<NotificationEntry> EntriesLocked()
        {
            _entries ??= LoadLocked();
            return _entries;
        }

        private static void TrimLocked()
        {
            var entries = EntriesLocked();
            if (entries.Count > MaxEntries)
                entries.RemoveRange(MaxEntries, entries.Count - MaxEntries);
        }

        /// <summary>
        /// Cross-process lock for store mutations. If another Tide
        /// process holds it past the timeout we still proceed (and
        /// log): losing one notification to a rare race is better
        /// than blocking a balloon/UI thread indefinitely.
        /// </summary>
        private static InterProcessLock? AcquireStoreLock()
        {
            try
            {
                var storeLock = new InterProcessLock("NotificationCenter", TimeSpan.FromSeconds(5));
                if (storeLock.IsAcquired)
                    return storeLock;

                App.Logger.WriteLine(LOG_IDENT, "Notification store lock was busy; proceeding without it");
                storeLock.Dispose();
                return null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not take the notification store lock; proceeding without it");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        /// <summary>Reload the store when another process changed
        /// it. The file wins wholesale: merging a stale in-memory
        /// copy back in would resurrect notifications another
        /// process cleared or marked read.</summary>
        private static void RefreshLocked(bool force = false)
        {
            if (!Paths.Initialized)
                return;

            // mutations pass force: the stamp (mtime ^ length) can
            // collide when another process rewrites the file within
            // the same tick at the same length, and a mutation must
            // never merge into a stale copy and resurrect entries
            // the other process cleared
            var stamp = FileStamp();
            if (!force && _entries is not null && stamp == _loadedFileStamp)
                return;

            _entries = LoadLocked();
            _loadedFileStamp = FileStamp();
        }

        private static (long Ticks, long Length) FileStamp()
        {
            try
            {
                var info = new FileInfo(StorePath);
                // Ticks and length separately: XOR-ing them let two
                // different files collide into the same stamp and
                // serve a stale store.
                return info.Exists ? (info.LastWriteTimeUtc.Ticks, info.Length) : (0, 0);
            }
            catch (Exception)
            {
                return (-1, -1);
            }
        }

        private static string Truncate(string? value, int max)
        {
            value = (value ?? "").Trim();
            if (value.Length <= max)
                return value;

            int cut = max;
            if (cut > 0 && Char.IsHighSurrogate(value[cut - 1]))
                cut--;

            return value[..cut] + "…";
        }

        /// <summary>
        /// Strip control/bidi characters and redact credential-shaped
        /// substrings before text is persisted or displayed.
        /// </summary>
        internal static string Sanitize(string? value)
        {
            if (String.IsNullOrEmpty(value))
                return "";

            // stored text is truncated to a few hundred characters;
            // do not run the redaction regexes over an unbounded
            // caller-supplied string first
            if (value.Length > 8192)
                value = value[..8192];

            var builder = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                if (Char.IsControl(c)
                    || c is '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E'
                    or '\u2066' or '\u2067' or '\u2068' or '\u2069'
                    or '\u200E' or '\u200F' or '\uFEFF')
                    builder.Append(' ');
                else
                    builder.Append(c);
            }

            string text = builder.ToString();

            // Roblox session cookie, with or without its warning banner
            text = Regex.Replace(text, @"_\|WARNING:-DO-NOT-SHARE-THIS[^\s""']*", "[redacted]", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\.ROBLOSECURITY\s*=\s*[^\s;""']+", ".ROBLOSECURITY=[redacted]", RegexOptions.IgnoreCase);
            // launch URIs carry an auth ticket
            text = Regex.Replace(text, @"(authTicket|ticket)\s*=\s*[^\s&;""']+", "$1=[redacted]", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\bBearer\s+[A-Za-z0-9._\-+/=]{8,}", "Bearer [redacted]", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"\b(password|passwd|token|secret|api[-_]?key)\s*[:=]\s*[^\s;""']+", "$1=[redacted]", RegexOptions.IgnoreCase);

            return text;
        }

        private static List<NotificationEntry> LoadLocked()
        {
            try
            {
                if (!Paths.Initialized || !File.Exists(StorePath))
                    return new List<NotificationEntry>();

                // bounded read: a length check followed by a whole
                // file read would race a growing/swapped file
                byte[] bytes;
                using (var stream = new FileStream(StorePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (stream.Length > MaxFileBytes)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Notification store is oversized, starting empty");
                        return new List<NotificationEntry>();
                    }

                    using var buffer = new MemoryStream();
                    byte[] chunk = new byte[8192];
                    int read;
                    while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        if (buffer.Length + read > MaxFileBytes)
                        {
                            App.Logger.WriteLine(LOG_IDENT, "Notification store is oversized, starting empty");
                            return new List<NotificationEntry>();
                        }
                        buffer.Write(chunk, 0, read);
                    }
                    bytes = buffer.ToArray();
                }

                var entries = JsonSerializer.Deserialize<List<NotificationEntry>>(bytes);
                if (entries is null)
                    return new List<NotificationEntry>();

                return entries
                    .Where(e => e is not null)
                    .Take(MaxEntries)
                    .Select(e => new NotificationEntry
                    {
                        Id = IsValidId(e.Id) ? e.Id : Guid.NewGuid().ToString("N"),
                        Time = e.Time,
                        Category = Truncate(Sanitize(e.Category), 32),
                        Title = Truncate(Sanitize(e.Title), MaxTitleLength),
                        Message = Truncate(Sanitize(e.Message), MaxMessageLength),
                        Read = e.Read
                    })
                    .GroupBy(e => e.Id, StringComparer.Ordinal)
                    .Select(g => g.First())
                    .ToList();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Notification store unreadable, starting empty");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new List<NotificationEntry>();
            }
        }

        private static bool IsValidId(string? id)
            => !String.IsNullOrEmpty(id)
                && id.Length <= 64
                && id.All(c => Char.IsAsciiLetterOrDigit(c) || c == '-');

        private static void SaveLocked()
        {
            string? temp = null;

            try
            {
                if (!Paths.Initialized)
                    return;

                Directory.CreateDirectory(Paths.Base);

                // unique temp name + CreateNew: a predictable
                // "Notifications.json.tmp" could be pre-planted as a
                // link and the store would be written through it
                temp = StorePath + $".{Guid.NewGuid():N}.tmp";
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                using (var writer = new StreamWriter(stream))
                    writer.Write(JsonSerializer.Serialize(_entries ?? new List<NotificationEntry>()));

                File.Move(temp, StorePath, overwrite: true);
                temp = null;
                _loadedFileStamp = FileStamp();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to save the notification store");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            finally
            {
                if (temp is not null)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (Exception deleteEx) { App.Logger.WriteLine(LOG_IDENT, $"Could not delete the temporary notification store: {deleteEx.Message}"); }
                }
            }
        }
    }
}
