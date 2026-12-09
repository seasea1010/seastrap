namespace Seastrap.Models.APIs.Roblox
{
    /// <summary>
    /// Request body of POST https://presence.roblox.com/v1/presence/users
    /// </summary>
    public class PresenceUsersRequest
    {
        [JsonPropertyName("userIds")]
        public List<long> UserIds { get; set; } = new();
    }

    /// <summary>
    /// One user's presence, as returned by
    /// POST https://presence.roblox.com/v1/presence/users
    ///
    /// UserPresenceType values: 0 = offline, 1 = online, 2 = in game,
    /// 3 = in Studio, 4 = invisible. GameId is the id of the server
    /// instance the user is playing on, when they are in a game.
    /// </summary>
    public class UserPresence
    {
        [JsonPropertyName("userPresenceType")]
        public int UserPresenceType { get; set; }

        private string _lastLocation = string.Empty;

        [JsonPropertyName("lastLocation")]
        public string LastLocation
        {
            get => _lastLocation;
            set => _lastLocation = value ?? string.Empty;
        }

        [JsonPropertyName("placeId")]
        public long? PlaceId { get; set; }

        [JsonPropertyName("rootPlaceId")]
        public long? RootPlaceId { get; set; }

        [JsonPropertyName("gameId")]
        public string? GameId { get; set; }

        [JsonPropertyName("universeId")]
        public long? UniverseId { get; set; }

        [JsonPropertyName("userId")]
        public long UserId { get; set; }
    }

    /// <summary>
    /// Response of POST https://presence.roblox.com/v1/presence/users
    /// </summary>
    public class PresenceUsersResponse
    {
        private List<UserPresence> _userPresences = new();

        [JsonPropertyName("userPresences")]
        public List<UserPresence> UserPresences
        {
            get => _userPresences;
            set => _userPresences = value is null ? new List<UserPresence>() : value.Where(x => x is not null).ToList();
        }
    }
}
