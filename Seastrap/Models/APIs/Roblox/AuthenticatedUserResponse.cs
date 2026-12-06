namespace Seastrap.Models.APIs.Roblox
{
    /// <summary>
    /// Response of GET https://users.roblox.com/v1/users/authenticated
    /// </summary>
    public class AuthenticatedUserResponse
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
