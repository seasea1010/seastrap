namespace Seastrap.Utility
{
    /// <summary>One upcoming/ongoing virtual event of a favorite game (item 39).</summary>
    public sealed class FavoriteGameEventInfo
    {
        public long PlaceId { get; init; }

        public string GameName { get; init; } = string.Empty;

        public string Title { get; init; } = string.Empty;

        public DateTimeOffset? StartUtc { get; init; }

        public DateTimeOffset? EndUtc { get; init; }
    }

    internal sealed class GameInsightsRefreshResult
    {
        public bool RateLimited { get; init; }

        public int? RetryAfterSeconds { get; init; }

        /// <summary>Favorite games whose details were fetched.</summary>
        public int GamesChecked { get; init; }

        /// <summary>Games whose "updated" stamp advanced since the last check.</summary>
        public int NewUpdates { get; init; }

        public bool Failed { get; init; }
    }

    internal sealed class FavoriteGameEventsResult
    {
        public List<FavoriteGameEventInfo> Events { get; init; } = new();

        public bool RateLimited { get; init; }

        public int? RetryAfterSeconds { get; init; }

        /// <summary>True when at least one game's events could not be read.</summary>
        public bool Partial { get; init; }
    }

    /// <summary>
    /// Fetches the public data behind items 35/38/39 for the user's
    /// favorite games: universe details (playing count + "updated"
    /// publish stamp, recorded into <see cref="GameInsightsStore"/>)
    /// and virtual events. Everything is unauthenticated, batched
    /// where the API allows it, capped per refresh, and stops at the
    /// first HTTP 429 (honouring Retry-After) instead of pushing on.
    /// </summary>
    internal static class GameInsightsService
    {
        private const string LOG_IDENT = "GameInsightsService";

        private const int BatchSize = 50;
        private const int MaxFavoritesPerRefresh = 100;
        private const int MaxEventChecksPerRefresh = 25;
        private static readonly TimeSpan EventCheckGap = TimeSpan.FromMilliseconds(250);

        private static List<FavoriteGame> GetFavorites()
        {
            try
            {
                return App.Favorites.Favorites
                    .Where(x => x is not null && x.PlaceId > 0)
                    .GroupBy(x => x.PlaceId)
                    .Select(g => g.First())
                    .Take(MaxFavoritesPerRefresh)
                    .ToList();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read favorite games");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new List<FavoriteGame>();
            }
        }

        /// <summary>
        /// Resolve favorites to universe ids, batched. Returns null
        /// (with the rate-limit details) when Roblox answered 429, so
        /// callers stop instead of issuing more requests.
        /// </summary>
        private static async Task<(Dictionary<long, long>? UniverseByPlaceId, int? RetryAfterSeconds)> ResolveUniversesAsync(
            List<FavoriteGame> favorites, CancellationToken cancellationToken)
        {
            var universeByPlaceId = new Dictionary<long, long>();

            foreach (var batch in favorites.Chunk(BatchSize))
            {
                string placeIds = String.Join(",", batch.Select(x => x.PlaceId));
                var (ok, details, status, retryAfter) = await NotificationHttp.TryGetJsonAsync<List<PlaceDetailsResponse>>(
                    $"https://games.roblox.com/v1/games/multiget-place-details?placeIds={placeIds}", cancellationToken);

                if (!ok)
                {
                    if (status == HttpStatusCode.TooManyRequests)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Rate limited resolving favorite places");
                        return (null, RetryAfterSeconds(retryAfter));
                    }

                    App.Logger.WriteLine(LOG_IDENT, $"Place details lookup failed (HTTP {(int)status}); skipping a batch");
                    continue;
                }

                foreach (var detail in details ?? new List<PlaceDetailsResponse>())
                {
                    if (detail is not null && detail.PlaceId > 0 && detail.UniverseId > 0)
                        universeByPlaceId[detail.PlaceId] = detail.UniverseId;
                }
            }

            return (universeByPlaceId, null);
        }

        private static int? RetryAfterSeconds(TimeSpan? retryAfter)
            => retryAfter is TimeSpan span && span > TimeSpan.Zero
                ? Math.Max(1, (int)Math.Ceiling(span.TotalSeconds))
                : null;

        /// <summary>
        /// Fetch current playing counts and "updated" stamps for all
        /// favorites and record them (items 35 and 38). One refresh is
        /// a handful of batched requests; a 429 stops it immediately.
        /// </summary>
        public static async Task<GameInsightsRefreshResult> RefreshFavoriteStatsAsync(CancellationToken cancellationToken)
        {
            var favorites = GetFavorites();

            if (favorites.Count == 0)
                return new GameInsightsRefreshResult();

            var (universeByPlaceId, resolveRetryAfter) = await ResolveUniversesAsync(favorites, cancellationToken);

            if (universeByPlaceId is null)
                return new GameInsightsRefreshResult { RateLimited = true, RetryAfterSeconds = resolveRetryAfter };

            if (universeByPlaceId.Count == 0)
                return new GameInsightsRefreshResult { Failed = true };

            var placeByUniverseId = new Dictionary<long, long>();

            foreach (var pair in universeByPlaceId)
                placeByUniverseId.TryAdd(pair.Value, pair.Key);

            int gamesChecked = 0;
            int newUpdates = 0;
            bool anyBatchFailed = false;

            foreach (var batch in placeByUniverseId.Keys.Chunk(BatchSize))
            {
                string ids = String.Join(",", batch);
                var (ok, response, status, retryAfter) = await NotificationHttp.TryGetJsonAsync<ApiArrayResponse<GameDetailResponse>>(
                    $"https://games.roblox.com/v1/games?universeIds={ids}", cancellationToken);

                if (!ok)
                {
                    if (status == HttpStatusCode.TooManyRequests)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Rate limited fetching favorite game details");
                        return new GameInsightsRefreshResult
                        {
                            RateLimited = true,
                            RetryAfterSeconds = RetryAfterSeconds(retryAfter),
                            GamesChecked = gamesChecked,
                            NewUpdates = newUpdates
                        };
                    }

                    App.Logger.WriteLine(LOG_IDENT, $"Game details lookup failed (HTTP {(int)status}); skipping a batch");
                    anyBatchFailed = true;
                    continue;
                }

                var snapshots = new List<(long, long)>();
                var observations = new List<(long, string?, DateTimeOffset)>();

                var seenUniverseIds = new HashSet<long>();

                foreach (var detail in response?.Data ?? Enumerable.Empty<GameDetailResponse>())
                {
                    if (detail is null || !seenUniverseIds.Add(detail.Id)
                        || !placeByUniverseId.TryGetValue(detail.Id, out long placeId))
                        continue;

                    gamesChecked++;
                    snapshots.Add((placeId, Math.Max(0, detail.Playing)));

                    // a missing/default "updated" must not be recorded
                    // as a year-1 observation (it would poison the
                    // change detection), nor a far-future one
                    if (detail.Updated.Year < 2000
                        || detail.Updated > DateTime.UtcNow.AddDays(1))
                        continue;

                    // GameDetailResponse.Updated is parsed from an ISO
                    // UTC stamp; treat an unspecified kind as UTC
                    var updatedUtc = new DateTimeOffset(
                        DateTime.SpecifyKind(detail.Updated, DateTimeKind.Utc));

                    observations.Add((placeId, detail.Name, updatedUtc));
                }

                GameInsightsStore.RecordSnapshots(snapshots);
                newUpdates += GameInsightsStore.RecordUpdateObservations(observations);
            }

            return new GameInsightsRefreshResult
            {
                GamesChecked = gamesChecked,
                NewUpdates = newUpdates,
                Failed = gamesChecked == 0 && anyBatchFailed
            };
        }

        /// <summary>
        /// Upcoming and ongoing virtual events across favorites,
        /// soonest first (item 39). The events endpoint is public but
        /// undocumented and per-universe, so checks are capped with a
        /// small gap, a failure for one game only marks the result
        /// partial, and a 429 stops the whole refresh.
        /// </summary>
        public static async Task<FavoriteGameEventsResult> FetchFavoriteEventsAsync(CancellationToken cancellationToken)
        {
            var favorites = GetFavorites();
            var events = new List<FavoriteGameEventInfo>();

            if (favorites.Count == 0)
                return new FavoriteGameEventsResult { Events = events };

            var (universeByPlaceId, resolveRetryAfter) = await ResolveUniversesAsync(favorites, cancellationToken);

            if (universeByPlaceId is null)
            {
                return new FavoriteGameEventsResult
                {
                    Events = events,
                    RateLimited = true,
                    RetryAfterSeconds = resolveRetryAfter
                };
            }

            var now = DateTimeOffset.UtcNow;
            bool partial = universeByPlaceId.Count < favorites.Count;
            bool first = true;
            int checkedCount = 0;

            foreach (var favorite in favorites)
            {
                if (checkedCount >= MaxEventChecksPerRefresh)
                {
                    partial = true;
                    break;
                }

                if (!universeByPlaceId.TryGetValue(favorite.PlaceId, out long universeId))
                    continue;

                if (!first)
                    await Task.Delay(EventCheckGap, cancellationToken);

                first = false;
                checkedCount++;

                var (ok, document, status, retryAfter) = await NotificationHttp.TryGetJsonAsync<JsonElement>(
                    $"https://apis.roblox.com/virtual-events/v1/universes/{universeId}/virtual-events", cancellationToken);

                if (!ok)
                {
                    if (status == HttpStatusCode.TooManyRequests)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Rate limited checking favorite game events");
                        return new FavoriteGameEventsResult
                        {
                            Events = SortEvents(events),
                            RateLimited = true,
                            RetryAfterSeconds = RetryAfterSeconds(retryAfter),
                            Partial = true
                        };
                    }

                    App.Logger.WriteLine(LOG_IDENT, $"Events lookup failed for place {favorite.PlaceId} (HTTP {(int)status})");
                    partial = true;
                    continue;
                }

                foreach (var gameEvent in ParseEvents(document))
                {
                    // past events are history, not calendar entries
                    if (gameEvent.EndUtc is DateTimeOffset end && end <= now)
                        continue;

                    events.Add(new FavoriteGameEventInfo
                    {
                        PlaceId = favorite.PlaceId,
                        GameName = String.IsNullOrWhiteSpace(favorite.Name)
                            ? String.Format(Strings.Menu_Games_Favorites_PlaceId, favorite.PlaceId)
                            : favorite.Name,
                        Title = gameEvent.Title,
                        StartUtc = gameEvent.StartUtc,
                        EndUtc = gameEvent.EndUtc
                    });
                }
            }

            return new FavoriteGameEventsResult { Events = SortEvents(events), Partial = partial };
        }

        private static List<FavoriteGameEventInfo> SortEvents(List<FavoriteGameEventInfo> events)
            => events
                .OrderBy(x => x.StartUtc ?? DateTimeOffset.MaxValue)
                .ThenBy(x => x.GameName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

        private sealed class ParsedEvent
        {
            public string Title { get; init; } = string.Empty;
            public DateTimeOffset? StartUtc { get; init; }
            public DateTimeOffset? EndUtc { get; init; }
        }

        /// <summary>
        /// Tolerant parse of the virtual-events listing, mirroring the
        /// shapes FavoriteGameNotificationService accepts: a bare
        /// array or one wrapped under "data"/"virtualEvents", with the
        /// schedule under eventTime.startUtc/endUtc.
        /// </summary>
        private static List<ParsedEvent> ParseEvents(JsonElement document)
        {
            var events = new List<ParsedEvent>();
            JsonElement list = document;

            if (document.ValueKind == JsonValueKind.Object)
            {
                if (document.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                    list = data;
                else if (document.TryGetProperty("virtualEvents", out var wrapped) && wrapped.ValueKind == JsonValueKind.Array)
                    list = wrapped;
                else
                    return events;
            }

            if (list.ValueKind != JsonValueKind.Array)
                return events;

            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                string title = ReadString(item, "title") ?? ReadString(item, "name") ?? string.Empty;
                DateTimeOffset? start = null;
                DateTimeOffset? end = null;

                if (item.TryGetProperty("eventTime", out var eventTime) && eventTime.ValueKind == JsonValueKind.Object)
                {
                    start = ReadDate(eventTime, "startUtc") ?? ReadDate(eventTime, "startTime");
                    end = ReadDate(eventTime, "endUtc") ?? ReadDate(eventTime, "endTime");
                }

                start ??= ReadDate(item, "startUtc") ?? ReadDate(item, "startTime");
                end ??= ReadDate(item, "endUtc") ?? ReadDate(item, "endTime");

                if (String.IsNullOrWhiteSpace(title) && start is null)
                    continue;

                events.Add(new ParsedEvent { Title = title.Trim(), StartUtc = start, EndUtc = end });
            }

            return events;
        }

        private static string? ReadString(JsonElement element, string property)
            => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        private static DateTimeOffset? ReadDate(JsonElement element, string property)
        {
            if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
                return null;

            return DateTimeOffset.TryParse(
                value.GetString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed)
                ? parsed
                : null;
        }
    }
}
