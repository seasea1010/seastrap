namespace Seastrap.Models.APIs.Roblox
{

    /// <summary>
    /// Roblox.Games.Api.Models.Response.GameDetailResponse
    /// Response model for getting the game detail
    /// </summary>
    public class GameDetailResponse
    {
        /// <summary>
        /// The game universe id
        /// </summary>
        [JsonPropertyName("id")]
        public long Id { get; set; }

        /// <summary>
        /// The game root place id
        /// </summary>
        [JsonPropertyName("rootPlaceId")]
        public long RootPlaceId { get; set; }

        /// <summary>
        /// The game name
        /// </summary>
        private string _name = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get => _name; set => _name = value ?? string.Empty; }

        /// <summary>
        /// The game description
        /// </summary>
        private string _description = string.Empty;

        [JsonPropertyName("description")]
        public string Description { get => _description; set => _description = value ?? string.Empty; }

        /// <summary>
        /// The game name in the source language, if different from the returned name.
        /// </summary>
        private string _sourceName = string.Empty;

        [JsonPropertyName("sourceName")]
        public string SourceName { get => _sourceName; set => _sourceName = value ?? string.Empty; }

        /// <summary>
        /// The game description in the source language, if different from the returned description.
        /// </summary>
        private string _sourceDescription = string.Empty;

        [JsonPropertyName("sourceDescription")]
        public string SourceDescription { get => _sourceDescription; set => _sourceDescription = value ?? string.Empty; }

        private GameCreator _creator = new();

        [JsonPropertyName("creator")]
        public GameCreator Creator { get => _creator; set => _creator = value ?? new GameCreator(); }

        /// <summary>
        /// The game paid access price
        /// </summary>
        [JsonPropertyName("price")]
        public long? Price { get; set; }

        /// <summary>
        /// The game allowed gear genres
        /// </summary>
        private IEnumerable<string> _allowedGearGenres = Enumerable.Empty<string>();

        [JsonPropertyName("allowedGearGenres")]
        public IEnumerable<string> AllowedGearGenres
        {
            get => _allowedGearGenres;
            set => _allowedGearGenres = value is null
                ? Enumerable.Empty<string>()
                : value.Where(x => x is not null).ToList();
        }

        /// <summary>
        /// The game allowed gear categoris
        /// </summary>
        private IEnumerable<string> _allowedGearCategories = Enumerable.Empty<string>();

        [JsonPropertyName("allowedGearCategories")]
        public IEnumerable<string> AllowedGearCategories
        {
            get => _allowedGearCategories;
            set => _allowedGearCategories = value is null
                ? Enumerable.Empty<string>()
                : value.Where(x => x is not null).ToList();
        }

        /// <summary>
        /// The game allows place to be copied
        /// </summary>
        [JsonPropertyName("isGenreEnforced")]
        public bool IsGenreEnforced { get; set; }

        /// <summary>
        /// The game allows place to be copied
        /// </summary>
        [JsonPropertyName("copyingAllowed")]
        public bool CopyingAllowed { get; set; }

        /// <summary>
        /// Current player count of the game
        /// </summary>
        [JsonPropertyName("playing")]
        public long Playing { get; set; }

        /// <summary>
        /// The total visits to the game
        /// </summary>
        [JsonPropertyName("visits")]
        public long Visits { get; set; }

        /// <summary>
        /// The game max players
        /// </summary>
        [JsonPropertyName("maxPlayers")]
        public int MaxPlayers { get; set; }

        /// <summary>
        /// The game created time
        /// </summary>
        [JsonPropertyName("created")]
        public DateTime Created { get; set; }

        /// <summary>
        /// The game updated time
        /// </summary>
        [JsonPropertyName("updated")]
        public DateTime Updated { get; set; }

        /// <summary>
        /// The setting of IsStudioAccessToApisAllowed of the universe
        /// </summary>
        [JsonPropertyName("studioAccessToApisAllowed")]
        public bool StudioAccessToApisAllowed { get; set; }

        /// <summary>
        /// Gets or sets the flag to indicate whether the create vip servers button should be allowed in game details page
        /// </summary>
        [JsonPropertyName("createVipServersAllowed")]
        public bool CreateVipServersAllowed { get; set; }

        /// <summary>
        /// Avatar type. Possible values are MorphToR6, MorphToR15, and PlayerChoice ['MorphToR6' = 1, 'PlayerChoice' = 2, 'MorphToR15' = 3]
        /// </summary>
        private string _universeAvatarType = string.Empty;

        [JsonPropertyName("universeAvatarType")]
        public string UniverseAvatarType { get => _universeAvatarType; set => _universeAvatarType = value ?? string.Empty; }

        /// <summary>
        /// The game genre display name
        /// </summary>
        private string _genre = string.Empty;

        [JsonPropertyName("genre")]
        public string Genre { get => _genre; set => _genre = value ?? string.Empty; }

        /// <summary>
        /// Is this game all genre.
        /// </summary>
        [JsonPropertyName("isAllGenre")]
        public bool IsAllGenre { get; set; }

        /// <summary>
        /// Is this game favorited by user.
        /// </summary>
        [JsonPropertyName("isFavoritedByUser")]
        public bool IsFavoritedByUser { get; set; }

        /// <summary>
        /// Game number of favorites.
        /// </summary>
        [JsonPropertyName("favoritedCount")]
        public int FavoritedCount { get; set; }
    }
}
