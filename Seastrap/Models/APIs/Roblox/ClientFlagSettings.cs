namespace Seastrap.Models.APIs.Roblox
{
    public class ClientFlagSettings
    {
        private Dictionary<string, string>? _applicationSettings;

        [JsonPropertyName("applicationSettings")]
        public Dictionary<string, string>? ApplicationSettings
        {
            get => _applicationSettings;
            set => _applicationSettings = value is null
                ? null
                : value.Where(x => !String.IsNullOrEmpty(x.Key))
                    .ToDictionary(x => x.Key, x => x.Value ?? string.Empty);
        }
    }
}
