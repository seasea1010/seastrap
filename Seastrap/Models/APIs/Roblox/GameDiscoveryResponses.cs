namespace Seastrap.Models.APIs.Roblox
{
    /// <summary>
    /// Response of GET https://apis.roblox.com/search-api/omni-search
    /// with pageType=Games. This is the public, unauthenticated search
    /// endpoint the Roblox website itself uses; no cookie is sent.
    /// </summary>
    public class OmniSearchResponse
    {
        private List<OmniSearchResultGroup> _searchResults = new();

        [JsonPropertyName("searchResults")]
        public List<OmniSearchResultGroup> SearchResults
        {
            get => _searchResults;
            set => _searchResults = value is null ? new List<OmniSearchResultGroup>() : value.Where(x => x is not null).ToList();
        }

        /// <summary>
        /// Opaque token for the next page, passed back unchanged as the
        /// pageToken query parameter (with the same sessionId). Null or
        /// empty when there are no more results.
        /// </summary>
        [JsonPropertyName("nextPageToken")]
        public string? NextPageToken { get; set; }
    }

    /// <summary>
    /// One content group inside an omni-search response. With
    /// pageType=Games there is normally a single group of games, but
    /// the response shape allows several groups, so callers flatten
    /// every group's contents.
    /// </summary>
    public class OmniSearchResultGroup
    {
        [JsonPropertyName("contentGroupType")]
        public string? ContentGroupType { get; set; }

        private List<OmniSearchGameContent> _contents = new();

        [JsonPropertyName("contents")]
        public List<OmniSearchGameContent> Contents
        {
            get => _contents;
            set => _contents = value is null ? new List<OmniSearchGameContent>() : value.Where(x => x is not null).ToList();
        }
    }

    /// <summary>
    /// A single game inside an omni-search result group. Only the
    /// fields Tide displays are modelled; the endpoint returns more
    /// (description, votes, genre, maturity, ...). Sponsored entries
    /// can appear in the same list, which is why IsSponsored is kept:
    /// callers may want to drop or mark them.
    /// </summary>
    public class OmniSearchGameContent
    {
        [JsonPropertyName("universeId")]
        public long UniverseId { get; set; }

        [JsonPropertyName("rootPlaceId")]
        public long RootPlaceId { get; set; }

        private string _name = string.Empty;

        [JsonPropertyName("name")]
        public string Name
        {
            get => _name;
            set => _name = value ?? string.Empty;
        }

        [JsonPropertyName("creatorName")]
        public string? CreatorName { get; set; }

        /// <summary>
        /// Players in the game right now. Nullable because the field
        /// is not present on every entry; null means "unknown", which
        /// is different from a real zero.
        /// </summary>
        [JsonPropertyName("playerCount")]
        public long? PlayerCount { get; set; }

        [JsonPropertyName("isSponsored")]
        public bool IsSponsored { get; set; }
    }

    /// <summary>
    /// A single public game server instance, as returned by
    /// GET https://games.roblox.com/v1/games/{placeId}/servers/Public
    ///
    /// This mirrors <see cref="GameServerInstance"/> and adds the
    /// "ping" field that endpoint also reports, which the server
    /// browser displays. (GameServerInstance itself is left alone:
    /// best-server selection and the player finder do not use ping.)
    /// </summary>
    public class DiscoveryServerInstance
    {
        private string _id = string.Empty;

        [JsonPropertyName("id")]
        public string Id
        {
            get => _id;
            set => _id = value ?? string.Empty;
        }

        [JsonPropertyName("maxPlayers")]
        public int MaxPlayers { get; set; }

        [JsonPropertyName("playing")]
        public int Playing { get; set; }

        [JsonPropertyName("fps")]
        public double Fps { get; set; }

        /// <summary>
        /// Ping in milliseconds as reported by the API. Nullable
        /// because the field is not present on every entry; null
        /// means "not reported" and the UI omits it.
        /// </summary>
        [JsonPropertyName("ping")]
        public int? Ping { get; set; }
    }

    /// <summary>
    /// Response of GET https://games.roblox.com/v1/games/{placeId}/servers/Public
    /// </summary>
    public class DiscoveryServerListResponse
    {
        [JsonPropertyName("previousPageCursor")]
        public string? PreviousPageCursor { get; set; }

        [JsonPropertyName("nextPageCursor")]
        public string? NextPageCursor { get; set; }

        private List<DiscoveryServerInstance> _data = new();

        [JsonPropertyName("data")]
        public List<DiscoveryServerInstance> Data
        {
            get => _data;
            set => _data = value is null ? new List<DiscoveryServerInstance>() : value.Where(x => x is not null).ToList();
        }
    }
}
