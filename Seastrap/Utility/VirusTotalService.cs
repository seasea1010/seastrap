using System.Net.Http.Headers;

namespace Seastrap.Utility
{
    /// <summary>Overall outcome of a VirusTotal hash check.</summary>
    public enum VirusTotalVerdict
    {
        /// <summary>At least one checked file is known to VirusTotal
        /// and no checked file had detections. Only returned when
        /// every valid input hash was actually resolved (cache or
        /// network); a partial check never reports Clean.</summary>
        Clean,
        /// <summary>At least one checked file had detections
        /// (malicious + suspicious &gt; 0). Wins over every other
        /// outcome, including a rate limit hit later in the call.</summary>
        Malicious,
        /// <summary>Nothing checked is known to VirusTotal (all
        /// hashes returned 404), or there was nothing to check.
        /// Unknown does not mean safe.</summary>
        Unknown,
        /// <summary>No usable API key is saved; no request was made.</summary>
        SkippedNoKey,
        /// <summary>The free-tier budget stopped the check partway:
        /// HTTP 429, the local daily cap, the per-call request cap,
        /// or the total time budget. Files resolved before the stop
        /// are still reported.</summary>
        RateLimited,
        /// <summary>VirusTotal could not be reached (network error
        /// or per-request timeout). Partial results are reported.</summary>
        Unreachable,
        /// <summary>VirusTotal returned an unexpected response
        /// (e.g. a rejected key or a malformed body), or every input
        /// hash was invalid. Partial results are reported.</summary>
        Error
    }

    /// <summary>
    /// One input file's VirusTotal result. Known is false when
    /// VirusTotal has never seen the hash (HTTP 404): Detections is
    /// then 0, which must not be read as "safe". Permalink is null
    /// for unknown hashes. Files that were not checked at all in a
    /// call (see VirusTotalCheckResult.Detail) are omitted from the
    /// result list rather than reported as unknown.
    /// </summary>
    public sealed record VirusTotalFileResult(string RelativePath, string Sha256, int Detections, int TotalEngines, string? Permalink, bool Known);

    /// <summary>
    /// The result of one check. Files holds one entry per resolved
    /// input file, in input order (duplicate hashes share one lookup
    /// but each get an entry). Detail is English technical text with
    /// counts and stop reasons only; it never contains the API key
    /// or exception messages. UI wording is the caller's job.
    /// </summary>
    public sealed record VirusTotalCheckResult(VirusTotalVerdict Verdict, List<VirusTotalFileResult> Files, string Detail);

    /// <summary>
    /// Hash-only VirusTotal lookups for build integrity checks:
    /// GET https://www.virustotal.com/api/v3/files/{sha256} with the
    /// user's own API key in the x-apikey header. Files are never
    /// uploaded, so nothing about the local install leaves the
    /// machine beyond the hashes themselves.
    ///
    /// The key is stored CookieVault-protected in settings (like the
    /// GitHub and ipgeolocation.io keys), is sent only to
    /// www.virustotal.com over HTTPS, and is never logged or put in
    /// a result detail. A dedicated HttpClient without the logging
    /// handler and without redirects is used so the key header can
    /// never be forwarded to a redirect target.
    ///
    /// Free-tier limits (4 requests/minute, 500/day) are respected
    /// locally, well inside the quota:
    /// - Results are cached in Paths.VirusTotalCacheFile, keyed by
    ///   SHA-256. TTLs: known-clean 7 days; known-malicious 1 day
    ///   (so a cleared false positive is picked up soon); unknown
    ///   (404) 1 day (the file may be analysed by others at any
    ///   time, and unknown must not be cached as if it were safe).
    ///   Cache hits consume no quota.
    /// - At most 4 network requests per call, in caller priority
    ///   order; the rest are reported as not checked. Because the
    ///   checked hashes are then cached, a later call continues
    ///   with the next batch.
    /// - Network requests start at least 15 seconds apart, across
    ///   calls and (via the persisted last-request time) across
    ///   restarts. Calls are serialised on a static semaphore.
    /// - A persisted daily counter stops network use at 450
    ///   requests per UTC day, leaving headroom under the 500/day
    ///   free-tier limit. The counter is best-effort if several
    ///   Tide processes check at the same moment; the headroom
    ///   absorbs that.
    /// - Per-request timeout 20 seconds, total budget 90 seconds
    ///   per call (after acquiring the serialisation gate). HTTP
    ///   429, a rejected key, an unreachable host, or a malformed
    ///   response stops further requests in the call; results
    ///   already resolved are still returned.
    ///
    /// Caller cancellation throws OperationCanceledException (the
    /// standard .NET contract); internal timeouts/budget stops are
    /// reported through the verdict instead.
    /// </summary>
    public static class VirusTotalService
    {
        private const string LOG_IDENT = "VirusTotalService";

        private const int MaxNetworkRequestsPerCall = 4;
        private const int DailyRequestSoftCap = 450;
        private const int MaxResponseBytes = 2 * 1024 * 1024;
        private const int MaxCacheEntries = 2000;

        private static readonly TimeSpan MinRequestInterval = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan PerRequestTimeout = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan CleanCacheTtl = TimeSpan.FromDays(7);
        private static readonly TimeSpan MaliciousCacheTtl = TimeSpan.FromDays(1);
        private static readonly TimeSpan UnknownCacheTtl = TimeSpan.FromDays(1);

        // Serialises whole checks: this is what makes the throttle,
        // the daily counter and the cache file race-free within the
        // process.
        private static readonly SemaphoreSlim CheckGate = new(1, 1);

        // Guarded by CheckGate. Seeded from the cache file so the
        // 15-second interval also holds across restarts.
        private static DateTimeOffset? _lastRequestStartedUtc;

        // Dedicated client: no logging handler, no redirects (the
        // x-apikey header must never follow one), per-request CTS
        // below instead of HttpClient.Timeout.
        private static readonly HttpClient Client = new(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            // no cookie container: nothing here may store or resend
            // cookies a response sets, alongside the API-key header
            UseCookies = false
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        public static bool HasKey => !String.IsNullOrEmpty(App.Settings.Prop.VirusTotalApiKey);

        /// <summary>
        /// Store the user's VirusTotal API key, CookieVault-protected.
        /// Throws ArgumentException for a blank/oversized key or one
        /// containing whitespace/control characters; the message is
        /// fixed English text and never echoes the key, so the UI
        /// can show its own localised wording instead.
        /// </summary>
        public static void SetKey(string key)
        {
            key = (key ?? String.Empty).Trim();

            if (String.IsNullOrEmpty(key) || key.Length > 256
                || key.Any(c => Char.IsWhiteSpace(c) || Char.IsControl(c)))
                throw new ArgumentException("The VirusTotal API key is invalid.", nameof(key));

            App.Settings.Prop.VirusTotalApiKey = CookieVault.Protect(key);
            App.Settings.Save();
        }

        public static void ClearKey()
        {
            App.Settings.Prop.VirusTotalApiKey = String.Empty;
            App.Settings.Save();
        }

        private static string? TryGetKey(out bool storedUnreadable)
        {
            storedUnreadable = false;
            string stored = App.Settings.Prop.VirusTotalApiKey;

            if (String.IsNullOrEmpty(stored))
                return null;

            try
            {
                string key = CookieVault.Unprotect(stored).Trim();
                return String.IsNullOrEmpty(key) ? null : key;
            }
            catch (Exception ex)
            {
                // Type only: never log the stored value, the key, or
                // an exception message that might carry either.
                App.Logger.WriteLine(LOG_IDENT, $"The stored VirusTotal API key could not be read ({ex.GetType().Name}); treating it as missing");
                storedUnreadable = true;
                return null;
            }
        }

        /// <summary>
        /// Check file hashes against VirusTotal, in caller priority
        /// order. Hash-only; nothing is uploaded. See the class
        /// remarks for the cache, throttle and budget policy, and
        /// VirusTotalFileResult for how unchecked files are
        /// reported (omitted, counted in Detail).
        /// </summary>
        public static async Task<VirusTotalCheckResult> CheckHashesAsync(
            IReadOnlyList<(string RelativePath, string Sha256)> files, CancellationToken ct)
        {
            if (files is null)
                throw new ArgumentNullException(nameof(files));

            string? key = TryGetKey(out bool storedUnreadable);

            if (key is null)
            {
                string detail = storedUnreadable
                    ? "The stored VirusTotal API key could not be read; VirusTotal check skipped and no request was made."
                    : "No VirusTotal API key is saved; VirusTotal check skipped and no request was made.";
                App.Logger.WriteLine(LOG_IDENT, $"Check skipped: {(storedUnreadable ? "stored key unreadable" : "no key saved")} ({files.Count} file(s) not checked)");
                return new VirusTotalCheckResult(VirusTotalVerdict.SkippedNoKey, new List<VirusTotalFileResult>(), detail);
            }

            if (files.Count == 0)
                return new VirusTotalCheckResult(VirusTotalVerdict.Unknown, new List<VirusTotalFileResult>(),
                    "No files were provided; nothing was checked.");

            await CheckGate.WaitAsync(ct);

            try
            {
                return await CheckHashesCoreAsync(files, key, ct);
            }
            finally
            {
                CheckGate.Release();
            }
        }

        private sealed record ResolvedHash(int Detections, int TotalEngines, bool Known);

        private enum QueryOutcomeKind
        {
            Resolved,
            RateLimited,
            Unreachable,
            Error
        }

        private sealed record QueryOutcome(QueryOutcomeKind Kind, ResolvedHash? Resolved, string? StopNote);

        private static async Task<VirusTotalCheckResult> CheckHashesCoreAsync(
            IReadOnlyList<(string RelativePath, string Sha256)> files, string key, CancellationToken ct)
        {
            DateTimeOffset deadline = DateTimeOffset.UtcNow + TotalBudget;

            // Normalise inputs; duplicate hashes share one lookup.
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

            var resolved = new Dictionary<string, ResolvedHash>(StringComparer.Ordinal);
            var candidates = new List<string>();
            int cacheHits = 0;

            foreach (string hash in uniqueHashes)
            {
                if (cache.Entries.TryGetValue(hash, out CacheEntry? entry) && IsFresh(entry, now))
                {
                    resolved[hash] = new ResolvedHash(entry.Detections, entry.Total, entry.Known);
                    cacheHits++;
                }
                else
                {
                    candidates.Add(hash);
                }
            }

            VirusTotalVerdict? stopVerdict = null;
            string? stopNote = null;
            int networkRequests = 0;

            foreach (string hash in candidates.Take(MaxNetworkRequestsPerCall))
            {
                ct.ThrowIfCancellationRequested();

                if (cache.DailyCount >= DailyRequestSoftCap)
                {
                    stopVerdict = VirusTotalVerdict.RateLimited;
                    stopNote = $"The local daily VirusTotal request budget ({DailyRequestSoftCap} requests per UTC day) has been reached; no further requests were made.";
                    break;
                }

                TimeSpan throttleWait = ThrottleWait(DateTimeOffset.UtcNow);

                if (throttleWait > TimeSpan.Zero)
                {
                    if (DateTimeOffset.UtcNow + throttleWait >= deadline)
                    {
                        stopVerdict = VirusTotalVerdict.RateLimited;
                        stopNote = "The VirusTotal check time budget ran out while waiting for the free-tier request interval; no further requests were made.";
                        break;
                    }

                    await Task.Delay(throttleWait, ct);
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    stopVerdict = VirusTotalVerdict.RateLimited;
                    stopNote = "The VirusTotal check time budget ran out; no further requests were made.";
                    break;
                }

                // Count the request before sending it and persist
                // immediately, so a crash mid-request cannot make
                // the quota accounting forget it happened.
                cache.DailyCount++;
                networkRequests++;
                _lastRequestStartedUtc = DateTimeOffset.UtcNow;
                cache.LastRequestUtc = _lastRequestStartedUtc;
                SaveCache(cache);

                QueryOutcome outcome = await QueryOneAsync(hash, key, ct, deadline);

                if (outcome.Kind == QueryOutcomeKind.Resolved && outcome.Resolved is not null)
                {
                    resolved[hash] = outcome.Resolved;
                    cache.Entries[hash] = new CacheEntry
                    {
                        Detections = outcome.Resolved.Detections,
                        Total = outcome.Resolved.TotalEngines,
                        Known = outcome.Resolved.Known,
                        CheckedAtUtc = DateTimeOffset.UtcNow
                    };
                    SaveCache(cache);
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Hash {hash}: known={outcome.Resolved.Known}, detections={outcome.Resolved.Detections}/{outcome.Resolved.TotalEngines}");
                }
                else
                {
                    stopVerdict = outcome.Kind switch
                    {
                        QueryOutcomeKind.RateLimited => VirusTotalVerdict.RateLimited,
                        QueryOutcomeKind.Unreachable => VirusTotalVerdict.Unreachable,
                        _ => VirusTotalVerdict.Error
                    };
                    stopNote = outcome.StopNote;
                    App.Logger.WriteLine(LOG_IDENT, $"Hash {hash}: check stopped ({stopVerdict})");
                    break;
                }
            }

            int notCheckedCount = uniqueHashes.Count - resolved.Count;

            // The per-call cap is a rate limit too: a partial check
            // must not report Clean just because the first batch was.
            if (stopVerdict is null && notCheckedCount > 0)
            {
                stopVerdict = VirusTotalVerdict.RateLimited;
                stopNote = $"Only the first {MaxNetworkRequestsPerCall} uncached hash(es) are checked per call to respect the VirusTotal free-tier limit; run the check again later to continue from the cache.";
            }

            var results = new List<VirusTotalFileResult>();

            foreach (var (relativePath, hash) in inputs)
            {
                if (hash is not null && resolved.TryGetValue(hash, out ResolvedHash? entry))
                {
                    results.Add(new VirusTotalFileResult(
                        relativePath,
                        hash,
                        entry.Detections,
                        entry.TotalEngines,
                        entry.Known ? $"https://www.virustotal.com/gui/file/{hash}" : null,
                        entry.Known));
                }
            }

            int maliciousFiles = results.Count(x => x.Detections > 0);
            int unknownHashes = resolved.Values.Count(x => !x.Known);
            int knownWithoutEngines = resolved.Values.Count(x => x.Known && x.TotalEngines == 0);

            // "known but zero engines reported" is no evidence at
            // all; it must not be what makes the verdict Clean
            bool anyKnown = resolved.Values.Any(x => x.Known && x.TotalEngines > 0);

            VirusTotalVerdict verdict;

            if (maliciousFiles > 0)
                verdict = VirusTotalVerdict.Malicious;
            else if (stopVerdict is not null)
                verdict = stopVerdict.Value;
            else if (anyKnown)
                verdict = VirusTotalVerdict.Clean;
            else if (resolved.Count > 0)
                verdict = VirusTotalVerdict.Unknown;
            else if (invalidCount > 0)
                verdict = VirusTotalVerdict.Error;
            else
                verdict = VirusTotalVerdict.Unknown;

            var notes = new List<string>
            {
                $"Checked {resolved.Count} of {uniqueHashes.Count} unique file hash(es) " +
                $"({cacheHits} from cache, {networkRequests} network request(s)); " +
                $"{results.Count} of {files.Count} file(s) reported."
            };

            if (maliciousFiles > 0)
                notes.Add($"{maliciousFiles} file(s) had VirusTotal detections (malicious + suspicious).");
            else if (verdict == VirusTotalVerdict.Clean)
                notes.Add("No detections were reported for the checked file(s) known to VirusTotal.");

            if (unknownHashes > 0)
                notes.Add($"{unknownHashes} hash(es) are not known to VirusTotal; unknown does not mean safe.");

            if (knownWithoutEngines > 0)
                notes.Add($"VirusTotal knew {knownWithoutEngines} hash(es) but reported no engine results for them.");

            if (notCheckedCount > 0)
                notes.Add($"{notCheckedCount} hash(es) were not checked in this call.");

            if (invalidCount > 0)
                notes.Add($"{invalidCount} input(s) had an invalid SHA-256 and were skipped.");

            if (stopNote is not null)
                notes.Add(stopNote);

            App.Logger.WriteLine(LOG_IDENT,
                $"Verdict {verdict}: {resolved.Count}/{uniqueHashes.Count} hash(es) resolved " +
                $"({cacheHits} cache, {networkRequests} network), {notCheckedCount} not checked, " +
                $"{invalidCount} invalid, daily count {cache.DailyCount}");

            return new VirusTotalCheckResult(verdict, results, String.Join(" ", notes));
        }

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

        private static async Task<QueryOutcome> QueryOneAsync(string hash, string key, CancellationToken ct, DateTimeOffset deadline)
        {
            TimeSpan remaining = deadline - DateTimeOffset.UtcNow;
            TimeSpan timeout = remaining < PerRequestTimeout ? remaining : PerRequestTimeout;

            if (timeout <= TimeSpan.Zero)
            {
                return new QueryOutcome(QueryOutcomeKind.RateLimited, null,
                    "The VirusTotal check time budget ran out; no further requests were made.");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://www.virustotal.com/api/v3/files/{Uri.EscapeDataString(hash)}");
            request.Headers.Add("x-apikey", key);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd($"{App.ProjectName}/{App.Version}");

            try
            {
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                int status = (int)response.StatusCode;

                if (response.StatusCode == HttpStatusCode.NotFound)
                    return new QueryOutcome(QueryOutcomeKind.Resolved, new ResolvedHash(0, 0, false), null);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return new QueryOutcome(QueryOutcomeKind.RateLimited, null,
                        "VirusTotal rate-limited the request (HTTP 429); no further requests were made.");
                }

                if (!response.IsSuccessStatusCode)
                {
                    string note = status is 401 or 403
                        ? $"VirusTotal rejected the request (HTTP {status}); the saved API key may be invalid. No further requests were made."
                        : $"VirusTotal returned HTTP {status}; no further requests were made.";
                    return new QueryOutcome(QueryOutcomeKind.Error, null, note);
                }

                byte[] body = await ReadBodyCappedAsync(response, timeoutCts.Token);
                ResolvedHash? parsed = ParseFileObject(body);

                if (parsed is null)
                {
                    return new QueryOutcome(QueryOutcomeKind.Error, null,
                        "VirusTotal returned an unexpected response shape; no further requests were made.");
                }

                return new QueryOutcome(QueryOutcomeKind.Resolved, parsed, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // The linked per-request timeout fired (HttpClient
                // itself has no timeout here).
                return new QueryOutcome(QueryOutcomeKind.Unreachable, null,
                    "VirusTotal did not respond in time; no further requests were made.");
            }
            catch (HttpRequestException ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"VirusTotal request failed ({ex.GetType().Name}, HTTP {(ex.StatusCode is null ? "none" : ((int)ex.StatusCode.Value).ToString(CultureInfo.InvariantCulture))})");
                return new QueryOutcome(QueryOutcomeKind.Unreachable, null,
                    "VirusTotal could not be reached; no further requests were made.");
            }
            catch (Exception ex)
            {
                // Type only: exception messages are never surfaced,
                // so the key cannot leak through one.
                App.Logger.WriteLine(LOG_IDENT, $"VirusTotal request failed ({ex.GetType().Name})");
                return new QueryOutcome(QueryOutcomeKind.Error, null,
                    "The VirusTotal request failed unexpectedly; no further requests were made.");
            }
        }

        private static async Task<byte[]> ReadBodyCappedAsync(HttpResponseMessage response, CancellationToken ct)
        {
            if (response.Content.Headers.ContentLength is long contentLength && contentLength > MaxResponseBytes)
                throw new InvalidDataException("VirusTotal response too large");

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;

            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > MaxResponseBytes)
                    throw new InvalidDataException("VirusTotal response too large");

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }

        /// <summary>
        /// Parse data.attributes.last_analysis_stats. Detections are
        /// malicious + suspicious; TotalEngines is the sum of every
        /// stat. Returns null for any unexpected shape.
        /// </summary>
        private static ResolvedHash? ParseFileObject(byte[] body)
        {
            try
            {
                using var document = JsonDocument.Parse(body);

                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("data", out JsonElement data)
                    || data.ValueKind != JsonValueKind.Object
                    || !data.TryGetProperty("attributes", out JsonElement attributes)
                    || attributes.ValueKind != JsonValueKind.Object
                    || !attributes.TryGetProperty("last_analysis_stats", out JsonElement stats)
                    || stats.ValueKind != JsonValueKind.Object)
                    return null;

                long detections = 0;
                long total = 0;

                foreach (JsonProperty stat in stats.EnumerateObject())
                {
                    if (stat.Value.ValueKind != JsonValueKind.Number
                        || !stat.Value.TryGetInt64(out long value))
                        continue;

                    value = Math.Clamp(value, 0, 10000);
                    total += value;

                    if (stat.NameEquals("malicious") || stat.NameEquals("suspicious"))
                        detections += value;
                }

                int totalEngines = (int)Math.Min(total, int.MaxValue);
                int detectionCount = (int)Math.Min(detections, totalEngines);
                return new ResolvedHash(detectionCount, totalEngines, true);
            }
            catch (JsonException)
            {
                return null;
            }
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

        private static bool IsFresh(CacheEntry entry, DateTimeOffset now)
        {
            TimeSpan age = now - entry.CheckedAtUtc;

            if (age < TimeSpan.Zero)
                age = TimeSpan.Zero;

            TimeSpan ttl = !entry.Known
                ? UnknownCacheTtl
                : entry.Detections > 0 ? MaliciousCacheTtl : CleanCacheTtl;

            return age <= ttl;
        }

        // ---- Cache file (Paths.VirusTotalCacheFile) ----
        // Shape: { "version": 1, "dailyDateUtc": "yyyy-MM-dd",
        // "dailyCount": n, "lastRequestUtc": "...",
        // "entries": { "<sha256>": { "detections": n, "total": n,
        // "known": bool, "checkedAtUtc": "..." } } }
        // Cache IO is always best-effort: a corrupt or unwritable
        // cache degrades to network lookups, never to a failed check.

        private sealed class CacheEntry
        {
            [JsonPropertyName("detections")]
            public int Detections { get; set; }

            [JsonPropertyName("total")]
            public int Total { get; set; }

            [JsonPropertyName("known")]
            public bool Known { get; set; }

            [JsonPropertyName("checkedAtUtc")]
            public DateTimeOffset CheckedAtUtc { get; set; }
        }

        private sealed class CacheFile
        {
            [JsonPropertyName("version")]
            public int Version { get; set; } = 1;

            [JsonPropertyName("dailyDateUtc")]
            public string DailyDateUtc { get; set; } = "";

            [JsonPropertyName("dailyCount")]
            public int DailyCount { get; set; }

            [JsonPropertyName("lastRequestUtc")]
            public DateTimeOffset? LastRequestUtc { get; set; }

            [JsonPropertyName("entries")]
            public Dictionary<string, CacheEntry> Entries { get; set; } = new(StringComparer.Ordinal);
        }

        private static string TodayUtc() =>
            DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        private static CacheFile LoadCache()
        {
            var cache = new CacheFile { DailyDateUtc = TodayUtc() };

            try
            {
                string path = Paths.VirusTotalCacheFile;

                if (String.IsNullOrEmpty(path) || !File.Exists(path))
                    return cache;

                if (new FileInfo(path).Length > 4 * 1024 * 1024)
                {
                    App.Logger.WriteLine(LOG_IDENT, "VirusTotal cache file is unexpectedly large; ignoring it");
                    return cache;
                }

                CacheFile? loaded = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(path));

                if (loaded is null)
                    return cache;

                cache = loaded;
                cache.Entries ??= new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
                cache.DailyCount = Math.Clamp(cache.DailyCount, 0, 100000);

                if (!String.Equals(cache.DailyDateUtc, TodayUtc(), StringComparison.Ordinal))
                {
                    cache.DailyDateUtc = TodayUtc();
                    cache.DailyCount = 0;
                }

                if (cache.LastRequestUtc is DateTimeOffset lastRequest
                    && (_lastRequestStartedUtc is null || lastRequest > _lastRequestStartedUtc.Value))
                    _lastRequestStartedUtc = lastRequest;

                // Sanitise entries: valid lowercase hashes only,
                // plausible counts, nothing from the far future,
                // nothing older than the longest TTL.
                DateTimeOffset now = DateTimeOffset.UtcNow;
                var clean = new Dictionary<string, CacheEntry>(StringComparer.Ordinal);

                foreach (var pair in cache.Entries)
                {
                    string? hash = NormalizeSha256(pair.Key);
                    CacheEntry? entry = pair.Value;

                    if (hash is null || entry is null)
                        continue;

                    if (entry.CheckedAtUtc > now + TimeSpan.FromDays(1)
                        || now - entry.CheckedAtUtc > CleanCacheTtl)
                        continue;

                    entry.Detections = Math.Max(0, entry.Detections);
                    entry.Total = Math.Max(entry.Detections, Math.Max(0, entry.Total));

                    if (!entry.Known)
                    {
                        entry.Detections = 0;
                        entry.Total = 0;
                    }

                    clean[hash] = entry;
                }

                cache.Entries = clean;
                return cache;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"VirusTotal cache could not be read ({ex.GetType().Name}); continuing without it");
                return new CacheFile { DailyDateUtc = TodayUtc() };
            }
        }

        private static void SaveCache(CacheFile cache)
        {
            string? tempPath = null;

            try
            {
                string path = Paths.VirusTotalCacheFile;

                if (String.IsNullOrEmpty(path))
                    return;

                if (cache.Entries.Count > MaxCacheEntries)
                {
                    foreach (string hash in cache.Entries
                        .OrderBy(x => x.Value.CheckedAtUtc)
                        .Take(cache.Entries.Count - MaxCacheEntries)
                        .Select(x => x.Key)
                        .ToList())
                        cache.Entries.Remove(hash);
                }

                string? directory = Path.GetDirectoryName(path);

                if (!String.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                tempPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
                File.WriteAllText(tempPath, JsonSerializer.Serialize(cache));
                File.Move(tempPath, path, true);
                tempPath = null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"VirusTotal cache could not be saved ({ex.GetType().Name})");
            }
            finally
            {
                if (tempPath is not null)
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch
                    {
                        // best-effort cleanup of our own temp file
                    }
                }
            }
        }
    }
}
