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
            string deeplink = $"roblox://experiences/start?placeId={placeId}";

            if (!String.IsNullOrEmpty(gameInstanceId))
                deeplink += $"&gameInstanceId={gameInstanceId}";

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
            string fileName = String.Join("_", favorite.Name.Split(Path.GetInvalidFileNameChars())).Trim();

            if (String.IsNullOrWhiteSpace(fileName))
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
        public static async Task LaunchGameAsync(long placeId, string? gameInstanceId = null)
        {
            const string LOG_IDENT = "GameLauncher::LaunchGameAsync";

            if (String.IsNullOrEmpty(gameInstanceId) && App.Settings.Prop.EnableBestServerSelection)
                gameInstanceId = await ResolveBestServerInstanceAsync(placeId);

            string deeplink = BuildJoinDeeplink(placeId, gameInstanceId);

            var startInfo = new ProcessStartInfo
            {
                FileName = Paths.Process,
                UseShellExecute = false
            };

            startInfo.ArgumentList.Add(deeplink);

            Process.Start(startInfo);

            App.Logger.WriteLine(LOG_IDENT, $"Launched place {placeId}");
        }

        /// <summary>
        /// Pick the most comfortable public server for a place: the server
        /// with the highest reported FPS among servers that are not full,
        /// breaking ties by the lowest player fill ratio.
        ///
        /// Roblox's public API does not expose per-server ping or IP
        /// addresses, so reported FPS and fullness are the best selection
        /// criteria available. Returns null on any failure (API error,
        /// timeout, no joinable servers); callers must treat that as
        /// "join normally".
        /// </summary>
        public static async Task<string?> ResolveBestServerInstanceAsync(long placeId)
        {
            const string LOG_IDENT = "GameLauncher::ResolveBestServerInstanceAsync";

            try
            {
                string url = $"https://games.roblox.com/v1/games/{placeId}/servers/Public?sortOrder=Asc&limit=100";

                using var timeout = new CancellationTokenSource(ServerQueryTimeout);

                using var response = await App.HttpClient.GetAsync(url, timeout.Token);

                response.EnsureSuccessStatusCode();

                string json = await response.Content.ReadAsStringAsync(timeout.Token);

                var serverList = JsonSerializer.Deserialize<GameServerListResponse>(json);

                var best = serverList?.Data
                    .Where(x => x.MaxPlayers > 0 && x.Playing < x.MaxPlayers && !String.IsNullOrEmpty(x.Id))
                    .OrderByDescending(x => x.Fps)
                    .ThenBy(x => (double)x.Playing / x.MaxPlayers)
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
