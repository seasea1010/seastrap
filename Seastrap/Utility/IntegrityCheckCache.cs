using System.Security.Cryptography;

namespace Seastrap.Utility
{
    /// <summary>
    /// Cache of full integrity-check results, so re-deploying or
    /// re-checking the exact same build does not re-run every
    /// layer (Defender / ClamAV scans and reputation lookups are
    /// the expensive ones) every time.
    ///
    /// An entry is keyed by version GUID and guarded by a
    /// fingerprint of the build root: SHA-256 of
    /// RobloxPlayerBeta.exe's contents plus the sorted
    /// name+size list of every root *.exe/*.dll. A hit therefore
    /// means "same GUID, same player binary, same root binary
    /// set" as the build that passed. Entries expire after
    /// 7 days. Only Passed reports are ever stored: a failure is
    /// always rechecked in full, never served from cache.
    ///
    /// Known fingerprint limitation: root DLLs other than the
    /// player are fingerprinted by name+size only, so a same-size
    /// in-place edit of a DLL would not invalidate the cache.
    /// That is why the integration decides when a hit may be
    /// used. Recommendation: allow cache hits only for repeat
    /// checks of an already-deployed build from the same source
    /// (repair/relaunch paths); never for the first deploy of a
    /// build from a community archive, never after a quarantine,
    /// and never when the source changed. A user-forced recheck
    /// must call Invalidate first.
    ///
    /// Stored as JSON in Paths.Base\IntegrityCheckCache.json.
    /// All operations are thread-safe and never throw: a corrupt
    /// or unwritable cache degrades to "no cache", i.e. a full
    /// recheck, which is always the safe direction.
    /// </summary>
    public static class IntegrityCheckCache
    {
        private const string LOG_IDENT = "IntegrityCheckCache";
        private const string CacheFileName = "IntegrityCheckCache.json";
        private const string PlayerExeName = "RobloxPlayerBeta.exe";
        private const int MaxEntries = 50;

        private static readonly TimeSpan EntryTtl = TimeSpan.FromDays(7);
        private static readonly object Gate = new();

        private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

        private static JsonSerializerOptions CreateJsonOptions()
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            options.Converters.Add(new JsonStringEnumConverter());
            return options;
        }

        private static string CachePath => Path.Combine(Paths.Base, CacheFileName);

        /// <summary>
        /// SHA-256 fingerprint of a build root (player contents +
        /// root binary names/sizes), or null when the root or the
        /// player exe is missing/unreadable. A null fingerprint
        /// never matches and is never stored.
        /// </summary>
        public static string? ComputeFingerprint(string root)
        {
            try
            {
                if (String.IsNullOrEmpty(root) || !Directory.Exists(root))
                    return null;

                string playerPath = Path.Combine(root, PlayerExeName);

                if (!File.Exists(playerPath))
                    return null;

                string? playerHash = TryHashFile(playerPath);

                if (playerHash is null)
                    return null;

                var lines = new List<string> { $"{PlayerExeName}:{playerHash}" };

                var binaries = new List<(string Name, long Size)>();

                foreach (string pattern in new[] { "*.exe", "*.dll" })
                {
                    foreach (string file in Directory.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly))
                    {
                        var info = new FileInfo(file);
                        binaries.Add((info.Name, info.Length));
                    }
                }

                foreach (var (name, size) in binaries
                    .OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(b => b.Name, StringComparer.Ordinal))
                    lines.Add($"{name}:{size.ToString(CultureInfo.InvariantCulture)}");

                byte[] fingerprintBytes = SHA256.HashData(
                    Encoding.UTF8.GetBytes(String.Join("\n", lines)));
                return Convert.ToHexString(fingerprintBytes).ToLowerInvariant();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not fingerprint build root {root}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        /// <summary>
        /// Returns the cached Passed report for this GUID when the
        /// build root still fingerprints identically and the entry
        /// is within its 7-day TTL. Any doubt (missing/corrupt
        /// cache, fingerprint mismatch, expiry, a stored report
        /// that is not Passed or is for another GUID) is a miss.
        /// </summary>
        public static bool TryGet(string versionGuid, string root, out IntegrityReport? report)
        {
            report = null;

            try
            {
                if (String.IsNullOrEmpty(versionGuid) || !Paths.Initialized)
                    return false;

                string? fingerprint = ComputeFingerprint(root);

                if (fingerprint is null)
                    return false;

                lock (Gate)
                {
                    CacheFile cache = LoadCache();

                    if (!cache.Entries.TryGetValue(versionGuid, out CacheEntry? entry) || entry is null)
                        return false;

                    DateTimeOffset now = DateTimeOffset.UtcNow;

                    if (entry.StoredAtUtc > now + TimeSpan.FromDays(1)
                        || now - entry.StoredAtUtc > EntryTtl)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Cached integrity result for {versionGuid} has expired; full recheck required");
                        cache.Entries.Remove(versionGuid);
                        SaveCache(cache);
                        return false;
                    }

                    if (!String.Equals(entry.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Build fingerprint for {versionGuid} changed since the cached check; full recheck required");
                        return false;
                    }

                    IntegrityReport? stored = entry.Report;

                    if (stored is null || !stored.Passed
                        || !String.Equals(stored.VersionGuid, versionGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Cached integrity result for {versionGuid} is not a matching passed report; ignoring it");
                        return false;
                    }

                    report = stored;
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Using cached passed integrity result for {versionGuid} (checked {stored.CheckedAt:yyyy-MM-dd HH:mm:ss zzz})");
                    return true;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Integrity check cache lookup failed for {versionGuid}");
                App.Logger.WriteException(LOG_IDENT, ex);
                report = null;
                return false;
            }
        }

        /// <summary>
        /// Store a Passed report for this GUID + build root.
        /// Non-passed reports are refused (failures always
        /// recheck), as are roots that cannot be fingerprinted.
        /// Never throws.
        /// </summary>
        public static void Store(string versionGuid, string root, IntegrityReport report)
        {
            try
            {
                if (String.IsNullOrEmpty(versionGuid) || report is null || !Paths.Initialized)
                    return;

                if (!report.Passed)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Not caching the integrity result for {versionGuid}: only passed reports are cached");
                    return;
                }

                string? fingerprint = ComputeFingerprint(root);

                if (fingerprint is null)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Not caching the integrity result for {versionGuid}: build root could not be fingerprinted");
                    return;
                }

                lock (Gate)
                {
                    CacheFile cache = LoadCache();
                    DateTimeOffset now = DateTimeOffset.UtcNow;

                    // prune expired entries while we are here
                    foreach (string guid in cache.Entries
                        .Where(pair => pair.Value is null
                            || pair.Value.StoredAtUtc > now + TimeSpan.FromDays(1)
                            || now - pair.Value.StoredAtUtc > EntryTtl)
                        .Select(pair => pair.Key)
                        .ToList())
                        cache.Entries.Remove(guid);

                    cache.Entries[versionGuid] = new CacheEntry
                    {
                        Fingerprint = fingerprint,
                        StoredAtUtc = now,
                        Report = report
                    };

                    if (cache.Entries.Count > MaxEntries)
                    {
                        foreach (string guid in cache.Entries
                            .OrderBy(pair => pair.Value.StoredAtUtc)
                            .Take(cache.Entries.Count - MaxEntries)
                            .Select(pair => pair.Key)
                            .ToList())
                            cache.Entries.Remove(guid);
                    }

                    SaveCache(cache);
                }

                App.Logger.WriteLine(LOG_IDENT, $"Cached passed integrity result for {versionGuid} (valid {EntryTtl.TotalDays:0} days)");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not cache the integrity result for {versionGuid}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>
        /// Drop any cached result for this GUID (forced recheck).
        /// Never throws.
        /// </summary>
        public static void Invalidate(string versionGuid)
        {
            try
            {
                if (String.IsNullOrEmpty(versionGuid) || !Paths.Initialized)
                    return;

                lock (Gate)
                {
                    CacheFile cache = LoadCache();

                    if (cache.Entries.Remove(versionGuid))
                    {
                        SaveCache(cache);
                        App.Logger.WriteLine(LOG_IDENT, $"Invalidated cached integrity result for {versionGuid}");
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not invalidate the cached integrity result for {versionGuid}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static string? TryHashFile(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 81920, options: FileOptions.SequentialScan);
                using var sha256 = SHA256.Create();
                return Convert.ToHexString(sha256.ComputeHash(stream)).ToLowerInvariant();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not hash {path}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        // ---- Cache file (Paths.Base\IntegrityCheckCache.json) ----
        // Shape: { "version": 1, "entries": { "<versionGuid>":
        // { "fingerprint": "<sha256hex>", "storedAtUtc": "...",
        // "report": { ...IntegrityReport... } } } }

        private sealed class CacheEntry
        {
            [JsonPropertyName("fingerprint")]
            public string Fingerprint { get; set; } = "";

            [JsonPropertyName("storedAtUtc")]
            public DateTimeOffset StoredAtUtc { get; set; }

            [JsonPropertyName("report")]
            public IntegrityReport? Report { get; set; }
        }

        private sealed class CacheFile
        {
            [JsonPropertyName("version")]
            public int Version { get; set; } = 1;

            [JsonPropertyName("entries")]
            public Dictionary<string, CacheEntry> Entries { get; set; } =
                new(StringComparer.OrdinalIgnoreCase);
        }

        // Caller must hold Gate.
        private static CacheFile LoadCache()
        {
            var cache = new CacheFile();

            try
            {
                if (!File.Exists(CachePath))
                    return cache;

                if (new FileInfo(CachePath).Length > 8 * 1024 * 1024)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Integrity check cache file is unexpectedly large; ignoring it");
                    return cache;
                }

                CacheFile? loaded = JsonSerializer.Deserialize<CacheFile>(
                    File.ReadAllText(CachePath), JsonOptions);

                if (loaded is null)
                    return cache;

                cache = loaded;

                // rewrap with case-insensitive keys: GUID casing
                // must not miss.
                cache.Entries = cache.Entries is null
                    ? new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, CacheEntry>(cache.Entries, StringComparer.OrdinalIgnoreCase);

                return cache;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Integrity check cache could not be read ({ex.GetType().Name}); treating as empty");
                return new CacheFile();
            }
        }

        // Caller must hold Gate.
        private static void SaveCache(CacheFile cache)
        {
            string? tempPath = null;

            try
            {
                Directory.CreateDirectory(Paths.Base);

                tempPath = CachePath + ".tmp-" + Guid.NewGuid().ToString("N");
                File.WriteAllText(tempPath, JsonSerializer.Serialize(cache, JsonOptions));
                File.Move(tempPath, CachePath, true);
                tempPath = null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Integrity check cache could not be saved ({ex.GetType().Name})");
            }
            finally
            {
                if (tempPath is not null)
                {
                    try { File.Delete(tempPath); }
                    catch { /* best-effort cleanup of our own temp file */ }
                }
            }
        }
    }
}
