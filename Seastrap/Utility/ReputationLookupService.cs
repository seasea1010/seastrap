namespace Seastrap.Utility
{
    /// <summary>Overall outcome of a keyless reputation hash check.</summary>
    public enum ReputationVerdict
    {
        /// <summary>Every checked hash was resolved, at least one is
        /// known to a reputation source, none is known-malicious and
        /// none is unknown. A partial check never reports Clean.</summary>
        Clean,
        /// <summary>At least one checked hash is known-malicious
        /// (MalwareBazaar sample, or CIRCL flags it malicious).
        /// Wins over every other outcome.</summary>
        Malicious,
        /// <summary>Nothing checked is known-malicious, but at least
        /// one hash is not known to either source (or there was
        /// nothing to check). Unknown does NOT mean safe: a fresh
        /// cookie stealer is unknown to every reputation database
        /// until somebody reports it.</summary>
        Unknown,
        /// <summary>HTTP 429 or the total time budget stopped the
        /// check partway. Files resolved before the stop are still
        /// reported.</summary>
        RateLimited,
        /// <summary>Neither source could be reached (network error
        /// or per-request timeout) for at least one hash, and no
        /// malicious hash was found. Partial results are reported.</summary>
        Unreachable,
        /// <summary>Unexpected response (malformed body, rejected
        /// request, cancellation), or every input hash was invalid.
        /// Partial results are reported.</summary>
        Error
    }

    /// <summary>
    /// One input file's reputation result. Known is false when
    /// neither source has ever seen the hash: Malicious is then
    /// false, which must not be read as "safe". Source names the
    /// database that decided the entry ("MalwareBazaar",
    /// "CIRCL hashlookup", or "none" for unknown/unresolved).
    /// Files that were not checked at all in a call are omitted
    /// from the result list rather than reported as unknown.
    /// </summary>
    public sealed record ReputationFileResult(string RelativePath, string Sha256, bool Known, bool Malicious, string Source, string Detail);

    /// <summary>
    /// The result of one check. Files holds one entry per resolved
    /// input file, in input order (duplicate hashes share one
    /// lookup but each get an entry). Detail is English technical
    /// text with counts and stop reasons only.
    /// </summary>
    public sealed record ReputationCheckResult(ReputationVerdict Verdict, List<ReputationFileResult> Files, string Detail);

    /// <summary>
    /// Keyless hash-reputation lookups for build integrity checks,
    /// complementing the keyed VirusTotal layer. Two free sources,
    /// hash-only; files are never uploaded, so nothing about the
    /// local install leaves the machine beyond the hashes:
    ///
    /// 1. MalwareBazaar (abuse.ch): POST
    ///    https://mb-api.abuse.ch/api/v1/ with form fields
    ///    query=get_info and hash=&lt;sha256&gt;. A hit means the
    ///    hash is a known malware sample, full stop.
    ///    NOTE: abuse.ch has been moving its APIs behind a free
    ///    Auth-Key; if the endpoint starts answering HTTP 401/403
    ///    without one, that is treated as "source unavailable"
    ///    (never as clean, never as an error verdict by itself)
    ///    and the check falls through to CIRCL. If a key ever
    ///    becomes mandatory, add an optional Auth-Key header here;
    ///    do not hard-code one.
    /// 2. CIRCL hashlookup: GET
    ///    https://hashlookup.circl.lu/lookup/sha256/{hash}.
    ///    404 = never seen. A 200 means the hash is in CIRCL's
    ///    corpus (largely NSRL / known-software hashes); an
    ///    explicit malicious flag in the record is honoured.
    ///
    /// Policy (be a good citizen of free services):
    /// - Results are cached in Paths.Base\ReputationCache.json,
    ///   keyed by SHA-256, TTL 7 days for every outcome. Cache
    ///   hits consume no requests. Unknown is cached too (the
    ///   TTL bounds how stale "never seen" can get), but unknown
    ///   is never reported as safe.
    /// - Whole checks are serialised on a static semaphore and
    ///   network requests start at least 2 seconds apart.
    /// - Per-request timeout 15 seconds, total budget 60 seconds
    ///   per call. HTTP 429 stops further requests in the call
    ///   (RateLimited, partial results kept).
    /// - Never throws: network failures, malformed responses,
    ///   cache IO failures and even caller cancellation are
    ///   reported through the verdict/Detail instead.
    /// </summary>
    public static class ReputationLookupService
    {
        private const string LOG_IDENT = "ReputationLookupService";

        private const string MalwareBazaarUrl = "https://mb-api.abuse.ch/api/v1/";
        private const string CirclLookupBaseUrl = "https://hashlookup.circl.lu/lookup/sha256/";

        private const int MaxResponseBytes = 2 * 1024 * 1024;
        private const int MaxCacheEntries = 5000;

        private static readonly TimeSpan MinRequestInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan PerRequestTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(7);

        // Serialises whole checks: makes the throttle and the cache
        // file race-free within the process.
        private static readonly SemaphoreSlim CheckGate = new(1, 1);

        // Guarded by CheckGate.
        private static DateTimeOffset? _lastRequestStartedUtc;

        // Dedicated client: no logging handler, no redirects (a
        // hash lookup has no business being redirected elsewhere),
        // per-request CTS below instead of HttpClient.Timeout.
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

        private static string CacheFilePath =>
            String.IsNullOrEmpty(Paths.Base)
                ? String.Empty
                : Path.Combine(Paths.Base, "ReputationCache.json");

        /// <summary>
        /// Check file hashes against MalwareBazaar and CIRCL
        /// hashlookup, in caller priority order. Hash-only; nothing
        /// is uploaded. Never throws. See the class remarks for the
        /// cache, throttle and budget policy, and
        /// ReputationFileResult for how unchecked files are
        /// reported (omitted, counted in Detail).
        /// </summary>
        public static async Task<ReputationCheckResult> CheckHashesAsync(
            IReadOnlyList<(string RelativePath, string Sha256)> files, CancellationToken ct)
        {
            try
            {
                if (files is null || files.Count == 0)
                {
                    return new ReputationCheckResult(ReputationVerdict.Unknown,
                        new List<ReputationFileResult>(),
                        "No files were provided; nothing was checked. Unknown does not mean safe.");
                }

                await CheckGate.WaitAsync(ct).ConfigureAwait(false);

                try
                {
                    return await CheckHashesCoreAsync(files, ct).ConfigureAwait(false);
                }
                finally
                {
                    CheckGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                App.Logger.WriteLine(LOG_IDENT, "Check cancelled by caller");
                return new ReputationCheckResult(ReputationVerdict.Error,
                    new List<ReputationFileResult>(),
                    "The reputation check was cancelled; no verdict was reached. Unknown does not mean safe.");
            }
            catch (Exception ex)
            {
                // Never throw: an integrity layer that crashes the
                // install flow is worse than one that reports Error
                // and lets the other layers decide.
                App.Logger.WriteLine(LOG_IDENT, "Check failed unexpectedly");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new ReputationCheckResult(ReputationVerdict.Error,
                    new List<ReputationFileResult>(),
                    $"The reputation check failed unexpectedly ({ex.GetType().Name}); no verdict was reached. Unknown does not mean safe.");
            }
        }

        private sealed record ResolvedHash(bool Known, bool Malicious, string Source, string Detail);

        private enum SourceOutcomeKind
        {
            // Source answered definitively (known or unknown).
            Answered,
            // Source needs an Auth-Key we do not send (401/403).
            Unavailable,
            RateLimited,
            Unreachable,
            Error
        }

        private sealed record SourceOutcome(SourceOutcomeKind Kind, ResolvedHash? Resolved, string? Note);

        private static async Task<ReputationCheckResult> CheckHashesCoreAsync(
            IReadOnlyList<(string RelativePath, string Sha256)> files, CancellationToken ct)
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

            Dictionary<string, CacheEntry> cache = LoadCache();
            DateTimeOffset now = DateTimeOffset.UtcNow;

            var resolved = new Dictionary<string, ResolvedHash>(StringComparer.Ordinal);
            var candidates = new List<string>();
            int cacheHits = 0;

            foreach (string hash in uniqueHashes)
            {
                if (cache.TryGetValue(hash, out CacheEntry? entry)
                    && now - entry.CheckedAtUtc < CacheTtl
                    && entry.CheckedAtUtc <= now)
                {
                    resolved[hash] = new ResolvedHash(entry.Known, entry.Malicious,
                        entry.Source, entry.Detail + " (cached)");
                    cacheHits++;
                }
                else
                {
                    candidates.Add(hash);
                }
            }

            ReputationVerdict? stopVerdict = null;
            string? stopNote = null;
            int networkRequests = 0;
            bool malwareBazaarUnavailable = false;
            bool anyUnreachable = false;
            bool anySourceError = false;

            foreach (string hash in candidates)
            {
                if (ct.IsCancellationRequested)
                {
                    stopVerdict = ReputationVerdict.Error;
                    stopNote = "The reputation check was cancelled partway; remaining hashes were not checked.";
                    break;
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    stopVerdict = ReputationVerdict.RateLimited;
                    stopNote = "The reputation check time budget (60 seconds) ran out; remaining hashes were not checked.";
                    break;
                }

                ResolvedHash? result = null;
                ResolvedHash? fallbackUnknown = null;
                bool hashUnreachable = false;
                bool hashError = false;

                // 1) MalwareBazaar: a hit is conclusive malware.
                if (!malwareBazaarUnavailable)
                {
                    SourceOutcome mb = await QueryThrottledAsync(
                        () => QueryMalwareBazaarAsync(hash, ct, deadline),
                        ct, deadline).ConfigureAwait(false);
                    networkRequests += mb.Kind == SourceOutcomeKind.Error && mb.Note == "budget" ? 0 : 1;

                    switch (mb.Kind)
                    {
                        case SourceOutcomeKind.Answered:
                            if (mb.Resolved is { Malicious: true })
                                result = mb.Resolved;
                            else
                                fallbackUnknown = mb.Resolved;
                            // Answered-but-unknown: fall through to
                            // CIRCL, which may know it as legitimate
                            // software (or as malicious). If CIRCL
                            // then fails, the MalwareBazaar unknown
                            // is still reported (uncached).
                            break;
                        case SourceOutcomeKind.Unavailable:
                            malwareBazaarUnavailable = true;
                            App.Logger.WriteLine(LOG_IDENT,
                                "MalwareBazaar answered 401/403 (Auth-Key now required?); treating source as unavailable and relying on CIRCL hashlookup");
                            break;
                        case SourceOutcomeKind.RateLimited:
                            stopVerdict = ReputationVerdict.RateLimited;
                            stopNote = "MalwareBazaar rate-limited the check (HTTP 429); remaining hashes were not checked.";
                            break;
                        case SourceOutcomeKind.Unreachable:
                            hashUnreachable = true;
                            break;
                        default:
                            if (mb.Note == "budget")
                            {
                                stopVerdict = ReputationVerdict.RateLimited;
                                stopNote = "The reputation check time budget (60 seconds) ran out; remaining hashes were not checked.";
                            }
                            else
                            {
                                hashError = true;
                            }
                            break;
                    }
                }

                if (stopVerdict is not null)
                    break;

                // 2) CIRCL hashlookup.
                if (result is null)
                {
                    SourceOutcome circl = await QueryThrottledAsync(
                        () => QueryCirclAsync(hash, ct, deadline),
                        ct, deadline).ConfigureAwait(false);
                    networkRequests += circl.Kind == SourceOutcomeKind.Error && circl.Note == "budget" ? 0 : 1;

                    switch (circl.Kind)
                    {
                        case SourceOutcomeKind.Answered:
                            result = circl.Resolved;
                            if (result is { Known: false } && malwareBazaarUnavailable)
                            {
                                result = result with
                                {
                                    Detail = result.Detail +
                                        " MalwareBazaar was unavailable (authentication required), so only CIRCL was consulted."
                                };
                            }
                            break;
                        case SourceOutcomeKind.RateLimited:
                            stopVerdict = ReputationVerdict.RateLimited;
                            stopNote = "CIRCL hashlookup rate-limited the check (HTTP 429); remaining hashes were not checked.";
                            break;
                        case SourceOutcomeKind.Unreachable:
                            hashUnreachable = true;
                            break;
                        case SourceOutcomeKind.Unavailable:
                            hashError = true;
                            break;
                        default:
                            if (circl.Note == "budget")
                            {
                                stopVerdict = ReputationVerdict.RateLimited;
                                stopNote = "The reputation check time budget (60 seconds) ran out; remaining hashes were not checked.";
                            }
                            else
                            {
                                hashError = true;
                            }
                            break;
                    }
                }

                if (stopVerdict is not null)
                    break;

                result ??= fallbackUnknown;

                if (result is not null)
                {
                    // A hash one source could not answer for but the
                    // other resolved is still resolved; only cache
                    // when the answer is not known to be partial in
                    // the dangerous direction: unknown + a source
                    // error/unreachable must not be cached for 7
                    // days as if both sources had said "never seen".
                    bool partialUnknown = !result.Known && (hashUnreachable || hashError);

                    resolved[hash] = result;
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Hash {hash}: known={result.Known}, malicious={result.Malicious}, source={result.Source}");

                    if (!partialUnknown)
                    {
                        cache[hash] = new CacheEntry
                        {
                            Known = result.Known,
                            Malicious = result.Malicious,
                            Source = result.Source,
                            Detail = result.Detail,
                            CheckedAtUtc = DateTimeOffset.UtcNow
                        };
                        SaveCache(cache);
                    }
                    else
                    {
                        anyUnreachable |= hashUnreachable;
                        anySourceError |= hashError;
                    }
                }
                else
                {
                    // Neither source answered: leave unresolved (the
                    // file is omitted, counted in Detail) and keep
                    // going; a later hash may still resolve, and a
                    // malicious hit anywhere must win.
                    anyUnreachable |= hashUnreachable;
                    anySourceError |= hashError;
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Hash {hash}: no source answered (unreachable={hashUnreachable}, error={hashError})");
                }
            }

            int notCheckedCount = uniqueHashes.Count - resolved.Count;

            var results = new List<ReputationFileResult>();

            foreach (var (relativePath, hash) in inputs)
            {
                if (hash is not null && resolved.TryGetValue(hash, out ResolvedHash? entry))
                {
                    results.Add(new ReputationFileResult(
                        relativePath, hash, entry.Known, entry.Malicious, entry.Source, entry.Detail));
                }
            }

            int maliciousFiles = results.Count(x => x.Malicious);
            int unknownHashes = resolved.Values.Count(x => !x.Known);
            bool anyKnown = resolved.Values.Any(x => x.Known);

            ReputationVerdict verdict;

            if (maliciousFiles > 0)
                verdict = ReputationVerdict.Malicious;
            else if (stopVerdict is not null)
                verdict = stopVerdict.Value;
            else if (notCheckedCount > 0 && anyUnreachable)
                verdict = ReputationVerdict.Unreachable;
            else if (notCheckedCount > 0 && anySourceError)
                verdict = ReputationVerdict.Error;
            else if (anyKnown && unknownHashes == 0 && notCheckedCount == 0 && invalidCount == 0)
                verdict = ReputationVerdict.Clean;
            else if (resolved.Count > 0)
                verdict = ReputationVerdict.Unknown;
            else if (invalidCount > 0)
                verdict = ReputationVerdict.Error;
            else if (anyUnreachable)
                verdict = ReputationVerdict.Unreachable;
            else if (anySourceError)
                verdict = ReputationVerdict.Error;
            else
                verdict = ReputationVerdict.Unknown;

            var notes = new List<string>
            {
                $"Checked {resolved.Count} of {uniqueHashes.Count} unique file hash(es) " +
                $"({cacheHits} from cache, {networkRequests} network request(s)); " +
                $"{results.Count} of {files.Count} file(s) reported."
            };

            if (maliciousFiles > 0)
                notes.Add($"{maliciousFiles} file(s) are known-malicious to a reputation source.");
            else if (verdict == ReputationVerdict.Clean)
                notes.Add("Every checked hash is known to a reputation source and none is known-malicious.");

            if (unknownHashes > 0)
                notes.Add($"{unknownHashes} hash(es) are not known to MalwareBazaar or CIRCL hashlookup; unknown does not mean safe.");

            if (malwareBazaarUnavailable)
                notes.Add("MalwareBazaar was unavailable without an Auth-Key (HTTP 401/403); only CIRCL hashlookup was consulted for the remaining hashes.");

            if (invalidCount > 0)
                notes.Add($"{invalidCount} input hash(es) were not valid SHA-256 and were not checked.");

            if (notCheckedCount > 0 && stopNote is null)
                notes.Add($"{notCheckedCount} hash(es) could not be resolved by either source and were not checked.");

            if (stopNote is not null)
                notes.Add(stopNote);

            string detail = String.Join(" ", notes);
            App.Logger.WriteLine(LOG_IDENT, $"Verdict {verdict}: {detail}");
            return new ReputationCheckResult(verdict, results, detail);
        }

        // Applies the >=2s spacing between request starts, then
        // runs one source query. A budget expiry while waiting is
        // reported as Error/"budget" so the caller can map it to
        // RateLimited without having spent a request.
        private static async Task<SourceOutcome> QueryThrottledAsync(
            Func<Task<SourceOutcome>> query, CancellationToken ct, DateTimeOffset deadline)
        {
            if (_lastRequestStartedUtc is DateTimeOffset last)
            {
                TimeSpan wait = last + MinRequestInterval - DateTimeOffset.UtcNow;

                if (wait > TimeSpan.Zero)
                {
                    if (DateTimeOffset.UtcNow + wait >= deadline)
                        return new SourceOutcome(SourceOutcomeKind.Error, null, "budget");

                    try
                    {
                        await Task.Delay(wait, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return new SourceOutcome(SourceOutcomeKind.Error, null, "cancelled");
                    }
                }
            }

            if (DateTimeOffset.UtcNow >= deadline)
                return new SourceOutcome(SourceOutcomeKind.Error, null, "budget");

            _lastRequestStartedUtc = DateTimeOffset.UtcNow;
            return await query().ConfigureAwait(false);
        }

        private static async Task<SourceOutcome> QueryMalwareBazaarAsync(
            string hash, CancellationToken ct, DateTimeOffset deadline)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, MalwareBazaarUrl);
                request.Headers.UserAgent.ParseAdd("Tide-IntegrityCheck/1.0");
                request.Content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("query", "get_info"),
                    new KeyValuePair<string, string>("hash", hash)
                });

                using HttpResponseMessage response = await SendWithTimeoutAsync(request, ct, deadline)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    return new SourceOutcome(SourceOutcomeKind.RateLimited, null, null);

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return new SourceOutcome(SourceOutcomeKind.Unavailable, null, null);

                if (!response.IsSuccessStatusCode)
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"MalwareBazaar answered HTTP {(int)response.StatusCode} for hash {hash}");
                    return new SourceOutcome(SourceOutcomeKind.Error, null, null);
                }

                string body = await ReadBodyCappedAsync(response, ct).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(body);
                JsonElement root = doc.RootElement;

                string? queryStatus = root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("query_status", out JsonElement statusEl)
                    && statusEl.ValueKind == JsonValueKind.String
                        ? statusEl.GetString()
                        : null;

                switch (queryStatus)
                {
                    case "ok":
                    {
                        string signature = "unknown family";
                        string firstSeen = "";

                        if (root.TryGetProperty("data", out JsonElement data)
                            && data.ValueKind == JsonValueKind.Array
                            && data.GetArrayLength() > 0
                            && data[0].ValueKind == JsonValueKind.Object)
                        {
                            JsonElement sample = data[0];

                            if (sample.TryGetProperty("signature", out JsonElement sig)
                                && sig.ValueKind == JsonValueKind.String
                                && !String.IsNullOrWhiteSpace(sig.GetString()))
                                signature = NotificationText.Truncate(sig.GetString(), 100);

                            if (sample.TryGetProperty("first_seen", out JsonElement seen)
                                && seen.ValueKind == JsonValueKind.String
                                && !String.IsNullOrWhiteSpace(seen.GetString()))
                                firstSeen = $", first seen {NotificationText.Truncate(seen.GetString(), 40)}";
                        }

                        return new SourceOutcome(SourceOutcomeKind.Answered,
                            new ResolvedHash(true, true, "MalwareBazaar",
                                $"Known malware sample in MalwareBazaar (signature: {signature}{firstSeen})."),
                            null);
                    }
                    case "hash_not_found":
                    case "no_results":
                        return new SourceOutcome(SourceOutcomeKind.Answered,
                            new ResolvedHash(false, false, "none",
                                "Not known to MalwareBazaar or CIRCL hashlookup; unknown does not mean safe."),
                            null);
                    case "unauthorized":
                    case "invalid_auth_key":
                    case "missing_auth_key":
                        return new SourceOutcome(SourceOutcomeKind.Unavailable, null, null);
                    default:
                        App.Logger.WriteLine(LOG_IDENT,
                            $"MalwareBazaar returned unexpected query_status '{queryStatus ?? "(missing)"}' for hash {hash}");
                        return new SourceOutcome(SourceOutcomeKind.Error, null, null);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new SourceOutcome(SourceOutcomeKind.Error, null, "cancelled");
            }
            catch (OperationCanceledException)
            {
                // Per-request timeout (linked CTS), not the caller.
                return new SourceOutcome(SourceOutcomeKind.Unreachable, null, null);
            }
            catch (HttpRequestException ex)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    $"MalwareBazaar unreachable for hash {hash} ({ex.GetType().Name})");
                return new SourceOutcome(SourceOutcomeKind.Unreachable, null, null);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    $"MalwareBazaar query failed for hash {hash} ({ex.GetType().Name}: {ex.Message})");
                return new SourceOutcome(SourceOutcomeKind.Error, null, null);
            }
        }

        private static async Task<SourceOutcome> QueryCirclAsync(
            string hash, CancellationToken ct, DateTimeOffset deadline)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, CirclLookupBaseUrl + hash);
                request.Headers.UserAgent.ParseAdd("Tide-IntegrityCheck/1.0");
                request.Headers.Accept.ParseAdd("application/json");

                using HttpResponseMessage response = await SendWithTimeoutAsync(request, ct, deadline)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    return new SourceOutcome(SourceOutcomeKind.RateLimited, null, null);

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return new SourceOutcome(SourceOutcomeKind.Answered,
                        new ResolvedHash(false, false, "none",
                            "Not known to MalwareBazaar or CIRCL hashlookup; unknown does not mean safe."),
                        null);
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return new SourceOutcome(SourceOutcomeKind.Unavailable, null, null);

                if (!response.IsSuccessStatusCode)
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"CIRCL hashlookup answered HTTP {(int)response.StatusCode} for hash {hash}");
                    return new SourceOutcome(SourceOutcomeKind.Error, null, null);
                }

                string body = await ReadBodyCappedAsync(response, ct).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(body);
                JsonElement root = doc.RootElement;

                if (root.ValueKind != JsonValueKind.Object)
                    return new SourceOutcome(SourceOutcomeKind.Error, null, null);

                // a 200 with an empty/unrecognizable object is no
                // evidence the hash is known software; only a record
                // carrying identifying fields counts as known
                bool hasIdentifyingField = new[]
                    {
                        "SHA256", "sha256", "FileName", "file_name", "filename",
                        "MD5", "md5", "SHA1", "sha1", "ProductName", "KnownMalicious",
                        "known_malicious", "malicious", "Malicious"
                    }
                    .Any(prop => root.TryGetProperty(prop, out _));

                if (!hasIdentifyingField)
                    return new SourceOutcome(SourceOutcomeKind.Error, null, null);

                // CIRCL records carry an explicit malicious flag in
                // some feeds ("KnownMalicious"); honour any explicit
                // true flag, but never infer malice from absence of
                // trust data alone.
                bool malicious =
                    IsTrueProperty(root, "KnownMalicious") ||
                    IsTrueProperty(root, "known_malicious") ||
                    IsTrueProperty(root, "malicious") ||
                    IsTrueProperty(root, "Malicious");

                string fileName = "";
                foreach (string prop in new[] { "FileName", "file_name", "filename" })
                {
                    if (root.TryGetProperty(prop, out JsonElement nameEl)
                        && nameEl.ValueKind == JsonValueKind.String
                        && !String.IsNullOrWhiteSpace(nameEl.GetString()))
                    {
                        fileName = $" (recorded file name: {NotificationText.Truncate(nameEl.GetString(), 100)})";
                        break;
                    }
                }

                return new SourceOutcome(SourceOutcomeKind.Answered,
                    malicious
                        ? new ResolvedHash(true, true, "CIRCL hashlookup",
                            $"Flagged as known-malicious by CIRCL hashlookup{fileName}.")
                        : new ResolvedHash(true, false, "CIRCL hashlookup",
                            $"Known to CIRCL hashlookup and not flagged malicious{fileName}."),
                    null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new SourceOutcome(SourceOutcomeKind.Error, null, "cancelled");
            }
            catch (OperationCanceledException)
            {
                return new SourceOutcome(SourceOutcomeKind.Unreachable, null, null);
            }
            catch (HttpRequestException ex)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    $"CIRCL hashlookup unreachable for hash {hash} ({ex.GetType().Name})");
                return new SourceOutcome(SourceOutcomeKind.Unreachable, null, null);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    $"CIRCL hashlookup query failed for hash {hash} ({ex.GetType().Name}: {ex.Message})");
                return new SourceOutcome(SourceOutcomeKind.Error, null, null);
            }
        }

        private static bool IsTrueProperty(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out JsonElement el))
                return false;

            return el.ValueKind == JsonValueKind.True
                || (el.ValueKind == JsonValueKind.String
                    && String.Equals(el.GetString(), "true", StringComparison.OrdinalIgnoreCase));
        }

        private static async Task<HttpResponseMessage> SendWithTimeoutAsync(
            HttpRequestMessage request, CancellationToken ct, DateTimeOffset deadline)
        {
            TimeSpan remaining = deadline - DateTimeOffset.UtcNow;
            TimeSpan timeout = remaining < PerRequestTimeout ? remaining : PerRequestTimeout;

            if (timeout <= TimeSpan.Zero)
                throw new OperationCanceledException("Reputation check budget exhausted.");

            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            return await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                .ConfigureAwait(false);
        }

        private static async Task<string> ReadBodyCappedAsync(HttpResponseMessage response, CancellationToken ct)
        {
            using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[81920];
            int read;

            while ((read = await stream.ReadAsync(chunk, 0, chunk.Length, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxResponseBytes)
                    throw new InvalidDataException("Reputation response exceeded the size cap.");

                buffer.Write(chunk, 0, read);
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }

        private static string? NormalizeSha256(string? sha256)
        {
            if (String.IsNullOrWhiteSpace(sha256))
                return null;

            string trimmed = sha256.Trim();

            if (trimmed.Length != 64)
                return null;

            foreach (char c in trimmed)
            {
                bool hex = c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
                if (!hex)
                    return null;
            }

            return trimmed.ToLowerInvariant();
        }

        // ---- cache ------------------------------------------------

        private sealed class CacheEntry
        {
            public bool Known { get; set; }
            public bool Malicious { get; set; }
            public string Source { get; set; } = "none";
            public string Detail { get; set; } = "";
            public DateTimeOffset CheckedAtUtc { get; set; }
        }

        private sealed class CacheFile
        {
            public Dictionary<string, CacheEntry> Entries { get; set; } = new(StringComparer.Ordinal);
        }

        private static Dictionary<string, CacheEntry> LoadCache()
        {
            string path = CacheFilePath;

            if (String.IsNullOrEmpty(path) || !File.Exists(path))
                return new Dictionary<string, CacheEntry>(StringComparer.Ordinal);

            try
            {
                if (new FileInfo(path).Length > 4 * 1024 * 1024)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Reputation cache file is unexpectedly large; ignoring it");
                    return new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
                }

                string json = File.ReadAllText(path);
                CacheFile? file = JsonSerializer.Deserialize<CacheFile>(json);

                if (file?.Entries is null)
                    return new Dictionary<string, CacheEntry>(StringComparer.Ordinal);

                // Re-key defensively: only well-formed hashes, only
                // entries with a plausible timestamp.
                var entries = new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
                DateTimeOffset now = DateTimeOffset.UtcNow;

                foreach (var (hash, entry) in file.Entries)
                {
                    string? normalized = NormalizeSha256(hash);

                    if (normalized is null || entry is null)
                        continue;

                    if (now - entry.CheckedAtUtc >= CacheTtl || entry.CheckedAtUtc > now)
                        continue;

                    // a tampered cache must not manufacture verdicts:
                    // unknown is never malicious, sources are the two
                    // known names, detail text is bounded
                    if (!entry.Known)
                        entry.Malicious = false;

                    entry.Source = entry.Source is "MalwareBazaar" or "CIRCL hashlookup" or "none"
                        ? entry.Source
                        : "none";
                    entry.Detail = NotificationText.Truncate(entry.Detail, 500);
                    entries[normalized] = entry;

                    if (entries.Count >= MaxCacheEntries)
                        break;
                }

                return entries;
            }
            catch (Exception ex)
            {
                // A corrupt cache must never block the check; it is
                // rebuilt from fresh answers.
                App.Logger.WriteLine(LOG_IDENT, "Reputation cache could not be read; starting empty");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
            }
        }

        private static void SaveCache(Dictionary<string, CacheEntry> entries)
        {
            string path = CacheFilePath;

            if (String.IsNullOrEmpty(path))
                return;

            try
            {
                if (entries.Count > MaxCacheEntries)
                {
                    foreach (string stale in entries
                        .OrderBy(x => x.Value.CheckedAtUtc)
                        .Take(entries.Count - MaxCacheEntries)
                        .Select(x => x.Key)
                        .ToList())
                    {
                        entries.Remove(stale);
                    }
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);

                string json = JsonSerializer.Serialize(
                    new CacheFile { Entries = entries },
                    new JsonSerializerOptions { WriteIndented = true });

                // Atomic replace: a crash mid-write must not leave
                // a torn cache behind. Unique temp name, like the
                // other caches: a predictable ".tmp" could be
                // pre-planted as a link.
                string tempPath = path + ".tmp-" + Guid.NewGuid().ToString("N");

                try
                {
                    File.WriteAllText(tempPath, json);
                    File.Move(tempPath, path, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                    catch { /* best-effort cleanup of our own temp file */ }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Reputation cache could not be saved");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }
    }
}
