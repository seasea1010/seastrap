namespace Seastrap.Utility
{
    /// <summary>
    /// Settings snapshot for <see cref="FriendNotificationService"/>.
    /// The coordinator builds this from the user's settings and hands it
    /// to Configure/Start whenever the settings change; the service
    /// itself never reads Settings directly, so it stays usable (and
    /// testable) without the settings store.
    /// </summary>
    internal sealed class FriendNotificationOptions
    {
        public bool Enabled { get; init; }

        /// <summary>Presence poll interval. Clamped to 2-15 minutes:
        /// presence is not worth hammering Roblox for, and a friend
        /// starting a game is not a seconds-critical event.</summary>
        public TimeSpan PollInterval { get; init; } = TimeSpan.FromMinutes(3);

        /// <summary>Also notify when a friend who is already in a game
        /// switches to a different game. Off by default: hopping between
        /// games would otherwise notify repeatedly.</summary>
        public bool NotifyOnGameChange { get; init; }

        /// <summary>Minimum time between notifications about the same
        /// friend, so leaving and rejoining does not spam.</summary>
        public TimeSpan PerFriendCooldown { get; init; } = TimeSpan.FromMinutes(30);

        /// <summary>Most individual balloons per poll; anything beyond
        /// this collapses into one summary balloon.</summary>
        public int MaxNotificationsPerPoll { get; init; } = 3;

        internal FriendNotificationOptions Normalized() => new()
        {
            Enabled = Enabled,
            PollInterval = PollInterval < TimeSpan.FromMinutes(2)
                ? TimeSpan.FromMinutes(2)
                : PollInterval > TimeSpan.FromMinutes(15)
                    ? TimeSpan.FromMinutes(15)
                    : PollInterval,
            NotifyOnGameChange = NotifyOnGameChange,
            PerFriendCooldown = PerFriendCooldown < TimeSpan.FromMinutes(5)
                ? TimeSpan.FromMinutes(5)
                : PerFriendCooldown > TimeSpan.FromHours(6)
                    ? TimeSpan.FromHours(6)
                    : PerFriendCooldown,
            MaxNotificationsPerPoll = Math.Clamp(MaxNotificationsPerPoll, 1, 5)
        };
    }

    /// <summary>
    /// Opt-in "a friend started playing" notifications.
    ///
    /// Polls the active account's in-game friends (through
    /// FriendsService, which owns the cookie handling: the cookie is
    /// decrypted in memory, sent only to Roblox endpoints in a header,
    /// and never logged) and shows a Windows balloon -- which Windows
    /// surfaces as a toast -- when a friend transitions into a game.
    ///
    /// Spam guards, in order of importance:
    /// - the first successful poll after start, re-enable, or an active
    ///   account change only establishes a baseline and notifies nobody,
    ///   so there is never a startup burst;
    /// - only transitions into a game notify (game switches only when
    ///   NotifyOnGameChange is on);
    /// - a per-friend cooldown covers leave/rejoin flapping;
    /// - a poll with many transitions collapses into one summary balloon;
    /// - failures back off exponentially (a rejected cookie waits at
    ///   least 15 minutes between attempts instead of retrying a bad
    ///   credential every poll).
    ///
    /// Lifecycle: Configure() with Enabled=false, or Stop(), cancels the
    /// poll loop cleanly; Configure() while running just swaps the
    /// options. RefreshNowAsync() runs one poll immediately (still
    /// baseline/cooldown aware) when the service is enabled.
    /// </summary>
    internal static class FriendNotificationService
    {
        private const string LOG_IDENT = "FriendNotificationService";

        private static readonly object Lock = new();
        private static readonly SemaphoreSlim PollGate = new(1, 1);
        private static TaskCompletionSource? _wakeSignal;
        private static readonly NotificationBackoff Backoff = new();

        private static FriendNotificationOptions _options = new();
        private static CancellationTokenSource? _loopCancellation;
        private static Task? _loopTask;

        // Baseline of who was in a game at the last successful poll, and
        // which account that baseline belongs to. Guarded by PollGate
        // (only touched inside a poll) except for the reset in Stop,
        // which is safe because a cancelled poll discards its result.
        private static long? _baselineAccountId;
        private static Dictionary<long, long> _inGameByUserId = new(); // userId -> placeId
        private static readonly Dictionary<long, DateTimeOffset> LastNotifiedByUserId = new();

        public static bool IsRunning
        {
            get { lock (Lock) return _loopTask is { IsCompleted: false }; }
        }

        /// <summary>Apply a settings snapshot: starts polling when
        /// enabled, stops when disabled, updates options in place when
        /// already running.</summary>
        public static void Configure(FriendNotificationOptions options)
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
                    // Already running: pick up the new options. Wake the
                    // loop when the interval changed so the new cadence
                    // applies now instead of after the old wait; the
                    // baseline already exists, so this cannot burst.
                    if (intervalChanged)
                        WakeLocked();

                    return;
                }

                _baselineAccountId = null;
                _inGameByUserId = new Dictionary<long, long>();
                Backoff.Reset();

                _loopCancellation = new CancellationTokenSource();
                var token = _loopCancellation.Token;
                _loopTask = Task.Run(() => RunLoopAsync(token), CancellationToken.None);

                App.Logger.WriteLine(LOG_IDENT, $"Friend notifications started (poll every {normalized.PollInterval.TotalMinutes:0} min)");
            }
        }

        public static void Start(FriendNotificationOptions options) => Configure(options);

        /// <summary>Stop polling. Non-blocking; use StopAsync to also
        /// wait for the loop to wind down (e.g. on app exit).</summary>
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
                // A poll in flight finishes its current request (bounded
                // by FriendsService timeouts) but discards the result;
                // never block shutdown for long on it.
                await loop.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // Timeout or a faulted loop: stopping is best-effort.
            }
        }

        /// <summary>Run one poll right away instead of waiting for the
        /// next interval. No-op when disabled. Baseline and cooldown
        /// rules still apply, so this cannot produce a burst.</summary>
        public static async Task RefreshNowAsync()
        {
            FriendNotificationOptions options;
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
            _baselineAccountId = null;
            _inGameByUserId = new Dictionary<long, long>();

            App.Logger.WriteLine(LOG_IDENT, "Friend notifications stopped");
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
                FriendNotificationOptions options;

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
                    App.Logger.WriteLine(LOG_IDENT, "Friend notification poll failed unexpectedly");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    delay = Backoff.RegisterFailure();
                }

                try
                {
                    // Wait for the next poll, an early wake (interval
                    // change), or shutdown, whichever comes first.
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

        /// <summary>One poll. Returns how long to wait before the next
        /// one (the poll interval, or a backoff delay after a failure).</summary>
        private static async Task<TimeSpan> PollOnceAsync(FriendNotificationOptions options, CancellationToken cancellationToken)
        {
            if (!options.Enabled)
                return options.PollInterval;

            // Serialize loop polls and manual refreshes; if a poll is
            // already running, a second one would only duplicate work.
            if (!await PollGate.WaitAsync(0, cancellationToken))
                return options.PollInterval;

            try
            {
                long accountId = GetActiveAccountId();

                if (accountId <= 0)
                {
                    // No account yet: check again next interval. This is
                    // not a failure, so no backoff escalation.
                    _baselineAccountId = null;
                    _inGameByUserId = new Dictionary<long, long>();
                    return options.PollInterval;
                }

                var (status, friends) = await FriendsService.GetInGameFriendsAsync();

                // Stopped (or restarted) while the request was in flight:
                // discard rather than notify from a stale loop.
                cancellationToken.ThrowIfCancellationRequested();

                // The active account changed mid-poll: these results
                // belong to the previous account's friend list. Discard
                // and re-baseline for the new account on a prompt retry.
                if (GetActiveAccountId() != accountId)
                {
                    _baselineAccountId = null;
                    _inGameByUserId = new Dictionary<long, long>();
                    App.Logger.WriteLine(LOG_IDENT, "Active account changed during poll; re-baselining");
                    return TimeSpan.FromSeconds(15);
                }

                switch (status)
                {
                    case FriendsLoadStatus.Success:
                        Backoff.Reset();
                        NotifyTransitions(options, accountId, friends);
                        return options.PollInterval;

                    case FriendsLoadStatus.NoAccount:
                        _baselineAccountId = null;
                        _inGameByUserId = new Dictionary<long, long>();
                        return options.PollInterval;

                    case FriendsLoadStatus.InvalidCookie:
                        // Retrying a rejected credential every few minutes
                        // helps nobody; wait at least 15 minutes. The user
                        // fixes this by re-adding the account, after which
                        // the account-change reset re-baselines anyway.
                        App.Logger.WriteLine(LOG_IDENT, "Active account cookie was rejected; backing off");
                        return Backoff.RegisterFailure(minimum: TimeSpan.FromMinutes(15));

                    default:
                        // Includes HTTP 429: FriendsService does not
                        // surface the status code, so every error backs
                        // off exponentially (1, 2, 4, ... up to 30 min),
                        // which covers rate limiting politely.
                        App.Logger.WriteLine(LOG_IDENT, "Friend presence poll failed; backing off");
                        return Backoff.RegisterFailure();
                }
            }
            finally
            {
                PollGate.Release();
            }
        }

        private static long GetActiveAccountId()
        {
            try
            {
                return App.Accounts.ActiveAccount?.UserId ?? 0;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the active account");
                App.Logger.WriteException(LOG_IDENT, ex);
                return 0;
            }
        }

        private static void NotifyTransitions(FriendNotificationOptions options, long accountId, List<InGameFriend> friends)
        {
            var current = new Dictionary<long, InGameFriend>();

            foreach (var friend in friends)
            {
                if (friend is not null && friend.UserId > 0)
                    current[friend.UserId] = friend;
            }

            if (_baselineAccountId != accountId)
            {
                // First successful poll for this account (startup,
                // re-enable, account switch): record who is already
                // playing and notify nobody.
                _baselineAccountId = accountId;
                _inGameByUserId = current.ToDictionary(x => x.Key, x => x.Value.PlaceId);
                App.Logger.WriteLine(LOG_IDENT, $"Baseline established: {current.Count} friend(s) already in a game");
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var started = new List<InGameFriend>();
            var changedGame = new List<InGameFriend>();

            foreach (var friend in current.Values)
            {
                if (!_inGameByUserId.TryGetValue(friend.UserId, out long previousPlaceId))
                    started.Add(friend);
                else if (options.NotifyOnGameChange && previousPlaceId != friend.PlaceId)
                    changedGame.Add(friend);
            }

            _inGameByUserId = current.ToDictionary(x => x.Key, x => x.Value.PlaceId);

            // Per-friend cooldown: a friend who was just announced and
            // rejoins (or hops games) stays quiet until it expires. The
            // baseline above still updates, so no stale announcement is
            // queued for later.
            started = started.Where(f => !IsOnCooldown(f.UserId, options, now)).ToList();
            changedGame = changedGame.Where(f => !IsOnCooldown(f.UserId, options, now)).ToList();

            PruneCooldowns(options, now);

            if (started.Count == 0 && changedGame.Count == 0)
                return;

            started.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(DisplayName(a), DisplayName(b)));
            changedGame.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(DisplayName(a), DisplayName(b)));

            int budget = options.MaxNotificationsPerPoll;

            if (started.Count > budget)
            {
                // Many friends started at once (e.g. after a long sleep
                // the machine woke to a busy friend list): one summary
                // balloon instead of a stack of them.
                // summary keeps the per-friend game detail too, so a
                // collapsed balloon still says who joined which game
                string names = String.Join(", ", started.Select(f => $"{DisplayName(f)} ({GameName(f)})"));
                ShowBalloon(
                    Strings.Notifications_FriendStartedPlaying_Title,
                    String.Format(Strings.Notifications_FriendStartedPlaying_SummaryMessage, started.Count, names));

                foreach (var friend in started)
                    LastNotifiedByUserId[friend.UserId] = now;

                budget = 0;
            }
            else
            {
                foreach (var friend in started)
                {
                    ShowBalloon(
                        Strings.Notifications_FriendStartedPlaying_Title,
                        String.Format(Strings.Notifications_FriendStartedPlaying_Message, DisplayName(friend), GameName(friend)));
                    LastNotifiedByUserId[friend.UserId] = now;
                    budget--;
                }
            }

            foreach (var friend in changedGame)
            {
                if (budget <= 0)
                    break;

                ShowBalloon(
                    Strings.Notifications_FriendChangedGame_Title,
                    String.Format(Strings.Notifications_FriendChangedGame_Message, DisplayName(friend), GameName(friend)));
                LastNotifiedByUserId[friend.UserId] = now;
                budget--;
            }
        }

        private static bool IsOnCooldown(long userId, FriendNotificationOptions options, DateTimeOffset now)
            => LastNotifiedByUserId.TryGetValue(userId, out var last) && now - last < options.PerFriendCooldown;

        private static void PruneCooldowns(FriendNotificationOptions options, DateTimeOffset now)
        {
            var expired = LastNotifiedByUserId
                .Where(x => now - x.Value > options.PerFriendCooldown * 4)
                .Select(x => x.Key)
                .ToList();

            foreach (long userId in expired)
                LastNotifiedByUserId.Remove(userId);
        }

        private static string DisplayName(InGameFriend friend)
        {
            string name = friend.FriendDisplayName;
            return String.IsNullOrWhiteSpace(name)
                ? Strings.Notifications_FriendStartedPlaying_UnknownFriend
                : name.Trim();
        }

        private static string GameName(InGameFriend friend)
            => String.IsNullOrWhiteSpace(friend.GameName) ? $"Place {friend.PlaceId}" : friend.GameName.Trim();

        private static void ShowBalloon(string title, string message)
        {
            try
            {
                // The existing balloon path: Windows shows this as a
                // toast notification from Tide's tray icon. A native
                // WinRT toast would need a packaged app identity or an
                // extra dependency, neither of which Tide has.
                Frontend.ShowBalloonTip(
                    NotificationText.Truncate(title, NotificationText.MaxTitleLength),
                    NotificationText.Truncate(message, NotificationText.MaxMessageLength),
                    System.Windows.Forms.ToolTipIcon.Info);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to show a friend notification");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }
    }
}
