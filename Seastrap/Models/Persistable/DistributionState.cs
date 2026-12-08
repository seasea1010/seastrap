namespace Seastrap.Models.Persistable
{
    public class DistributionState
    {
        private string _versionGuid = string.Empty;
        private string _pinnedVersionGuid = string.Empty;
        private Dictionary<string, string> _packageHashes = new(StringComparer.OrdinalIgnoreCase);
        private int _size;
        private List<string> _modManifest = new();

        /// <summary>
        /// Only a plain version-* GUID may ever be stored: this
        /// value becomes a directory name under Versions, so a
        /// hand-edited or partially written state file must not be
        /// able to point it outside that folder ("../../...") or at
        /// a build that can never deploy. Anything unusable reads
        /// as empty, which the bootstrapper treats as "deploy
        /// fresh". Stored lower-case so folder/pin/history
        /// comparisons never depend on the case a GUID was pasted
        /// or recorded in.
        /// </summary>
        private static string NormalizeGuid(string? value)
        {
            string trimmed = (value ?? string.Empty).Trim();

            if (trimmed.Length is < 16 or > 40
                || !trimmed.StartsWith("version-", StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            string suffix = trimmed["version-".Length..];

            if (suffix.Length is < 8 or > 32)
                return string.Empty;

            foreach (char c in suffix)
            {
                bool isHex = c is >= '0' and <= '9'
                    or >= 'a' and <= 'f'
                    or >= 'A' and <= 'F';

                if (!isHex)
                    return string.Empty;
            }

            return trimmed.ToLowerInvariant();
        }

        public string VersionGuid
        {
            get => _versionGuid;
            set => _versionGuid = NormalizeGuid(value);
        }

        /// <summary>
        /// version-* GUID the default (non-instance) Player install is
        /// pinned to by the version downgrader, or empty to follow the
        /// latest published version. While set, launches deploy/keep
        /// this version instead of upgrading. Player only; Studio and
        /// VNG ignore it.
        /// </summary>
        public string PinnedVersionGuid
        {
            get => _pinnedVersionGuid;
            set => _pinnedVersionGuid = NormalizeGuid(value);
        }

        public Dictionary<string, string> PackageHashes
        {
            get => _packageHashes;
            set
            {
                // null collections/values and case-duplicate keys
                // are hand-edit corruption; the rest of the app
                // indexes and clears this without null checks.
                // Package names match case-insensitively on disk.
                _packageHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                if (value is null)
                    return;

                foreach (var pair in value)
                {
                    if (!String.IsNullOrEmpty(pair.Key))
                        _packageHashes[pair.Key] = pair.Value ?? string.Empty;
                }
            }
        }

        public int Size
        {
            get => _size;
            set => _size = Math.Max(0, value);
        }

        public List<string> ModManifest
        {
            get => _modManifest;
            set
            {
                _modManifest = new List<string>();

                if (value is null)
                    return;

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (string entry in value)
                {
                    if (!String.IsNullOrWhiteSpace(entry) && seen.Add(entry))
                        _modManifest.Add(entry);
                }
            }
        }

        /// <summary>
        /// Fields a newer Tide wrote that this build does not know.
        /// Preserved verbatim on save so downgrading Tide for a
        /// while does not silently strip newer state (the same
        /// reason PinnedVersionGuid would have been lost by builds
        /// predating it).
        /// </summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownFields { get; set; }
    }
}
