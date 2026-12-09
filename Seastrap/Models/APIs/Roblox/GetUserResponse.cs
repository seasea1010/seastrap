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
        [JsonPropertyName("description")]
        private string _description = string.Empty;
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
        [JsonPropertyName("externalAppDisplayName")]
        private string _externalAppDisplayName = string.Empty;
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
        [JsonPropertyName("name")]
        private string _name = string.Empty;
        public string Name { get => _name; set => _name = value ?? string.Empty; }

        /// <summary>
        /// The user DisplayName.
        /// </summary>
        [JsonPropertyName("displayName")]
        private string _displayName = string.Empty;
        public string DisplayName { get => _displayName; set => _displayName = value ?? string.Empty; }
    }
}
