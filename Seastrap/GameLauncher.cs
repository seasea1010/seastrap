using System.Web;

namespace Seastrap
{
    /// <summary>
    /// Launches Roblox games from within Tide itself (favorites, friends),
    /// as opposed to launches handed to Tide by the browser.
    ///
    /// The join is expressed as a roblox:// deeplink and handed to a new
    /// Tide process, which runs it through the normal bootstrapper flow -
    /// the same deeplink form the server rejoin feature already uses. Note
    /// that, unlike AccountManager's launches, this does not mint a fresh
    /// authentication ticket: AccountManager exposes no public API for a
    /// place-scoped ticket launch (its ticket fetch and cookie decryption
    /// are private, and LaunchAccountAsync takes no place id), so the join
    /// relies on the Roblox Player's own session, exactly like server
    /// rejoin does.
    /// </summary>
    public static class GameLauncher
    {
        private static readonly TimeSpan ServerQueryTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Build the join deeplink for a place, optionally targeting a
        /// specific server instance.
        /// </summary>
        public static string BuildJoinDeeplink(long placeId, string? gameInstanceId = null)
        {
            const string LOG_IDENT = "GameLauncher::BuildJoinDeeplink";

            // placeId is a long, so it can only ever render as digits
            string deeplink = $"roblox://experiences/start?placeId={placeId}";

            if (!String.IsNullOrEmpty(gameInstanceId))
            {
                // instance ids come from Roblox API responses and are GUIDs;
                // never embed one raw, as a crafted value could smuggle in
                // extra deeplink parameters
                if (Guid.TryParse(gameInstanceId, out _))
                    deeplink += $"&gameInstanceId={Uri.EscapeDataString(gameInstanceId)}";
                else
                    App.Logger.WriteLine(LOG_IDENT, $"Skipping malformed game instance id for place {placeId}");
            }

            return deeplink;
        }

        /// <summary>
        /// The roblox-player: launch URI for joining a place, in the shape
        /// the Roblox website generates. It cannot carry an authentication
        /// ticket (tickets are short-lived, so one cannot be baked into a
        /// file); the join relies on the Player's own session.
        /// </summary>
        public static string BuildPlayerLaunchUri(long placeId)
        {
            string placeLauncherUrl = $"https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestGame&placeId={placeId}&isPlayTogetherGame=false";

            return $"roblox-player:1+launchmode:play+launchtime:{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}+placelauncherurl:{HttpUtility.UrlEncode(placeLauncherUrl)}";
        }

        /// <summary>
        /// Create a Windows internet shortcut (.url) on the desktop that
        /// joins the given favorite game through Tide.
        /// </summary>
        public static void CreateDesktopShortcut(FavoriteGame favorite)
        {
            string fileName = String.Join("_", (favorite.Name ?? string.Empty).Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.', ' ');

            // reserved device names and empty results cannot be written
            string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

            // cap the name: a very long game name would exceed the
            // 255-character file-name limit and the write would fail
            if (fileName.Length > 100)
                fileName = fileName[..100].TrimEnd('.', ' ');

            if (String.IsNullOrWhiteSpace(fileName) || reserved.Contains(fileName, StringComparer.OrdinalIgnoreCase)
                || reserved.Contains(Path.GetFileNameWithoutExtension(fileName), StringComparer.OrdinalIgnoreCase))
                fileName = $"Roblox {favorite.PlaceId}";

            string path = Path.Combine(Paths.Desktop, fileName + ".url");

            string contents = $"[InternetShortcut]\r\nURL={BuildPlayerLaunchUri(favorite.PlaceId)}\r\n";

            File.WriteAllText(path, contents);
        }

        /// <summary>
        /// Launch a game in a new Tide process. When no specific server
        /// instance is requested and the "join the most comfortable server"
        /// setting is enabled, the best public server is resolved first;
        /// any failure there silently falls back to a normal join.
        /// </summary>
        public static async Task LaunchGameAsync(long placeId, string? gameInstanceId = null, string? instanceId = null)
        {
            const string LOG_IDENT = "GameLauncher::LaunchGameAsync";

            if (placeId <= 0)
                throw new ArgumentOutOfRangeException(nameof(placeId));

            if (String.IsNullOrEmpty(gameInstanceId) && App.Settings.Prop.EnableBestServerSelection)
                gameInstanceId = await ResolveBestServerInstanceAsync(placeId);

            string deeplink = BuildJoinDeeplink(placeId, gameInstanceId);

            var startInfo = new ProcessStartInfo
            {
                FileName = Paths.Process,
                UseShellExecute = false
            };

            startInfo.ArgumentList.Add(deeplink);

            if (!String.IsNullOrEmpty(instanceId) && InstanceManager.IsUsableInstanceId(instanceId))
            {
                startInfo.ArgumentList.Add("-instance");
                startInfo.ArgumentList.Add(instanceId);
            }

            using var launchedProcess = Process.Start(startInfo);

            if (launchedProcess is null)
                throw new InvalidOperationException($"The launch process for place {placeId} did not start.");

            App.Logger.WriteLine(LOG_IDENT, $"Launched place {placeId}");
        }

        // hard cap on server list pages considered in one best-server query
        private const int MaxServerPages = 5;

        /// <summary>
        /// Pick the most comfortable public server for a place: the server
        /// with the highest reported FPS among servers that can actually be
        /// joined (not full), breaking ties in favour of the server with
        /// MORE players, since a near-empty server at the same FPS is more
        /// likely to be closing or dead than a populated one. Up to
        /// MaxServerPages pages of the server list are considered before
        /// ranking, so popular games are not judged on their first page
        /// alone.
        ///
        /// Roblox's public API does not expose per-server ping or IP
        /// addresses, so reported FPS and player count are the best
        /// selection criteria available. Returns null on any failure (API
        /// error, timeout, no joinable servers); callers must treat that as
        /// "join normally".
        /// </summary>
        public static async Task<string?> ResolveBestServerInstanceAsync(long placeId)
        {
            const string LOG_IDENT = "GameLauncher::ResolveBestServerInstanceAsync";

            try
            {
                using var timeout = new CancellationTokenSource(ServerQueryTimeout);

                var candidates = new List<GameServerInstance>();
                string? cursor = null;

                for (int page = 0; page < MaxServerPages; page++)
                {
                    string url = $"https://games.roblox.com/v1/games/{placeId}/servers/Public?sortOrder=Asc&limit=100";

                    if (!String.IsNullOrEmpty(cursor))
                        url += $"&cursor={HttpUtility.UrlEncode(cursor)}";

                    GameServerListResponse? serverList;

                    try
                    {
                        using var response = await App.HttpClient.GetAsync(url, timeout.Token);

                        response.EnsureSuccessStatusCode();

                        string json = await response.Content.ReadAsStringAsync(timeout.Token);

                        serverList = JsonSerializer.Deserialize<GameServerListResponse>(json);
                    }
                    catch (Exception ex)
                    {
                        // a failure on a later page (timeout, 429) must not
                        // discard the candidates already collected; rank
                        // what we have instead of joining normally
                        if (candidates.Count == 0)
                            throw;

                        App.Logger.WriteLine(LOG_IDENT, $"Server list page {page + 1} for place {placeId} failed, ranking the {candidates.Count} servers already collected");
                        App.Logger.WriteException(LOG_IDENT, ex);
                        break;
                    }

                    if (serverList is null)
                        break;

                    candidates.AddRange(serverList.Data.Where(x => x is not null));

                    cursor = serverList.NextPageCursor;

                    if (String.IsNullOrEmpty(cursor))
                        break;
                }

                // servers that cannot be joined (full, or with no player
                // slots at all) are never candidates
                var best = candidates
                    .Where(x => x.MaxPlayers > 0 && x.Playing >= 0 && x.Playing < x.MaxPlayers && !String.IsNullOrEmpty(x.Id))
                    .GroupBy(x => x.Id)
                    .Select(g => g.First())
                    .OrderByDescending(x => x.Fps)
                    .ThenByDescending(x => x.Playing)
                    .FirstOrDefault();

                if (best is null)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"No joinable public servers found for place {placeId}");
                    return null;
                }

                App.Logger.WriteLine(LOG_IDENT, $"Selected a server for place {placeId} (fps {best.Fps}, {best.Playing}/{best.MaxPlayers} players)");

                return best.Id;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to query servers for place {placeId}, joining normally");
                App.Logger.WriteException(LOG_IDENT, ex);

                return null;
            }
        }
    }
}
