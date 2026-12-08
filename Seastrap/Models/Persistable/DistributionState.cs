namespace Seastrap.Models.Persistable
{
    public class DistributionState
    {
        public string VersionGuid { get; set; } = string.Empty;

        /// <summary>
        /// version-* GUID the default (non-instance) Player install is
        /// pinned to by the version downgrader, or empty to follow the
        /// latest published version. While set, launches deploy/keep
        /// this version instead of upgrading. Player only; Studio and
        /// VNG ignore it.
        /// </summary>
        public string PinnedVersionGuid { get; set; } = string.Empty;

        public Dictionary<string, string> PackageHashes { get; set; } = new();

        public int Size { get; set; }

        public List<string> ModManifest { get; set; } = new();
    }
}
