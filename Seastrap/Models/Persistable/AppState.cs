namespace Seastrap.Models.Persistable
{
    public class AppState
    {
        // legacy RobloxState.json shape (pre-2.11 migration source):
        // nulls/negatives from a hand-edited file must not crash the
        // migration that reads these
        private string _versionGuid = string.Empty;
        public string VersionGuid { get => _versionGuid; set => _versionGuid = value ?? string.Empty; }

        private Dictionary<string, string> _packageHashes = new();
        public Dictionary<string, string> PackageHashes
        {
            get => _packageHashes;
            set => _packageHashes = value is null
                ? new Dictionary<string, string>()
                : value.Where(x => !String.IsNullOrEmpty(x.Key))
                    .ToDictionary(x => x.Key, x => x.Value ?? string.Empty);
        }

        private int _size;
        public int Size { get => _size; set => _size = Math.Max(0, value); }
    }
}
