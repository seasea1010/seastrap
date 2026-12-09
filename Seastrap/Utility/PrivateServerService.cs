namespace Seastrap.Utility
{
    public enum PrivateServersLoadStatus
    {
        Success,
        NoAccount,
        InvalidCookie,
        RateLimited,
        Error
    }

    /// <summary>
    /// One private server the active account owns or has been given access
    /// to, ready for display. The join credential (access/link/share code)
    /// is held internally only: it is never exposed to the UI, never
    /// logged, and leaves this object only inside the deeplink handed to
    /// the new Tide process by <see cref="PrivateServerService.JoinAsync"/>.
    /// </summary>
    public class PrivateServerInfo
    {
        public long PlaceId { get; internal set; }

        public long UniverseId { get; internal set; }

        public long VipServerId { get; internal set; }

        public string Name { get; internal set; } = string.Empty;

        public string GameName { get; internal set; } = string.Empty;

        public string? ThumbnailUrl { get; internal set; }

        public long OwnerId { get; internal set; }

        public string OwnerName { get; internal set; } = string.Empty;

        public bool IsOwnedByActiveAccount { get; internal set; }

        public int? Playing { get; internal set; }

        public int? MaxPlayers { get; internal set; }

        public DateTime? ExpirationDate { get; internal set; }

        /// <summary>
        /// True when Tide has everything needed to join this server
        /// directly (a place id plus a join credential returned by
        /// Roblox). Entries without a credential are listed for
        /// information only; see the limitation note on
        /// <see cref="PrivateServerService"/>.
        /// </summary>
        public bool CanJoin => PlaceId > 0 && JoinCredentialKind is not null;

        internal string? JoinCredentialKind =>
            IsUsableCode(AccessCode) ? "accessCode" :
            IsUsableCode(LinkCode) ? "linkCode" :
            IsUsableCode(ShareCode) ? "shareCode" :
            null;

        // credentials: internal, never log/display/serialize
        internal string AccessCode { get; set; } = string.Empty;

        internal string LinkCode { get; set; } = string.Empty;

        internal string ShareCode { get; set; } = string.Empty;

        internal string JobId { get; set; } = string.Empty;

        internal bool FromMyServersList { get; set; }

        internal static bool IsUsableCode(string? code)
        {
            if (String.IsNullOrEmpty(code) || code.Length > 512)
                return false;

            // codes are opaque tokens; anything with whitespace or control
            // characters is not a code Roblox issued and must not be
            // embedded in a deeplink, even escaped
            return !code.Any(c => Char.IsWhiteSpace(c) || Char.IsControl(c));
        }
    }

    public class PrivateServersLoadResult
    {
        public PrivateServersLoadStatus Status { get; internal set; } = PrivateServersLoadStatus.Error;

        public IReadOnlyList<PrivateServerInfo> Servers { get; internal set; } = Array.Empty<PrivateServerInfo>();

        /// <summary>
        /// True when part of the load could not be completed (a candidate
        /// game could not be checked, a page failed, the candidate cap was
        /// hit, ...), so <see cref="Servers"/> may be incomplete even
        /// though the load itself succeeded.
        /// </summary>
        public bool IsPartial { get; internal set; }

        /// <summary>True when Roblox rate-limited part of this load.</summary>
        public bool WasRateLimited { get; internal set; }

        /// <summary>Display name of the account the list belongs to, if known.</summary>
        public string AccountDisplayName { get; internal set; } = string.Empty;
    }

    /// <summary>
    /// Lists and joins the active Tide account's private servers.
    ///
    /// Sources, both authenticated with the active account's stored cookie
    /// (decrypted in memory via CookieVault, sent only as a header to
    /// games.roblox.com, never logged):
    ///
    /// 1. GET https://games.roblox.com/v1/private-servers/my-private-servers
    ///    — the account-wide list of the user's own private servers.
    /// 2. GET https://games.roblox.com/v1/games/{placeId}/private-servers
    ///    — the per-experience list behind the website's Servers tab. This
    ///    is the list that also contains servers other people have given
    ///    the account access to, and its entries carry the accessCode
    ///    needed to join. It is queried for the games Tide already knows
    ///    about (favorites and recent play history, capped), plus any game
    ///    from source 1 whose entry arrived without a join credential.
    ///
    /// Limitation, by design of Roblox's APIs: there is no account-wide
    /// "servers shared with me" list, and a numeric vipServerId alone is
    /// not joinable — joining needs the accessCode (or a link/share code).
    /// So a server the user was only invited to by link, for a game that
    /// is neither favorited nor in recent history, cannot be discovered
    /// here; and an entry Roblox returns without any code is shown with
    /// joining unavailable instead of guessing a deeplink.
    ///
    /// Joining uses the same deeplink form as server rejoin
    /// (roblox://experiences/start?placeId=...&amp;accessCode=...), handed
    /// to a new Tide process so it goes through the normal bootstrapper
    /// flow. The code is never written to the log or shown in the UI.
    /// </summary>
    public static class PrivateServerService
    {
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

        // overall budget for the per-game candidate checks in one load, so
        // a long favorites list cannot keep the page loading (or hammer
        // Roblox) indefinitely
        private static readonly TimeSpan CandidateBudget = TimeSpan.FromSeconds(45);

        private const int MaxMyServersPages = 10;
        private const int MaxPlacePages = 2;
        private const int MaxCandidatePlaces = 24;
        private const int PageLimit = 100;

        private class PrivateServerApiException : Exception
        {
            public HttpStatusCode StatusCode { get; }

            public PrivateServerApiException(HttpStatusCode statusCode)
                : base($"Roblox private-server request failed with status {(int)statusCode}")
            {
                StatusCode = statusCode;
            }
        }

        /// <summary>
        /// Load the active account's own and shared private servers.
        /// Never throws for account/API problems (they are reported via
        /// <see cref="PrivateServersLoadResult.Status"/>); only caller
        /// cancellation propagates.
        /// </summary>
        public static async Task<PrivateServersLoadResult> GetPrivateServersAsync(CancellationToken cancellationToken = default)
        {
            const string LOG_IDENT = "PrivateServerService::GetPrivateServersAsync";

            var (account, cookie, failure) = GetActiveAccountCookie(LOG_IDENT);

            if (failure is not null)
                return failure;

            var result = new PrivateServersLoadResult
            {
                AccountDisplayName = AccountDisplayName(account!)
            };

            var servers = new List<PrivateServerInfo>();
            bool myListFailed = false;

            // source 1: the account-wide own-servers list
            try
            {
                var entries = await FetchPagedAsync(
                    cursor => BuildMyServersUrl(cursor),
                    MaxMyServersPages,
                    cookie!,
                    "my-private-servers",
                    cancellationToken);

                foreach (var entry in Flatten(entries))
                    MergeInto(servers, ToInfo(entry, placeIdHint: 0, universeIdHint: 0, gameNameHint: string.Empty, fromMyList: true), account!.UserId);
            }
            catch (PrivateServerApiException ex) when (IsAuthFailure(ex.StatusCode))
            {
                App.Logger.WriteLine(LOG_IDENT, "The active account's cookie was rejected by Roblox");
                result.Status = PrivateServersLoadStatus.InvalidCookie;
                return result;
            }
            catch (PrivateServerApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                // do not fall through to the per-game checks: Roblox just
                // told us to slow down
                App.Logger.WriteLine(LOG_IDENT, "Roblox rate-limited the private-server list request");
                result.Status = PrivateServersLoadStatus.RateLimited;
                result.WasRateLimited = true;
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // the account-wide endpoint is undocumented; if it moves or
                // changes shape, the per-game checks below can still find
                // the servers for games Tide knows about
                App.Logger.WriteLine(LOG_IDENT, "Failed to load the account-wide private-server list, falling back to per-game checks");
                App.Logger.WriteException(LOG_IDENT, ex);
                myListFailed = true;
                result.IsPartial = true;
            }

            // entries that only carried a universe id get their root
            // place resolved now, so the per-game checks below can still
            // fetch a join credential for them
            await ResolveGameDetailsAsync(servers, cancellationToken);

            // source 2: per-game checks for shared/invited servers and for
            // credentials the account-wide list did not include
            var candidates = CollectCandidatePlaces(servers, out bool candidatesCapped);

            if (candidatesCapped)
                result.IsPartial = true;

            var deadline = DateTime.UtcNow + CandidateBudget;

            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (DateTime.UtcNow >= deadline)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Private-server candidate budget exhausted, returning the servers found so far");
                    result.IsPartial = true;
                    break;
                }

                try
                {
                    var entries = await FetchPagedAsync(
                        cursor => BuildPlaceServersUrl(candidate.PlaceId, cursor),
                        MaxPlacePages,
                        cookie!,
                        "place private-servers",
                        cancellationToken);

                    foreach (var entry in Flatten(entries))
                        MergeInto(servers, ToInfo(entry, candidate.PlaceId, candidate.UniverseId, candidate.GameName, fromMyList: false), account!.UserId);
                }
                catch (PrivateServerApiException ex) when (IsAuthFailure(ex.StatusCode))
                {
                    App.Logger.WriteLine(LOG_IDENT, "The active account's cookie was rejected by Roblox");
                    result.Status = PrivateServersLoadStatus.InvalidCookie;
                    result.Servers = SortServers(servers);
                    return result;
                }
                catch (PrivateServerApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Roblox rate-limited private-server checks at place {candidate.PlaceId}, stopping candidate checks");
                    result.WasRateLimited = true;
                    result.IsPartial = true;
                    break;
                }
                catch (PrivateServerApiException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
                {
                    // a game with private servers disabled (or a stale
                    // favorite/history place) legitimately has no list;
                    // that is not a partial failure
                    App.Logger.WriteLine(LOG_IDENT, $"No private-server list for place {candidate.PlaceId} (HTTP {(int)ex.StatusCode})");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to check private servers for place {candidate.PlaceId}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    result.IsPartial = true;
                }
            }

            // drop entries that identify neither a game nor a server; they
            // can only be grouping rows or malformed data
            servers.RemoveAll(x => x.PlaceId <= 0 && x.UniverseId <= 0);

            await ResolveGameDetailsAsync(servers, cancellationToken);

            servers.RemoveAll(x => x.PlaceId <= 0);

            result.Servers = SortServers(servers);

            if (result.Servers.Count > 0)
                result.Status = PrivateServersLoadStatus.Success;
            else if (result.WasRateLimited)
                result.Status = PrivateServersLoadStatus.RateLimited;
            else if (myListFailed && candidates.Count == 0)
                result.Status = PrivateServersLoadStatus.Error;
            else
                result.Status = PrivateServersLoadStatus.Success;

            App.Logger.WriteLine(LOG_IDENT, $"Loaded {result.Servers.Count} private server(s) for the active account (partial: {result.IsPartial})");

            return result;
        }

        /// <summary>
        /// Load the private servers the active account can join in one
        /// specific game (own and shared). Same status reporting as
        /// <see cref="GetPrivateServersAsync"/>.
        /// </summary>
        public static async Task<PrivateServersLoadResult> GetPrivateServersForPlaceAsync(long placeId, CancellationToken cancellationToken = default)
        {
            const string LOG_IDENT = "PrivateServerService::GetPrivateServersForPlaceAsync";

            if (placeId <= 0)
                throw new ArgumentOutOfRangeException(nameof(placeId));

            var (account, cookie, failure) = GetActiveAccountCookie(LOG_IDENT);

            if (failure is not null)
                return failure;

            var result = new PrivateServersLoadResult
            {
                AccountDisplayName = AccountDisplayName(account!)
            };

            try
            {
                var entries = await FetchPagedAsync(
                    cursor => BuildPlaceServersUrl(placeId, cursor),
                    MaxPlacePages,
                    cookie!,
                    "place private-servers",
                    cancellationToken);

                var servers = new List<PrivateServerInfo>();

                foreach (var entry in Flatten(entries))
                    MergeInto(servers, ToInfo(entry, placeId, universeIdHint: 0, gameNameHint: string.Empty, fromMyList: false), account!.UserId);

                await ResolveGameDetailsAsync(servers, cancellationToken);

                result.Servers = SortServers(servers);
                result.Status = PrivateServersLoadStatus.Success;
            }
            catch (PrivateServerApiException ex) when (IsAuthFailure(ex.StatusCode))
            {
                result.Status = PrivateServersLoadStatus.InvalidCookie;
            }
            catch (PrivateServerApiException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                result.Status = PrivateServersLoadStatus.RateLimited;
                result.WasRateLimited = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to load private servers for place {placeId}");
                App.Logger.WriteException(LOG_IDENT, ex);
                result.Status = PrivateServersLoadStatus.Error;
            }

            return result;
        }

        /// <summary>
        /// Join a private server by handing its deeplink to a new Tide
        /// process (the normal bootstrapper flow, like server rejoin).
        /// Throws <see cref="InvalidOperationException"/> when the entry
        /// has no usable join credential. The credential itself is never
        /// logged or included in exception messages.
        /// </summary>
        public static Task JoinAsync(PrivateServerInfo server)
        {
            const string LOG_IDENT = "PrivateServerService::JoinAsync";

            if (server is null)
                throw new ArgumentNullException(nameof(server));

            string deeplink = BuildJoinDeeplink(server);

            var startInfo = new ProcessStartInfo
            {
                FileName = Paths.Process,
                UseShellExecute = false
            };

            startInfo.ArgumentList.Add(deeplink);

            using var launchedProcess = Process.Start(startInfo);

            if (launchedProcess is null)
                throw new InvalidOperationException("Failed to start a new Tide process for the private-server join");

            // place id and credential kind only: never the code itself
            App.Logger.WriteLine(LOG_IDENT, $"Joining private server in place {server.PlaceId} via {server.JoinCredentialKind}");

            return Task.CompletedTask;
        }

        private static string BuildJoinDeeplink(PrivateServerInfo server)
        {
            if (server.PlaceId <= 0)
                throw new InvalidOperationException("This private server entry has no place to join");

            // the accessCode form is the one server rejoin already uses
            // (ActivityData.GetInviteDeeplink); linkCode is the deeplink
            // form of a private-server invite link. Values are escaped so
            // a crafted code cannot smuggle in extra parameters.
            if (PrivateServerInfo.IsUsableCode(server.AccessCode))
                return $"roblox://experiences/start?placeId={server.PlaceId}&accessCode={Uri.EscapeDataString(server.AccessCode)}";

            if (PrivateServerInfo.IsUsableCode(server.LinkCode))
                return $"roblox://experiences/start?placeId={server.PlaceId}&linkCode={Uri.EscapeDataString(server.LinkCode)}";

            if (PrivateServerInfo.IsUsableCode(server.ShareCode))
                return $"roblox://navigation/share_links?code={Uri.EscapeDataString(server.ShareCode)}&type=Server";

            throw new InvalidOperationException("Roblox did not return a join code for this private server");
        }

        #region Account / cookie

        private static bool IsAuthFailure(HttpStatusCode statusCode) =>
            statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

        private static string AccountDisplayName(StoredAccount account)
        {
            if (!String.IsNullOrEmpty(account.DisplayName))
                return account.DisplayName;

            if (!String.IsNullOrEmpty(account.Username))
                return account.Username;

            return Strings.Menu_Accounts_UnknownAccount;
        }

        /// <summary>
        /// Resolve the active account and decrypt its cookie in memory.
        /// On failure, returns a ready-to-return result instead. The
        /// plaintext cookie must only ever be passed to
        /// <see cref="SendAuthenticatedAsync"/> and never logged.
        /// </summary>
        private static (StoredAccount? Account, string? Cookie, PrivateServersLoadResult? Failure) GetActiveAccountCookie(string logIdent)
        {
            StoredAccount? account;

            try
            {
                account = App.Accounts.ActiveAccount;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(logIdent, "Failed to read the active account");
                App.Logger.WriteException(logIdent, ex);

                return (null, null, new PrivateServersLoadResult { Status = PrivateServersLoadStatus.Error });
            }

            if (account is null)
                return (null, null, new PrivateServersLoadResult { Status = PrivateServersLoadStatus.NoAccount });

            try
            {
                string cookie = CookieVault.Unprotect(account.EncryptedCookie);

                if (String.IsNullOrEmpty(cookie))
                    throw new InvalidOperationException("The active account's cookie decrypted to an empty value");

                return (account, cookie, null);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(logIdent, "Failed to decrypt the active account's cookie");
                App.Logger.WriteException(logIdent, ex);

                return (null, null, new PrivateServersLoadResult
                {
                    Status = PrivateServersLoadStatus.InvalidCookie,
                    AccountDisplayName = AccountDisplayName(account)
                });
            }
        }

        #endregion

        #region Roblox API

        private static string BuildMyServersUrl(string? cursor)
        {
            string url = $"https://games.roblox.com/v1/private-servers/my-private-servers?limit={PageLimit}";

            if (!String.IsNullOrEmpty(cursor))
                url += $"&cursor={Uri.EscapeDataString(cursor)}";

            return url;
        }

        private static string BuildPlaceServersUrl(long placeId, string? cursor)
        {
            string url = $"https://games.roblox.com/v1/games/{placeId}/private-servers?limit={PageLimit}";

            if (!String.IsNullOrEmpty(cursor))
                url += $"&cursor={Uri.EscapeDataString(cursor)}";

            return url;
        }

        /// <summary>
        /// Fetch a cursor-paginated private-server list. Stops at
        /// <paramref name="maxPages"/>, on an empty page, or when Roblox
        /// repeats a cursor (which would otherwise loop forever).
        /// </summary>
        private static async Task<List<PrivateServerEntryResponse>> FetchPagedAsync(
            Func<string?, string> buildUrl,
            int maxPages,
            string cookie,
            string endpointName,
            CancellationToken cancellationToken)
        {
            var entries = new List<PrivateServerEntryResponse>();
            var seenCursors = new HashSet<string>();
            string? cursor = null;

            for (int page = 0; page < maxPages; page++)
            {
                var response = await SendAuthenticatedAsync(buildUrl(cursor), cookie, endpointName, cancellationToken);

                entries.AddRange(response.Data.Where(x => x is not null));

                cursor = response.NextPageCursor;

                if (String.IsNullOrEmpty(cursor) || response.Data.Count == 0 || !seenCursors.Add(cursor))
                    break;
            }

            return entries;
        }

        private static async Task<PrivateServerListResponse> SendAuthenticatedAsync(string url, string cookie, string endpointName, CancellationToken cancellationToken)
        {
            // the cookie must only ever go to Roblox's own endpoints, in a
            // header (never in a URL, where it would end up in logs). The
            // URLs are built by this class, but check anyway so a future
            // caller cannot widen where the credential travels.
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || uri.Host != "games.roblox.com")
            {
                throw new InvalidOperationException("Refusing to send the account cookie to a non-Roblox endpoint");
            }

            if (!CookieVault.IsSendableCookie(cookie))
                throw new InvalidOperationException("Refusing to send a malformed account cookie");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);

            request.Headers.TryAddWithoutValidation("Cookie", $".ROBLOSECURITY={cookie}");
            request.Headers.TryAddWithoutValidation("Referer", "https://www.roblox.com/");

            // no-redirect client: the cookie must never be forwarded to
            // a redirect target; a 3xx is treated as failure below.
            // ResponseHeadersRead so the body cap below is real: the
            // default buffered the whole body first.
            using var response = await App.AuthenticatedHttpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

            if (!response.IsSuccessStatusCode)
            {
                // status and endpoint name only: the response body is not
                // logged, as error payloads around private servers are
                // not worth the risk of echoing a code back into the log
                App.Logger.WriteLine("PrivateServerService::SendAuthenticatedAsync", $"Roblox returned {(int)response.StatusCode} for {endpointName}");
                throw new PrivateServerApiException(response.StatusCode);
            }

            const int maxResponseBytes = 5 * 1024 * 1024;
            string json;

            await using (var stream = await response.Content.ReadAsStreamAsync(timeout.Token))
            using (var buffer = new MemoryStream())
            {
                byte[] chunk = new byte[81920];
                int read;

                while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
                {
                    if (buffer.Length + read > maxResponseBytes)
                        throw new InvalidHTTPResponseException("Roblox private-server API returned an unexpectedly large response");

                    buffer.Write(chunk, 0, read);
                }

                json = Encoding.UTF8.GetString(buffer.ToArray());
            }

            var parsed = JsonSerializer.Deserialize<PrivateServerListResponse>(json)
                ?? throw new InvalidHTTPResponseException("Roblox private-server API returned invalid data");

            parsed.Data ??= new List<PrivateServerEntryResponse>();
            return parsed;
        }

        #endregion

        #region Candidate places

        private class CandidatePlace
        {
            public long PlaceId { get; set; }

            public long UniverseId { get; set; }

            public string GameName { get; set; } = string.Empty;
        }

        /// <summary>
        /// Games worth a per-game private-server check, in priority order:
        /// games from the account-wide list whose entries have no join
        /// credential yet, then favorites, then recent play history.
        /// Only place/universe ids are taken from history — a stored
        /// session access code is never reused for listing or joining.
        /// </summary>
        private static List<CandidatePlace> CollectCandidatePlaces(List<PrivateServerInfo> servers, out bool capped)
        {
            const string LOG_IDENT = "PrivateServerService::CollectCandidatePlaces";

            var candidates = new List<CandidatePlace>();
            var seen = new HashSet<long>();

            void Add(long placeId, long universeId, string gameName)
            {
                if (placeId <= 0 || !seen.Add(placeId))
                    return;

                candidates.Add(new CandidatePlace
                {
                    PlaceId = placeId,
                    UniverseId = universeId,
                    GameName = gameName ?? string.Empty
                });
            }

            foreach (var server in servers.Where(x => !x.CanJoin))
                Add(server.PlaceId, server.UniverseId, server.GameName);

            try
            {
                foreach (var favorite in App.Favorites.Favorites)
                    Add(favorite.PlaceId, 0, favorite.Name);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read favorites for private-server candidates");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            try
            {
                // GetEntries reads a file under an inter-process lock;
                // entries are newest first, so this naturally prefers
                // recently played games
                foreach (var entry in ActivityHistoryManager.GetEntries())
                    Add(entry.PlaceId, entry.UniverseId, string.Empty);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read play history for private-server candidates");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            capped = candidates.Count > MaxCandidatePlaces;

            if (capped)
                candidates = candidates.Take(MaxCandidatePlaces).ToList();

            return candidates;
        }

        #endregion

        #region Mapping / merging

        /// <summary>
        /// Flatten grouping entries (game/universe rows with nested
        /// servers) into plain server entries, inheriting the group's
        /// place/universe/game name where the nested entry lacks them.
        /// </summary>
        private static IEnumerable<PrivateServerEntryResponse> Flatten(IEnumerable<PrivateServerEntryResponse> entries)
        {
            foreach (var entry in entries)
            {
                if (entry is null)
                    continue;

                if (entry.NestedServers.Count == 0)
                {
                    yield return entry;
                    continue;
                }

                foreach (var nested in Flatten(entry.NestedServers))
                {
                    if (nested.PlaceId == 0)
                        nested.PlaceId = entry.PlaceId;
                    if (nested.UniverseId == 0)
                        nested.UniverseId = entry.UniverseId;
                    if (String.IsNullOrEmpty(nested.GameName))
                        nested.GameName = !String.IsNullOrEmpty(entry.GameName) ? entry.GameName : entry.Name;
                    if (nested.Owner is null)
                        nested.Owner = entry.Owner;

                    yield return nested;
                }
            }
        }

        private static PrivateServerInfo ToInfo(PrivateServerEntryResponse entry, long placeIdHint, long universeIdHint, string gameNameHint, bool fromMyList)
        {
            return new PrivateServerInfo
            {
                PlaceId = entry.PlaceId > 0 ? entry.PlaceId : placeIdHint,
                UniverseId = entry.UniverseId > 0 ? entry.UniverseId : universeIdHint,
                VipServerId = Math.Max(0, entry.VipServerId),
                Name = NotificationText.Truncate(entry.Name, 200),
                GameName = NotificationText.Truncate(
                    !String.IsNullOrEmpty(entry.GameName) ? entry.GameName : gameNameHint, 200),
                OwnerId = Math.Max(0, entry.Owner?.Id ?? 0),
                OwnerName = NotificationText.Truncate(OwnerDisplayName(entry.Owner), 100),
                Playing = entry.Playing is int playing ? Math.Max(0, playing) : null,
                MaxPlayers = entry.MaxPlayers is int maxPlayers && maxPlayers > 0 ? maxPlayers : null,
                ExpirationDate = entry.ExpirationDate,
                AccessCode = entry.AccessCode ?? string.Empty,
                LinkCode = entry.LinkCode ?? string.Empty,
                ShareCode = entry.ShareCode ?? string.Empty,
                JobId = entry.Id ?? string.Empty,
                FromMyServersList = fromMyList
            };
        }

        private static string OwnerDisplayName(PrivateServerOwner? owner)
        {
            if (owner is null)
                return string.Empty;

            if (!String.IsNullOrEmpty(owner.DisplayName))
                return owner.DisplayName;

            return owner.Name ?? string.Empty;
        }

        /// <summary>
        /// Identity used to merge the same server seen from both sources.
        /// The numeric vipServerId is authoritative; otherwise the same
        /// owner can only hold one private server per game, so
        /// place+owner (or place+name when the owner is unknown) is a
        /// safe fallback. Credentials are never part of the key.
        /// </summary>
        private static string MergeKey(PrivateServerInfo server)
        {
            if (server.VipServerId > 0)
                return $"vip:{server.VipServerId}";

            if (server.PlaceId > 0 && server.OwnerId > 0)
                return $"place-owner:{server.PlaceId}:{server.OwnerId}";

            if (server.PlaceId > 0 && !String.IsNullOrEmpty(server.Name))
                return $"place-name:{server.PlaceId}:{server.Name.Trim().ToLowerInvariant()}";

            // no stable identity: keep the entry separate rather than
            // merging it into an unrelated server
            return $"unique:{Guid.NewGuid()}";
        }

        private static void MergeInto(List<PrivateServerInfo> servers, PrivateServerInfo incoming, long activeUserId)
        {
            string key = MergeKey(incoming);
            var existing = servers.FirstOrDefault(x => MergeKey(x) == key && !key.StartsWith("unique:"));

            if (existing is null)
            {
                incoming.IsOwnedByActiveAccount =
                    (incoming.OwnerId > 0 && incoming.OwnerId == activeUserId)
                    || (incoming.OwnerId == 0 && incoming.FromMyServersList);
                servers.Add(incoming);
                return;
            }

            if (existing.PlaceId == 0)
                existing.PlaceId = incoming.PlaceId;
            if (existing.UniverseId == 0)
                existing.UniverseId = incoming.UniverseId;
            if (existing.VipServerId == 0)
                existing.VipServerId = incoming.VipServerId;
            if (String.IsNullOrEmpty(existing.Name))
                existing.Name = incoming.Name;
            if (String.IsNullOrEmpty(existing.GameName))
                existing.GameName = incoming.GameName;
            if (existing.OwnerId == 0)
                existing.OwnerId = incoming.OwnerId;
            if (String.IsNullOrEmpty(existing.OwnerName))
                existing.OwnerName = incoming.OwnerName;
            if (existing.ExpirationDate is null)
                existing.ExpirationDate = incoming.ExpirationDate;

            // player counts from the per-game list describe the running
            // instance; the account-wide list's counts (when present at
            // all) do not, so they only fill gaps
            if (!incoming.FromMyServersList || existing.Playing is null)
                existing.Playing = incoming.Playing ?? existing.Playing;
            if (!incoming.FromMyServersList || existing.MaxPlayers is null)
                existing.MaxPlayers = incoming.MaxPlayers ?? existing.MaxPlayers;

            if (String.IsNullOrEmpty(existing.AccessCode))
                existing.AccessCode = incoming.AccessCode;
            if (String.IsNullOrEmpty(existing.LinkCode))
                existing.LinkCode = incoming.LinkCode;
            if (String.IsNullOrEmpty(existing.ShareCode))
                existing.ShareCode = incoming.ShareCode;
            if (String.IsNullOrEmpty(existing.JobId))
                existing.JobId = incoming.JobId;

            existing.FromMyServersList |= incoming.FromMyServersList;
            existing.IsOwnedByActiveAccount =
                (existing.OwnerId > 0 && existing.OwnerId == activeUserId)
                || (existing.OwnerId == 0 && existing.FromMyServersList);
        }

        private static IReadOnlyList<PrivateServerInfo> SortServers(List<PrivateServerInfo> servers)
        {
            return servers
                .OrderByDescending(x => x.IsOwnedByActiveAccount)
                .ThenBy(x => x.GameName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        #endregion

        #region Game name / icon resolution

        /// <summary>
        /// Best-effort game name, root place, and icon resolution using
        /// public endpoints only (no cookie is sent: this data is public
        /// and the credential should not travel where it is not needed).
        /// Failures leave fallback labels in place and never fail the load.
        /// </summary>
        private static async Task ResolveGameDetailsAsync(List<PrivateServerInfo> servers, CancellationToken cancellationToken)
        {
            const string LOG_IDENT = "PrivateServerService::ResolveGameDetailsAsync";

            if (servers.Count == 0)
                return;

            try
            {
                // place -> universe + name, in batches
                var placeIds = servers
                    .Where(x => x.PlaceId > 0 && (x.UniverseId == 0 || String.IsNullOrEmpty(x.GameName)))
                    .Select(x => x.PlaceId)
                    .Distinct()
                    .ToList();

                foreach (var batch in placeIds.Chunk(50))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(RequestTimeout);

                    var details = await Http.GetJson<List<PlaceDetailsResponse>>(
                        $"https://games.roblox.com/v1/games/multiget-place-details?placeIds={String.Join(',', batch)}",
                        timeout.Token);

                    foreach (var detail in details.Where(x => x is not null))
                    {
                        foreach (var server in servers.Where(x => x.PlaceId == detail.PlaceId))
                        {
                            if (server.UniverseId == 0)
                                server.UniverseId = detail.UniverseId;
                            if (String.IsNullOrEmpty(server.GameName) && !String.IsNullOrEmpty(detail.Name))
                                server.GameName = detail.Name;
                        }
                    }
                }

                // universe -> root place (for entries that only carried a
                // universe id), canonical name, and icon
                var universeIds = servers
                    .Where(x => x.UniverseId > 0 && (x.PlaceId == 0 || String.IsNullOrEmpty(x.GameName) || x.ThumbnailUrl is null))
                    .Select(x => x.UniverseId)
                    .Distinct()
                    .ToList();

                foreach (var batch in universeIds.Chunk(50))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(RequestTimeout);

                    await UniverseDetails.FetchBulk(String.Join(',', batch)).WaitAsync(timeout.Token);
                }

                foreach (var server in servers.Where(x => x.UniverseId > 0))
                {
                    var details = UniverseDetails.LoadFromCache(server.UniverseId);

                    if (details?.Data is null)
                        continue;

                    if (server.PlaceId == 0 && details.Data.RootPlaceId > 0)
                        server.PlaceId = details.Data.RootPlaceId;
                    if (String.IsNullOrEmpty(server.GameName) && !String.IsNullOrEmpty(details.Data.Name))
                        server.GameName = details.Data.Name;

                    server.ThumbnailUrl = SafeThumbnailUrl(details.Thumbnail?.ImageUrl);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to resolve private-server game names/icons, using fallback labels");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static string? SafeThumbnailUrl(string? url)
        {
            if (String.IsNullOrEmpty(url)
                || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps)
            {
                return null;
            }

            string host = uri.Host;

            bool isRobloxHost =
                host == "roblox.com" || host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase)
                || host == "rbxcdn.com" || host.EndsWith(".rbxcdn.com", StringComparison.OrdinalIgnoreCase);

            return isRobloxHost ? url : null;
        }

        #endregion
    }
}
