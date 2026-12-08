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
        public string Id { get; set; } = String.Empty;

        public string Name { get; set; } = String.Empty;

        /// <summary>
        /// version-* GUID this instance is pinned to, or empty to follow
        /// the latest published version like the default install.
        /// </summary>
        public string PinnedVersionGuid { get; set; } = String.Empty;

        public DateTime CreatedUtc { get; set; }

        public DateTime LastUsedUtc { get; set; }
    }

    public class InstanceStore
    {
        public List<RobloxInstance> Instances { get; set; } = new();
    }
}
