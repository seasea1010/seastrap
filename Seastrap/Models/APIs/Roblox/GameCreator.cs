namespace Seastrap.Models.APIs.Roblox
{
    /// <summary>
    /// Roblox.Games.Api.Models.Response.GameCreator
    /// Response model for getting the game creator
    /// </summary>
    public class GameCreator
    {
        /// <summary>
        /// The game creator id
        /// </summary>
        [JsonPropertyName("id")]
        public long Id { get; set; }

        /// <summary>
        /// The game creator name
        /// </summary>
        private string _name = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get => _name; set => _name = value ?? string.Empty; }

        /// <summary>
        /// The game creator type
        /// </summary>
        private string _type = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get => _type; set => _type = value ?? string.Empty; }

        /// <summary>
        /// The game creator account is Luobu Real Name Verified
        /// </summary>
        [JsonPropertyName("isRNVAccount")]
        public bool IsRNVAccount { get; set; }

        /// <summary>
        /// Builder verified badge status.
        /// </summary>
        [JsonPropertyName("hasVerifiedBadge")]
        public bool HasVerifiedBadge { get; set; }
    }
}
