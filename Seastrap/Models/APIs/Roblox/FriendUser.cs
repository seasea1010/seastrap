namespace Seastrap.Models.APIs.Roblox
{
    /// <summary>
    /// A friend entry, as returned by
    /// GET https://friends.roblox.com/v1/users/{userId}/friends
    /// </summary>
    public class FriendUser
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("displayName")]
        public string DisplayName { get; set; } = string.Empty;
    }
}
