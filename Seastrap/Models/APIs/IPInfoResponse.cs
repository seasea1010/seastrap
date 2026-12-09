namespace Seastrap.Models.APIs
{
    public class IPInfoResponse
    {
        [JsonPropertyName("city")]
        private string _city = string.Empty;
        public string City { get => _city; set => _city = value ?? string.Empty; }

        [JsonPropertyName("country")]
        private string _country = string.Empty;
        public string Country { get => _country; set => _country = value ?? string.Empty; }

        [JsonPropertyName("region")]
        private string _region = string.Empty;
        public string Region { get => _region; set => _region = value ?? string.Empty; }
    }
}
