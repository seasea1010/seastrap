namespace Seastrap.Utility
{
    internal sealed class SocialNotificationOptions
    {
        public bool FriendProfileChangesEnabled { get; init; }
        public bool GroupNewsEnabled { get; init; }
        public TimeSpan PollInterval { get; init; } = TimeSpan.FromMinutes(30);

        public bool AnyEnabled => FriendProfileChangesEnabled || GroupNewsEnabled;

        internal SocialNotificationOptions Normalized() => new()
        {
            FriendProfileChangesEnabled = FriendProfileChangesEnabled,
            GroupNewsEnabled = GroupNewsEnabled,
            PollInterval = PollInterval < TimeSpan.FromMinutes(15)
                ? TimeSpan.FromMinutes(15)
                : PollInterval > TimeSpan.FromHours(4) ? TimeSpan.FromHours(4) : PollInterval
        };
    }

    /// <summary>
    /// Opt-in friend-profile-change and group-news (group shout)
    /// notifications. Both default off and only poll while enabled.
    ///
    /// - Friend profiles: the authenticated friends list (cookie in a
    ///   header to Roblox only, same handling as FriendsService) gives
    ///   username/display name; a change against the persisted baseline
    ///   notifies. New/removed friends only update the baseline.
    /// - Group news: the account's groups (public endpoint, no cookie),
    ///   then each group's shout (public). At most 25 groups per poll,
    ///   rotating, with a gap between requests.
    ///
    /// The first successful check of each kind only baselines (persisted
    /// under Paths.Base), so enabling never announces history. At most
    /// 3 balloons per poll, extras collapse into a summary. Failures
    /// (including HTTP 429) back off exponentially via
    /// <see cref="NotificationBackoff"/>.
    /// </summary>
    internal static class SocialNotificationService
    {
        private const string LOG_IDENT = "SocialNotificationService";
        private const int MaxGroupsPerPoll = 25;
        private const int MaxFriendsTracked = 500;
        private const int MaxBalloonsPerPoll = 3;
        private static readonly TimeSpan GroupRequestGap = TimeSpan.FromMilliseconds(250);

        private static readonly object Lock = new();
        private static readonly SemaphoreSlim PollGate = new(1, 1);
        private static readonly NotificationBackoff Backoff = new();
        private static SocialNotificationOptions _options = new();
        private static CancellationTokenSource? _loopCancellation;
        private static Task? _loopTask;
        private static int _groupRotation;

        // set when a kind transitions disabled -> enabled while the
        // loop keeps running for the other kind: its persisted
        // baseline is stale by however long it was off, and diffing
        // against it would announce every change from that period
        private static bool _resetFriendBaseline;
        private static bool _resetGroupBaseline;

        // the first Configure after launch is not a re-enable: the
        // persisted baseline is exactly what prevents a startup burst
        private static bool _configuredOnce;

        private sealed class FriendSeen
        {
            public string Name { get; set; } = string.Empty;
            public string DisplayName { get; set; } = string.Empty;
        }

        private sealed class GroupSeen
        {
            public string Name { get; set; } = string.Empty;
            public string ShoutHash { get; set; } = string.Empty;
        }

        private sealed class SeenState
        {
            public long AccountId { get; set; }
            // null = not baselined yet for that kind
            public Dictionary<string, FriendSeen>? Friends { get; set; }
            public Dictionary<string, GroupSeen>? Groups { get; set; }
        }

        private static string StatePath => Path.Combine(Paths.Base, "social-notifications.json");

        public static void Configure(SocialNotificationOptions options)
        {
            var normalized = options.Normalized();
            lock (Lock)
            {
                if (_configuredOnce
                    && !_options.FriendProfileChangesEnabled && normalized.FriendProfileChangesEnabled)
                    _resetFriendBaseline = true;

                if (_configuredOnce
                    && !_options.GroupNewsEnabled && normalized.GroupNewsEnabled)
                    _resetGroupBaseline = true;

                _configuredOnce = true;
                _options = normalized;
                if (!normalized.AnyEnabled)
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
                App.Logger.WriteLine(LOG_IDENT, "Social notifications started");
            }
        }

        public static void Stop()
        {
            lock (Lock)
                StopLocked();
        }

        private static void StopLocked()
        {
            _loopCancellation?.Cancel();
            _loopCancellation = null;
            _loopTask = null;
        }

        private static async Task RunLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                SocialNotificationOptions options;
                lock (Lock)
                    options = _options;

                TimeSpan delay;
                try
                {
                    delay = await PollOnceAsync(options, cancellationToken);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Social notification poll failed unexpectedly");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    delay = Backoff.RegisterFailure();
                }

                try
                {
                    await Task.Delay(delay, cancellationToken);
                }
                catch (OperationCanceledException) { break; }
            }
        }

        private static async Task<TimeSpan> PollOnceAsync(SocialNotificationOptions options, CancellationToken cancellationToken)
        {
            if (!options.AnyEnabled)
                return options.PollInterval;
            if (!await PollGate.WaitAsync(0, cancellationToken))
                return options.PollInterval;

            try
            {
                StoredAccount? account;
                try { account = App.Accounts.ActiveAccount; }
                catch { account = null; }
                if (account is null || account.UserId <= 0)
                    return options.PollInterval;

                var state = LoadState();
                if (state.AccountId != account.UserId)
                    state = new SeenState { AccountId = account.UserId };

                lock (Lock)
                {
                    if (_resetFriendBaseline)
                    {
                        state.Friends = null;
                        _resetFriendBaseline = false;
                    }

                    if (_resetGroupBaseline)
                    {
                        state.Groups = null;
                        _resetGroupBaseline = false;
                    }
                }

                var messages = new List<(string Title, string Body)>();
                bool failed = false;
                bool rateLimited = false;
                TimeSpan? retryAfter = null;

                if (options.FriendProfileChangesEnabled)
                {
                    var result = await CheckFriendProfilesAsync(account, state, messages, cancellationToken);
                    failed |= result.Failed;
                    rateLimited |= result.RateLimited;
                    retryAfter ??= result.RetryAfter;
                }

                if (options.GroupNewsEnabled && !rateLimited)
                {
                    var result = await CheckGroupNewsAsync(account, state, messages, cancellationToken);
                    failed |= result.Failed;
                    rateLimited |= result.RateLimited;
                    retryAfter ??= result.RetryAfter;
                }

                cancellationToken.ThrowIfCancellationRequested();
                SaveState(state);
                ShowMessages(messages);

                if (failed)
                    return Backoff.RegisterFailure(rateLimited, retryAfter);
                Backoff.Reset();
                return options.PollInterval;
            }
            finally
            {
                PollGate.Release();
            }
        }

        private readonly record struct CheckResult(bool Failed, bool RateLimited, TimeSpan? RetryAfter);

        private static async Task<CheckResult> CheckFriendProfilesAsync(
            StoredAccount account, SeenState state,
            List<(string Title, string Body)> messages, CancellationToken cancellationToken)
        {
            string cookie;
            try
            {
                cookie = CookieVault.Unprotect(account.EncryptedCookie);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to decrypt the active account's cookie");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new CheckResult(true, false, null);
            }

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                if (String.IsNullOrEmpty(cookie) || cookie.Length > 8192
                    || cookie.Any(c => Char.IsControl(c) || Char.IsWhiteSpace(c) || c == ';'))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Refusing to send a malformed account cookie");
                    return new CheckResult(true, false, null);
                }

                using var request = new HttpRequestMessage(HttpMethod.Get,
                    $"https://friends.roblox.com/v1/users/{account.UserId}/friends");
                request.Headers.TryAddWithoutValidation("Cookie", $".ROBLOSECURITY={cookie}");
                request.Headers.TryAddWithoutValidation("Referer", "https://www.roblox.com/");

                using var response = await App.AuthenticatedHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    return new CheckResult(true, true, RetryAfterOf(response));
                if (!response.IsSuccessStatusCode)
                    return new CheckResult(true, false, null);

                string json;
                using (var stream = await response.Content.ReadAsStreamAsync(timeout.Token))
                using (var memory = new MemoryStream())
                {
                    byte[] buffer = new byte[81920];
                    int read;
                    while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                    {
                        if (memory.Length + read > 2 * 1024 * 1024)
                            return new CheckResult(true, false, null);
                        memory.Write(buffer, 0, read);
                    }
                    json = Encoding.UTF8.GetString(memory.ToArray());
                }
                using var document = JsonDocument.Parse(json);
                if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                    return new CheckResult(true, false, null);

                var current = new Dictionary<string, FriendSeen>();
                foreach (var entry in data.EnumerateArray())
                {
                    if (current.Count >= MaxFriendsTracked)
                        break;
                    if (entry.ValueKind != JsonValueKind.Object
                        || !entry.TryGetProperty("id", out var idElement) || !idElement.TryGetInt64(out long id) || id <= 0)
                        continue;
                    current[id.ToString(CultureInfo.InvariantCulture)] = new FriendSeen
                    {
                        Name = NotificationText.Truncate(GetString(entry, "name"), 50),
                        DisplayName = NotificationText.Truncate(GetString(entry, "displayName"), 50)
                    };
                }

                if (state.Friends is not null)
                {
                    foreach (var pair in current)
                    {
                        if (!state.Friends.TryGetValue(pair.Key, out var before))
                            continue; // new friend: baseline only
                        var now = pair.Value;
                        string label = !String.IsNullOrEmpty(now.DisplayName) ? now.DisplayName
                            : !String.IsNullOrEmpty(now.Name) ? now.Name : pair.Key;
                        if (!String.Equals(before.DisplayName, now.DisplayName, StringComparison.Ordinal)
                            && !String.IsNullOrEmpty(before.DisplayName) && !String.IsNullOrEmpty(now.DisplayName))
                        {
                            messages.Add((Strings.Notifications_FriendProfileChanged_Title,
                                String.Format(Strings.Notifications_FriendProfileChanged_DisplayName,
                                    before.DisplayName, now.DisplayName)));
                        }
                        else if (!String.Equals(before.Name, now.Name, StringComparison.Ordinal)
                            && !String.IsNullOrEmpty(before.Name) && !String.IsNullOrEmpty(now.Name))
                        {
                            messages.Add((Strings.Notifications_FriendProfileChanged_Title,
                                String.Format(Strings.Notifications_FriendProfileChanged_Username,
                                    label, before.Name, now.Name)));
                        }
                    }
                }

                state.Friends = current;
                return new CheckResult(false, false, null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Friend profile check failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new CheckResult(true, false, null);
            }
        }

        private static async Task<CheckResult> CheckGroupNewsAsync(
            StoredAccount account, SeenState state,
            List<(string Title, string Body)> messages, CancellationToken cancellationToken)
        {
            var (ok, roles, status, retryAfter) = await NotificationHttp.TryGetJsonAsync<JsonElement>(
                $"https://groups.roblox.com/v1/users/{account.UserId}/groups/roles", cancellationToken);
            if (!ok)
                return new CheckResult(true, status == HttpStatusCode.TooManyRequests, retryAfter);

            var groups = new List<(long Id, string Name)>();
            if (roles.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                var seenGroupIds = new HashSet<long>();

                foreach (var entry in data.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object
                        && entry.TryGetProperty("group", out var group)
                        && group.ValueKind == JsonValueKind.Object
                        && group.TryGetProperty("id", out var idElement)
                        && idElement.TryGetInt64(out long id) && id > 0
                        && seenGroupIds.Add(id))
                    {
                        groups.Add((id, GetString(group, "name")));

                        if (groups.Count >= 1000)
                            break;
                    }
                }
            }

            bool firstBaseline = state.Groups is null;
            state.Groups ??= new Dictionary<string, GroupSeen>();

            // groups the account left must not accumulate in the
            // persisted state forever
            var currentGroupKeys = new HashSet<string>(
                groups.Select(g => g.Id.ToString(CultureInfo.InvariantCulture)));

            foreach (string staleKey in state.Groups.Keys.Where(k => !currentGroupKeys.Contains(k)).ToList())
                state.Groups.Remove(staleKey);

            // rotate through large group lists instead of checking all
            var batch = groups.Count <= MaxGroupsPerPoll
                ? groups
                : Enumerable.Range(0, MaxGroupsPerPoll)
                    .Select(i => groups[(_groupRotation + i) % groups.Count]).ToList();
            _groupRotation = groups.Count == 0 ? 0 : (_groupRotation + MaxGroupsPerPoll) % groups.Count;

            foreach (var (groupId, groupName) in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (groupOk, detail, groupStatus, groupRetry) = await NotificationHttp.TryGetJsonAsync<JsonElement>(
                    $"https://groups.roblox.com/v1/groups/{groupId}", cancellationToken);
                if (!groupOk)
                {
                    if (groupStatus == HttpStatusCode.TooManyRequests)
                        return new CheckResult(true, true, groupRetry);
                    continue; // one unreadable group must not fail the rest
                }

                string name = GetString(detail, "name");
                if (String.IsNullOrEmpty(name))
                    name = groupName;
                string shoutBody = string.Empty;
                string shoutStamp = string.Empty;
                if (detail.TryGetProperty("shout", out var shout) && shout.ValueKind == JsonValueKind.Object)
                {
                    shoutBody = GetString(shout, "body");
                    shoutStamp = GetString(shout, "updated");
                    if (String.IsNullOrEmpty(shoutStamp))
                        shoutStamp = GetString(shout, "created");
                }

                string hash = NotificationStateStore.HashDescription(shoutBody + "|" + shoutStamp);
                string key = groupId.ToString(CultureInfo.InvariantCulture);
                bool known = state.Groups.TryGetValue(key, out var before);

                if (!firstBaseline && known && before!.ShoutHash != hash && !String.IsNullOrWhiteSpace(shoutBody))
                {
                    messages.Add((Strings.Notifications_GroupNews_Title,
                        String.Format(Strings.Notifications_GroupNews_Message, name,
                            NotificationText.Truncate(shoutBody, 120))));
                }

                state.Groups[key] = new GroupSeen
                {
                    Name = NotificationText.Truncate(name, 100),
                    ShoutHash = hash
                };
                await Task.Delay(GroupRequestGap, cancellationToken);
            }

            return new CheckResult(false, false, null);
        }

        private static void ShowMessages(List<(string Title, string Body)> messages)
        {
            if (messages.Count == 0)
                return;
            try
            {
                if (messages.Count > MaxBalloonsPerPoll)
                {
                    ShowBalloon(Strings.Notifications_Social_SummaryTitle,
                        String.Format(Strings.Notifications_Social_SummaryMessage, messages.Count));
                    return;
                }
                foreach (var (title, body) in messages)
                    ShowBalloon(title, body);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to show a social notification");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static void ShowBalloon(string title, string message)
            => Frontend.ShowBalloonTip(
                NotificationText.Truncate(title, NotificationText.MaxTitleLength),
                NotificationText.Truncate(message, NotificationText.MaxMessageLength),
                System.Windows.Forms.ToolTipIcon.Info);

        private static TimeSpan? RetryAfterOf(HttpResponseMessage response)
        {
            if (response.Headers.RetryAfter is not { } hint)
                return null;
            if (hint.Delta is TimeSpan delta && delta > TimeSpan.Zero)
                return delta;
            if (hint.Date is DateTimeOffset date)
            {
                var until = date - DateTimeOffset.UtcNow;
                return until > TimeSpan.Zero ? until : null;
            }
            return null;
        }

        private static string GetString(JsonElement element, string property)
            => element.ValueKind == JsonValueKind.Object
               && element.TryGetProperty(property, out var value)
               && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : string.Empty;

        private static SeenState LoadState()
        {
            try
            {
                if (!Paths.Initialized || !File.Exists(StatePath)
                    || new FileInfo(StatePath).Length > 1024 * 1024)
                    return new SeenState();
                var state = JsonSerializer.Deserialize<SeenState>(File.ReadAllText(StatePath)) ?? new SeenState();

                // explicit nulls in a hand-edited file must not turn
                // into a poll that throws (and backs off) forever:
                // drop null entries, cap the dictionaries
                if (state.Friends is not null)
                {
                    state.Friends = state.Friends
                        .Where(x => x.Value is not null)
                        .Take(MaxFriendsTracked)
                        .ToDictionary(x => x.Key, x => new FriendSeen
                        {
                            Name = NotificationText.Truncate(x.Value.Name, 50),
                            DisplayName = NotificationText.Truncate(x.Value.DisplayName, 50)
                        });
                }

                if (state.Groups is not null)
                {
                    state.Groups = state.Groups
                        .Where(x => x.Value is not null)
                        .Take(1000)
                        .ToDictionary(x => x.Key, x => new GroupSeen
                        {
                            Name = NotificationText.Truncate(x.Value.Name, 100),
                            ShoutHash = NotificationText.Truncate(x.Value.ShoutHash, 128)
                        });
                }

                return state;
            }
            catch (Exception ex)
            {
                // corrupt state re-baselines silently, never bursts
                App.Logger.WriteLine(LOG_IDENT, "Social notification state could not be read; re-baselining");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new SeenState();
            }
        }

        private static void SaveState(SeenState state)
        {
            string? tempPath = null;
            try
            {
                if (!Paths.Initialized)
                    return;
                Directory.CreateDirectory(Paths.Base);
                tempPath = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(state));
                File.Move(tempPath, StatePath, overwrite: true);
                tempPath = null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Social notification state could not be saved");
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
    }
}
