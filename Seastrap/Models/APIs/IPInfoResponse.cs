namespace Seastrap.Models.APIs
{
    public class IPInfoResponse
    {
        private string _city = string.Empty;

        [JsonPropertyName("city")]
        public string City { get => _city; set => _city = value ?? string.Empty; }

        private string _country = string.Empty;

        [JsonPropertyName("country")]
        public string Country { get => _country; set => _country = value ?? string.Empty; }

        private string _region = string.Empty;

        [JsonPropertyName("region")]
        public string Region { get => _region; set => _region = value ?? string.Empty; }
    }
}
