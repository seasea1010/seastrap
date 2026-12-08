namespace Seastrap.Utility
{
    public sealed class FastFlagSnapshot
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public DateTimeOffset SavedUtc { get; set; }
        public Dictionary<string, string> Flags { get; set; } = new();

        /// <summary>Flag names added/changed/removed versus the previous snapshot.</summary>
        public List<string> ChangedKeys { get; set; } = new();
    }

    /// <summary>
    /// Item 43: FastFlag change history with rollback. Every successful
    /// FastFlagManager.Save() records a snapshot here (capped, newest
    /// first on disk is oldest-first list order), so any earlier saved
    /// state can be restored from the Fast Flags page. Stored next to
    /// the other Tide state files; a corrupt history file is moved
    /// aside, never silently overwritten.
    /// </summary>
    internal static class FastFlagHistory
    {
        private const string LOG_IDENT = "FastFlagHistory";
        private const int MaxSnapshots = 30;
        private const long MaxFileBytes = 4L * 1024 * 1024;

        private static readonly object _lock = new();

        private static string FilePath => Path.Combine(Paths.Base, "FastFlagHistory.json");

        private sealed class HistoryFile
        {
            public int Version { get; set; } = 1;
            public List<FastFlagSnapshot> Snapshots { get; set; } = new();
        }

        /// <summary>All snapshots, newest first.</summary>
        public static List<FastFlagSnapshot> Load()
        {
            lock (_lock)
            {
                return LoadLocked().OrderByDescending(s => s.SavedUtc).ToList();
            }
        }

        private static List<FastFlagSnapshot> LoadLocked()
        {
            if (String.IsNullOrEmpty(Paths.Base) || !File.Exists(FilePath))
                return new List<FastFlagSnapshot>();

            try
            {
                if (new FileInfo(FilePath).Length > MaxFileBytes)
                    throw new InvalidDataException("History file is unexpectedly large");

                var file = JsonSerializer.Deserialize<HistoryFile>(File.ReadAllText(FilePath));

                return (file?.Snapshots ?? new List<FastFlagSnapshot>())
                    .Where(s => s is not null && s.Flags is not null)
                    .ToList();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "FastFlag history could not be read; moving it aside");
                App.Logger.WriteException(LOG_IDENT, ex);

                try
                {
                    File.Move(FilePath,
                        FilePath + ".bak-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture));
                }
                catch
                {
                    // best effort; the next save replaces it
                }

                return new List<FastFlagSnapshot>();
            }
        }

        private static void SaveLocked(List<FastFlagSnapshot> snapshots)
        {
            Directory.CreateDirectory(Paths.Base);

            string tempPath = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                var file = new HistoryFile { Version = 1, Snapshots = snapshots };
                File.WriteAllText(tempPath,
                    JsonSerializer.Serialize(file, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, FilePath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        /// <summary>
        /// Records the just-saved flag state. A state identical to the
        /// newest snapshot records nothing, so saving without changes
        /// does not flood the history.
        /// </summary>
        public static void Record(IReadOnlyDictionary<string, object> flags)
        {
            try
            {
                lock (_lock)
                {
                    if (String.IsNullOrEmpty(Paths.Base))
                        return;

                    var current = flags
                        .Where(pair => pair.Value is not null)
                        .ToDictionary(pair => pair.Key, pair => pair.Value!.ToString() ?? String.Empty);

                    var snapshots = LoadLocked();
                    var previous = snapshots.OrderByDescending(s => s.SavedUtc).FirstOrDefault();

                    if (previous is not null && DictionariesEqual(previous.Flags, current))
                        return;

                    var changed = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

                    if (previous is not null)
                    {
                        foreach (string key in current.Keys.Union(previous.Flags.Keys, StringComparer.OrdinalIgnoreCase))
                        {
                            bool inCurrent = current.TryGetValue(key, out string? newValue);
                            bool inPrevious = previous.Flags.TryGetValue(key, out string? oldValue);

                            if (inCurrent != inPrevious
                                || (inCurrent && !String.Equals(newValue, oldValue, StringComparison.Ordinal)))
                                changed.Add(key);
                        }
                    }
                    else
                    {
                        foreach (string key in current.Keys)
                            changed.Add(key);
                    }

                    snapshots.Add(new FastFlagSnapshot
                    {
                        SavedUtc = DateTimeOffset.UtcNow,
                        Flags = current,
                        ChangedKeys = changed.ToList()
                    });

                    // keep only the newest snapshots
                    snapshots = snapshots
                        .OrderBy(s => s.SavedUtc)
                        .Skip(Math.Max(0, snapshots.Count - MaxSnapshots))
                        .ToList();

                    SaveLocked(snapshots);
                }
            }
            catch (Exception ex)
            {
                // history is a safety net, never a reason to fail a save
                App.Logger.WriteLine(LOG_IDENT, "Could not record a FastFlag history snapshot");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public static void Clear()
        {
            lock (_lock)
            {
                SaveLocked(new List<FastFlagSnapshot>());
            }
        }

        private static bool DictionariesEqual(
            IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b)
        {
            if (a.Count != b.Count)
                return false;

            foreach (var pair in a)
            {
                if (!b.TryGetValue(pair.Key, out string? value)
                    || !String.Equals(pair.Value, value, StringComparison.Ordinal))
                    return false;
            }

            return true;
        }
    }
}
