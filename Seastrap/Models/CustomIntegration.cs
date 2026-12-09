namespace Seastrap.Models
{
    public class CustomIntegration
    {
        // nulls from a hand-edited Settings.json read as empty,
        // matching the other persistable models
        private string _name = "";
        public string Name { get => _name; set => _name = value ?? ""; }

        private string _location = "";
        public string Location { get => _location; set => _location = value ?? ""; }

        private string _launchArgs = "";
        public string LaunchArgs { get => _launchArgs; set => _launchArgs = value ?? ""; }

        public bool AutoClose { get; set; } = true;
    }
}
