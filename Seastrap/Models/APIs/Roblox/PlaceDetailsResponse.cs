namespace Seastrap.Models.APIs.Roblox
{
    /// <summary>
    /// One entry of the array returned by
    /// GET https://games.roblox.com/v1/games/multiget-place-details?placeIds=...
    /// </summary>
    public class PlaceDetailsResponse
    {
        [JsonPropertyName("placeId")]
        public long PlaceId { get; set; }

        private string _name = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get => _name; set => _name = value ?? string.Empty; }

        [JsonPropertyName("universeId")]
        public long UniverseId { get; set; }
    }
}
