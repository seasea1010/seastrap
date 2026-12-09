using System.Net.Http.Headers;

namespace Seastrap.Utility
{
    /// <summary>Overall outcome of a Hybrid Analysis / MetaDefender hash check.</summary>
    public enum ExtraReputationVerdict
    {
        /// <summary>At least one checked file is known to a queried
        /// source and nothing checked was flagged. Only returned
        /// when every valid input hash was actually resolved for
        /// every configured source (cache or network); a partial
        /// check never reports Clean.</summary>
        Clean,
        /// <summary>At least one source flagged at least one file.
        /// Wins over every other outcome.</summary>
        Malicious,
        /// <summary>Nothing checked is known to any queried source
        /// (all hashes unknown), or there was nothing to check.
        /// Unknown does not mean safe.</summary>
        Unknown,
        /// <summary>No usable API key is saved for either source;
        /// no request was made.</summary>
        SkippedNoKey,
        /// <summary>The local budget stopped the check partway:
        /// HTTP 429, the per-call request cap, or the total time
        /// budget. Results resolved before the stop are reported.</summary>
        RateLimited,
        /// <summary>A source could not be reached (network error
        /// or per-request timeout). Partial results are reported.</summary>
        Unreachable,
        /// <summary>A source returned an unexpected response (e.g.
        /// a rejected key or a malformed body), or every input
        /// hash was invalid. Partial results are reported.</summary>
        Error
    }

    /// <summary>
    /// One input file's result from one source ("HybridAnalysis"
    /// or "MetaDefender"). Known is false when the source has
    /// never seen the hash: Malicious is then false, which must
    /// not be read as "safe". Files/sources that were not checked
    /// at all in a call are omitted rather than reported unknown.
    /// </summary>
    public sealed record ExtraReputationFileResult(
        string RelativePath, string Sha256, string Source,
        bool Known, bool Malicious, string Detail, string? Permalink);

    /// <summary>
    /// The result of one check. Files holds one entry per resolved
    /// (input file, configured source) pair, in input order with
    /// Hybrid Analysis before MetaDefender per file (duplicate
    /// hashes share one lookup but each get entries). Detail is
    /// English technical text with counts and stop reasons only;
    /// it never contains an API key or exception messages.
    /// </summary>
    public sealed record ExtraReputationCheckResult(
        ExtraReputationVerdict Verdict, List<ExtraReputationFileResult> Files, string Detail);

    /// <summary>
    /// Hash-only reputation lookups against two extra services, as
    /// additional integrity layers next to VirusTotal:
    ///  - Hybrid Analysis (Falcon Sandbox):
    ///    POST https://www.hybrid-analysis.com/api/v2/search/hash
    ///    with form field "hash", the user's key in the "api-key"
    ///    header, and the "Falcon Sandbox" user-agent the API
    ///    expects.
    ///  - OPSWAT MetaDefender Cloud:
    ///    GET https://api.metadefender.com/v4/hash/{sha256} with
    ///    the user's key in the "apikey" header.
    /// Files are never uploaded; only SHA-256 hashes leave the
    /// machine.
    ///
    /// Feasibility note: neither service offers a usable keyless
    /// hash lookup. Both require a (free) account API key, so
    /// this layer is strictly opt-in: with no key saved the check
    /// is SkippedNoKey and no request is made. Keys are stored
    /// CookieVault-protected in Paths.Base\ExtraReputationKeys.json
    /// (this service owns that file; Settings.cs is not touched),
    /// are sent only to their own service over HTTPS, and are
    /// never logged or put in a result detail. A dedicated
    /// HttpClient without the logging handler and without
    /// redirects is used so a key header can never be forwarded
    /// to a redirect target.
    ///
    /// Politeness/budget policy (mirrors VirusTotalService, with
    /// the looser limits these services allow):
    /// - Results are cached in Paths.Base\ExtraReputationCache.json,
    ///   keyed by source + SHA-256, TTL 7 days. Cache hits consume
    ///   no quota.
    /// - Network requests (both sources combined) start at least
    ///   5 seconds apart, across calls and (via the persisted
    ///   last-request time) across restarts. Calls are serialised
    ///   on a static semaphore.
    /// - At most 12 network requests per call, in caller priority
    ///   order; the rest are reported as not checked. Because the
    ///   checked hashes are then cached, a later call continues
    ///   with the next batch.
    /// - Per-request timeout 20 seconds, total budget 60 seconds
    ///   per call (after acquiring the serialisation gate). HTTP
    ///   429, a rejected key, an unreachable host, or a malformed
    ///   response stops further requests to that source in the
    ///   call (the other source may still run); results already
    ///   resolved are still returned.
    ///
    /// Caller cancellation throws OperationCanceledException (the
    /// standard .NET contract); internal timeouts/budget stops are
    /// reported through the verdict instead.
    /// </summary>
    public static class ExtraReputationService
    {
        private const string LOG_IDENT = "ExtraReputationService";
        private const string KeysFileName = "ExtraReputationKeys.json";
        private const string CacheFileName = "ExtraReputationCache.json";

        public const string HybridAnalysisSource = "HybridAnalysis";
        public const string MetaDefenderSource = "MetaDefender";

        private const int MaxNetworkRequestsPerCall = 12;
        private const int MaxResponseBytes = 2 * 1024 * 1024;
        private const int MaxCacheEntries = 4000;

        private static readonly TimeSpan MinRequestInterval = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan PerRequestTimeout = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(7);

        private static readonly object KeysLock = new();
        private static readonly SemaphoreSlim CheckGate = new(1, 1);

        // Guarded by CheckGate. Seeded from the cache file so the
        // 5-second interval also holds across restarts.
        private static DateTimeOffset? _lastRequestStartedUtc;

        // Dedicated client: no logging handler, no redirects (a
        // key header must never follow one), per-request CTS below
        // instead of HttpClient.Timeout.
        private static readonly HttpClient Client = new(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            UseCookies = false
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        // ---- API keys (Paths.Base\ExtraReputationKeys.json) ----
        // Stored CookieVault-protected, exactly like the
        // VirusTotal/GitHub keys in settings. Has*Key reports
        // presence of a stored value; an unreadable stored value
        // is treated as missing at check time (and logged by type
        // only, never by value).

        public static bool HasHybridAnalysisKey => !String.IsNullOrEmpty(LoadKeys().HybridAnalysisKeyProtected);

        public static bool HasMetaDefenderKey => !String.IsNullOrEmpty(LoadKeys().MetaDefenderKeyProtected);

        /// <summary>Store the user's Hybrid Analysis API key, CookieVault-protected.</summary>
        public static void SetHybridAnalysisKey(string key)
        {
            string validated = ValidateKey(key, "Hybrid Analysis");

            lock (KeysLock)
            {
                KeysFile keys = LoadKeys();
                keys.HybridAnalysisKeyProtected = CookieVault.Protect(validated);
                SaveKeys(keys);
            }
        }

        /// <summary>Store the user's MetaDefender API key, CookieVault-protected.</summary>
        public static void SetMetaDefenderKey(string key)
        {
            string validated = ValidateKey(key, "MetaDefender");

            lock (KeysLock)
            {
                KeysFile keys = LoadKeys();
                keys.MetaDefenderKeyProtected = CookieVault.Protect(validated);
                SaveKeys(keys);
            }
        }

        public static void ClearHybridAnalysisKey()
        {
            lock (KeysLock)
            {
                KeysFile keys = LoadKeys();
                keys.HybridAnalysisKeyProtected = "";
                SaveKeys(keys);
            }
        }

        public static void ClearMetaDefenderKey()
        {
            lock (KeysLock)
            {
                KeysFile keys = LoadKeys();
                keys.MetaDefenderKeyProtected = "";
                SaveKeys(keys);
            }
        }

        public static void ClearKeys()
        {
            lock (KeysLock)
                SaveKeys(new KeysFile());
        }

        private static string ValidateKey(string key, string serviceName)
        {
            key = (key ?? String.Empty).Trim();

            if (String.IsNullOrEmpty(key) || key.Length > 512
                || key.Any(c => Char.IsWhiteSpace(c) || Char.IsControl(c)))
                throw new ArgumentException($"The {serviceName} API key is invalid.", nameof(key));

            return key;
        }

        private sealed class KeysFile
        {
            [JsonPropertyName("version")]
            public int Version { get; set; } = 1;

            [JsonPropertyName("hybridAnalysisKeyProtected")]
            public string HybridAnalysisKeyProtected { get; set; } = "";

            [JsonPropertyName("metaDefenderKeyProtected")]
            public string MetaDefenderKeyProtected { get; set; } = "";
        }

        private static string KeysPath => Path.Combine(Paths.Base, KeysFileName);
        private static string CachePath => Path.Combine(Paths.Base, CacheFileName);

        private static KeysFile LoadKeys()
        {
            try
            {
                if (!Paths.Initialized || !File.Exists(KeysPath))
                    return new KeysFile();

                // vault-protected keys must not be read through a
                // link into a synced/shared folder
                if (SecretFileGuard.IsReparsePoint(KeysPath))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Extra reputation keys file is a link (reparse point); refusing to read it");
                    return new KeysFile();
                }

                if (new FileInfo(KeysPath).Length > 64 * 1024)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Extra reputation keys file is unexpectedly large; ignoring it");
                    return new KeysFile();
                }

                KeysFile? loaded = JsonSerializer.Deserialize<KeysFile>(File.ReadAllText(KeysPath));

                if (loaded is null)
                    return new KeysFile();

                loaded.HybridAnalysisKeyProtected ??= "";
                loaded.MetaDefenderKeyProtected ??= "";
                return loaded;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Extra reputation keys could not be read ({ex.GetType().Name}); treating as no keys saved");
                return new KeysFile();
            }
        }

        // Caller must hold KeysLock. Throws on IO failure so the
        // settings UI can report that the key was not saved.
        private static void SaveKeys(KeysFile keys)
        {
            if (!Paths.Initialized)
                throw new InvalidOperationException("Paths.Base is not initialised yet; the API key cannot be saved.");

            Directory.CreateDirectory(Paths.Base);

            if (SecretFileGuard.IsReparsePoint(KeysPath))
                throw new IOException("The extra reputation keys file is a link (reparse point) and will not be written through");

            string tempPath = KeysPath + ".tmp-" + Guid.NewGuid().ToString("N");

            try
            {
                File.WriteAllText(tempPath,
                    JsonSerializer.Serialize(keys, new JsonSerializerOptions { WriteIndented = true }));
                SecretFileGuard.TryRestrictToCurrentUser(tempPath, LOG_IDENT);
                File.Move(tempPath, KeysPath, true);
                SecretFileGuard.TryRestrictToCurrentUser(KeysPath, LOG_IDENT);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch { /* best-effort cleanup of our own temp file */ }
            }
        }

        private static string? TryUnprotectKey(string stored, string serviceName, bool isHybridAnalysis, out bool storedUnreadable)
        {
            storedUnreadable = false;

            if (String.IsNullOrEmpty(stored))
                return null;

            try
            {
                string key = CookieVault.Unprotect(stored).Trim();

                if (String.IsNullOrEmpty(key))
                    return null;

                // Unprotect's migration cannot persist into this
                // service's own keys file, so a weaker-scheme key
                // would stay weak forever; upgrade it here, under
                // the same lock and only if the stored value is
                // still the one just read
                string? migrated = CookieVault.TryMigrate(stored, key);

                if (migrated is not null)
                {
                    try
                    {
                        lock (KeysLock)
                        {
                            KeysFile current = LoadKeys();
                            string currentStored = isHybridAnalysis
                                ? current.HybridAnalysisKeyProtected
                                : current.MetaDefenderKeyProtected;

                            if (String.Equals(currentStored, stored, StringComparison.Ordinal))
                            {
                                if (isHybridAnalysis)
                                    current.HybridAnalysisKeyProtected = migrated;
                                else
                                    current.MetaDefenderKeyProtected = migrated;

                                SaveKeys(current);
                                App.Logger.WriteLine(LOG_IDENT, $"Migrated the stored {serviceName} API key to a stronger protection scheme");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // the key itself is usable; only the upgrade
                        // failed, and the weaker stored value remains
                        App.Logger.WriteLine(LOG_IDENT, $"Could not persist the migrated {serviceName} API key ({ex.GetType().Name})");
                    }
                }

                return key;
            }
            catch (Exception ex)
            {
                // Type only: never log the stored value, the key, or
                // an exception message that might carry either.
                App.Logger.WriteLine(LOG_IDENT, $"The stored {serviceName} API key could not be read ({ex.GetType().Name}); treating it as missing");
                storedUnreadable = true;
                return null;
            }
        }

        // ---- Check ----

        private sealed record SourceConfig(string Name, string Key);

        private sealed record ResolvedHash(bool Known, bool Malicious, string Detail);

        private enum QueryOutcomeKind
        {
            Resolved,
            RateLimited,
            Unreachable,
            Error
        }

        private sealed record QueryOutcome(QueryOutcomeKind Kind, ResolvedHash? Resolved, string? StopNote);

        /// <summary>
        /// Check file hashes against every source that has a key
        /// saved, in caller priority order. Hash-only; nothing is
        /// uploaded. See the class remarks for the cache, throttle
        /// and budget policy.
        /// </summary>
        public static async Task<ExtraReputationCheckResult> CheckHashesAsync(
            IReadOnlyList<(string RelativePath, string Sha256)> files, CancellationToken ct)
        {
            if (files is null)
                throw new ArgumentNullException(nameof(files));

            KeysFile stored = LoadKeys();
            var sources = new List<SourceConfig>();
            bool anyUnreadable = false;

            string? haKey = TryUnprotectKey(stored.HybridAnalysisKeyProtected, "Hybrid Analysis", isHybridAnalysis: true, out bool haUnreadable);
            string? mdKey = TryUnprotectKey(stored.MetaDefenderKeyProtected, "MetaDefender", isHybridAnalysis: false, out bool mdUnreadable);
            anyUnreadable = haUnreadable || mdUnreadable;

            if (haKey is not null)
                sources.Add(new SourceConfig(HybridAnalysisSource, haKey));

            if (mdKey is not null)
                sources.Add(new SourceConfig(MetaDefenderSource, mdKey));

            if (sources.Count == 0)
            {
                string detail = anyUnreadable
                    ? "The stored Hybrid Analysis / MetaDefender API key could not be read; extra reputation check skipped and no request was made."
                    : "No Hybrid Analysis or MetaDefender API key is saved; extra reputation check skipped and no request was made. Both services require a (free) account API key; there is no keyless hash lookup.";
                App.Logger.WriteLine(LOG_IDENT, $"Check skipped: {(anyUnreadable ? "stored key unreadable" : "no key saved")} ({files.Count} file(s) not checked)");
                return new ExtraReputationCheckResult(ExtraReputationVerdict.SkippedNoKey,
                    new List<ExtraReputationFileResult>(), detail);
            }

            if (files.Count == 0)
                return new ExtraReputationCheckResult(ExtraReputationVerdict.Unknown,
                    new List<ExtraReputationFileResult>(), "No files were provided; nothing was checked.");

            await CheckGate.WaitAsync(ct);

            try
            {
                return await CheckHashesCoreAsync(files, sources, ct);
            }
            finally
            {
                CheckGate.Release();
            }
        }

        private static async Task<ExtraReputationCheckResult> CheckHashesCoreAsync(
            IReadOnlyList<(string RelativePath, string Sha256)> files,
            List<SourceConfig> sources, CancellationToken ct)
        {
            DateTimeOffset deadline = DateTimeOffset.UtcNow + TotalBudget;

            // Normalise inputs; duplicate hashes share one lookup
            // per source.
            var inputs = new List<(string RelativePath, string? Sha256)>(files.Count);
            var uniqueHashes = new List<string>();
            var seenHashes = new HashSet<string>(StringComparer.Ordinal);
            int invalidCount = 0;

            foreach (var (relativePath, sha256) in files)
            {
                string? normalized = NormalizeSha256(sha256);

                if (normalized is null)
                    invalidCount++;
                else if (seenHashes.Add(normalized))
                    uniqueHashes.Add(normalized);

                inputs.Add((relativePath ?? String.Empty, normalized));
            }

            CacheFile cache = LoadCache();
            DateTimeOffset now = DateTimeOffset.UtcNow;

            // resolved[(source, hash)]
            var resolved = new Dictionary<(string, string), ResolvedHash>();
            var candidates = new List<(SourceConfig Source, string Hash)>();
            int cacheHits = 0;

            foreach (string hash in uniqueHashes)
            {
                foreach (SourceConfig source in sources)
                {
                    string cacheKey = CacheKey(source.Name, hash);

                    if (cache.Entries.TryGetValue(cacheKey, out CacheEntry? entry) && IsFresh(entry, now))
                    {
                        resolved[(source.Name, hash)] =
                            new ResolvedHash(entry.Known, entry.Malicious, entry.Detail ?? "");
                        cacheHits++;
                    }
                    else
                    {
                        candidates.Add((source, hash));
                    }
                }
            }

            var stopNotes = new List<string>();
            var stoppedSources = new HashSet<string>(StringComparer.Ordinal);
            ExtraReputationVerdict? stopVerdict = null;
            int networkRequests = 0;

            void RecordStop(ExtraReputationVerdict verdict, string note)
            {
                // keep the strongest stop reason: a rate limit is
                // the most actionable, then unreachable, then error.
                if (stopVerdict is null
                    || (verdict == ExtraReputationVerdict.RateLimited
                        && stopVerdict != ExtraReputationVerdict.RateLimited)
                    || (verdict == ExtraReputationVerdict.Unreachable
                        && stopVerdict == ExtraReputationVerdict.Error))
                    stopVerdict = verdict;

                if (!stopNotes.Contains(note))
                    stopNotes.Add(note);
            }

            foreach (var (source, hash) in candidates)
            {
                ct.ThrowIfCancellationRequested();

                if (stoppedSources.Contains(source.Name))
                    continue;

                if (networkRequests >= MaxNetworkRequestsPerCall)
                {
                    RecordStop(ExtraReputationVerdict.RateLimited,
                        $"Only the first {MaxNetworkRequestsPerCall} uncached hash lookup(s) are made per call; run the check again later to continue from the cache.");
                    break;
                }

                TimeSpan throttleWait = ThrottleWait(DateTimeOffset.UtcNow);

                if (throttleWait > TimeSpan.Zero)
                {
                    if (DateTimeOffset.UtcNow + throttleWait >= deadline)
                    {
                        RecordStop(ExtraReputationVerdict.RateLimited,
                            "The extra reputation check time budget ran out while waiting for the request interval; no further requests were made.");
                        break;
                    }

                    await Task.Delay(throttleWait, ct);
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    RecordStop(ExtraReputationVerdict.RateLimited,
                        "The extra reputation check time budget ran out; no further requests were made.");
                    break;
                }

                networkRequests++;
                _lastRequestStartedUtc = DateTimeOffset.UtcNow;
                cache.LastRequestUtc = _lastRequestStartedUtc;
                SaveCache(cache);

                QueryOutcome outcome = source.Name == HybridAnalysisSource
                    ? await QueryHybridAnalysisAsync(hash, source.Key, ct, deadline)
                    : await QueryMetaDefenderAsync(hash, source.Key, ct, deadline);

                if (outcome.Kind == QueryOutcomeKind.Resolved && outcome.Resolved is not null)
                {
                    resolved[(source.Name, hash)] = outcome.Resolved;
                    cache.Entries[CacheKey(source.Name, hash)] = new CacheEntry
                    {
                        Known = outcome.Resolved.Known,
                        Malicious = outcome.Resolved.Malicious,
                        Detail = outcome.Resolved.Detail,
                        CheckedAtUtc = DateTimeOffset.UtcNow
                    };
                    SaveCache(cache);
                    App.Logger.WriteLine(LOG_IDENT,
                        $"{source.Name} hash {hash}: known={outcome.Resolved.Known}, malicious={outcome.Resolved.Malicious}");
                }
                else
                {
                    // stop this source for the rest of the call; the
                    // other source may still be usable.
                    stoppedSources.Add(source.Name);
                    ExtraReputationVerdict stopVerdictForSource = outcome.Kind switch
                    {
                        QueryOutcomeKind.RateLimited => ExtraReputationVerdict.RateLimited,
                        QueryOutcomeKind.Unreachable => ExtraReputationVerdict.Unreachable,
                        _ => ExtraReputationVerdict.Error
                    };
                    RecordStop(stopVerdictForSource, outcome.StopNote ?? $"{source.Name} check stopped.");
                    App.Logger.WriteLine(LOG_IDENT, $"{source.Name} hash {hash}: check stopped ({stopVerdictForSource})");
                }
            }

            int expectedLookups = uniqueHashes.Count * sources.Count;
            int notCheckedCount = expectedLookups - resolved.Count;

            if (stopVerdict is null && notCheckedCount > 0)
            {
                RecordStop(ExtraReputationVerdict.RateLimited,
                    "Some hash lookups were not made in this call; run the check again later to continue from the cache.");
            }

            var results = new List<ExtraReputationFileResult>();

            foreach (var (relativePath, hash) in inputs)
            {
                if (hash is null)
                    continue;

                foreach (SourceConfig source in sources)
                {
                    if (resolved.TryGetValue((source.Name, hash), out ResolvedHash? entry))
                    {
                        results.Add(new ExtraReputationFileResult(
                            relativePath, hash, source.Name,
                            entry.Known, entry.Malicious, entry.Detail,
                            entry.Known ? PermalinkFor(source.Name, hash) : null));
                    }
                }
            }

            int maliciousResults = results.Count(x => x.Malicious);
            int unknownLookups = resolved.Values.Count(x => !x.Known);
            bool anyKnown = resolved.Values.Any(x => x.Known);

            ExtraReputationVerdict verdict;

            if (maliciousResults > 0)
                verdict = ExtraReputationVerdict.Malicious;
            else if (stopVerdict is not null)
                verdict = stopVerdict.Value;
            else if (anyKnown)
                verdict = ExtraReputationVerdict.Clean;
            else if (resolved.Count > 0)
                verdict = ExtraReputationVerdict.Unknown;
            else if (invalidCount > 0)
                verdict = ExtraReputationVerdict.Error;
            else
                verdict = ExtraReputationVerdict.Unknown;

            var notes = new List<string>
            {
                $"Checked {resolved.Count} of {expectedLookups} hash lookup(s) " +
                $"({String.Join(", ", sources.Select(s => s.Name))}; " +
                $"{cacheHits} from cache, {networkRequests} network request(s)); " +
                $"{results.Count} result(s) for {files.Count} file(s) reported."
            };

            if (sources.Count == 1)
            {
                string skipped = sources[0].Name == HybridAnalysisSource ? "MetaDefender" : "Hybrid Analysis";
                notes.Add($"{skipped} was not checked (no API key saved for it).");
            }

            if (maliciousResults > 0)
                notes.Add($"{maliciousResults} result(s) were flagged as malicious/suspicious.");
            else if (verdict == ExtraReputationVerdict.Clean)
                notes.Add("No source flagged the checked file(s) it knew about.");

            if (unknownLookups > 0)
                notes.Add($"{unknownLookups} lookup(s) are not known to their source; unknown does not mean safe.");

            if (notCheckedCount > 0)
                notes.Add($"{notCheckedCount} lookup(s) were not checked in this call.");

            if (invalidCount > 0)
                notes.Add($"{invalidCount} input(s) had an invalid SHA-256 and were skipped.");

            notes.AddRange(stopNotes);

            App.Logger.WriteLine(LOG_IDENT,
                $"Verdict {verdict}: {resolved.Count}/{expectedLookups} lookup(s) resolved " +
                $"({cacheHits} cache, {networkRequests} network), {notCheckedCount} not checked, {invalidCount} invalid");

            return new ExtraReputationCheckResult(verdict, results, String.Join(" ", notes));
        }

        private static string? PermalinkFor(string source, string hash) => source switch
        {
            // MetaDefender Cloud hash-result page. Hybrid Analysis
            // sample pages are per-environment, so no stable
            // hash-only permalink is offered for it.
            MetaDefenderSource => $"https://metadefender.opswat.com/results/file/{hash}/hash/overview",
            _ => null
        };

        private static TimeSpan ThrottleWait(DateTimeOffset now)
        {
            if (_lastRequestStartedUtc is not DateTimeOffset last)
                return TimeSpan.Zero;

            TimeSpan wait = last + MinRequestInterval - now;

            if (wait <= TimeSpan.Zero)
                return TimeSpan.Zero;

            // A last-request time in the future (clock moved
            // backwards, hand-edited cache) must not stall the
            // check for longer than one interval.
            return wait > MinRequestInterval ? MinRequestInterval : wait;
        }

        // ---- Hybrid Analysis ----

        private static async Task<QueryOutcome> QueryHybridAnalysisAsync(
            string hash, string key, CancellationToken ct, DateTimeOffset deadline)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                "https://www.hybrid-analysis.com/api/v2/search/hash");
            request.Headers.Add("api-key", key);
            // the API expects this exact user-agent; other agents
            // are rejected by its front end.
            request.Headers.UserAgent.ParseAdd("Falcon Sandbox");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("hash", hash)
            });

            return await SendQueryAsync(request, "Hybrid Analysis", ct, deadline,
                ParseHybridAnalysisBody);
        }

        /// <summary>
        /// The search/hash response is a JSON array of analysis
        /// reports (empty when the hash is unknown). A report's
        /// "verdict" is one of malicious / suspicious /
        /// "no specific threat" / whitelisted; "threat_score" is
        /// 0-100. Any malicious/suspicious report, or a threat
        /// score of 70+, flags the hash.
        /// </summary>
        private static ResolvedHash? ParseHybridAnalysisBody(byte[] body)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                JsonElement root = document.RootElement;

                if (root.ValueKind != JsonValueKind.Array)
                    return null;

                if (root.GetArrayLength() == 0)
                    return new ResolvedHash(false, false, "Hybrid Analysis has no report for this hash.");

                bool malicious = false;
                string worstVerdict = "";
                long worstScore = -1;
                bool anyUsableReport = false;

                foreach (JsonElement report in root.EnumerateArray())
                {
                    if (report.ValueKind != JsonValueKind.Object)
                        continue;

                    string reportVerdict = report.TryGetProperty("verdict", out JsonElement v)
                        && v.ValueKind == JsonValueKind.String
                        ? (v.GetString() ?? "")
                        : "";

                    long score = report.TryGetProperty("threat_score", out JsonElement s)
                        && s.ValueKind == JsonValueKind.Number
                        && s.TryGetInt64(out long parsedScore)
                        ? Math.Clamp(parsedScore, 0, 100)
                        : -1;

                    if (score > worstScore)
                    {
                        worstScore = score;
                        worstVerdict = reportVerdict;
                    }
                    else if (worstVerdict.Length == 0)
                    {
                        worstVerdict = reportVerdict;
                    }

                    if (reportVerdict.Length > 0 || score >= 0)
                        anyUsableReport = true;

                    if (String.Equals(reportVerdict, "malicious", StringComparison.OrdinalIgnoreCase)
                        || String.Equals(reportVerdict, "suspicious", StringComparison.OrdinalIgnoreCase)
                        || score >= 70)
                        malicious = true;
                }

                // reports with neither verdict nor score are no
                // evidence; reading them as "known and clean" would
                // manufacture a Clean verdict from an empty shape
                if (!anyUsableReport)
                    return null;

                worstVerdict = NotificationText.Truncate(worstVerdict, 60);

                string detail = $"Hybrid Analysis: {root.GetArrayLength()} report(s)"
                    + (worstVerdict.Length > 0 ? $", verdict \"{worstVerdict}\"" : "")
                    + (worstScore >= 0 ? $", threat score {worstScore}/100" : "")
                    + ".";

                return new ResolvedHash(true, malicious, detail);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // ---- MetaDefender ----

        private static async Task<QueryOutcome> QueryMetaDefenderAsync(
            string hash, string key, CancellationToken ct, DateTimeOffset deadline)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.metadefender.com/v4/hash/{Uri.EscapeDataString(hash)}");
            request.Headers.Add("apikey", key);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd($"{App.ProjectName}/{App.Version}");

            return await SendQueryAsync(request, "MetaDefender", ct, deadline,
                ParseMetaDefenderBody);
        }

        /// <summary>
        /// The hash response carries scan_results with
        /// total_detected_avs / total_avs and scan_all_result_a
        /// (e.g. "No threat detected", "Infected"). Any detecting
        /// engine, or an infected/malicious overall result, flags
        /// the hash.
        /// </summary>
        private static ResolvedHash? ParseMetaDefenderBody(byte[] body)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                JsonElement root = document.RootElement;

                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("scan_results", out JsonElement scan)
                    || scan.ValueKind != JsonValueKind.Object)
                    return null;

                long detected = ReadInt64(scan, "total_detected_avs");
                long total = ReadInt64(scan, "total_avs");

                string overall = scan.TryGetProperty("scan_all_result_a", out JsonElement o)
                    && o.ValueKind == JsonValueKind.String
                    ? (o.GetString() ?? "")
                    : "";

                // an empty scan_results object is no evidence
                if (total <= 0 && overall.Length == 0)
                    return null;

                overall = NotificationText.Truncate(overall, 80);

                bool malicious = detected > 0
                    || overall.Contains("infected", StringComparison.OrdinalIgnoreCase)
                    || overall.Contains("malicious", StringComparison.OrdinalIgnoreCase);

                string detail = $"MetaDefender: {detected}/{total} engine(s) detected"
                    + (overall.Length > 0 ? $", overall \"{overall}\"" : "")
                    + ".";

                return new ResolvedHash(true, malicious, detail);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static long ReadInt64(JsonElement obj, string property)
        {
            return obj.TryGetProperty(property, out JsonElement value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt64(out long parsed)
                ? Math.Clamp(parsed, 0, 10000)
                : 0;
        }

        // ---- Shared HTTP plumbing ----

        private static async Task<QueryOutcome> SendQueryAsync(
            HttpRequestMessage request, string serviceName,
            CancellationToken ct, DateTimeOffset deadline,
            Func<byte[], ResolvedHash?> parseBody)
        {
            TimeSpan remaining = deadline - DateTimeOffset.UtcNow;
            TimeSpan timeout = remaining < PerRequestTimeout ? remaining : PerRequestTimeout;

            if (timeout <= TimeSpan.Zero)
            {
                return new QueryOutcome(QueryOutcomeKind.RateLimited, null,
                    $"The extra reputation check time budget ran out; no further {serviceName} requests were made.");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            try
            {
                using var response = await Client.SendAsync(request,
                    HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                int status = (int)response.StatusCode;

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return new QueryOutcome(QueryOutcomeKind.Resolved,
                        new ResolvedHash(false, false, $"{serviceName} has no report for this hash."), null);
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return new QueryOutcome(QueryOutcomeKind.RateLimited, null,
                        $"{serviceName} rate-limited the request (HTTP 429); no further {serviceName} requests were made.");
                }

                if (!response.IsSuccessStatusCode)
                {
                    string note = status is 401 or 403
                        ? $"{serviceName} rejected the request (HTTP {status}); the saved API key may be invalid. No further {serviceName} requests were made."
                        : $"{serviceName} returned HTTP {status}; no further {serviceName} requests were made.";
                    return new QueryOutcome(QueryOutcomeKind.Error, null, note);
                }

                byte[] body = await ReadBodyCappedAsync(response, timeoutCts.Token);
                ResolvedHash? parsed = parseBody(body);

                if (parsed is null)
                {
                    return new QueryOutcome(QueryOutcomeKind.Error, null,
                        $"{serviceName} returned an unexpected response shape; no further {serviceName} requests were made.");
                }

                return new QueryOutcome(QueryOutcomeKind.Resolved, parsed, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new QueryOutcome(QueryOutcomeKind.Unreachable, null,
                    $"{serviceName} did not respond in time; no further {serviceName} requests were made.");
            }
            catch (HttpRequestException ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"{serviceName} request failed ({ex.GetType().Name}, HTTP {(ex.StatusCode is null ? "none" : ((int)ex.StatusCode.Value).ToString(CultureInfo.InvariantCulture))})");
                return new QueryOutcome(QueryOutcomeKind.Unreachable, null,
                    $"{serviceName} could not be reached; no further {serviceName} requests were made.");
            }
            catch (Exception ex)
            {
                // Type only: exception messages are never surfaced,
                // so a key cannot leak through one.
                App.Logger.WriteLine(LOG_IDENT, $"{serviceName} request failed ({ex.GetType().Name})");
                return new QueryOutcome(QueryOutcomeKind.Error, null,
                    $"The {serviceName} request failed unexpectedly; no further {serviceName} requests were made.");
            }
        }

        private static async Task<byte[]> ReadBodyCappedAsync(HttpResponseMessage response, CancellationToken ct)
        {
            if (response.Content.Headers.ContentLength is long contentLength && contentLength > MaxResponseBytes)
                throw new InvalidDataException("Response too large");

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;

            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > MaxResponseBytes)
                    throw new InvalidDataException("Response too large");

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }

        private static string? NormalizeSha256(string? sha256)
        {
            if (sha256 is null)
                return null;

            string normalized = sha256.Trim().ToLowerInvariant();

            if (normalized.Length != 64)
                return null;

            return normalized.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
                ? normalized
                : null;
        }

        // ---- Cache file (Paths.Base\ExtraReputationCache.json) ----
        // Shape: { "version": 1, "lastRequestUtc": "...",
        // "entries": { "<source>:<sha256>": { "known": bool,
        // "malicious": bool, "detail": "...",
        // "checkedAtUtc": "..." } } }
        // Cache IO is always best-effort: a corrupt or unwritable
        // cache degrades to network lookups, never to a failed check.

        private sealed class CacheEntry
        {
            [JsonPropertyName("known")]
            public bool Known { get; set; }

            [JsonPropertyName("malicious")]
            public bool Malicious { get; set; }

            [JsonPropertyName("detail")]
            public string? Detail { get; set; }

            [JsonPropertyName("checkedAtUtc")]
            public DateTimeOffset CheckedAtUtc { get; set; }
        }

        private sealed class CacheFile
        {
            [JsonPropertyName("version")]
            public int Version { get; set; } = 1;

            [JsonPropertyName("lastRequestUtc")]
            public DateTimeOffset? LastRequestUtc { get; set; }

            [JsonPropertyName("entries")]
            public Dictionary<string, CacheEntry> Entries { get; set; } = new(StringComparer.Ordinal);
        }

        private static string CacheKey(string source, string hash) => $"{source}:{hash}";

        private static bool IsFresh(CacheEntry entry, DateTimeOffset now)
        {
            TimeSpan age = now - entry.CheckedAtUtc;

            if (age < TimeSpan.Zero)
                age = TimeSpan.Zero;

            return age <= CacheTtl;
        }

        private static CacheFile LoadCache()
        {
            var cache = new CacheFile();

            try
            {
                if (!Paths.Initialized || !File.Exists(CachePath))
                    return cache;

                if (new FileInfo(CachePath).Length > 4 * 1024 * 1024)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Extra reputation cache file is unexpectedly large; ignoring it");
                    return cache;
                }

                CacheFile? loaded = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(CachePath));

                if (loaded is null)
                    return cache;

                cache = loaded;
                cache.Entries ??= new Dictionary<string, CacheEntry>(StringComparer.Ordinal);

                if (cache.LastRequestUtc is DateTimeOffset lastRequest
                    && (_lastRequestStartedUtc is null || lastRequest > _lastRequestStartedUtc.Value))
                    _lastRequestStartedUtc = lastRequest;

                // Sanitise entries: known source prefix + valid
                // lowercase hash only, nothing from the far future,
                // nothing older than the TTL.
                DateTimeOffset now = DateTimeOffset.UtcNow;
                var clean = new Dictionary<string, CacheEntry>(StringComparer.Ordinal);

                foreach (var pair in cache.Entries)
                {
                    CacheEntry? entry = pair.Value;
                    string key = pair.Key ?? "";
                    int separator = key.IndexOf(':');

                    if (entry is null || separator <= 0)
                        continue;

                    string source = key.Substring(0, separator);
                    string? hash = NormalizeSha256(key.Substring(separator + 1));

                    if (hash is null
                        || (source != HybridAnalysisSource && source != MetaDefenderSource))
                        continue;

                    if (entry.CheckedAtUtc > now + TimeSpan.FromDays(1)
                        || now - entry.CheckedAtUtc > CacheTtl)
                        continue;

                    if (!entry.Known)
                        entry.Malicious = false;

                    entry.Detail = entry.Detail is { Length: > 500 }
                        ? entry.Detail.Substring(0, 500)
                        : entry.Detail;

                    clean[CacheKey(source, hash)] = entry;
                }

                cache.Entries = clean;
                return cache;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Extra reputation cache could not be read ({ex.GetType().Name}); continuing without it");
                return new CacheFile();
            }
        }

        private static void SaveCache(CacheFile cache)
        {
            string? tempPath = null;

            try
            {
                if (!Paths.Initialized)
                    return;

                if (cache.Entries.Count > MaxCacheEntries)
                {
                    foreach (string key in cache.Entries
                        .OrderBy(x => x.Value.CheckedAtUtc)
                        .Take(cache.Entries.Count - MaxCacheEntries)
                        .Select(x => x.Key)
                        .ToList())
                        cache.Entries.Remove(key);
                }

                Directory.CreateDirectory(Paths.Base);

                tempPath = CachePath + ".tmp-" + Guid.NewGuid().ToString("N");
                File.WriteAllText(tempPath, JsonSerializer.Serialize(cache));
                File.Move(tempPath, CachePath, true);
                tempPath = null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Extra reputation cache could not be saved ({ex.GetType().Name})");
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
