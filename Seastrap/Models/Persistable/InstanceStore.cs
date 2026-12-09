namespace Seastrap.Models.Persistable
{
    /// <summary>
    /// One named Roblox Player instance (Prism Launcher style): its own
    /// pinned version (empty = always latest) and its own Modifications
    /// folder (mods + FastFlags) under Instances\&lt;Id&gt;. Version
    /// folders themselves stay in the shared Versions pool, and accounts,
    /// settings, classic clients and VNG remain shared.
    /// </summary>
    public class RobloxInstance
    {
        private string _id = String.Empty;
        private string _name = String.Empty;
        private string _pinnedVersionGuid = String.Empty;

        // nulls are hand-edit/partial-write corruption; every
        // consumer assumes real strings
        public string Id
        {
            get => _id;
            set => _id = (value ?? String.Empty).Trim();
        }

        public string Name
        {
            get => _name;
            set => _name = value ?? String.Empty;
        }

        /// <summary>
        /// version-* GUID this instance is pinned to, or empty to follow
        /// the latest published version like the default install.
        /// Stored lower-case (see DistributionState).
        /// </summary>
        public string PinnedVersionGuid
        {
            get => _pinnedVersionGuid;
            set => _pinnedVersionGuid = (value ?? String.Empty).Trim().ToLowerInvariant();
        }

        public DateTime CreatedUtc { get; set; }

        public DateTime LastUsedUtc { get; set; }

        /// <summary>Fields from a newer Tide, preserved on save.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownFields { get; set; }
    }

    public class InstanceStore
    {
        private List<RobloxInstance> _instances = new();

        public List<RobloxInstance> Instances
        {
            get => _instances;
            set => _instances = value is null
                ? new List<RobloxInstance>()
                : value.Where(x => x is not null).ToList();
        }

        /// <summary>Fields from a newer Tide, preserved on save.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownFields { get; set; }
    }
}
