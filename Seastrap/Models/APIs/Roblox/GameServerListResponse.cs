namespace Seastrap.Models.APIs.Roblox
{
    /// <summary>
    /// A single public game server instance, as returned by
    /// GET https://games.roblox.com/v1/games/{placeId}/servers/Public
    /// </summary>
    public class GameServerInstance
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("maxPlayers")]
        public int MaxPlayers { get; set; }

        [JsonPropertyName("playing")]
        public int Playing { get; set; }

        [JsonPropertyName("fps")]
        public double Fps { get; set; }

        /// <summary>
        /// Opaque per-player tokens for the players on this server. A token
        /// can be resolved to a user through the thumbnails batch endpoint
        /// (see PlayerFinderService); the server list itself does not expose
        /// user ids.
        /// </summary>
        [JsonPropertyName("playerTokens")]
        public List<string> PlayerTokens { get; set; } = new();
    }

    /// <summary>
    /// Response of GET https://games.roblox.com/v1/games/{placeId}/servers/Public
    /// </summary>
    public class GameServerListResponse
    {
        [JsonPropertyName("previousPageCursor")]
        public string? PreviousPageCursor { get; set; }

        [JsonPropertyName("nextPageCursor")]
        public string? NextPageCursor { get; set; }

        [JsonPropertyName("data")]
        public List<GameServerInstance> Data { get; set; } = new();
    }
}
