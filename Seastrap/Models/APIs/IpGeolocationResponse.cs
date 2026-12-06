namespace Seastrap.Models.APIs
{
    /// <summary>
    /// Subset of the ipgeolocation.io ipgeo response Tide uses.
    /// https://api.ipgeolocation.io/ipgeo?apiKey=...&amp;ip=...
    /// </summary>
    public class IpGeolocationResponse
    {
        [JsonPropertyName("city")]
        public string? City { get; set; }

        [JsonPropertyName("state_prov")]
        public string? StateProv { get; set; }

        [JsonPropertyName("country_name")]
        public string? CountryName { get; set; }

        [JsonPropertyName("country_code2")]
        public string? CountryCode2 { get; set; }
    }
}
