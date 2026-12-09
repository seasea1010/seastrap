namespace Seastrap.Utility
{
    /// <summary>One recorded pin expiry (item 18). Scope is "default"
    /// or an instance id; the expiry only applies while the pin still
    /// points at <see cref="VersionGuid"/>.</summary>
    public sealed class PinExpiryEntry
    {
        public string Scope { get; set; } = String.Empty;
        public string VersionGuid { get; set; } = String.Empty;
        public DateTime ExpiresUtc { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownFields { get; set; }
    }

    /// <summary>One observed new-version change (item 20).</summary>
    public sealed class VersionChangeEntry
    {
        public string Product { get; set; } = String.Empty;
        public string FromGuid { get; set; } = String.Empty;
        public string ToGuid { get; set; } = String.Empty;
        public DateTime SeenUtc { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownFields { get; set; }
    }

    internal sealed class VersionExtrasStore
    {
        private List<string> _favorites = new();
        private List<string> _archived = new();
        private List<string> _studioSeen = new();
        private Dictionary<string, string> _memos = new(StringComparer.OrdinalIgnoreCase);
        private List<PinExpiryEntry> _pinExpiries = new();
        private List<VersionChangeEntry> _changeLog = new();

        public List<string> Favorites
        {
            get => _favorites;
            set => _favorites = value ?? new List<string>();
        }

        /// <summary>GUIDs protected from cleanup by auto-archive (14).</summary>
        public List<string> Archived
        {
            get => _archived;
            set => _archived = value ?? new List<string>();
        }

        /// <summary>Studio GUIDs Tide has seen (16), newest first.</summary>
        public List<string> StudioSeen
        {
            get => _studioSeen;
            set => _studioSeen = value ?? new List<string>();
        }

        public Dictionary<string, string> Memos
        {
            get => _memos;
            set => _memos = value is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(value, StringComparer.OrdinalIgnoreCase);
        }

        public List<PinExpiryEntry> PinExpiries
        {
            get => _pinExpiries;
            set => _pinExpiries = value ?? new List<PinExpiryEntry>();
        }

        public List<VersionChangeEntry> ChangeLog
        {
            get => _changeLog;
            set => _changeLog = value ?? new List<VersionChangeEntry>();
        }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownFields { get; set; }
    }

    /// <summary>
    /// Local bookkeeping for the version extras (items 13/14/16/18/19/20):
    /// favorite version bookmarks, per-version memos, auto-archived
    /// (cleanup-protected) versions, pin expiries, seen Studio GUIDs and
    /// the new-version change log. One small JSON store next to the other
    /// Tide state files. Every mutation reloads under a cross-process
    /// lock and refuses to save over a store that could not be read, the
    /// same discipline as VersionHistoryService: a hand-edited or
    /// half-written file must not turn into "no favorites" on save.
    /// Nothing here downloads or deploys anything; deployment still goes
    /// through the bootstrapper / archive chain with their verification.
    /// </summary>
    internal static class VersionExtrasService
    {
        private const string LOG_IDENT = "VersionExtrasService";
        private const int MaxFavorites = 500;
        private const int MaxArchived = 500;
        private const int MaxStudioSeen = 100;
        private const int MaxMemos = 500;
        private const int MaxMemoLength = 500;
        private const int MaxChangeLog = 100;

        private static readonly object Lock = new();
        private static JsonManager<VersionExtrasStore>? _store;

        private static JsonManager<VersionExtrasStore> Store
        {
            get
            {
                _store ??= new JsonManager<VersionExtrasStore>(nameof(VersionExtrasStore))
                {
                    SuppressSaveFailureAlert = true
                };
                return _store;
            }
        }

        private static string? Normalize(string? guid)
            => InstanceManager.IsUsableVersionGuid(guid) ? guid!.Trim().ToLowerInvariant() : null;

        /// <summary>Loads and sanitizes the store. False when the file
        /// exists but no copy could be read (callers must not save).</summary>
        private static bool LoadCore(out VersionExtrasStore store)
        {
            store = new VersionExtrasStore();

            if (!Paths.Initialized)
                return false;

            try
            {
                Store.Load(alertFailure: false);

                if (Store.LoadFailed && !Store.RecoveredFromBackup)
                    return false;

                store = Store.Prop;
                store.Favorites = SanitizeGuidList(store.Favorites, MaxFavorites);
                store.Archived = SanitizeGuidList(store.Archived, MaxArchived);
                store.StudioSeen = SanitizeGuidList(store.StudioSeen, MaxStudioSeen);

                var memos = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var pair in store.Memos)
                {
                    string? guid = Normalize(pair.Key);
                    string memo = SanitizeMemo(pair.Value);

                    if (guid is not null && memo.Length > 0 && memos.Count < MaxMemos)
                        memos[guid] = memo;
                }

                store.Memos = memos;

                store.PinExpiries = store.PinExpiries
                    .Where(x => x is not null
                        && !String.IsNullOrWhiteSpace(x.Scope)
                        && x.Scope.Length <= 64
                        && Normalize(x.VersionGuid) is not null
                        && x.ExpiresUtc.Year is >= 2000 and <= 2100)
                    .Select(x =>
                    {
                        x.Scope = x.Scope.Trim();
                        x.VersionGuid = Normalize(x.VersionGuid)!;
                        return x;
                    })
                    .Take(100)
                    .ToList();

                store.ChangeLog = store.ChangeLog
                    .Where(x => x is not null
                        && !String.IsNullOrWhiteSpace(x.Product)
                        && Normalize(x.ToGuid) is not null)
                    .Take(MaxChangeLog)
                    .ToList();

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to load the version extras store");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        private static List<string> SanitizeGuidList(List<string>? values, int max)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string value in values ?? new List<string>())
            {
                string? guid = Normalize(value);

                if (guid is not null && seen.Add(guid))
                    result.Add(guid);

                if (result.Count >= max)
                    break;
            }

            return result;
        }

        public static string SanitizeMemo(string? memo)
        {
            string cleaned = new((memo ?? String.Empty)
                .Where(c => !Char.IsControl(c) || c is '\n' or '\t')
                .Take(MaxMemoLength)
                .ToArray());

            return cleaned.Trim();
        }

        /// <summary>Runs a mutation under the locks; returns false when
        /// the store could not be read or saved.</summary>
        private static bool Mutate(Func<VersionExtrasStore, bool> change)
        {
            if (!Paths.Initialized)
                return false;

            lock (Lock)
            {
                try
                {
                    using var ipl = new InterProcessLock("VersionExtras", TimeSpan.FromSeconds(5));

                    if (!ipl.IsAcquired)
                        return false;

                    if (!LoadCore(out var store))
                        return false;

                    if (!change(store))
                        return true; // nothing to write, not a failure

                    Store.Prop = store;
                    Store.Save();
                    _snapshotCache = null;
                    return Store.LastSaveSucceeded;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to update the version extras store");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return false;
                }
            }
        }

        // short-lived read cache: cleanup classification asks
        // IsFavorite/IsArchived once per version folder, and reloading
        // the JSON for every folder would make a scan of ~1000 folders
        // do ~1000 file reads. Two seconds is far below any user-visible
        // staleness, and every mutation through this service drops it.
        private static VersionExtrasStore? _snapshotCache;
        private static DateTime _snapshotCacheUtc = DateTime.MinValue;

        private static VersionExtrasStore Snapshot()
        {
            lock (Lock)
            {
                if (_snapshotCache is not null
                    && DateTime.UtcNow - _snapshotCacheUtc < TimeSpan.FromSeconds(2))
                    return _snapshotCache;

                // a read-only snapshot: on load failure return empty
                // rather than throwing into UI code; mutations still
                // refuse to save over the unreadable file
                var store = LoadCore(out var loaded) ? loaded : new VersionExtrasStore();
                _snapshotCache = store;
                _snapshotCacheUtc = DateTime.UtcNow;
                return store;
            }
        }

        // ---- favorites (13) ----

        public static HashSet<string> GetFavorites()
            => new(Snapshot().Favorites, StringComparer.OrdinalIgnoreCase);

        public static bool IsFavorite(string? guid)
        {
            string? normalized = Normalize(guid);
            return normalized is not null && GetFavorites().Contains(normalized);
        }

        /// <summary>Toggles a bookmark. Returns the new state, or null
        /// when the store could not be written.</summary>
        public static bool? ToggleFavorite(string? guid)
        {
            string? normalized = Normalize(guid);

            if (normalized is null)
                return null;

            bool? nowFavorite = null;

            bool ok = Mutate(store =>
            {
                if (store.Favorites.Remove(normalized))
                {
                    nowFavorite = false;
                }
                else
                {
                    if (store.Favorites.Count >= MaxFavorites)
                        return false;

                    store.Favorites.Insert(0, normalized);
                    nowFavorite = true;
                }

                return true;
            });

            return ok ? nowFavorite : null;
        }

        // ---- memos (19) ----

        public static Dictionary<string, string> GetMemos()
            => new(Snapshot().Memos, StringComparer.OrdinalIgnoreCase);

        public static string GetMemo(string? guid)
        {
            string? normalized = Normalize(guid);
            return normalized is not null && GetMemos().TryGetValue(normalized, out string? memo)
                ? memo
                : String.Empty;
        }

        /// <summary>Sets (or, with an empty memo, clears) a memo.</summary>
        public static bool SetMemo(string? guid, string? memo)
        {
            string? normalized = Normalize(guid);

            if (normalized is null)
                return false;

            string cleaned = SanitizeMemo(memo);
            bool capReached = false;

            bool ok = Mutate(store =>
            {
                if (cleaned.Length == 0)
                    return store.Memos.Remove(normalized);

                if (!store.Memos.ContainsKey(normalized) && store.Memos.Count >= MaxMemos)
                {
                    // Mutate reads "no change" as success; a memo
                    // refused by the cap is not a successful save
                    capReached = true;
                    return false;
                }

                store.Memos[normalized] = cleaned;
                return true;
            });

            return ok && !capReached;
        }

        // ---- auto-archive protection (14) ----

        public static HashSet<string> GetArchived()
            => new(Snapshot().Archived, StringComparer.OrdinalIgnoreCase);

        public static bool IsArchived(string? guid)
        {
            string? normalized = Normalize(guid);
            return normalized is not null && GetArchived().Contains(normalized);
        }

        /// <summary>
        /// Marks a version as archived: recorded in the local history
        /// (so it stays a downgrade target) and protected from every
        /// cleanup path. The folder itself stays where it is - copying
        /// several GB elsewhere would double disk use for no gain, since
        /// the folder on disk is already the complete verified install.
        /// </summary>
        public static bool ArchiveVersion(string? guid, string? version = null)
        {
            string? normalized = Normalize(guid);

            if (normalized is null)
                return false;

            VersionHistoryService.Record(normalized, version);

            return Mutate(store =>
            {
                if (store.Archived.Contains(normalized))
                    return false;

                if (store.Archived.Count >= MaxArchived)
                    store.Archived.RemoveAt(store.Archived.Count - 1);

                store.Archived.Insert(0, normalized);
                return true;
            });
        }

        public static bool UnarchiveVersion(string? guid)
        {
            string? normalized = Normalize(guid);
            return normalized is not null && Mutate(store => store.Archived.Remove(normalized));
        }

        /// <summary>
        /// Item 14 hook for the downgrader: when the setting is on,
        /// archive the version that is about to be switched away from.
        /// Best-effort and silent; a failure never blocks the switch.
        /// </summary>
        public static void AutoArchiveBeforeSwitch(string? currentGuid)
        {
            try
            {
                if (App.Settings.Prop.VersionAutoArchiveBeforeSwitch)
                    ArchiveVersion(currentGuid);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Auto-archive before switch failed");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        // ---- pin expiry (18) ----

        // copies: callers must not mutate the cached snapshot
        public static List<PinExpiryEntry> GetPinExpiries() => new(Snapshot().PinExpiries);

        public static PinExpiryEntry? GetPinExpiry(string scope)
            => GetPinExpiries().FirstOrDefault(x =>
                String.Equals(x.Scope, scope, StringComparison.OrdinalIgnoreCase));

        public static bool SetPinExpiry(string scope, string? guid, DateTime? expiresUtc)
        {
            if (String.IsNullOrWhiteSpace(scope) || scope.Length > 64)
                return false;

            string? normalized = Normalize(guid);

            if (expiresUtc is not null && normalized is null)
                return false;

            return Mutate(store =>
            {
                int removed = store.PinExpiries.RemoveAll(x =>
                    String.Equals(x.Scope, scope, StringComparison.OrdinalIgnoreCase));

                if (expiresUtc is null)
                    return removed > 0;

                store.PinExpiries.Add(new PinExpiryEntry
                {
                    Scope = scope.Trim(),
                    VersionGuid = normalized!,
                    ExpiresUtc = DateTime.SpecifyKind(expiresUtc.Value, DateTimeKind.Utc)
                });
                return true;
            });
        }

        /// <summary>
        /// Expiries whose date has passed. The caller clears the actual
        /// pin (it owns the pin-writing locks) and then calls
        /// <see cref="ClearPinExpiry"/>; an expiry whose pin was already
        /// changed to another GUID is stale and simply dropped here.
        /// </summary>
        public static List<PinExpiryEntry> GetExpiredPinExpiries(
            Func<string, string> currentPinForScope)
        {
            var expired = new List<PinExpiryEntry>();
            var staleScopes = new List<string>();

            foreach (var entry in GetPinExpiries())
            {
                string pin = currentPinForScope(entry.Scope) ?? String.Empty;

                if (!String.Equals(pin, entry.VersionGuid, StringComparison.OrdinalIgnoreCase))
                    staleScopes.Add(entry.Scope);
                else if (entry.ExpiresUtc <= DateTime.UtcNow)
                    expired.Add(entry);
            }

            foreach (string scope in staleScopes)
                SetPinExpiry(scope, null, null);

            return expired;
        }

        // ---- Studio seen GUIDs (16) ----

        public static List<string> GetStudioSeen() => new(Snapshot().StudioSeen);

        public static void RecordStudioSeen(string? guid)
        {
            string? normalized = Normalize(guid);

            if (normalized is null)
                return;

            Mutate(store =>
            {
                if (store.StudioSeen.FirstOrDefault() == normalized)
                    return false;

                store.StudioSeen.Remove(normalized);
                store.StudioSeen.Insert(0, normalized);

                if (store.StudioSeen.Count > MaxStudioSeen)
                    store.StudioSeen.RemoveRange(MaxStudioSeen, store.StudioSeen.Count - MaxStudioSeen);

                return true;
            });
        }

        // ---- new-version change log (20) ----

        public static List<VersionChangeEntry> GetChangeLog() => new(Snapshot().ChangeLog);

        public static void RecordVersionChange(string product, string? fromGuid, string? toGuid)
        {
            string? to = Normalize(toGuid);

            if (to is null || String.IsNullOrWhiteSpace(product))
                return;

            string from = Normalize(fromGuid) ?? String.Empty;

            Mutate(store =>
            {
                // the same change observed again (startup check plus a
                // manual check) is one entry, not two
                if (store.ChangeLog.Any(x =>
                        String.Equals(x.Product, product, StringComparison.OrdinalIgnoreCase)
                        && String.Equals(x.FromGuid, from, StringComparison.OrdinalIgnoreCase)
                        && String.Equals(x.ToGuid, to, StringComparison.OrdinalIgnoreCase)))
                    return false;

                store.ChangeLog.Insert(0, new VersionChangeEntry
                {
                    Product = product.Trim(),
                    FromGuid = from,
                    ToGuid = to,
                    SeenUtc = DateTime.UtcNow
                });

                if (store.ChangeLog.Count > MaxChangeLog)
                    store.ChangeLog.RemoveRange(MaxChangeLog, store.ChangeLog.Count - MaxChangeLog);

                return true;
            });
        }
    }
}
