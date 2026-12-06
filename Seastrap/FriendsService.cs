namespace Seastrap
{
    public enum FriendsLoadStatus
    {
        Success,
        NoAccount,
        InvalidCookie,
        Error
    }

    /// <summary>
    /// A friend who is currently in a game, with everything needed to join
    /// the exact server they are playing on.
    /// </summary>
    public class InGameFriend
    {
        public long UserId { get; set; }

        public string Username { get; set; } = string.Empty;

        public string DisplayName { get; set; } = string.Empty;

        public long PlaceId { get; set; }

        public string? GameInstanceId { get; set; }

        public string GameName { get; set; } = string.Empty;

        public string FriendDisplayName => !String.IsNullOrEmpty(DisplayName) ? DisplayName : Username;
    }

    /// <summary>
    /// Loads the active Tide account's friends who are currently in a game,
    /// using Roblox's friends and presence APIs with the account's stored
    /// cookie (decrypted via CookieVault, the same store AccountManager
    /// uses). The cookie is held in memory only, is only ever sent to
    /// Roblox's own endpoints in a header, and is never logged.
    /// </summary>
    public static class FriendsService
    {
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

        // userPresenceType value for "in a game"
        private const int PresenceInGame = 2;

        // the presence endpoint is queried in batches of this many users
        private const int PresenceBatchSize = 100;

        public static async Task<(FriendsLoadStatus Status, List<InGameFriend> Friends)> GetInGameFriendsAsync()
        {
            const string LOG_IDENT = "FriendsService::GetInGameFriendsAsync";

            StoredAccount? account;

            try
            {
                account = App.Accounts.ActiveAccount;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the active account");
                App.Logger.WriteException(LOG_IDENT, ex);

                return (FriendsLoadStatus.Error, new List<InGameFriend>());
            }

            if (account is null)
                return (FriendsLoadStatus.NoAccount, new List<InGameFriend>());

            string cookie;

            try
            {
                cookie = CookieVault.Unprotect(account.EncryptedCookie);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to decrypt the active account's cookie");
                App.Logger.WriteException(LOG_IDENT, ex);

                return (FriendsLoadStatus.InvalidCookie, new List<InGameFriend>());
            }

            try
            {
                using var timeout = new CancellationTokenSource(RequestTimeout);

                var friendsResponse = await SendAuthenticatedAsync<ApiArrayResponse<FriendUser>>(
                    HttpMethod.Get,
                    $"https://friends.roblox.com/v1/users/{account.UserId}/friends",
                    cookie,
                    null,
                    timeout.Token);

                // drop null/invalid/duplicate entries a malformed response
                // could contain instead of failing the whole load on them
                var friends = friendsResponse.Data
                    .Where(x => x is not null && x.Id > 0)
                    .GroupBy(x => x.Id)
                    .Select(g => g.First())
                    .ToList();

                if (friends.Count == 0)
                    return (FriendsLoadStatus.Success, new List<InGameFriend>());

                var presences = new List<UserPresence>();

                foreach (var batch in friends.Chunk(PresenceBatchSize))
                {
                    // each batch gets its own timeout budget: sharing the
                    // single token of the whole load makes a large friend
                    // list predictably run out of time partway through and
                    // fail the entire load
                    using var batchTimeout = new CancellationTokenSource(RequestTimeout);

                    var presenceResponse = await SendAuthenticatedAsync<PresenceUsersResponse>(
                        HttpMethod.Post,
                        "https://presence.roblox.com/v1/presence/users",
                        cookie,
                        new PresenceUsersRequest { UserIds = batch.Select(x => x.Id).ToList() },
                        batchTimeout.Token);

                    presences.AddRange(presenceResponse.UserPresences.Where(x => x is not null));
                }

                var inGame = new List<InGameFriend>();

                var seenFriendIds = new HashSet<long>();

                foreach (var presence in presences)
                {
                    if (presence.UserPresenceType != PresenceInGame)
                        continue;

                    long placeId = presence.PlaceId ?? presence.RootPlaceId ?? 0;

                    if (placeId == 0)
                        continue;

                    var friend = friends.FirstOrDefault(x => x.Id == presence.UserId);

                    if (friend is null || !seenFriendIds.Add(friend.Id))
                        continue;

                    inGame.Add(new InGameFriend
                    {
                        UserId = friend.Id,
                        Username = friend.Name,
                        DisplayName = friend.DisplayName,
                        PlaceId = placeId,
                        GameInstanceId = presence.GameId
                    });
                }

                // resolve game names, one lookup per distinct place
                // (best effort; a place id label is used if a name cannot
                // be fetched). this phase gets its own timeout budget: the
                // token used for the friends request started before the
                // presence batches, so reusing it would leave name
                // resolution with whatever time happened to remain. if the
                // budget fires partway, the remaining places keep the
                // fallback label and the friends fetched so far are still
                // returned, never discarded
                using var nameTimeout = new CancellationTokenSource(RequestTimeout);
                bool nameResolutionAborted = false;

                foreach (var placeGroup in inGame.GroupBy(x => x.PlaceId))
                {
                    string name = $"Place {placeGroup.Key}";

                    if (!nameResolutionAborted)
                    {
                        try
                        {
                            var info = await RobloxPlaceInfo.ResolveAsync(placeGroup.Key, nameTimeout.Token);

                            if (!String.IsNullOrEmpty(info.Name))
                                name = info.Name;
                        }
                        catch (OperationCanceledException)
                        {
                            nameResolutionAborted = true;

                            App.Logger.WriteLine(LOG_IDENT, "Game name resolution timed out, using fallback names for the remaining places");
                        }
                        catch (Exception ex)
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"Failed to resolve the game name for place {placeGroup.Key}");
                            App.Logger.WriteException(LOG_IDENT, ex);
                        }
                    }

                    foreach (var friend in placeGroup)
                        friend.GameName = name;
                }

                return (FriendsLoadStatus.Success, inGame);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                App.Logger.WriteLine(LOG_IDENT, "The active account's cookie was rejected by Roblox");

                return (FriendsLoadStatus.InvalidCookie, new List<InGameFriend>());
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to load in-game friends");
                App.Logger.WriteException(LOG_IDENT, ex);

                return (FriendsLoadStatus.Error, new List<InGameFriend>());
            }
        }

        private static async Task<T> SendAuthenticatedAsync<T>(HttpMethod method, string url, string cookie, object? body, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(method, url);

            // the cookie must only ever go to Roblox's own endpoints, in a
            // header (never in a URL, where it would end up in logs)
            request.Headers.TryAddWithoutValidation("Cookie", $".ROBLOSECURITY={cookie}");
            request.Headers.TryAddWithoutValidation("Referer", "https://www.roblox.com/");

            if (body is not null)
                request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

            using var response = await App.HttpClient.SendAsync(request, cancellationToken);

            response.EnsureSuccessStatusCode();

            string json = await response.Content.ReadAsStringAsync(cancellationToken);

            return JsonSerializer.Deserialize<T>(json)
                ?? throw new InvalidHTTPResponseException("Roblox API returned invalid data");
        }
    }
}
