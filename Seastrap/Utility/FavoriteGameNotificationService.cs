namespace Seastrap.Utility
{
    /// <summary>
    /// Settings snapshot for <see cref="FavoriteGameNotificationService"/>,
    /// built by the coordinator from the user's settings. The service
    /// never reads Settings directly.
    /// </summary>
    internal sealed class FavoriteGameNotificationOptions
    {
        public bool Enabled { get; init; }

        /// <summary>Check interval. Clamped to 10 minutes - 6 hours:
        /// game updates and events are announced on a scale of hours,
        /// not minutes, and every check costs a few public API calls.</summary>
        public TimeSpan PollInterval { get; init; } = TimeSpan.FromMinutes(30);

        /// <summary>Notify when a favorite game's universe "updated"
        /// timestamp advances, or its name/description changes.</summary>
        public bool NotifyOnUpdate { get; init; } = true;

        /// <summary>Notify when a new upcoming/ongoing virtual event
        /// appears for a favorite game. Best-effort: the events listing
        /// is a public but undocumented endpoint, so failures simply
        /// disable event checks for that game for a day (update
        /// detection keeps working regardless).</summary>
        public bool NotifyOnNewEvent { get; init; } = true;

        /// <summary>Notify when the playing count at least doubles (and
        /// grows by 500+) since the last check. Off by default: player
        /// counts fluctuate a lot, so this is only for users who
        /// explicitly want it.</summary>
        public bool NotifyOnPlayingSpike { get; init; }

        /// <summary>Minimum time between notifications about the same
        /// game. Changes seen during the cooldown are recorded silently,
        /// never queued up as stale news.</summary>
        public TimeSpan PerGameCooldown { get; init; } = TimeSpan.FromHours(1);

        /// <summary>Most individual balloons per poll; anything beyond
        /// this collapses into one summary balloon.</summary>
        public int MaxNotificationsPerPoll { get; init; } = 3;

        internal FavoriteGameNotificationOptions Normalized() => new()
        {
            Enabled = Enabled,
            PollInterval = PollInterval < TimeSpan.FromMinutes(10)
                ? TimeSpan.FromMinutes(10)
                : PollInterval > TimeSpan.FromHours(6)
                    ? TimeSpan.FromHours(6)
                    : PollInterval,
            NotifyOnUpdate = NotifyOnUpdate,
            NotifyOnNewEvent = NotifyOnNewEvent,
            NotifyOnPlayingSpike = NotifyOnPlayingSpike,
            PerGameCooldown = PerGameCooldown < TimeSpan.FromMinutes(10)
                ? TimeSpan.FromMinutes(10)
                : PerGameCooldown > TimeSpan.FromHours(24)
                    ? TimeSpan.FromHours(24)
                    : PerGameCooldown,
            MaxNotificationsPerPoll = Math.Clamp(MaxNotificationsPerPoll, 1, 5)
        };
    }

    /// <summary>
    /// Opt-in "a favorite game updated / has a new event" notifications.
    ///
    /// Signals, all from public unauthenticated Roblox endpoints (no
    /// cookie is ever sent; these are the same endpoints RobloxPlaceInfo
    /// and UniverseDetails already use):
    /// - place -&gt; universe + name, batched:
    ///   GET games.roblox.com/v1/games/multiget-place-details
    /// - universe details, batched (name, description, playing, and the
    ///   "updated" timestamp that advances when the developer publishes):
    ///   GET games.roblox.com/v1/games?universeIds=...
    /// - virtual events per universe (one request per game, capped and
    ///   rotated per poll):
    ///   GET apis.roblox.com/virtual-events/v1/universes/{id}/virtual-events
    ///
    /// Last-seen state persists under Paths.Base via
    /// NotificationStateStore. A game with no saved state -- first run,
    /// newly favorited, or a corrupt state file -- baselines silently,
    /// so enabling the feature never announces history. The same applies
    /// to the first successful event check per game.
    ///
    /// Rate limiting: requests are batched where the API allows it,
    /// event checks are capped per poll with a small gap between them,
    /// and any HTTP 429 stops the poll and backs off exponentially
    /// (honouring Retry-After). Other failures back off the same way;
    /// a per-game events failure pauses only that game's event checks
    /// for a day.
    ///
    /// Lifecycle mirrors FriendNotificationService: Configure() starts,
    /// stops, or updates options in place; RefreshNowAsync() checks once
    /// immediately when enabled.
    /// </summary>
    internal static class FavoriteGameNotificationService
    {
        private const string LOG_IDENT = "FavoriteGameNotificationService";

        private const int BatchSize = 50;
        private const int MaxFavoritesPerPoll = 200;
        private const int MaxEventChecksPerPoll = 25;
        private const int MaxKnownEventIds = 50;
        private static readonly TimeSpan EventCheckGap = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan EventFailurePause = TimeSpan.FromHours(24);

        // The universe "updated" stamp also moves for trivial metadata
        // touches; require it to advance by more than this to count.
        private static readonly TimeSpan UpdatedEpsilon = TimeSpan.FromMinutes(1);

        private static readonly object Lock = new();
        private static readonly SemaphoreSlim PollGate = new(1, 1);
        private static TaskCompletionSource? _wakeSignal;
        private static readonly NotificationBackoff Backoff = new();

        private static FavoriteGameNotificationOptions _options = new();
        private static CancellationTokenSource? _loopCancellation;
        private static Task? _loopTask;

        public static bool IsRunning
        {
            get { lock (Lock) return _loopTask is { IsCompleted: false }; }
        }

        public static void Configure(FavoriteGameNotificationOptions options)
        {
            var normalized = options.Normalized();

            lock (Lock)
            {
                bool intervalChanged = normalized.PollInterval != _options.PollInterval;
                _options = normalized;

                if (!normalized.Enabled)
                {
                    StopLocked();
                    return;
                }

                if (_loopTask is { IsCompleted: false })
                {
                    if (intervalChanged)
                        WakeLocked();

                    return;
                }

                Backoff.Reset();
                _loopCancellation = new CancellationTokenSource();
                var token = _loopCancellation.Token;
                _loopTask = Task.Run(() => RunLoopAsync(token), CancellationToken.None);

                App.Logger.WriteLine(LOG_IDENT, $"Favorite game notifications started (check every {normalized.PollInterval.TotalMinutes:0} min)");
            }
        }

        public static void Start(FavoriteGameNotificationOptions options) => Configure(options);

        public static void Stop()
        {
            lock (Lock)
                StopLocked();
        }

        public static async Task StopAsync()
        {
            Task? loop;

            lock (Lock)
            {
                loop = _loopTask;
                StopLocked();
            }

            if (loop is null)
                return;

            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // Timeout or a faulted loop: stopping is best-effort.
            }
        }

        /// <summary>Check once right away instead of waiting for the next
        /// interval. No-op when disabled; baseline and cooldown rules
        /// still apply.</summary>
        public static async Task RefreshNowAsync()
        {
            FavoriteGameNotificationOptions options;
            CancellationToken token;

            lock (Lock)
            {
                if (!_options.Enabled || _loopCancellation is null)
                    return;

                options = _options;
                token = _loopCancellation.Token;
            }

            try
            {
                await PollOnceAsync(options, token);
            }
            catch (OperationCanceledException)
            {
                // Stopped mid-refresh.
            }
        }

        private static void StopLocked()
        {
            if (_loopCancellation is null)
                return;

            // Not disposed: the loop may still hold the token, and a
            // disposed source can make token registrations throw. The
            // source is small and garbage-collected with the loop.
            _loopCancellation.Cancel();
            _loopCancellation = null;
            _loopTask = null;

            App.Logger.WriteLine(LOG_IDENT, "Favorite game notifications stopped");
        }

        private static void WakeLocked()
        {
            // A fresh completion source per wait: a semaphore waiter
            // abandoned by Task.WhenAny would swallow the next wake.
            _wakeSignal?.TrySetResult();
        }

        private static async Task RunLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                FavoriteGameNotificationOptions options;

                lock (Lock)
                    options = _options;

                TimeSpan delay;

                try
                {
                    delay = await PollOnceAsync(options, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Favorite game notification check failed unexpectedly");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    delay = Backoff.RegisterFailure();
                }

                try
                {
                    TaskCompletionSource wakeSignal;

                    lock (Lock)
                    {
                        wakeSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _wakeSignal = wakeSignal;
                    }

                    // If the interval changed while polling, apply the
                    // new cadence to this wait (backoff delays are left
                    // alone: they are not the plain poll interval).
                    lock (Lock)
                    {
                        if (delay == options.PollInterval)
                            delay = _options.PollInterval;
                    }

                    var wait = Task.Delay(delay, cancellationToken);
                    await Task.WhenAny(wait, wakeSignal.Task);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private sealed class PendingNotification
        {
            public long PlaceId { get; init; }
            public string Title { get; init; } = string.Empty;
            public string Message { get; init; } = string.Empty;
        }

        private sealed class FavoriteEvent
        {
            public string Id { get; init; } = string.Empty;
            public string Title { get; init; } = string.Empty;
            public DateTimeOffset? StartUtc { get; init; }
            public DateTimeOffset? EndUtc { get; init; }
        }

        /// <summary>One check. Returns how long to wait before the next
        /// one (the poll interval, or a backoff delay after a failure).</summary>
        private static async Task<TimeSpan> PollOnceAsync(FavoriteGameNotificationOptions options, CancellationToken cancellationToken)
        {
            if (!options.Enabled)
                return options.PollInterval;

            if (!await PollGate.WaitAsync(0, cancellationToken))
                return options.PollInterval;

            try
            {
                return await PollLockedAsync(options, cancellationToken);
            }
            finally
            {
                PollGate.Release();
            }
        }

        private static async Task<TimeSpan> PollLockedAsync(FavoriteGameNotificationOptions options, CancellationToken cancellationToken)
        {
            List<FavoriteGame> favorites;

            try
            {
                favorites = App.Favorites.Favorites
                    .Where(x => x is not null && x.PlaceId > 0)
                    .GroupBy(x => x.PlaceId)
                    .Select(g => g.First())
                    .Take(MaxFavoritesPerPoll)
                    .ToList();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read favorite games");
                App.Logger.WriteException(LOG_IDENT, ex);
                return Backoff.RegisterFailure();
            }

            var state = NotificationStateStore.LoadFavoriteState();
            var now = DateTimeOffset.UtcNow;

            // Forget games that are no longer favorites; if one is
            // re-added later it baselines silently like any new favorite.
            var favoritePlaceIds = new HashSet<long>(favorites.Select(x => x.PlaceId));
            var staleKeys = state.Games.Keys
                .Where(k => !long.TryParse(k, out long id) || !favoritePlaceIds.Contains(id))
                .ToList();

            foreach (string key in staleKeys)
                state.Games.Remove(key);

            if (favorites.Count == 0)
            {
                NotificationStateStore.SaveFavoriteState(state);
                Backoff.Reset();
                return options.PollInterval;
            }

            // place -> universe, batched. A failed batch only skips its
            // own games this poll (their saved state is kept); a 429
            // stops the whole poll and backs off.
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
                        App.Logger.WriteLine(LOG_IDENT, "Rate limited resolving favorite places; backing off");
                        NotificationStateStore.SaveFavoriteState(state);
                        return Backoff.RegisterFailure(rateLimited: true, retryAfter: retryAfter);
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

            // Fall back to the universe id saved last time for places the
            // batch lookup could not resolve.
            foreach (var favorite in favorites)
            {
                if (!universeByPlaceId.ContainsKey(favorite.PlaceId)
                    && state.Games.TryGetValue(Key(favorite.PlaceId), out var saved)
                    && saved.UniverseId > 0)
                {
                    universeByPlaceId[favorite.PlaceId] = saved.UniverseId;
                }
            }

            // Universe details, batched: name, description, playing, and
            // the "updated" publish timestamp.
            var detailByUniverseId = new Dictionary<long, GameDetailResponse>();
            var universeIds = universeByPlaceId.Values.Distinct().ToList();

            foreach (var batch in universeIds.Chunk(BatchSize))
            {
                string ids = String.Join(",", batch);
                var (ok, response, status, retryAfter) = await NotificationHttp.TryGetJsonAsync<ApiArrayResponse<GameDetailResponse>>(
                    $"https://games.roblox.com/v1/games?universeIds={ids}", cancellationToken);

                if (!ok)
                {
                    if (status == HttpStatusCode.TooManyRequests)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Rate limited fetching favorite game details; backing off");
                        NotificationStateStore.SaveFavoriteState(state);
                        return Backoff.RegisterFailure(rateLimited: true, retryAfter: retryAfter);
                    }

                    App.Logger.WriteLine(LOG_IDENT, $"Game details lookup failed (HTTP {(int)status}); skipping a batch");
                    continue;
                }

                foreach (var detail in response?.Data ?? new List<GameDetailResponse>())
                {
                    if (detail is not null && detail.Id > 0)
                        detailByUniverseId[detail.Id] = detail;
                }
            }

            var pending = new List<PendingNotification>();
            var baselinedPlaceIds = new HashSet<long>();

            foreach (var favorite in favorites)
            {
                if (!universeByPlaceId.TryGetValue(favorite.PlaceId, out long universeId)
                    || !detailByUniverseId.TryGetValue(universeId, out var detail))
                {
                    continue;
                }

                string key = Key(favorite.PlaceId);
                string name = String.IsNullOrWhiteSpace(detail.Name)
                    ? (String.IsNullOrWhiteSpace(favorite.Name) ? $"Place {favorite.PlaceId}" : favorite.Name.Trim())
                    : detail.Name.Trim();
                string descriptionHash = NotificationStateStore.HashDescription(detail.Description);
                DateTimeOffset updatedUtc = ToUtc(detail.Updated);
                long playing = Math.Max(0, detail.Playing);

                if (!state.Games.TryGetValue(key, out var entry))
                {
                    // First sight of this favorite: baseline silently.
                    state.Games[key] = new FavoriteGameSeenState
                    {
                        UniverseId = universeId,
                        Name = NotificationText.Truncate(name, 200),
                        DescriptionHash = descriptionHash,
                        UpdatedUtc = updatedUtc,
                        Playing = playing
                    };
                    baselinedPlaceIds.Add(favorite.PlaceId);
                    continue;
                }

                bool updatedChanged = entry.UpdatedUtc is DateTimeOffset previousUpdated
                    && updatedUtc > previousUpdated + UpdatedEpsilon;
                bool nameChanged = !String.IsNullOrEmpty(entry.Name)
                    && !String.Equals(entry.Name, name, StringComparison.Ordinal);
                bool descriptionChanged = !String.IsNullOrEmpty(entry.DescriptionHash)
                    && !String.Equals(entry.DescriptionHash, descriptionHash, StringComparison.Ordinal);
                bool playingSpike = options.NotifyOnPlayingSpike
                    && entry.Playing > 0
                    && entry.Playing <= long.MaxValue / 2
                    && playing >= entry.Playing * 2
                    && playing - entry.Playing >= 500;

                bool onCooldown = entry.LastNotifiedUtc is DateTimeOffset lastNotified
                    && now - lastNotified < options.PerGameCooldown;

                if (!onCooldown && options.NotifyOnUpdate && (updatedChanged || nameChanged || descriptionChanged))
                {
                    pending.Add(new PendingNotification
                    {
                        PlaceId = favorite.PlaceId,
                        Title = Strings.Notifications_FavoriteGameUpdated_Title,
                        Message = String.Format(Strings.Notifications_FavoriteGameUpdated_Message, name)
                    });
                }
                else if (!onCooldown && playingSpike)
                {
                    pending.Add(new PendingNotification
                    {
                        PlaceId = favorite.PlaceId,
                        Title = Strings.Notifications_FavoriteGamePlayingSpike_Title,
                        Message = String.Format(
                            Strings.Notifications_FavoriteGamePlayingSpike_Message,
                            name,
                            playing.ToString("N0", CultureInfo.CurrentCulture))
                    });
                }

                // Record the new state whether or not we notified: a
                // change swallowed by the cooldown must not resurface
                // as stale news once the cooldown expires.
                entry.UniverseId = universeId;
                entry.Name = NotificationText.Truncate(name, 200);
                entry.DescriptionHash = descriptionHash;
                entry.UpdatedUtc = updatedUtc;
                entry.Playing = playing;
            }

            if (options.NotifyOnNewEvent)
            {
                var eventDelay = await CheckEventsAsync(options, favorites, universeByPlaceId, state, baselinedPlaceIds, pending, now, cancellationToken);

                if (eventDelay is TimeSpan backoff)
                {
                    // Rate limited mid-event-checks: keep whatever state
                    // and pending notifications we already have, save,
                    // and back off. Pending update notifications are
                    // still shown -- they were already determined.
                    ShowPending(options, pending, state, now);
                    NotificationStateStore.SaveFavoriteState(state);
                    return backoff;
                }
            }

            ShowPending(options, pending, state, now);
            NotificationStateStore.SaveFavoriteState(state);
            Backoff.Reset();
            return options.PollInterval;
        }

        /// <summary>
        /// Check a rotating slice of favorites for new virtual events.
        /// Returns a backoff delay when rate limited, otherwise null.
        /// Games whose events endpoint failed recently are skipped for a
        /// day; a game's first successful check baselines silently.
        /// </summary>
        private static async Task<TimeSpan?> CheckEventsAsync(
            FavoriteGameNotificationOptions options,
            List<FavoriteGame> favorites,
            Dictionary<long, long> universeByPlaceId,
            FavoriteGameNotificationState state,
            HashSet<long> baselinedPlaceIds,
            List<PendingNotification> pending,
            DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            // Oldest-checked first, so a long favorites list rotates
            // through the per-poll cap instead of starving its tail.
            // Games paused after an events failure are filtered out
            // before the cap: they used to occupy the front slots
            // (their LastEventCheckUtc never advances) and starve
            // every game behind them for a day.
            var candidates = favorites
                .Where(f => universeByPlaceId.ContainsKey(f.PlaceId) && state.Games.ContainsKey(Key(f.PlaceId)))
                .Where(f => state.Games[Key(f.PlaceId)].EventCheckFailedUtc is not DateTimeOffset failedAt
                    || now - failedAt >= EventFailurePause)
                .OrderBy(f => state.Games[Key(f.PlaceId)].LastEventCheckUtc ?? DateTimeOffset.MinValue)
                .Take(MaxEventChecksPerPoll)
                .ToList();

            bool first = true;

            foreach (var favorite in candidates)
            {
                var entry = state.Games[Key(favorite.PlaceId)];

                if (entry.EventCheckFailedUtc is DateTimeOffset failedAt && now - failedAt < EventFailurePause)
                    continue;

                if (!first)
                    await Task.Delay(EventCheckGap, cancellationToken);

                first = false;
                long universeId = universeByPlaceId[favorite.PlaceId];

                var (ok, document, status, retryAfter) = await NotificationHttp.TryGetJsonAsync<JsonElement>(
                    $"https://apis.roblox.com/virtual-events/v1/universes/{universeId}/virtual-events", cancellationToken);

                if (!ok)
                {
                    if (status == HttpStatusCode.TooManyRequests)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Rate limited checking favorite game events; backing off");
                        return Backoff.RegisterFailure(rateLimited: true, retryAfter: retryAfter);
                    }

                    // The events listing is public but undocumented and
                    // not every universe has one; a failure here must
                    // not affect update detection. Pause this game's
                    // event checks for a day and move on.
                    entry.EventCheckFailedUtc = now;
                    App.Logger.WriteLine(LOG_IDENT, $"Events lookup failed for place {favorite.PlaceId} (HTTP {(int)status}); pausing its event checks for a day");
                    continue;
                }

                entry.EventCheckFailedUtc = null;
                entry.LastEventCheckUtc = now;

                var events = ParseEvents(document);
                bool firstEventCheck = entry.KnownEventIds is null;
                var known = new HashSet<string>(entry.KnownEventIds ?? new List<string>(), StringComparer.Ordinal);

                var newEvents = events
                    .Where(e => !known.Contains(e.Id))
                    // Only announce events that are upcoming or still
                    // running; a newly listed past event is history.
                    .Where(e => e.EndUtc is null || e.EndUtc > now)
                    .OrderBy(e => e.StartUtc ?? DateTimeOffset.MaxValue)
                    .ToList();

                // Remember every event we have seen (including past
                // ones), newest first, capped.
                entry.KnownEventIds = events
                    .OrderByDescending(e => e.StartUtc ?? DateTimeOffset.MinValue)
                    .Select(e => e.Id)
                    .Concat(known)
                    .Distinct(StringComparer.Ordinal)
                    .Take(MaxKnownEventIds)
                    .ToList();

                if (firstEventCheck || baselinedPlaceIds.Contains(favorite.PlaceId) || newEvents.Count == 0)
                    continue;

                bool onCooldown = entry.LastNotifiedUtc is DateTimeOffset lastNotified
                    && now - lastNotified < options.PerGameCooldown;

                if (onCooldown)
                    continue;

                var next = newEvents[0];
                string gameName = String.IsNullOrWhiteSpace(entry.Name) ? $"Place {favorite.PlaceId}" : entry.Name;
                string eventTitle = String.IsNullOrWhiteSpace(next.Title)
                    ? Strings.Notifications_FavoriteGameEvent_UntitledEvent
                    : next.Title.Trim();
                string startText = next.StartUtc is DateTimeOffset start
                    ? start.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
                    : string.Empty;

                pending.Add(new PendingNotification
                {
                    PlaceId = favorite.PlaceId,
                    Title = Strings.Notifications_FavoriteGameEvent_Title,
                    Message = String.IsNullOrEmpty(startText)
                        ? String.Format(Strings.Notifications_FavoriteGameEvent_Message, gameName, eventTitle)
                        : String.Format(Strings.Notifications_FavoriteGameEvent_MessageWithStart, gameName, eventTitle, startText)
                });
            }

            return null;
        }

        /// <summary>
        /// Tolerant parse of the virtual-events listing. The endpoint is
        /// undocumented, so accept the shapes it is known to take (a bare
        /// array, or an object wrapping one under "data") and read fields
        /// defensively; anything unrecognisable yields no events rather
        /// than an exception.
        /// </summary>
        private static List<FavoriteEvent> ParseEvents(JsonElement document)
        {
            var events = new List<FavoriteEvent>();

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

                string id = ReadId(item);

                if (String.IsNullOrEmpty(id))
                    continue;

                string title = ReadString(item, "title") ?? ReadString(item, "name") ?? string.Empty;
                DateTimeOffset? start = null;
                DateTimeOffset? end = null;

                if (item.TryGetProperty("eventTime", out var eventTime) && eventTime.ValueKind == JsonValueKind.Object)
                {
                    start = ReadDate(eventTime, "startUtc") ?? ReadDate(eventTime, "startTime");
                    end = ReadDate(eventTime, "endUtc") ?? ReadDate(eventTime, "endTime");
                }

                start ??= ReadDate(item, "startUtc") ?? ReadDate(item, "startTime") ?? ReadDate(item, "startDate");
                end ??= ReadDate(item, "endUtc") ?? ReadDate(item, "endTime") ?? ReadDate(item, "endDate");

                events.Add(new FavoriteEvent
                {
                    Id = NotificationText.Truncate(id, 64),
                    Title = NotificationText.Truncate(title, 200),
                    StartUtc = start,
                    EndUtc = end
                });

                if (events.Count >= 200)
                    break;
            }

            return events;
        }

        private static string ReadId(JsonElement item)
        {
            foreach (string property in new[] { "id", "eventId", "virtualEventId" })
            {
                if (!item.TryGetProperty(property, out var value))
                    continue;

                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long numeric) && numeric > 0)
                    return numeric.ToString(CultureInfo.InvariantCulture);

                if (value.ValueKind == JsonValueKind.String && value.GetString() is string text && !String.IsNullOrWhiteSpace(text))
                    return text.Trim();
            }

            return string.Empty;
        }

        private static string? ReadString(JsonElement item, string property)
            => item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        private static DateTimeOffset? ReadDate(JsonElement item, string property)
        {
            string? text = ReadString(item, property);

            if (String.IsNullOrWhiteSpace(text))
                return null;

            return DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed)
                ? parsed
                : null;
        }

        private static void ShowPending(
            FavoriteGameNotificationOptions options,
            List<PendingNotification> pending,
            FavoriteGameNotificationState state,
            DateTimeOffset now)
        {
            if (pending.Count == 0)
                return;

            if (pending.Count > options.MaxNotificationsPerPoll)
            {
                int gameCount = pending.Select(x => x.PlaceId).Distinct().Count();

                ShowBalloon(
                    Strings.Notifications_FavoriteGame_SummaryTitle,
                    String.Format(Strings.Notifications_FavoriteGame_SummaryMessage, gameCount));
            }
            else
            {
                foreach (var notification in pending)
                    ShowBalloon(notification.Title, notification.Message);
            }

            // Every game in the batch counts as notified for cooldown
            // purposes, including ones folded into the summary.
            foreach (long placeId in pending.Select(x => x.PlaceId).Distinct())
            {
                if (state.Games.TryGetValue(Key(placeId), out var entry))
                    entry.LastNotifiedUtc = now;
            }
        }

        private static string Key(long placeId) => placeId.ToString(CultureInfo.InvariantCulture);

        private static DateTimeOffset ToUtc(DateTime value)
        {
            // GameDetailResponse.Updated comes from an ISO-8601 "Z"
            // timestamp, which System.Text.Json parses as Kind=Utc;
            // treat an unspecified kind as UTC too rather than local.
            return value.Kind switch
            {
                DateTimeKind.Utc => new DateTimeOffset(value, TimeSpan.Zero),
                DateTimeKind.Local => new DateTimeOffset(value).ToUniversalTime(),
                _ => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc), TimeSpan.Zero)
            };
        }

        private static void ShowBalloon(string title, string message)
        {
            try
            {
                // Existing balloon path; Windows surfaces it as a toast.
                Frontend.ShowBalloonTip(
                    NotificationText.Truncate(title, NotificationText.MaxTitleLength),
                    NotificationText.Truncate(message, NotificationText.MaxMessageLength),
                    System.Windows.Forms.ToolTipIcon.Info);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to show a favorite game notification");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }
    }
}
