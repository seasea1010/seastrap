namespace Seastrap.Models.APIs.Roblox
{
    public class ClientVersion
    {
        private string _version = string.Empty;

        [JsonPropertyName("version")]
        public string Version { get => _version; set => _version = value ?? string.Empty; }

        private string _versionGuid = string.Empty;

        [JsonPropertyName("clientVersionUpload")]
        public string VersionGuid { get => _versionGuid; set => _versionGuid = value ?? string.Empty; }

        private string _bootstrapperVersion = string.Empty;

        [JsonPropertyName("bootstrapperVersion")]
        public string BootstrapperVersion { get => _bootstrapperVersion; set => _bootstrapperVersion = value ?? string.Empty; }

        public DateTime? Timestamp { get; set; }
    }
}
