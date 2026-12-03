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

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("universeId")]
        public long UniverseId { get; set; }
    }
}
