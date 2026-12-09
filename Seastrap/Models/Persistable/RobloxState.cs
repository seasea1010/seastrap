namespace Seastrap.Models.Persistable
{
    public class RobloxState
    {
        private AppState _player = new();
        public AppState Player { get => _player; set => _player = value ?? new AppState(); }

        private AppState _studio = new();
        public AppState Studio { get => _studio; set => _studio = value ?? new AppState(); }

        private List<string> _modManifest = new();
        public List<string> ModManifest
        {
            get => _modManifest;
            set => _modManifest = value is null
                ? new List<string>()
                : value.Where(x => !String.IsNullOrWhiteSpace(x)).ToList();
        }
    }
}
