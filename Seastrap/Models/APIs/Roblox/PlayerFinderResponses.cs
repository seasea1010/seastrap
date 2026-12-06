namespace Seastrap.Models.APIs.Roblox
{
    /// <summary>
    /// Request body for POST https://users.roblox.com/v1/usernames/users,
    /// which resolves usernames to user accounts.
    /// </summary>
    public class UsernameLookupRequest
    {
        [JsonPropertyName("usernames")]
        public List<string> Usernames { get; set; } = new();

        [JsonPropertyName("excludeBannedUsers")]
        public bool ExcludeBannedUsers { get; set; }
    }

    /// <summary>
    /// One resolved user in the response of the usernames lookup endpoint
    /// (the response itself is an ApiArrayResponse of these).
    /// </summary>
    public class UsernameLookupUser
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

    /// <summary>
    /// A thumbnails batch request that resolves a server player token to a
    /// user. Unlike ThumbnailRequest (which targets a known user id), this
    /// carries the opaque token handed out by the game server list.
    /// </summary>
    internal class ThumbnailTokenRequest
    {
        [JsonPropertyName("requestId")]
        public string RequestId { get; set; } = string.Empty;

        [JsonPropertyName("targetId")]
        public long TargetId { get; set; } = 0;

        [JsonPropertyName("type")]
        public string Type { get; set; } = "AvatarHeadShot";

        [JsonPropertyName("token")]
        public string Token { get; set; } = string.Empty;

        [JsonPropertyName("size")]
        public string Size { get; set; } = "150x150";

        [JsonPropertyName("format")]
        public string Format { get; set; } = "png";

        [JsonPropertyName("isCircular")]
        public bool IsCircular { get; set; } = false;
    }
}
