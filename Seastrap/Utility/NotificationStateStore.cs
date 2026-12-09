using System.Security.Cryptography;

namespace Seastrap.Utility
{
    /// <summary>
    /// Last-seen snapshot of one favorite game, persisted by
    /// <see cref="NotificationStateStore"/> so favorite-game update/event
    /// notifications survive restarts without re-announcing old changes.
    /// Only public game metadata is stored: no account data, no cookies.
    /// The description itself is not kept, only a hash of it, because
    /// descriptions can be long and only change detection matters here.
    /// </summary>
    internal sealed class FavoriteGameSeenState
    {
        [JsonPropertyName("universeId")]
        public long UniverseId { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("descriptionHash")]
        public string DescriptionHash { get; set; } = string.Empty;

        /// <summary>The universe "updated" timestamp last observed (UTC).</summary>
        [JsonPropertyName("updatedUtc")]
        public DateTimeOffset? UpdatedUtc { get; set; }

        [JsonPropertyName("playing")]
        public long Playing { get; set; }

        /// <summary>When the user was last notified about this game (UTC),
        /// for the per-game notification cooldown.</summary>
        [JsonPropertyName("lastNotifiedUtc")]
        public DateTimeOffset? LastNotifiedUtc { get; set; }

        /// <summary>Ids of virtual events already seen for this game.
        /// Null until the first successful event check, which baselines
        /// silently instead of announcing every existing event.</summary>
        [JsonPropertyName("knownEventIds")]
        public List<string>? KnownEventIds { get; set; }

        [JsonPropertyName("lastEventCheckUtc")]
        public DateTimeOffset? LastEventCheckUtc { get; set; }

        /// <summary>When the events endpoint last failed for this game
        /// (UTC). Event checks for the game pause for a day after a
        /// failure: some universes simply have no public events listing,
        /// and retrying every poll would waste requests.</summary>
        [JsonPropertyName("eventCheckFailedUtc")]
        public DateTimeOffset? EventCheckFailedUtc { get; set; }
    }

    internal sealed class FavoriteGameNotificationState
    {
        /// <summary>Keyed by place id (as a string, for JSON).</summary>
        [JsonPropertyName("games")]
        public Dictionary<string, FavoriteGameSeenState> Games { get; set; } = new();
    }

    /// <summary>
    /// Persistence for notification services: a small JSON file under
    /// Paths.Base, written atomically (temp file in the same folder, then
    /// moved over the target) and read corruption-tolerantly. A missing,
    /// oversized or unreadable file reads as empty state, which callers
    /// treat as "baseline silently" -- a corrupt state file must never
    /// turn into a burst of notifications for changes that are not new.
    /// </summary>
    internal static class NotificationStateStore
    {
        private const string LOG_IDENT = "NotificationStateStore";
        private const string FavoriteStateFileName = "favorite-game-notifications.json";

        // Caps so a corrupt or hand-edited file cannot bloat memory; the
        // real favorites list is far smaller than this.
        private const long MaxStateBytes = 1024 * 1024;
        private const int MaxGames = 500;
        private const int MaxKnownEventIds = 50;
        private const int MaxNameLength = 200;

        private static string FavoriteStatePath => Path.Combine(Paths.Base, FavoriteStateFileName);

        public static FavoriteGameNotificationState LoadFavoriteState()
        {
            try
            {
                if (!Paths.Initialized || !File.Exists(FavoriteStatePath))
                    return new FavoriteGameNotificationState();

                if (new FileInfo(FavoriteStatePath).Length > MaxStateBytes)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Favorite notification state file is oversized; baselining from scratch");
                    return new FavoriteGameNotificationState();
                }

                var state = JsonSerializer.Deserialize<FavoriteGameNotificationState>(File.ReadAllText(FavoriteStatePath));

                if (state?.Games is null)
                    return new FavoriteGameNotificationState();

                // Drop anything malformed instead of failing the load:
                // a hand-edited file should degrade to a re-baseline of
                // the affected games, not to no notifications ever.
                var sanitized = new Dictionary<string, FavoriteGameSeenState>();

                foreach (var pair in state.Games)
                {
                    if (sanitized.Count >= MaxGames)
                        break;

                    if (!long.TryParse(pair.Key, out long placeId) || placeId <= 0 || pair.Value is null)
                        continue;

                    var entry = pair.Value;
                    entry.Name = NotificationText.Truncate(entry.Name, MaxNameLength);
                    entry.DescriptionHash = NotificationText.Truncate(entry.DescriptionHash, 128);
                    entry.Playing = Math.Max(0, entry.Playing);
                    entry.UniverseId = Math.Max(0, entry.UniverseId);

                    // future stamps (clock skew, hand-edited file)
                    // would suppress notifications/cooldowns until
                    // that date; drop them instead
                    var now = DateTimeOffset.UtcNow;

                    if (entry.UpdatedUtc is DateTimeOffset updated
                        && (updated.Year < 2000 || updated > now.AddDays(1)))
                        entry.UpdatedUtc = null;

                    if (entry.LastNotifiedUtc > now.AddDays(1))
                        entry.LastNotifiedUtc = null;

                    if (entry.LastEventCheckUtc > now.AddDays(1))
                        entry.LastEventCheckUtc = null;

                    if (entry.EventCheckFailedUtc > now.AddDays(1))
                        entry.EventCheckFailedUtc = null;

                    if (entry.KnownEventIds is not null)
                    {
                        entry.KnownEventIds = entry.KnownEventIds
                            .Where(x => !String.IsNullOrEmpty(x))
                            .Select(x => NotificationText.Truncate(x, 64))
                            .Distinct(StringComparer.Ordinal)
                            .Take(MaxKnownEventIds)
                            .ToList();
                    }

                    sanitized[placeId.ToString(CultureInfo.InvariantCulture)] = entry;
                }

                return new FavoriteGameNotificationState { Games = sanitized };
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Favorite notification state could not be read; baselining from scratch");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new FavoriteGameNotificationState();
            }
        }

        public static void SaveFavoriteState(FavoriteGameNotificationState state)
        {
            string? tempPath = null;

            try
            {
                if (!Paths.Initialized)
                    return;

                Directory.CreateDirectory(Paths.Base);
                tempPath = FavoriteStatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, FavoriteStatePath, overwrite: true);
                tempPath = null;
            }
            catch (Exception ex)
            {
                // Best effort: losing the state only means the next poll
                // re-baselines silently, never a notification burst.
                App.Logger.WriteLine(LOG_IDENT, "Favorite notification state could not be saved");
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

        /// <summary>
        /// Stable hash of a game description for change detection.
        /// Whitespace is normalised first so a trailing-newline edit by
        /// the developer does not count as a meaningful change.
        /// </summary>
        public static string HashDescription(string? description)
        {
            if (String.IsNullOrWhiteSpace(description))
                return string.Empty;

            string normalized = Regex.Replace(description.Trim(), @"\s+", " ");
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
            return Convert.ToHexString(hash);
        }
    }

    /// <summary>
    /// Exponential backoff shared by the notification pollers. Consecutive
    /// failures double the delay from one minute up to half an hour;
    /// HTTP 429 responses start from at least five minutes and honour a
    /// Retry-After hint when Roblox sends one (capped at one hour so a
    /// bogus header cannot silence notifications for a day).
    /// </summary>
    internal sealed class NotificationBackoff
    {
        private static readonly TimeSpan BaseDelay = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan RateLimitedFloor = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);

        private int _consecutiveFailures;

        public void Reset() => Interlocked.Exchange(ref _consecutiveFailures, 0);

        /// <param name="minimum">Optional floor for this failure kind,
        /// e.g. a rejected cookie should not be retried every minute.</param>
        public TimeSpan RegisterFailure(bool rateLimited = false, TimeSpan? retryAfter = null, TimeSpan? minimum = null)
        {
            // Reset (Configure) can race a poll registering a
            // failure; keep the counter atomic either way.
            int failures = Math.Min(Interlocked.Increment(ref _consecutiveFailures), 10);
            Interlocked.Exchange(ref _consecutiveFailures, failures);

            double minutes = BaseDelay.TotalMinutes * Math.Pow(2, failures - 1);
            var delay = TimeSpan.FromMinutes(Math.Min(minutes, MaxDelay.TotalMinutes));

            if (rateLimited && delay < RateLimitedFloor)
                delay = RateLimitedFloor;

            if (retryAfter is TimeSpan hint && hint > delay)
                delay = hint > MaxRetryAfter ? MaxRetryAfter : hint;

            if (minimum is TimeSpan floor && delay < floor)
                delay = floor;

            return delay;
        }
    }

    internal static class NotificationText
    {
        // Windows balloon tips truncate around 63 characters for the title
        // and 255 for the body; keep well inside both so nothing is cut
        // mid-word by the shell.
        public const int MaxTitleLength = 60;
        public const int MaxMessageLength = 240;

        public static string Truncate(string? text, int maxLength)
        {
            if (String.IsNullOrEmpty(text) || maxLength <= 0)
                return string.Empty;

            // balloon text carries other people's names and
            // game/group text: strip control and bidi/zero-width
            // characters so it cannot fake lines or impersonate
            // a system notice
            string trimmed = new string(text
                .Where(c => !Char.IsControl(c)
                    && c is not ('\u200B' or '\u200E' or '\u200F' or '\u2060' or '\uFEFF')
                    && !(c is >= '\u202A' and <= '\u202E')
                    && !(c is >= '\u2066' and <= '\u2069'))
                .ToArray()).Trim();

            if (trimmed.Length <= maxLength)
                return trimmed;

            // Avoid splitting a surrogate pair at the cut point.
            int cut = maxLength - 1;

            if (cut > 0 && Char.IsHighSurrogate(trimmed[cut - 1]))
                cut--;

            return trimmed[..cut] + "…";
        }
    }

    /// <summary>
    /// JSON GET helper for the notification pollers that reports the HTTP
    /// status and Retry-After instead of throwing, so callers can back
    /// off politely on 429. Only ever used with public, unauthenticated
    /// Roblox endpoints: no cookie is attached, here or by App.HttpClient
    /// defaults. Caller cancellation still throws
    /// OperationCanceledException; a request timeout reads as a plain
    /// failure (status 0).
    /// </summary>
    internal static class NotificationHttp
    {
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

        public static async Task<(bool Ok, T? Value, HttpStatusCode Status, TimeSpan? RetryAfter)> TryGetJsonAsync<T>(
            string url, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);

            // defence in depth: this helper is only for public
            // Roblox endpoints, whatever a future caller passes
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || !(uri.Host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.Equals("roblox.com", StringComparison.OrdinalIgnoreCase)))
                return (false, default, 0, null);

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("Referer", "https://www.roblox.com/");

                using var response = await App.HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

                TimeSpan? retryAfter = null;

                if (response.Headers.RetryAfter is { } hint)
                {
                    if (hint.Delta is TimeSpan delta && delta > TimeSpan.Zero)
                        retryAfter = delta;
                    else if (hint.Date is DateTimeOffset date)
                    {
                        var until = date - DateTimeOffset.UtcNow;
                        retryAfter = until > TimeSpan.Zero ? until : null;
                    }
                }

                if (!response.IsSuccessStatusCode)
                    return (false, default, response.StatusCode, retryAfter);

                // bounded read: a huge body must not be buffered
                // whole before anyone can reject it
                string json;
                using (var stream = await response.Content.ReadAsStreamAsync(timeout.Token))
                using (var memory = new MemoryStream())
                {
                    byte[] buffer = new byte[81920];
                    int read;
                    while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                    {
                        if (memory.Length + read > 2 * 1024 * 1024)
                            return (false, default, response.StatusCode, retryAfter);
                        memory.Write(buffer, 0, read);
                    }
                    json = Encoding.UTF8.GetString(memory.ToArray());
                }

                var value = JsonSerializer.Deserialize<T>(json);

                return value is null
                    ? (false, default, response.StatusCode, retryAfter)
                    : (true, value, response.StatusCode, retryAfter);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Timeout, DNS, TLS, malformed JSON: all read the same to
                // the pollers -- back off and try again later. The caller
                // logs the failure kind; there is nothing sensitive in
                // these public URLs to protect, but exception messages
                // from the HTTP stack are not useful in the log either.
                return (false, default, 0, null);
            }
        }
    }
}
