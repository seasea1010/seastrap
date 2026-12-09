namespace Seastrap.Utility
{
    /// <summary>
    /// Why a game discovery request failed, so the UI can show a
    /// specific message (in particular for rate limiting) instead of
    /// one generic error.
    /// </summary>
    public enum GameDiscoveryErrorKind
    {
        RateLimited,
        HttpError,
        NetworkError,
        Timeout,
        InvalidResponse
    }

    public class GameDiscoveryException : Exception
    {
        public GameDiscoveryErrorKind Kind { get; }

        /// <summary>HTTP status code, when the failure was an HTTP response.</summary>
        public int? StatusCode { get; }

        /// <summary>
        /// Seconds to wait before retrying, when Roblox reported one
        /// (Retry-After / x-ratelimit-reset on a 429). Null when the
        /// wait is unknown.
        /// </summary>
        public int? RetryAfterSeconds { get; }

        public GameDiscoveryException(GameDiscoveryErrorKind kind, string message, int? statusCode = null, int? retryAfterSeconds = null, Exception? innerException = null)
            : base(message, innerException)
        {
            Kind = kind;
            StatusCode = statusCode;
            RetryAfterSeconds = retryAfterSeconds;
        }
    }

    /// <summary>
    /// One game found by search, reduced to what the UI shows.
    /// PlaceId is the root place: it is what GameLauncher joins and
    /// what the server list endpoint takes.
    /// </summary>
    public class DiscoveredGame
    {
        public long PlaceId { get; set; }

        public long UniverseId { get; set; }

        public string Name { get; set; } = string.Empty;

        public string? CreatorName { get; set; }

        /// <summary>Players right now; null when the API did not report a count.</summary>
        public long? PlayerCount { get; set; }
    }

    public class GameSearchPage
    {
        public List<DiscoveredGame> Games { get; set; } = new();

        /// <summary>Token for the next page; null when there are no more results.</summary>
        public string? NextPageToken { get; set; }
    }

    public class GameServerPage
    {
        public List<DiscoveryServerInstance> Servers { get; set; } = new();

        /// <summary>Cursor for the next page; null when there are no more servers.</summary>
        public string? NextPageCursor { get; set; }
    }

    /// <summary>
    /// Game search and public-server listing for the game explorer
    /// page, on top of Roblox's public APIs.
    ///
    /// Everything here is unauthenticated: requests go through the
    /// shared App.HttpClient with no Cookie header added (account
    /// cookies are only ever attached per-request by AccountManager),
    /// so searching and browsing servers never touches the user's
    /// Roblox session.
    ///
    /// Endpoints used:
    ///  - GET https://apis.roblox.com/search-api/omni-search
    ///        ?searchQuery=...&amp;pageType=Games&amp;sessionId={guid}
    ///        [&amp;pageToken=...]
    ///    The website's own game search. A fresh sessionId is minted
    ///    per search and reused for its pages; nextPageToken from one
    ///    response is passed back unchanged as pageToken.
    ///  - GET https://games.roblox.com/v1/games/{placeId}/servers/Public
    ///        ?sortOrder=Asc|Desc&amp;limit=100[&amp;cursor=...]
    ///    The same server list GameLauncher's best-server selection
    ///    already uses, here with the ping field kept.
    ///  - GET https://games.roblox.com/v1/games/multiget-place-details
    ///        ?placeIds=1,2,3
    ///    Batch place name/universe lookup for history entries (the
    ///    single-place form is what RobloxPlaceInfo.ResolveAsync uses).
    /// </summary>
    public static class GameDiscoveryService
    {
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

        // a search page or server page is tens of kilobytes; anything
        // vastly larger is not a response we should try to parse
        private const long MaxResponseBytes = 5 * 1024 * 1024;

        // omni-search rejects very long queries; the UI input is a
        // game name, so cap it well above any real title
        private const int MaxQueryLength = 100;

        /// <summary>
        /// Search games by name. <paramref name="sessionId"/> must stay
        /// the same across the pages of one search, and
        /// <paramref name="pageToken"/> is the previous page's
        /// NextPageToken (null for the first page).
        /// Throws <see cref="GameDiscoveryException"/> on failure and
        /// OperationCanceledException when <paramref name="cancellationToken"/>
        /// is cancelled.
        /// </summary>
        public static async Task<GameSearchPage> SearchGamesAsync(string query, string sessionId, string? pageToken, CancellationToken cancellationToken)
        {
            const string LOG_IDENT = "GameDiscoveryService::SearchGamesAsync";

            query = (query ?? string.Empty).Trim();

            if (query.Length > MaxQueryLength)
                query = query[..MaxQueryLength];

            if (String.IsNullOrEmpty(query))
                throw new ArgumentException("Search query must not be empty", nameof(query));

            if (String.IsNullOrEmpty(sessionId))
                throw new ArgumentException("Session id must not be empty", nameof(sessionId));

            string url = "https://apis.roblox.com/search-api/omni-search"
                + $"?searchQuery={Uri.EscapeDataString(query)}"
                + "&pageType=Games"
                + $"&sessionId={Uri.EscapeDataString(sessionId)}";

            if (!String.IsNullOrEmpty(pageToken))
                url += $"&pageToken={Uri.EscapeDataString(pageToken)}";

            var response = await GetJsonAsync<OmniSearchResponse>(url, cancellationToken);

            var games = new List<DiscoveredGame>();
            var seenPlaceIds = new HashSet<long>();

            foreach (var group in response.SearchResults)
            {
                if (games.Count >= 100)
                    break;

                if (group?.Contents is null)
                    continue;

                foreach (var content in group.Contents)
                {
                    // entries without a joinable root place (or with no
                    // name to show) cannot be launched or listed, and
                    // the same game can repeat across groups
                    if (content is null
                        || content.RootPlaceId <= 0
                        || String.IsNullOrWhiteSpace(content.Name)
                        || !seenPlaceIds.Add(content.RootPlaceId))
                    {
                        continue;
                    }

                    games.Add(new DiscoveredGame
                    {
                        PlaceId = content.RootPlaceId,
                        UniverseId = Math.Max(0, content.UniverseId),
                        Name = NotificationText.Truncate(content.Name, 200),
                        CreatorName = String.IsNullOrWhiteSpace(content.CreatorName)
                            ? null
                            : NotificationText.Truncate(content.CreatorName, 100),
                        PlayerCount = content.PlayerCount is long count && count >= 0 ? count : null
                    });

                    if (games.Count >= 100)
                        break;
                }
            }

            App.Logger.WriteLine(LOG_IDENT, $"Search returned {games.Count} games (more pages: {!String.IsNullOrEmpty(response.NextPageToken)})");

            return new GameSearchPage
            {
                Games = games,
                // a token identical to the one just used would page forever
                NextPageToken = String.IsNullOrEmpty(response.NextPageToken)
                    || response.NextPageToken.Length > 4096
                    || String.Equals(response.NextPageToken, pageToken, StringComparison.Ordinal)
                    ? null
                    : response.NextPageToken
            };
        }

        /// <summary>
        /// One page (up to 100) of a game's public servers.
        /// <paramref name="sortDescending"/> orders fullest first,
        /// otherwise emptiest first. <paramref name="cursor"/> is the
        /// previous page's NextPageCursor (null for the first page).
        /// Throws <see cref="GameDiscoveryException"/> on failure and
        /// OperationCanceledException when cancelled.
        /// </summary>
        public static async Task<GameServerPage> GetServersAsync(long placeId, bool sortDescending, string? cursor, CancellationToken cancellationToken)
        {
            const string LOG_IDENT = "GameDiscoveryService::GetServersAsync";

            if (placeId <= 0)
                throw new ArgumentOutOfRangeException(nameof(placeId));

            string url = $"https://games.roblox.com/v1/games/{placeId}/servers/Public"
                + $"?sortOrder={(sortDescending ? "Desc" : "Asc")}&limit=100";

            if (!String.IsNullOrEmpty(cursor))
                url += $"&cursor={Uri.EscapeDataString(cursor)}";

            var response = await GetJsonAsync<DiscoveryServerListResponse>(url, cancellationToken);

            // a server without a valid instance id cannot be joined
            // (GameLauncher only embeds GUID instance ids), so it is
            // not worth a row; duplicates across the page are dropped
            var servers = new List<DiscoveryServerInstance>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var server in response.Data)
            {
                if (server is null
                    || !Guid.TryParse(server.Id, out _)
                    || server.MaxPlayers <= 0
                    || !seenIds.Add(server.Id))
                {
                    continue;
                }

                server.Playing = Math.Clamp(server.Playing, 0, server.MaxPlayers);

                if (server.Ping is int ping)
                    server.Ping = Math.Clamp(ping, 0, 10000);

                if (Double.IsNaN(server.Fps) || Double.IsInfinity(server.Fps) || server.Fps < 0)
                    server.Fps = 0;

                servers.Add(server);

                if (servers.Count >= 100)
                    break;
            }

            App.Logger.WriteLine(LOG_IDENT, $"Server list for place {placeId} returned {servers.Count} servers (more pages: {!String.IsNullOrEmpty(response.NextPageCursor)})");

            return new GameServerPage
            {
                Servers = servers,
                NextPageCursor = String.IsNullOrEmpty(response.NextPageCursor)
                    || response.NextPageCursor.Length > 4096
                    || String.Equals(response.NextPageCursor, cursor, StringComparison.Ordinal)
                    ? null
                    : response.NextPageCursor
            };
        }

        /// <summary>
        /// Best-effort batch lookup of place names and universe ids,
        /// for labelling history entries. Never throws for API or
        /// network failures (the caller keeps its place-id fallback
        /// labels); only cancellation propagates.
        /// </summary>
        public static async Task<Dictionary<long, PlaceDetailsResponse>> ResolvePlacesAsync(IReadOnlyCollection<long> placeIds, CancellationToken cancellationToken)
        {
            const string LOG_IDENT = "GameDiscoveryService::ResolvePlacesAsync";

            var result = new Dictionary<long, PlaceDetailsResponse>();

            var ids = (placeIds ?? Array.Empty<long>()).Where(x => x > 0).Distinct().Take(1000).ToList();

            // chunked so one request never carries an unbounded id list
            const int chunkSize = 50;

            for (int offset = 0; offset < ids.Count; offset += chunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var chunk = ids.Skip(offset).Take(chunkSize).ToList();
                string url = $"https://games.roblox.com/v1/games/multiget-place-details?placeIds={String.Join(',', chunk)}";

                try
                {
                    var details = await GetJsonAsync<List<PlaceDetailsResponse>>(url, cancellationToken);

                    foreach (var detail in details)
                    {
                        if (detail is not null && detail.PlaceId > 0)
                            result[detail.PlaceId] = detail;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // names/icons are decorative here; a failed chunk
                    // leaves those rows with their fallback labels
                    App.Logger.WriteLine(LOG_IDENT, $"Place details lookup failed for {chunk.Count} places");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            return result;
        }

        /// <summary>
        /// GET and deserialize JSON with a per-request timeout,
        /// translating failures into <see cref="GameDiscoveryException"/>
        /// so the UI can tell rate limiting apart from other errors.
        /// Caller cancellation always surfaces as
        /// OperationCanceledException, never as a timeout.
        /// </summary>
        private static async Task<T> GetJsonAsync<T>(string url, CancellationToken cancellationToken)
        {
            const string LOG_IDENT = "GameDiscoveryService::GetJsonAsync";

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);

            try
            {
                using var response = await App.HttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    int? retryAfter = GetRetryAfterSeconds(response);

                    App.Logger.WriteLine(LOG_IDENT, $"Roblox rate limited the request (retry after {(retryAfter?.ToString() ?? "unknown")}s)");

                    throw new GameDiscoveryException(
                        GameDiscoveryErrorKind.RateLimited,
                        "Roblox rate limited the request",
                        (int)response.StatusCode,
                        retryAfter);
                }

                if (!response.IsSuccessStatusCode)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Roblox API returned HTTP {(int)response.StatusCode}");

                    throw new GameDiscoveryException(
                        GameDiscoveryErrorKind.HttpError,
                        $"Roblox API returned HTTP {(int)response.StatusCode}",
                        (int)response.StatusCode);
                }

                if (response.Content.Headers.ContentLength is long length && length > MaxResponseBytes)
                    throw new GameDiscoveryException(GameDiscoveryErrorKind.InvalidResponse, "Roblox API response was unexpectedly large");

                // capped streaming read: ReadAsStringAsync buffered a
                // chunked body whole before the length check could run
                string json;
                await using (var stream = await response.Content.ReadAsStreamAsync(timeout.Token))
                using (var buffer = new MemoryStream())
                {
                    byte[] chunk = new byte[81920];
                    int read;

                    while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
                    {
                        if (buffer.Length + read > MaxResponseBytes)
                            throw new GameDiscoveryException(GameDiscoveryErrorKind.InvalidResponse, "Roblox API response was unexpectedly large");

                        buffer.Write(chunk, 0, read);
                    }

                    json = Encoding.UTF8.GetString(buffer.ToArray());
                }

                return JsonSerializer.Deserialize<T>(json)
                    ?? throw new GameDiscoveryException(GameDiscoveryErrorKind.InvalidResponse, "Roblox API returned empty data");
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // the linked token fired but the caller did not cancel:
                // this was our own per-request timeout
                App.Logger.WriteLine(LOG_IDENT, "Roblox API request timed out");
                App.Logger.WriteException(LOG_IDENT, ex);

                throw new GameDiscoveryException(GameDiscoveryErrorKind.Timeout, "Roblox API request timed out", innerException: ex);
            }
            catch (JsonException ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Roblox API returned data that could not be parsed");
                App.Logger.WriteException(LOG_IDENT, ex);

                throw new GameDiscoveryException(GameDiscoveryErrorKind.InvalidResponse, "Roblox API returned invalid data", innerException: ex);
            }
            catch (HttpRequestException ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Roblox API request failed");
                App.Logger.WriteException(LOG_IDENT, ex);

                throw new GameDiscoveryException(GameDiscoveryErrorKind.NetworkError, "Roblox API request failed", innerException: ex);
            }
        }

        /// <summary>
        /// Seconds until the rate limit resets, from Retry-After when
        /// present, otherwise from Roblox's x-ratelimit-reset header
        /// (seconds until the window resets). Null when neither is
        /// usable.
        /// </summary>
        private static int? GetRetryAfterSeconds(HttpResponseMessage response)
        {
            if (response.Headers.RetryAfter?.Delta is TimeSpan delta && delta > TimeSpan.Zero)
                return Math.Clamp((int)Math.Ceiling(delta.TotalSeconds), 1, 3600);

            if (response.Headers.TryGetValues("x-ratelimit-reset", out var values))
            {
                foreach (string value in values)
                {
                    // clamp: the header is sometimes an epoch, and a
                    // bogus value must not become "wait 56 years"
                    if (Int32.TryParse(value.Trim(), out int seconds) && seconds > 0)
                        return Math.Min(seconds, 3600);
                }
            }

            return null;
        }
    }
}
