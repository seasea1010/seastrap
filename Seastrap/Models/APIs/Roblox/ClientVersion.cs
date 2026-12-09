namespace Seastrap.Models.APIs.Roblox
{
    public class ClientVersion
    {
        [JsonPropertyName("version")]
        private string _version = string.Empty;
        public string Version { get => _version; set => _version = value ?? string.Empty; }

        [JsonPropertyName("clientVersionUpload")]
        private string _versionGuid = string.Empty;
        public string VersionGuid { get => _versionGuid; set => _versionGuid = value ?? string.Empty; }

        [JsonPropertyName("bootstrapperVersion")]
        private string _bootstrapperVersion = string.Empty;
        public string BootstrapperVersion { get => _bootstrapperVersion; set => _bootstrapperVersion = value ?? string.Empty; }

        public DateTime? Timestamp { get; set; }
    }
}
