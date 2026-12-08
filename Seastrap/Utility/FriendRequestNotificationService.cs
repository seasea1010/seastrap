namespace Seastrap.Utility
{
    /// <summary>
    /// Opt-in "new friend request" notifications (item 28). Polls the
    /// active account's incoming friend requests every few minutes while
    /// an interactive Tide process is alive (same lifecycle as
    /// FriendNotificationService) and shows a balloon for senders that
    /// were not in the persisted baseline.
    ///
    /// Spam guards: the first successful poll per account only records
    /// the baseline (persisted in AccountExtras.json, so restarts do not
    /// re-announce long-pending requests); a poll with many new senders
    /// collapses into one summary; failures back off, and a rejected
    /// cookie waits at least 15 minutes.
    /// </summary>
    internal static class FriendRequestNotificationService
    {
        private const string LOG_IDENT = "FriendRequestNotificationService";
        private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(5);

        private static readonly object Lock = new();
        private static readonly SemaphoreSlim PollGate = new(1, 1);
        private static readonly NotificationBackoff Backoff = new();
        private static CancellationTokenSource? _loopCancellation;
        private static Task? _loopTask;
        private static bool _enabled;

        public static void Configure(bool enabled)
        {
            lock (Lock)
            {
                _enabled = enabled;

                if (!enabled)
                {
                    StopLocked();
                    return;
                }

                if (_loopTask is { IsCompleted: false })
                    return;

                Backoff.Reset();
                _loopCancellation = new CancellationTokenSource();
                var token = _loopCancellation.Token;
                _loopTask = Task.Run(() => RunLoopAsync(token), CancellationToken.None);
                App.Logger.WriteLine(LOG_IDENT, "Friend request notifications started");
            }
        }

        public static void Stop()
        {
            lock (Lock)
                StopLocked();
        }

        private static void StopLocked()
        {
            if (_loopCancellation is null)
                return;

            // not disposed: the loop may still hold the token
            _loopCancellation.Cancel();
            _loopCancellation = null;
            _loopTask = null;
            App.Logger.WriteLine(LOG_IDENT, "Friend request notifications stopped");
        }

        private static async Task RunLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TimeSpan delay;

                try
                {
                    delay = await PollOnceAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Friend request poll failed unexpectedly");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    delay = Backoff.RegisterFailure();
                }

                try
                {
                    await Task.Delay(delay, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private static async Task<TimeSpan> PollOnceAsync(CancellationToken cancellationToken)
        {
            lock (Lock)
            {
                if (!_enabled)
                    return PollInterval;
            }

            if (!await PollGate.WaitAsync(0, cancellationToken))
                return PollInterval;

            try
            {
                StoredAccount? account;
                try
                {
                    account = App.Accounts.ActiveAccount;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to read the active account");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return PollInterval;
                }

                if (account is null)
                    return PollInterval;

                List<FriendRequestInfo>? requests;

                try
                {
                    requests = await AccountSecurityService.GetFriendRequestsAsync(account);
                }
                catch (Exception ex)
                {
                    // decrypt failure etc.: do not retry a bad credential
                    // every poll
                    App.Logger.WriteLine(LOG_IDENT, "Friend request load failed; backing off");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return Backoff.RegisterFailure(minimum: TimeSpan.FromMinutes(15));
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (requests is null)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Friend request load returned no data; backing off");
                    return Backoff.RegisterFailure();
                }

                // account changed mid-poll: these belong to the old one
                if ((App.Accounts.ActiveAccount?.UserId ?? 0) != account.UserId)
                    return TimeSpan.FromSeconds(15);

                Backoff.Reset();

                var extras = AccountExtrasManager.Shared;
                var seen = extras.GetSeenFriendRequestSenders(account.UserId);
                var currentIds = requests.Select(x => x.SenderId).ToList();

                if (seen is null)
                {
                    extras.SetSeenFriendRequestSenders(account.UserId, currentIds);
                    App.Logger.WriteLine(LOG_IDENT, $"Baseline established: {currentIds.Count} pending friend request(s)");
                    return PollInterval;
                }

                var seenSet = new HashSet<long>(seen);
                var fresh = requests.Where(x => !seenSet.Contains(x.SenderId)).ToList();

                // always persist the current set: accepted/declined
                // requests drop out, so a later re-request notifies again
                extras.SetSeenFriendRequestSenders(account.UserId, currentIds);

                if (fresh.Count == 0)
                    return PollInterval;

                if (fresh.Count > 3)
                {
                    string names = String.Join(", ", fresh.Select(DisplayName));
                    ShowBalloon(
                        Strings.Notifications_FriendRequest_Title,
                        String.Format(Strings.Notifications_FriendRequest_SummaryMessage, fresh.Count, names));
                }
                else
                {
                    foreach (var request in fresh)
                    {
                        ShowBalloon(
                            Strings.Notifications_FriendRequest_Title,
                            String.Format(Strings.Notifications_FriendRequest_Message, DisplayName(request)));
                    }
                }

                return PollInterval;
            }
            finally
            {
                PollGate.Release();
            }
        }

        private static string DisplayName(FriendRequestInfo request)
        {
            string name = request.SenderDisplayName;
            return String.IsNullOrWhiteSpace(name)
                ? String.Format(Strings.Menu_Games_Friends_UnknownUser, request.SenderId)
                : name.Trim();
        }

        private static void ShowBalloon(string title, string message)
        {
            try
            {
                Frontend.ShowBalloonTip(
                    NotificationText.Truncate(title, NotificationText.MaxTitleLength),
                    NotificationText.Truncate(message, NotificationText.MaxMessageLength),
                    System.Windows.Forms.ToolTipIcon.Info);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to show a friend request notification");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }
    }
}
