namespace Seastrap.Models.Persistable
{
    /// <summary>
    /// FastFlag overrides for one Roblox game (place). At launch the
    /// enabled profile's flags are merged over the global FastFlags for
    /// that launch only; see PerGameFastFlagService for how the global
    /// values are snapshotted and restored afterwards.
    ///
    /// A flag value of null means "remove this flag from the global set
    /// for this game", restoring the Roblox default for it. Any other
    /// value replaces the global value (or adds the flag if the global
    /// set does not have it).
    /// </summary>
    public class PerGameFastFlagProfile
    {
        /// <summary>The Roblox place id this profile applies to.</summary>
        public long PlaceId { get; set; }

        private string _gameName = string.Empty;

        /// <summary>
        /// Cached display name of the game, captured when the profile
        /// was created (from favorites, a name lookup, or typed by the
        /// user). Purely cosmetic; the place id is the identity.
        /// </summary>
        public string GameName
        {
            get => _gameName;
            set => _gameName = value ?? string.Empty;
        }

        /// <summary>Disabled profiles are kept but never applied.</summary>
        public bool Enabled { get; set; } = true;

        private Dictionary<string, string?> _flags = new();

        /// <summary>Flag name to value; a null value removes the flag.</summary>
        public Dictionary<string, string?> Flags
        {
            get => _flags;
            set => _flags = value ?? new Dictionary<string, string?>();
        }

        public DateTime CreatedUtc { get; set; }

        public DateTime UpdatedUtc { get; set; }

        public PerGameFastFlagProfile Clone() => new()
        {
            PlaceId = PlaceId,
            GameName = GameName,
            Enabled = Enabled,
            Flags = new Dictionary<string, string?>(Flags ?? new Dictionary<string, string?>(), StringComparer.Ordinal),
            CreatedUtc = CreatedUtc,
            UpdatedUtc = UpdatedUtc
        };
    }

    /// <summary>
    /// On-disk shape of PerGameFastFlags.json in the Tide data folder:
    /// a map from place id (as an invariant-culture string, since JSON
    /// object keys are strings) to that game's FastFlag profile.
    /// </summary>
    public class PerGameFastFlagStore
    {
        /// <summary>Store format version. Readers refuse newer versions.</summary>
        public int Version { get; set; } = 1;

        private Dictionary<string, PerGameFastFlagProfile> _profiles = new();

        public Dictionary<string, PerGameFastFlagProfile> Profiles
        {
            get => _profiles;
            set => _profiles = value is null
                ? new Dictionary<string, PerGameFastFlagProfile>()
                : value.Where(x => !String.IsNullOrEmpty(x.Key) && x.Value is not null)
                    .ToDictionary(x => x.Key, x => x.Value);
        }
    }
}
