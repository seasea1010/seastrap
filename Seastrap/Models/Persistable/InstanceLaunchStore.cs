namespace Seastrap.Models.Persistable
{
    /// <summary>
    /// Per-instance launch extras, kept apart from InstanceStore so
    /// the instance record itself stays exactly what it was: which
    /// registered account this instance is pinned to (user id only,
    /// never a cookie), which launch-argument preset applies, and
    /// whether a crashed client may be relaunched automatically.
    /// Keyed by instance id in <see cref="InstanceLaunchStore"/>.
    /// </summary>
    public class InstanceLaunchExtras
    {
        /// <summary>User id of the pinned account, or 0 for none.</summary>
        public long PinnedAccountUserId { get; set; }

        private string _launchPresetId = String.Empty;

        /// <summary>Id of the assigned launch-argument preset, or empty.</summary>
        public string LaunchPresetId
        {
            get => _launchPresetId;
            set => _launchPresetId = (value ?? String.Empty).Trim();
        }

        /// <summary>
        /// Relaunch automatically when the client exits with a
        /// non-zero exit code (see LaunchMonitor). Off by default;
        /// restarts are additionally rate-limited in the monitor.
        /// </summary>
        public bool AutoRestartOnCrash { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownFields { get; set; }
    }

    /// <summary>
    /// A named set of Tide launch flags applied to Player launches
    /// of the instances it is assigned to. Only flags Tide itself
    /// understands can be preset -- there is deliberately no
    /// free-form argument string, which could smuggle in flags the
    /// preset UI never showed.
    /// </summary>
    public class LaunchArgumentPreset
    {
        private string _id = String.Empty;
        private string _name = String.Empty;
        private string _channel = String.Empty;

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

        /// <summary>Roblox channel for -channel, or empty for the default channel.</summary>
        public string Channel
        {
            get => _channel;
            set => _channel = (value ?? String.Empty).Trim();
        }

        /// <summary>-force: force an upgrade/reinstall check on launch.</summary>
        public bool Force { get; set; }

        /// <summary>-vng: launch the VNG client for this instance.</summary>
        public bool Vng { get; set; }

        /// <summary>-novng: never redirect this instance to the VNG client.</summary>
        public bool NoVng { get; set; }

        /// <summary>-quiet: hide the bootstrapper dialog for this instance.</summary>
        public bool Quiet { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownFields { get; set; }
    }

    /// <summary>
    /// On-disk shape of InstanceLaunchStore.json: per-instance
    /// extras, launch-argument presets, and the per-game instance
    /// auto-select map (place id to instance id). No secrets ever
    /// belong in here -- account pins are user ids only.
    /// </summary>
    public class InstanceLaunchStore
    {
        private Dictionary<string, InstanceLaunchExtras> _extras = new();
        private List<LaunchArgumentPreset> _presets = new();
        private Dictionary<string, string> _placeInstanceMap = new();
        private Dictionary<string, string> _placeNames = new();

        public Dictionary<string, InstanceLaunchExtras> Extras
        {
            get => _extras;
            set => _extras = value ?? new Dictionary<string, InstanceLaunchExtras>();
        }

        public List<LaunchArgumentPreset> Presets
        {
            get => _presets;
            set => _presets = value ?? new List<LaunchArgumentPreset>();
        }

        /// <summary>Place id (invariant string) to instance id.</summary>
        public Dictionary<string, string> PlaceInstanceMap
        {
            get => _placeInstanceMap;
            set => _placeInstanceMap = value ?? new Dictionary<string, string>();
        }

        /// <summary>Optional display name per mapped place id, cosmetic only.</summary>
        public Dictionary<string, string> PlaceNames
        {
            get => _placeNames;
            set => _placeNames = value ?? new Dictionary<string, string>();
        }

        /// <summary>
        /// Show the pre-launch checklist (instance, pin, mods,
        /// FastFlags, account) and ask before every Player launch.
        /// </summary>
        public bool PreLaunchChecklistEnabled { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownFields { get; set; }
    }

    /// <summary>
    /// One measured Player launch, recorded by the launch monitor
    /// companion process: when the launch started, how long the
    /// client took to appear, and how it eventually exited.
    /// </summary>
    public class LaunchHistoryEntry
    {
        private string _id = String.Empty;
        private string _instanceId = String.Empty;
        private string _instanceName = String.Empty;
        private string _outcome = String.Empty;

        public string Id
        {
            get => _id;
            set => _id = (value ?? String.Empty).Trim();
        }

        public DateTime StartedUtc { get; set; }

        /// <summary>Instance id, or empty for the default install.</summary>
        public string InstanceId
        {
            get => _instanceId;
            set => _instanceId = (value ?? String.Empty).Trim();
        }

        /// <summary>Instance name at launch time (history stays readable after a rename/delete).</summary>
        public string InstanceName
        {
            get => _instanceName;
            set => _instanceName = value ?? String.Empty;
        }

        /// <summary>Place being joined, or 0 when the launch carried none.</summary>
        public long PlaceId { get; set; }

        /// <summary>
        /// Milliseconds from launch start until the Player process
        /// appeared, or null when it never appeared in time.
        /// </summary>
        public long? AppearanceMs { get; set; }

        /// <summary>Running / Exited / Crashed / ShortExit / Timeout.</summary>
        public string Outcome
        {
            get => _outcome;
            set => _outcome = (value ?? String.Empty).Trim();
        }

        public int? ExitCode { get; set; }

        public long? RuntimeSeconds { get; set; }

        /// <summary>True when the monitor relaunched the client after this entry crashed.</summary>
        public bool Restarted { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownFields { get; set; }
    }

    /// <summary>On-disk shape of LaunchHistoryStore.json, newest last.</summary>
    public class LaunchHistoryStore
    {
        private List<LaunchHistoryEntry> _entries = new();

        public List<LaunchHistoryEntry> Entries
        {
            get => _entries;
            set => _entries = value ?? new List<LaunchHistoryEntry>();
        }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownFields { get; set; }
    }
}
