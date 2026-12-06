namespace Seastrap.Models.APIs.Roblox
{
    /// <summary>
    /// Request body of POST https://users.roblox.com/v1/users, which
    /// resolves a batch of user ids to their usernames and display
    /// names. The response is an ApiArrayResponse of FriendUser-shaped
    /// entries (id / name / displayName).
    /// </summary>
    public class UsersBatchRequest
    {
        [JsonPropertyName("userIds")]
        public List<long> UserIds { get; set; } = new();

        [JsonPropertyName("excludeBannedUsers")]
        public bool ExcludeBannedUsers { get; set; }
    }
}
