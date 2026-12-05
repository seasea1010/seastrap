namespace Seastrap.AppData
{
    public class RobloxPlayerData : CommonAppData, IAppData
    {
        public RobloxPlayerData(bool? useVng = null)
        {
            UseVng = useVng ?? false;
        }

        public bool UseVng { get; }

        public string ProductName => UseVng ? "Roblox VNG" : "Roblox";

        public string BinaryType => "WindowsPlayer";

        public string RegistryName => "RobloxPlayer";

        public string ProcessName => "RobloxPlayerBeta";

        public override string ExecutableName => "RobloxPlayerBeta.exe";

        public override string VersionsRoot => UseVng ? Paths.VersionsVng : Paths.Versions;

        public override JsonManager<DistributionState> DistributionStateManager => UseVng ? (JsonManager<DistributionState>)App.VngState : App.PlayerState;

        public override IReadOnlyDictionary<string, string> PackageDirectoryMap { get; set; } = new Dictionary<string, string>()
        {
            { "RobloxApp.zip", @"" }
        };
    }
}
