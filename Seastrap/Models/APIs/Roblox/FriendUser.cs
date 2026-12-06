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

        private string _name = string.Empty;

        [JsonPropertyName("name")]
        public string Name
        {
            get => _name;
            set => _name = value ?? string.Empty;
        }

        private string _displayName = string.Empty;

        [JsonPropertyName("displayName")]
        public string DisplayName
        {
            get => _displayName;
            set => _displayName = value ?? string.Empty;
        }
    }
}
