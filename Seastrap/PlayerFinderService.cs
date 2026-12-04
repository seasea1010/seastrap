using System.Web;

namespace Seastrap
{
    public enum PlayerFinderStatus
    {
        Found,
        NotFound,
        UserNotFound,
        TooManyServers,
        Cancelled,
        Error
    }

    /// <summary>
    /// The outcome of a player finder scan. When Status is Found,
    /// GameInstanceId identifies the server the target player is on.
    /// </summary>
    public class PlayerFinderResult
    {
        public PlayerFinderStatus Status { get; set; }

        public string Username { get; set; } = string.Empty;

        public long UserId { get; set; }

        public long PlaceId { get; set; }

        public string? GameInstanceId { get; set; }

        public int Playing { get; set; }

        public int MaxPlayers { get; set; }

        public int ServersChecked { get; set; }

        /// <summary>
        /// Servers that could not be determined during the scan (their
        /// thumbnail batches kept failing, or their headshots stayed
        /// Pending past the polling budget). A scan with skipped servers
        /// is incomplete: a NotFound result does not rule out the player
        /// being on one of them.
        /// </summary>
        public int ServersSkipped { get; set; }

        public bool ScanIncomplete => ServersSkipped > 0;
    }

    /// <summary>
    /// Finds which public server of a game a given player is currently on
    /// (BloxFinder-style), using only Roblox's public APIs - no account
    /// cookie is involved.
    ///
    /// The server list endpoint does not expose who is on a server, only a
    /// set of opaque player tokens per server. Each token is resolved
    /// through the thumbnails batch endpoint to that player's avatar
    /// headshot. Matching is done by IMAGE: a token matches the target
    /// player when its headshot URL is the target user's own headshot URL
    /// (exact URL first, then equality of the CDN hash segment, which is
    /// stable across render sizes). The batch response's targetId cannot
    /// be used as the primary signal for player-token requests - it echoes
    /// the request's targetId (0) instead of the resolved user id - so it
    /// is only adopted as an auxiliary signal when it is positive and
    /// equal to the target user id.
    /// </summary>
    public static class PlayerFinderService
    {
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

        // hard cap on server list pages scanned in one search
        private const int MaxPages = 50;

        // the thumbnails batch endpoint accepts at most this many requests
        // per call, so the tokens of a whole results page are sent in
        // chunks of it
        private const int ThumbnailBatchSize = 100;

        // headshots still rendering ("Pending") are re-polled within this
        // time budget before their servers are counted as undetermined
        private static readonly TimeSpan PendingPollBudget = TimeSpan.FromSeconds(10);

        private static readonly TimeSpan PendingPollInterval = TimeSpan.FromMilliseconds(750);

        // bounded retries with exponential backoff for rate limiting
        // (429) and server errors (5xx), so a single throttled response
        // does not fail the whole search
        private const int MaxSendAttempts = 3;

        private static readonly TimeSpan RetryBaseDelay = TimeSpan.FromSeconds(1);

        // after this many checked servers without a match, the reference
        // headshot URL is refreshed once (the target may have changed
        // avatar while a long scan was running)
        private const int ReferenceRefreshAfterServers = 100;

        /// <summary>
        /// Scan the public servers of a place for the given username.
        /// Progress reports the number of servers checked so far. All API
        /// failures are reported through the result status, never thrown;
        /// cancelling the token ends the scan with Status Cancelled.
        /// </summary>
        public static async Task<PlayerFinderResult> FindPlayerAsync(string username, long placeId, IProgress<int>? progress, CancellationToken cancellationToken)
        {
            const string LOG_IDENT = "PlayerFinderService::FindPlayerAsync";

            var result = new PlayerFinderResult
            {
                Status = PlayerFinderStatus.Error,
                Username = username,
                PlaceId = placeId
            };

            try
            {
                // step 1: resolve the username to a user id
                var lookup = await SendJsonAsync<ApiArrayResponse<UsernameLookupUser>>(
                    HttpMethod.Post,
                    "https://users.roblox.com/v1/usernames/users",
                    new UsernameLookupRequest
                    {
                        Usernames = new List<string> { username },
                        ExcludeBannedUsers = true
                    },
                    cancellationToken);

                var user = lookup.Data.FirstOrDefault();

                if (user is null)
                {
                    result.Status = PlayerFinderStatus.UserNotFound;
                    return result;
                }

                result.UserId = user.Id;
                result.Username = user.Name;

                // step 2: the target's own 150x150 headshot URL - the
                // primary matching signal (best effort; null disables
                // image matching and leaves only the auxiliary id check)
                string? targetHeadshotUrl = await GetUserHeadshotUrlAsync(user.Id, cancellationToken);

                var scan = new ScanState
                {
                    TargetUserId = user.Id,
                    TargetHeadshotUrl = targetHeadshotUrl
                };

                // step 3: walk the public server list page by page,
                // sequentially so the API is not hammered. Each page's
                // player tokens are batched together (page-level
                // batching) instead of one batch call per server.
                string? cursor = null;
                int serversChecked = 0;
                bool referenceRefreshed = false;

                for (int page = 0; page < MaxPages; page++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string url = $"https://games.roblox.com/v1/games/{placeId}/servers/Public?sortOrder=Asc&limit=100";

                    if (!String.IsNullOrEmpty(cursor))
                        url += $"&cursor={HttpUtility.UrlEncode(cursor)}";

                    var serverList = await SendJsonAsync<GameServerListResponse>(HttpMethod.Get, url, null, cancellationToken);

                    // collect this page's tokens into a token -> server
                    // map (a token appearing twice keeps its first server)
                    var tokenServers = new Dictionary<string, GameServerInstance>();
                    var pageServers = new List<GameServerInstance>();

                    foreach (var server in serverList.Data)
                    {
                        serversChecked++;
                        result.ServersChecked = serversChecked;

                        if (String.IsNullOrEmpty(server.Id) || server.PlayerTokens.Count == 0)
                            continue;

                        pageServers.Add(server);

                        foreach (string token in server.PlayerTokens)
                            tokenServers.TryAdd(token, server);
                    }

                    progress?.Report(serversChecked);

                    // one mid-scan refresh of the reference headshot, in
                    // case the target changed avatar during a long scan
                    if (!referenceRefreshed && serversChecked >= ReferenceRefreshAfterServers)
                    {
                        referenceRefreshed = true;

                        string? refreshed = await GetUserHeadshotUrlAsync(user.Id, cancellationToken);

                        if (refreshed is not null && refreshed != scan.TargetHeadshotUrl)
                        {
                            App.Logger.WriteLine(LOG_IDENT, "Reference headshot URL changed during the scan, using the refreshed URL");
                            scan.TargetHeadshotUrl = refreshed;
                        }
                    }

                    if (tokenServers.Count > 0)
                    {
                        var found = await ScanPageTokensAsync(tokenServers, pageServers, scan, result, cancellationToken);

                        if (found is not null)
                        {
                            result.Status = PlayerFinderStatus.Found;
                            result.GameInstanceId = found.Id;
                            result.Playing = found.Playing;
                            result.MaxPlayers = found.MaxPlayers;

                            App.Logger.WriteLine(LOG_IDENT, $"Found user {user.Id} in place {placeId} after checking {serversChecked} servers");

                            return result;
                        }
                    }

                    cursor = serverList.NextPageCursor;

                    if (String.IsNullOrEmpty(cursor))
                    {
                        if (result.ScanIncomplete)
                            App.Logger.WriteLine(LOG_IDENT, $"Scan of place {placeId} finished incomplete: {result.ServersSkipped} servers could not be determined");

                        result.Status = PlayerFinderStatus.NotFound;
                        return result;
                    }
                }

                App.Logger.WriteLine(LOG_IDENT, $"Stopped scanning place {placeId} after {MaxPages} pages ({serversChecked} servers)");

                result.Status = PlayerFinderStatus.TooManyServers;
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                result.Status = PlayerFinderStatus.Cancelled;
                return result;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to search for '{username}' in place {placeId}");
                App.Logger.WriteException(LOG_IDENT, ex);

                result.Status = PlayerFinderStatus.Error;
                return result;
            }
        }

        /// <summary>
        /// Mutable per-scan matching state, shared across pages.
        /// </summary>
        private sealed class ScanState
        {
            public long TargetUserId { get; set; }

            public string? TargetHeadshotUrl { get; set; }

            public bool MismatchLogged { get; set; }
        }

        /// <summary>
        /// Batch-resolve all player tokens of one server-list page (in
        /// chunks of at most ThumbnailBatchSize, the endpoint's limit) and
        /// return the server the target player is on, or null. A chunk
        /// that keeps failing marks its servers as skipped in the result
        /// and never aborts the overall search; cancellation of the search
        /// itself still propagates.
        /// </summary>
        private static async Task<GameServerInstance?> ScanPageTokensAsync(Dictionary<string, GameServerInstance> tokenServers, List<GameServerInstance> pageServers, ScanState scan, PlayerFinderResult result, CancellationToken cancellationToken)
        {
            const string LOG_IDENT = "PlayerFinderService::ScanPageTokensAsync";

            var requests = tokenServers.Keys.Select(token => new ThumbnailTokenRequest
            {
                RequestId = $"0:{token}:AvatarHeadshot:150x150:png:regular",
                Token = token,
                TargetId = 0
            }).ToList();

            var determinedServers = new HashSet<GameServerInstance>();

            foreach (var chunk in requests.Chunk(ThumbnailBatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var requestServer = chunk.ToDictionary(r => r.RequestId, r => tokenServers[r.Token]);

                var (found, resolvedServers) = await ResolveChunkAsync(chunk, requestServer, scan, cancellationToken);

                if (found is not null)
                    return found;

                foreach (var server in resolvedServers)
                    determinedServers.Add(server);
            }

            // any server of this page that no chunk could determine (batch
            // kept failing, or headshots stayed Pending past the budget)
            // counts as skipped, not as "player absent"
            foreach (var server in pageServers)
            {
                if (!determinedServers.Contains(server))
                {
                    result.ServersSkipped++;
                    App.Logger.WriteLine(LOG_IDENT, $"Server {server.Id} could not be determined, counting it as skipped");
                }
            }

            return null;
        }

        /// <summary>
        /// One thumbnails batch chunk: sends the requests, matches the
        /// responses, and re-polls the still-Pending ones within
        /// PendingPollBudget. Returns the matched server (if any) plus the
        /// set of servers whose tokens were all resolved to a final state.
        /// Batch failures (after the bounded retry in SendJsonAsync) are
        /// swallowed into an empty resolved set so the caller counts those
        /// servers as skipped.
        /// </summary>
        private static async Task<(GameServerInstance? Found, HashSet<GameServerInstance> ResolvedServers)> ResolveChunkAsync(IReadOnlyCollection<ThumbnailTokenRequest> chunk, Dictionary<string, GameServerInstance> requestServer, ScanState scan, CancellationToken cancellationToken)
        {
            const string LOG_IDENT = "PlayerFinderService::ResolveChunkAsync";

            var resolvedServers = new HashSet<GameServerInstance>();
            var pending = chunk.ToList();
            var deadline = DateTime.UtcNow + PendingPollBudget;

            try
            {
                while (true)
                {
                    var batch = await SendJsonAsync<ThumbnailBatchResponse>(
                        HttpMethod.Post,
                        "https://thumbnails.roblox.com/v1/batch",
                        pending,
                        cancellationToken);

                    var stillPending = new List<ThumbnailTokenRequest>();

                    foreach (var item in batch.Data)
                    {
                        if (!requestServer.TryGetValue(item.RequestId, out var server))
                            continue;

                        if (item.State == "Pending")
                        {
                            var original = pending.FirstOrDefault(r => r.RequestId == item.RequestId);

                            if (original is not null)
                                stillPending.Add(original);

                            continue;
                        }

                        resolvedServers.Add(server);

                        if (ItemMatchesTarget(item, scan))
                            return (server, resolvedServers);
                    }

                    if (stillPending.Count == 0)
                        return (null, resolvedServers);

                    pending = stillPending;

                    if (DateTime.UtcNow >= deadline)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"{pending.Count} headshots still Pending after {(int)PendingPollBudget.TotalSeconds}s, leaving their servers undetermined");

                        // servers with a token still Pending are not
                        // determined, even if another of their tokens
                        // resolved to a non-match
                        foreach (var request in pending)
                            resolvedServers.Remove(requestServer[request.RequestId]);

                        return (null, resolvedServers);
                    }

                    await Task.Delay(PendingPollInterval, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                App.Logger.WriteLine(LOG_IDENT, "Thumbnail batch failed after retries, leaving its servers undetermined and continuing");
                App.Logger.WriteException(LOG_IDENT, ex);

                return (null, new HashSet<GameServerInstance>());
            }
        }

        /// <summary>
        /// The primary match is by headshot image: exact URL equality
        /// first, then equality of the CDN hash segment (the segment that
        /// identifies the image content, stable across render sizes). The
        /// response's targetId is only an auxiliary signal, adopted when
        /// it is positive and equal - for player-token requests it echoes
        /// the request's 0 and normally carries no information.
        /// </summary>
        private static bool ItemMatchesTarget(ThumbnailResponse item, ScanState scan)
        {
            const string LOG_IDENT = "PlayerFinderService::ItemMatchesTarget";

            if (scan.TargetHeadshotUrl is not null && item.ImageUrl is not null)
            {
                if (String.Equals(item.ImageUrl, scan.TargetHeadshotUrl, StringComparison.OrdinalIgnoreCase))
                    return true;

                string targetHash = GetCdnHashSegment(scan.TargetHeadshotUrl);
                string itemHash = GetCdnHashSegment(item.ImageUrl);

                if (targetHash.Length > 0 && String.Equals(itemHash, targetHash, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (!scan.MismatchLogged)
                {
                    scan.MismatchLogged = true;
                    App.Logger.WriteLine(LOG_IDENT, $"First non-matching headshot: expected {scan.TargetHeadshotUrl}, got {item.ImageUrl}");
                }
            }

            return item.TargetId > 0 && item.TargetId == scan.TargetUserId;
        }

        /// <summary>
        /// Extract the content-identifying hash segment of a Roblox CDN
        /// thumbnail URL: the first path segment, with any expiry prefix
        /// (e.g. "180DAY-") stripped. Returns an empty string when the URL
        /// has no usable segment.
        /// </summary>
        private static string GetCdnHashSegment(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return string.Empty;

            string segment = uri.AbsolutePath.Trim('/').Split('/').FirstOrDefault() ?? string.Empty;

            int dash = segment.LastIndexOf('-');

            if (dash >= 0 && dash < segment.Length - 1)
                segment = segment[(dash + 1)..];

            return segment;
        }

        /// <summary>
        /// The user's 150x150 avatar headshot image URL, or null if it
        /// could not be fetched.
        /// </summary>
        private static async Task<string?> GetUserHeadshotUrlAsync(long userId, CancellationToken cancellationToken)
        {
            const string LOG_IDENT = "PlayerFinderService::GetUserHeadshotUrlAsync";

            try
            {
                var response = await SendJsonAsync<ApiArrayResponse<ThumbnailResponse>>(
                    HttpMethod.Get,
                    $"https://thumbnails.roblox.com/v1/users/avatar-headshot?userIds={userId}&size=150x150&format=Png&isCircular=false",
                    null,
                    cancellationToken);

                return response.Data.FirstOrDefault()?.ImageUrl;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to fetch the headshot for user {userId}, continuing with the auxiliary id check only");
                App.Logger.WriteException(LOG_IDENT, ex);

                return null;
            }
        }

        /// <summary>
        /// Send one JSON request, retrying rate-limit (429) and server
        /// error (5xx) responses with bounded exponential backoff (at most
        /// MaxSendAttempts attempts). Other failures are thrown at once.
        /// </summary>
        private static async Task<T> SendJsonAsync<T>(HttpMethod method, string url, object? body, CancellationToken cancellationToken)
        {
            const string LOG_IDENT = "PlayerFinderService::SendJsonAsync";

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(RequestTimeout);

                    using var request = new HttpRequestMessage(method, url);

                    if (body is not null)
                        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

                    using var response = await App.HttpClient.SendAsync(request, timeout.Token);

                    response.EnsureSuccessStatusCode();

                    string json = await response.Content.ReadAsStringAsync(timeout.Token);

                    return JsonSerializer.Deserialize<T>(json)
                        ?? throw new InvalidHTTPResponseException("Roblox API returned invalid data");
                }
                catch (HttpRequestException ex) when (attempt < MaxSendAttempts && IsRetryable(ex))
                {
                    var delay = TimeSpan.FromMilliseconds(RetryBaseDelay.TotalMilliseconds * (1 << (attempt - 1)));

                    App.Logger.WriteLine(LOG_IDENT, $"Request to {url} failed with {(int?)ex.StatusCode}, retrying in {delay.TotalSeconds:0}s (attempt {attempt}/{MaxSendAttempts})");

                    await Task.Delay(delay, cancellationToken);
                }
            }
        }

        private static bool IsRetryable(HttpRequestException ex)
        {
            return ex.StatusCode is HttpStatusCode.TooManyRequests
                || (ex.StatusCode is not null && (int)ex.StatusCode >= 500);
        }
    }
}
