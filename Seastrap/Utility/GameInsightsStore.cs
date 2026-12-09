namespace Seastrap.Utility
{
    /// <summary>Per-game memo and tags written by the user (item 36).</summary>
    internal sealed class GameMemoEntry
    {
        [JsonPropertyName("placeId")]
        public long PlaceId { get; set; }

        [JsonPropertyName("memo")]
        public string Memo { get; set; } = string.Empty;

        [JsonPropertyName("tags")]
        public List<string> Tags { get; set; } = new();
    }

    /// <summary>One saved game-search condition (item 40).</summary>
    internal sealed class SavedGameSearch
    {
        [JsonPropertyName("query")]
        public string Query { get; set; } = string.Empty;

        [JsonPropertyName("savedUtc")]
        public DateTimeOffset SavedUtc { get; set; }
    }

    /// <summary>
    /// One observed concurrent-player count for a game (item 38).
    /// Roblox publishes only the current count, so the history is
    /// whatever Tide itself observed while it was running/open.
    /// </summary>
    internal sealed class PlayerCountSnapshot
    {
        [JsonPropertyName("atUtc")]
        public DateTimeOffset AtUtc { get; set; }

        [JsonPropertyName("playing")]
        public long Playing { get; set; }
    }

    /// <summary>
    /// One observed advance of a game's universe "updated" timestamp
    /// (item 35). Roblox exposes only the latest publish time, never a
    /// changelog, so this history starts at Tide's first observation
    /// (marked <see cref="Baseline"/>) and grows from there.
    /// </summary>
    public sealed class GameUpdateObservation
    {
        [JsonPropertyName("placeId")]
        public long PlaceId { get; set; }

        [JsonPropertyName("gameName")]
        public string GameName { get; set; } = string.Empty;

        [JsonPropertyName("updatedUtc")]
        public DateTimeOffset UpdatedUtc { get; set; }

        [JsonPropertyName("observedUtc")]
        public DateTimeOffset ObservedUtc { get; set; }

        [JsonPropertyName("baseline")]
        public bool Baseline { get; set; }
    }

    /// <summary>
    /// Region of a server the user actually joined (item 32). The
    /// public server list exposes neither an IP nor a region, so the
    /// only honest per-server region Tide can know is one it resolved
    /// from the joined server's address in the Player log. Only the
    /// resolved region text is kept here, never the address itself.
    /// </summary>
    internal sealed class KnownServerRegion
    {
        [JsonPropertyName("placeId")]
        public long PlaceId { get; set; }

        [JsonPropertyName("jobId")]
        public string JobId { get; set; } = string.Empty;

        [JsonPropertyName("region")]
        public string Region { get; set; } = string.Empty;

        [JsonPropertyName("seenUtc")]
        public DateTimeOffset SeenUtc { get; set; }
    }

    internal sealed class GameInsightsData
    {
        [JsonPropertyName("memos")]
        public List<GameMemoEntry> Memos { get; set; } = new();

        [JsonPropertyName("savedSearches")]
        public List<SavedGameSearch> SavedSearches { get; set; } = new();

        /// <summary>Keyed by place id (as a string, for JSON).</summary>
        [JsonPropertyName("snapshots")]
        public Dictionary<string, List<PlayerCountSnapshot>> Snapshots { get; set; } = new();

        [JsonPropertyName("updates")]
        public List<GameUpdateObservation> Updates { get; set; } = new();

        [JsonPropertyName("knownRegions")]
        public List<KnownServerRegion> KnownRegions { get; set; } = new();

        /// <summary>
        /// Private-server expiry notifications already shown (item 34),
        /// keyed by vip server id + expiration + threshold. Contains no
        /// join code or other credential.
        /// </summary>
        [JsonPropertyName("expiryNotifiedKeys")]
        public List<string> ExpiryNotifiedKeys { get; set; } = new();

        /// <summary>Recent-games sort mode name (item 37).</summary>
        [JsonPropertyName("recentSort")]
        public string RecentSort { get; set; } = string.Empty;

        /// <summary>Server-browser sort mode name (items 31/37).</summary>
        [JsonPropertyName("serverSort")]
        public string ServerSort { get; set; } = string.Empty;
    }

    /// <summary>
    /// Persistence for the game/server extras (items 31-40): memos and
    /// tags, saved searches, player-count snapshots, observed update
    /// history, known server regions, expiry-notification marks and
    /// sort choices. One small JSON file under Paths.Base, written
    /// atomically like NotificationStateStore. A corrupt file is moved
    /// aside (never silently overwritten) and reading starts empty.
    /// No account data and no join codes are ever stored here.
    /// </summary>
    internal static class GameInsightsStore
    {
        private const string LOG_IDENT = "GameInsightsStore";
        private const string FileName = "game-insights.json";

        private const long MaxFileBytes = 8 * 1024 * 1024;
        private const int MaxMemos = 500;
        private const int MaxMemoLength = 2000;
        private const int MaxTagsPerGame = 10;
        private const int MaxTagLength = 32;
        private const int MaxSavedSearches = 30;
        private const int MaxQueryLength = 100;
        private const int MaxSnapshotGames = 100;
        private const int MaxSnapshotsPerGame = 2000;
        private static readonly TimeSpan SnapshotRetention = TimeSpan.FromDays(90);
        private static readonly TimeSpan SnapshotMinInterval = TimeSpan.FromMinutes(5);
        private const int MaxUpdateObservations = 500;
        private const int MaxKnownRegions = 300;
        private const int MaxExpiryKeys = 300;

        private static readonly object Lock = new();
        private static GameInsightsData? _data;

        private static string FilePath => Path.Combine(Paths.Base, FileName);

        private static GameInsightsData Data
        {
            get
            {
                // caller holds Lock
                _data ??= Load();
                return _data;
            }
        }

        private static GameInsightsData Load()
        {
            try
            {
                if (!Paths.Initialized || !File.Exists(FilePath))
                    return new GameInsightsData();

                if (new FileInfo(FilePath).Length > MaxFileBytes)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Game insights file is oversized; starting empty and keeping the old file aside");
                    MoveAside();
                    return new GameInsightsData();
                }

                var data = JsonSerializer.Deserialize<GameInsightsData>(File.ReadAllText(FilePath));

                if (data is null)
                    return new GameInsightsData();

                Sanitize(data);
                return data;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Game insights file could not be read; starting empty and keeping the old file aside");
                App.Logger.WriteException(LOG_IDENT, ex);
                MoveAside();
                return new GameInsightsData();
            }
        }

        private static void MoveAside()
        {
            try
            {
                if (File.Exists(FilePath))
                    File.Move(FilePath, FilePath + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture));
            }
            catch (Exception ex)
            {
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static void Sanitize(GameInsightsData data)
        {
            data.Memos ??= new();
            data.SavedSearches ??= new();
            data.Snapshots ??= new();
            data.Updates ??= new();
            data.KnownRegions ??= new();
            data.ExpiryNotifiedKeys ??= new();
            data.RecentSort ??= string.Empty;
            data.ServerSort ??= string.Empty;

            data.Memos = data.Memos
                .Where(x => x is not null && x.PlaceId > 0)
                .GroupBy(x => x.PlaceId)
                .Select(g => g.First())
                .Take(MaxMemos)
                .ToList();

            foreach (var memo in data.Memos)
            {
                memo.Memo = Truncate(memo.Memo, MaxMemoLength);
                memo.Tags = NormalizeTags(memo.Tags);
            }

            data.SavedSearches = data.SavedSearches
                .Where(x => x is not null && !String.IsNullOrWhiteSpace(x.Query))
                .Select(x => new SavedGameSearch { Query = Truncate(x.Query.Trim(), MaxQueryLength), SavedUtc = x.SavedUtc })
                .GroupBy(x => x.Query, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .Take(MaxSavedSearches)
                .ToList();

            var snapshots = new Dictionary<string, List<PlayerCountSnapshot>>();
            DateTimeOffset cutoff = DateTimeOffset.UtcNow - SnapshotRetention;

            foreach (var pair in data.Snapshots)
            {
                if (snapshots.Count >= MaxSnapshotGames)
                    break;

                if (!long.TryParse(pair.Key, out long placeId) || placeId <= 0 || pair.Value is null)
                    continue;

                var list = pair.Value
                    .Where(x => x is not null && x.Playing >= 0 && x.AtUtc >= cutoff
                                && x.AtUtc <= DateTimeOffset.UtcNow.AddDays(1))
                    .OrderBy(x => x.AtUtc)
                    .TakeLast(MaxSnapshotsPerGame)
                    .ToList();

                if (list.Count > 0)
                    snapshots[placeId.ToString(CultureInfo.InvariantCulture)] = list;
            }

            data.Snapshots = snapshots;

            data.Updates = data.Updates
                .Where(x => x is not null && x.PlaceId > 0
                            && x.UpdatedUtc.Year >= 2000
                            && x.UpdatedUtc <= DateTimeOffset.UtcNow.AddDays(1))
                .Select(x =>
                {
                    x.GameName = Truncate(x.GameName, 200);
                    return x;
                })
                .OrderByDescending(x => x.UpdatedUtc)
                .Take(MaxUpdateObservations)
                .ToList();

            data.KnownRegions = data.KnownRegions
                .Where(x => x is not null && x.PlaceId > 0 && Guid.TryParse(x.JobId, out _) && !String.IsNullOrWhiteSpace(x.Region))
                .Select(x =>
                {
                    x.Region = Truncate(x.Region.Trim(), 120);
                    return x;
                })
                .GroupBy(x => x.JobId, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => x.SeenUtc).First())
                .OrderByDescending(x => x.SeenUtc)
                .Take(MaxKnownRegions)
                .ToList();

            data.ExpiryNotifiedKeys = data.ExpiryNotifiedKeys
                .Where(x => !String.IsNullOrEmpty(x))
                .Select(x => Truncate(x, 128))
                .Distinct(StringComparer.Ordinal)
                .TakeLast(MaxExpiryKeys)
                .ToList();
        }

        private static string Truncate(string? text, int maxLength)
        {
            text = (text ?? string.Empty).Trim();
            return text.Length <= maxLength ? text : text[..maxLength];
        }

        internal static List<string> NormalizeTags(IEnumerable<string>? tags)
        {
            if (tags is null)
                return new List<string>();

            return tags
                .Select(x => Truncate(x, MaxTagLength))
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxTagsPerGame)
                .ToList();
        }

        private static void SaveLocked()
        {
            string? tempPath = null;

            try
            {
                if (!Paths.Initialized)
                    return;

                Directory.CreateDirectory(Paths.Base);
                tempPath = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(Data, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, FilePath, overwrite: true);
                tempPath = null;
            }
            catch (Exception ex)
            {
                // best effort: the in-memory copy still serves this
                // session, and the next mutation retries the write
                App.Logger.WriteLine(LOG_IDENT, "Game insights could not be saved");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            finally
            {
                if (tempPath is not null)
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        #region Memos and tags (36)

        public static GameMemoEntry? GetMemo(long placeId)
        {
            lock (Lock)
            {
                var entry = Data.Memos.FirstOrDefault(x => x.PlaceId == placeId);
                return entry is null
                    ? null
                    : new GameMemoEntry { PlaceId = entry.PlaceId, Memo = entry.Memo, Tags = new List<string>(entry.Tags) };
            }
        }

        public static void SetMemo(long placeId, string? memo, IEnumerable<string>? tags)
        {
            if (placeId <= 0)
                return;

            lock (Lock)
            {
                string normalizedMemo = Truncate(memo, MaxMemoLength);
                var normalizedTags = NormalizeTags(tags);

                Data.Memos.RemoveAll(x => x.PlaceId == placeId);

                if (normalizedMemo.Length > 0 || normalizedTags.Count > 0)
                {
                    Data.Memos.Add(new GameMemoEntry
                    {
                        PlaceId = placeId,
                        Memo = normalizedMemo,
                        Tags = normalizedTags
                    });

                    if (Data.Memos.Count > MaxMemos)
                        Data.Memos.RemoveRange(0, Data.Memos.Count - MaxMemos);
                }

                SaveLocked();
            }
        }

        #endregion

        #region Saved searches (40)

        public static List<SavedGameSearch> GetSavedSearches()
        {
            lock (Lock)
            {
                return Data.SavedSearches
                    .OrderByDescending(x => x.SavedUtc)
                    .Select(x => new SavedGameSearch { Query = x.Query, SavedUtc = x.SavedUtc })
                    .ToList();
            }
        }

        /// <returns>True when the query was added (or refreshed).</returns>
        public static bool AddSavedSearch(string? query)
        {
            query = Truncate(query, MaxQueryLength);

            if (query.Length == 0)
                return false;

            lock (Lock)
            {
                Data.SavedSearches.RemoveAll(x => String.Equals(x.Query, query, StringComparison.OrdinalIgnoreCase));
                Data.SavedSearches.Add(new SavedGameSearch { Query = query, SavedUtc = DateTimeOffset.UtcNow });

                if (Data.SavedSearches.Count > MaxSavedSearches)
                    Data.SavedSearches.RemoveRange(0, Data.SavedSearches.Count - MaxSavedSearches);

                SaveLocked();
                return true;
            }
        }

        public static void RemoveSavedSearch(string? query)
        {
            if (String.IsNullOrWhiteSpace(query))
                return;

            lock (Lock)
            {
                if (Data.SavedSearches.RemoveAll(x => String.Equals(x.Query, query.Trim(), StringComparison.OrdinalIgnoreCase)) > 0)
                    SaveLocked();
            }
        }

        #endregion

        #region Player-count snapshots (38)

        /// <summary>
        /// Record one observed player count. Observations closer than
        /// five minutes to the previous one for the same game are
        /// skipped, so refreshing a list cannot flood the history.
        /// </summary>
        public static void RecordSnapshot(long placeId, long playing)
            => RecordSnapshots(new[] { (placeId, playing) });

        /// <summary>
        /// Record many observations with a single file write, so a
        /// search page or favorites refresh does not rewrite the
        /// store once per game.
        /// </summary>
        public static void RecordSnapshots(IEnumerable<(long PlaceId, long Playing)> observations)
        {
            lock (Lock)
            {
                bool changed = false;

                foreach (var (placeId, playing) in observations)
                    changed |= RecordSnapshotLocked(placeId, playing);

                if (changed)
                    SaveLocked();
            }
        }

        private static bool RecordSnapshotLocked(long placeId, long playing)
        {
            if (placeId <= 0 || playing < 0)
                return false;

            {
                string key = placeId.ToString(CultureInfo.InvariantCulture);
                var now = DateTimeOffset.UtcNow;

                if (!Data.Snapshots.TryGetValue(key, out var list))
                {
                    if (Data.Snapshots.Count >= MaxSnapshotGames)
                    {
                        // drop the game whose newest snapshot is oldest
                        string? stalest = Data.Snapshots
                            .OrderBy(x => x.Value.Count == 0 ? DateTimeOffset.MinValue : x.Value[^1].AtUtc)
                            .Select(x => x.Key)
                            .FirstOrDefault();

                        if (stalest is not null)
                            Data.Snapshots.Remove(stalest);
                    }

                    list = new List<PlayerCountSnapshot>();
                    Data.Snapshots[key] = list;
                }

                if (list.Count > 0 && now - list[^1].AtUtc < SnapshotMinInterval)
                    return false;

                list.Add(new PlayerCountSnapshot { AtUtc = now, Playing = playing });

                DateTimeOffset cutoff = now - SnapshotRetention;
                list.RemoveAll(x => x.AtUtc < cutoff);

                if (list.Count > MaxSnapshotsPerGame)
                    list.RemoveRange(0, list.Count - MaxSnapshotsPerGame);

                return true;
            }
        }

        public static List<PlayerCountSnapshot> GetSnapshots(long placeId)
        {
            lock (Lock)
            {
                string key = placeId.ToString(CultureInfo.InvariantCulture);

                return Data.Snapshots.TryGetValue(key, out var list)
                    ? list.OrderBy(x => x.AtUtc)
                        .Select(x => new PlayerCountSnapshot { AtUtc = x.AtUtc, Playing = x.Playing })
                        .ToList()
                    : new List<PlayerCountSnapshot>();
            }
        }

        #endregion

        #region Update history (35)

        /// <summary>
        /// Record a game's current universe "updated" timestamp.
        /// Returns true only when it advanced past the last observed
        /// value (the first observation is a silent baseline).
        /// </summary>
        public static bool RecordUpdateObservation(long placeId, string? gameName, DateTimeOffset updatedUtc)
            => RecordUpdateObservations(new[] { (placeId, gameName, updatedUtc) }) > 0;

        /// <summary>
        /// Record many observations with a single file write.
        /// Returns how many games had genuinely updated (baselines
        /// do not count).
        /// </summary>
        public static int RecordUpdateObservations(
            IEnumerable<(long PlaceId, string? GameName, DateTimeOffset UpdatedUtc)> observations)
        {
            lock (Lock)
            {
                int newUpdates = 0;
                bool changed = false;

                foreach (var (placeId, gameName, updatedUtc) in observations)
                {
                    var (recorded, isNewUpdate) = RecordUpdateObservationLocked(placeId, gameName, updatedUtc);
                    changed |= recorded;

                    if (isNewUpdate)
                        newUpdates++;
                }

                if (changed)
                    SaveLocked();

                return newUpdates;
            }
        }

        private static (bool Recorded, bool IsNewUpdate) RecordUpdateObservationLocked(
            long placeId, string? gameName, DateTimeOffset updatedUtc)
        {
            if (placeId <= 0 || updatedUtc.Year < 2000
                || updatedUtc > DateTimeOffset.UtcNow.AddDays(1))
                return (false, false);

            {
                var previous = Data.Updates
                    .Where(x => x.PlaceId == placeId)
                    .OrderByDescending(x => x.UpdatedUtc)
                    .FirstOrDefault();

                // the stamp also moves for trivial metadata touches;
                // require a real advance, like the notification service
                if (previous is not null && updatedUtc <= previous.UpdatedUtc + TimeSpan.FromMinutes(1))
                    return (false, false);

                Data.Updates.Add(new GameUpdateObservation
                {
                    PlaceId = placeId,
                    GameName = Truncate(gameName, 200),
                    UpdatedUtc = updatedUtc,
                    ObservedUtc = DateTimeOffset.UtcNow,
                    Baseline = previous is null
                });

                if (Data.Updates.Count > MaxUpdateObservations)
                {
                    Data.Updates = Data.Updates
                        .OrderByDescending(x => x.UpdatedUtc)
                        .Take(MaxUpdateObservations)
                        .ToList();
                }

                return (true, previous is not null);
            }
        }

        public static List<GameUpdateObservation> GetUpdateHistory()
        {
            lock (Lock)
            {
                return Data.Updates
                    .OrderByDescending(x => x.UpdatedUtc)
                    .Select(x => new GameUpdateObservation
                    {
                        PlaceId = x.PlaceId,
                        GameName = x.GameName,
                        UpdatedUtc = x.UpdatedUtc,
                        ObservedUtc = x.ObservedUtc,
                        Baseline = x.Baseline
                    })
                    .ToList();
            }
        }

        #endregion

        #region Known server regions (32)

        public static void RecordKnownRegion(long placeId, string? jobId, string? region)
        {
            if (placeId <= 0 || !Guid.TryParse(jobId, out _) || String.IsNullOrWhiteSpace(region))
                return;

            lock (Lock)
            {
                Data.KnownRegions.RemoveAll(x => String.Equals(x.JobId, jobId, StringComparison.OrdinalIgnoreCase));
                Data.KnownRegions.Add(new KnownServerRegion
                {
                    PlaceId = placeId,
                    JobId = jobId!,
                    Region = Truncate(region, 120),
                    SeenUtc = DateTimeOffset.UtcNow
                });

                if (Data.KnownRegions.Count > MaxKnownRegions)
                {
                    Data.KnownRegions = Data.KnownRegions
                        .OrderByDescending(x => x.SeenUtc)
                        .Take(MaxKnownRegions)
                        .ToList();
                }

                SaveLocked();
            }
        }

        /// <summary>Region text for one server instance, or null when
        /// Tide has never joined it (the common case).</summary>
        public static string? GetKnownRegion(string? jobId)
        {
            if (String.IsNullOrEmpty(jobId))
                return null;

            lock (Lock)
            {
                return Data.KnownRegions
                    .FirstOrDefault(x => String.Equals(x.JobId, jobId, StringComparison.OrdinalIgnoreCase))
                    ?.Region;
            }
        }

        #endregion

        #region Expiry notifications (34)

        /// <returns>True the first time a key is marked, so the caller
        /// shows the notification exactly once per key.</returns>
        public static bool TryMarkExpiryNotified(string key)
        {
            if (String.IsNullOrEmpty(key))
                return false;

            // compare in stored (truncated) form, or an over-long key
            // would never match and re-notify forever
            key = Truncate(key, 128);

            lock (Lock)
            {
                if (Data.ExpiryNotifiedKeys.Contains(key, StringComparer.Ordinal))
                    return false;

                Data.ExpiryNotifiedKeys.Add(key);

                if (Data.ExpiryNotifiedKeys.Count > MaxExpiryKeys)
                    Data.ExpiryNotifiedKeys.RemoveRange(0, Data.ExpiryNotifiedKeys.Count - MaxExpiryKeys);

                SaveLocked();
                return true;
            }
        }

        #endregion

        #region Sort choices (37)

        public static string RecentSort
        {
            get { lock (Lock) { return Data.RecentSort; } }
            set
            {
                lock (Lock)
                {
                    Data.RecentSort = Truncate(value, 32);
                    SaveLocked();
                }
            }
        }

        public static string ServerSort
        {
            get { lock (Lock) { return Data.ServerSort; } }
            set
            {
                lock (Lock)
                {
                    Data.ServerSort = Truncate(value, 32);
                    SaveLocked();
                }
            }
        }

        #endregion
    }
}
