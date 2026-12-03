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
    }

    /// <summary>
    /// Finds which public server of a game a given player is currently on
    /// (BloxFinder-style), using only Roblox's public APIs - no account
    /// cookie is involved.
    ///
    /// The server list endpoint does not expose who is on a server, only a
    /// set of opaque player tokens per server. Each token is resolved
    /// through the thumbnails batch endpoint, whose response reports the
    /// user id (targetId) behind the token's avatar headshot; a token whose
    /// targetId matches the target user marks that server as the match. If
    /// a response ever omits targetId, the token's headshot image URL is
    /// compared against the target user's own headshot URL instead.
    /// </summary>
    public static class PlayerFinderService
    {
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

        // hard cap on server list pages scanned in one search
        private const int MaxPages = 50;

        // a server's thumbnail batch is retried this many times while some
        // of its headshots are still being rendered ("Pending" state)
        private const int MaxPendingRetries = 3;

        private static readonly TimeSpan PendingRetryDelay = TimeSpan.FromMilliseconds(500);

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

                // step 2: the target's own headshot URL, used as the
                // fallback matching signal if token resolution ever comes
                // back without user ids (best effort; null disables it)
                string? targetHeadshotUrl = await GetUserHeadshotUrlAsync(user.Id, cancellationToken);

                // step 3: walk the public server list page by page,
                // sequentially so the API is not hammered
                string? cursor = null;
                int serversChecked = 0;

                for (int page = 0; page < MaxPages; page++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string url = $"https://games.roblox.com/v1/games/{placeId}/servers/Public?sortOrder=Asc&limit=100";

                    if (!String.IsNullOrEmpty(cursor))
                        url += $"&cursor={HttpUtility.UrlEncode(cursor)}";

                    var serverList = await SendJsonAsync<GameServerListResponse>(HttpMethod.Get, url, null, cancellationToken);

                    foreach (var server in serverList.Data)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        serversChecked++;
                        result.ServersChecked = serversChecked;
                        progress?.Report(serversChecked);

                        if (String.IsNullOrEmpty(server.Id) || server.PlayerTokens.Count == 0)
                            continue;

                        if (await ServerContainsPlayerAsync(server, user.Id, targetHeadshotUrl, cancellationToken))
                        {
                            result.Status = PlayerFinderStatus.Found;
                            result.GameInstanceId = server.Id;
                            result.Playing = server.Playing;
                            result.MaxPlayers = server.MaxPlayers;

                            App.Logger.WriteLine(LOG_IDENT, $"Found user {user.Id} in place {placeId} after checking {serversChecked} servers");

                            return result;
                        }
                    }

                    cursor = serverList.NextPageCursor;

                    if (String.IsNullOrEmpty(cursor))
                    {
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
        /// The user's 48x48 avatar headshot image URL, or null if it could
        /// not be fetched.
        /// </summary>
        private static async Task<string?> GetUserHeadshotUrlAsync(long userId, CancellationToken cancellationToken)
        {
            const string LOG_IDENT = "PlayerFinderService::GetUserHeadshotUrlAsync";

            try
            {
                var response = await SendJsonAsync<ApiArrayResponse<ThumbnailResponse>>(
                    HttpMethod.Get,
                    $"https://thumbnails.roblox.com/v1/users/avatar-headshot?userIds={userId}&size=48x48&format=Png&isCircular=false",
                    null,
                    cancellationToken);

                return response.Data.FirstOrDefault()?.ImageUrl;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to fetch the headshot for user {userId}, continuing with id matching only");
                App.Logger.WriteException(LOG_IDENT, ex);

                return null;
            }
        }

        /// <summary>
        /// Resolve every player token of one server in a single thumbnails
        /// batch call and check whether the target user is among them.
        /// </summary>
        private static async Task<bool> ServerContainsPlayerAsync(GameServerInstance server, long targetUserId, string? targetHeadshotUrl, CancellationToken cancellationToken)
        {
            var requests = server.PlayerTokens.Select(token => new ThumbnailTokenRequest
            {
                RequestId = $"{token}::AvatarHeadShot:48x48:Png:regular",
                Token = token
            }).ToList();

            for (int attempt = 0; ; attempt++)
            {
                var batch = await SendJsonAsync<ThumbnailBatchResponse>(
                    HttpMethod.Post,
                    "https://thumbnails.roblox.com/v1/batch",
                    requests,
                    cancellationToken);

                var items = batch.Data;

                // primary match: the user id the token resolved to
                if (items.Any(x => x.TargetId == targetUserId))
                    return true;

                // fallback match: the token's headshot is the target's own
                // headshot image (compared with size segments stripped, in
                // case the two endpoints render different sizes)
                if (targetHeadshotUrl is not null)
                {
                    string normalizedTarget = NormalizeImageUrl(targetHeadshotUrl);

                    if (items.Any(x => x.ImageUrl is not null && NormalizeImageUrl(x.ImageUrl) == normalizedTarget))
                        return true;
                }

                bool anyPending = items.Any(x => x.State == "Pending");

                if (!anyPending || attempt >= MaxPendingRetries)
                    return false;

                await Task.Delay(PendingRetryDelay, cancellationToken);
            }
        }

        /// <summary>
        /// Strip the query string and the /{width}/{height}/ size segment
        /// from a Roblox thumbnail CDN URL so renders of the same image at
        /// different sizes compare equal.
        /// </summary>
        private static string NormalizeImageUrl(string url)
        {
            int queryIndex = url.IndexOf('?');

            if (queryIndex >= 0)
                url = url[..queryIndex];

            return Regex.Replace(url, @"/\d+/\d+/", "/");
        }

        private static async Task<T> SendJsonAsync<T>(HttpMethod method, string url, object? body, CancellationToken cancellationToken)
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
    }
}
