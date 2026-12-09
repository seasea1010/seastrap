namespace Seastrap.Models.RobloxApi
{
    /// <summary>
    /// Roblox.Users.Api.GetUserResponse
    /// </summary>
    public class GetUserResponse
    {
        /// <summary>
        /// The user description.
        /// </summary>
        private string _description = string.Empty;

        [JsonPropertyName("description")]
        public string Description { get => _description; set => _description = value ?? string.Empty; }

        /// <summary>
        /// When the user signed up.
        /// </summary>
        [JsonPropertyName("created")]
        public DateTime Created { get; set; }

        /// <summary>
        /// Whether the user is banned
        /// </summary>
        [JsonPropertyName("isBanned")]
        public bool IsBanned { get; set; }

        /// <summary>
        /// Unused, legacy attribute… rely on its existence.
        /// </summary>
        private string _externalAppDisplayName = string.Empty;

        [JsonPropertyName("externalAppDisplayName")]
        public string ExternalAppDisplayName { get => _externalAppDisplayName; set => _externalAppDisplayName = value ?? string.Empty; }

        /// <summary>
        /// The user's verified badge status.
        /// </summary>
        [JsonPropertyName("hasVerifiedBadge")]
        public bool HasVerifiedBadge { get; set; }

        /// <summary>
        /// The user Id.
        /// </summary>
        [JsonPropertyName("id")]
        public long Id { get; set; }

        /// <summary>
        /// The user name.
        /// </summary>
        private string _name = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get => _name; set => _name = value ?? string.Empty; }

        /// <summary>
        /// The user DisplayName.
        /// </summary>
        private string _displayName = string.Empty;

        [JsonPropertyName("displayName")]
        public string DisplayName { get => _displayName; set => _displayName = value ?? string.Empty; }
    }
}
