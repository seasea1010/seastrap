using Seastrap.Integrations;

namespace Seastrap.Utility
{
    /// <summary>
    /// Friend co-play time (item 56), as far as the available data allows.
    /// The player log says nothing about who else is in the server, so
    /// while the user is in a game this polls the same friends/presence
    /// APIs the friend notifications use and credits friends whose
    /// presence reports the exact server (job id) the user is in.
    ///
    /// Honest limits, also stated on the statistics page: recording only
    /// starts with this build, it needs a stored Tide account and activity
    /// tracking, and time is credited in poll-interval chunks, so short
    /// overlaps can be missed and boundaries are approximate.
    /// </summary>
    public class CoPlayTracker : IDisposable
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(3);

        private readonly ActivityWatcher _activityWatcher;

        private readonly CancellationTokenSource _cancellation = new();

        private Task? _pollTask;

        // friends already credited in the current game session, so their
        // session count only goes up once per game session
        private readonly HashSet<long> _seenThisSession = new();

        private DateTime? _lastPollAt;

        public CoPlayTracker(ActivityWatcher activityWatcher)
        {
            _activityWatcher = activityWatcher;
            _activityWatcher.OnGameJoin += OnGameJoin;
            _activityWatcher.OnGameLeave += OnGameLeave;
        }

        private void OnGameJoin(object? sender, EventArgs e)
        {
            lock (_seenThisSession)
                _seenThisSession.Clear();

            _lastPollAt = null;

            if (_pollTask is null || _pollTask.IsCompleted)
                _pollTask = Task.Run(PollLoopAsync);
        }

        private void OnGameLeave(object? sender, EventArgs e)
        {
            // one last credit for the partial interval since the last poll
            // would need a presence answer from after leaving, which no
            // longer describes the session; skip it rather than guess
            _lastPollAt = null;
        }

        private async Task PollLoopAsync()
        {
            const string LOG_IDENT = "CoPlayTracker::PollLoopAsync";

            try
            {
                while (!_cancellation.IsCancellationRequested)
                {
                    await Task.Delay(PollInterval, _cancellation.Token);

                    if (!_activityWatcher.InGame || _activityWatcher.Data.PlaceId == 0)
                    {
                        _lastPollAt = null;
                        continue;
                    }

                    string jobId = _activityWatcher.Data.JobId;
                    long placeId = _activityWatcher.Data.PlaceId;

                    if (String.IsNullOrEmpty(jobId))
                        continue;

                    var (status, friends) = await FriendsService.GetInGameFriendsAsync();

                    if (status == FriendsLoadStatus.NoAccount || status == FriendsLoadStatus.InvalidCookie)
                    {
                        // no usable account: co-play cannot be observed,
                        // stop polling instead of asking every interval
                        App.Logger.WriteLine(LOG_IDENT, $"Co-play tracking stopped ({status})");
                        return;
                    }

                    if (status != FriendsLoadStatus.Success)
                    {
                        _lastPollAt = null;
                        continue;
                    }

                    // the user may have left or teleported while the
                    // request was in flight; only credit the server that
                    // is still current
                    if (!_activityWatcher.InGame || _activityWatcher.Data.JobId != jobId)
                    {
                        _lastPollAt = null;
                        continue;
                    }

                    var now = DateTime.Now;
                    var credit = _lastPollAt is DateTime last
                        ? now - last
                        : PollInterval;

                    // never credit more than one interval plus slack, e.g.
                    // after the PC slept through several polls
                    if (credit > PollInterval + TimeSpan.FromMinutes(1))
                        credit = PollInterval;

                    _lastPollAt = now;

                    foreach (var friend in friends)
                    {
                        bool sameServer = !String.IsNullOrEmpty(friend.GameInstanceId)
                            && String.Equals(friend.GameInstanceId, jobId, StringComparison.OrdinalIgnoreCase);

                        if (!sameServer || friend.PlaceId != placeId)
                            continue;

                        bool newSession;

                        lock (_seenThisSession)
                            newSession = _seenThisSession.Add(friend.UserId);

                        StatisticsRecorder.RecordCoPlay(friend.UserId, friend.FriendDisplayName, credit, newSession);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // watcher shutting down
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Co-play polling failed, stopping");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public void Dispose()
        {
            _activityWatcher.OnGameJoin -= OnGameJoin;
            _activityWatcher.OnGameLeave -= OnGameLeave;
            _cancellation.Cancel();
            _cancellation.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
