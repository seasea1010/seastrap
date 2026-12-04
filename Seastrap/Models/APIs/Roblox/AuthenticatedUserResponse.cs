namespace Seastrap.Models.APIs.Roblox
{
    /// <summary>
    /// Response of GET https://users.roblox.com/v1/users/authenticated
    /// </summary>
    public class AuthenticatedUserResponse
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("displayName")]
        public string DisplayName { get; set; } = string.Empty;
    }
}
