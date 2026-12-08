namespace Seastrap.Models.Persistable
{
    /// <summary>
    /// One locally saved avatar outfit preset: the worn asset set (with the
    /// per-asset meta Roblox returned, so layered-clothing order/puffiness
    /// survive), body colours, scales and avatar type at save time.
    /// Contains no credentials; asset ids are public identifiers.
    /// </summary>
    public class OutfitPreset
    {
        private string _id = string.Empty;
        public string Id { get => _id; set => _id = value ?? string.Empty; }

        public long UserId { get; set; }

        private string _name = string.Empty;
        public string Name { get => _name; set => _name = value ?? string.Empty; }

        public DateTime SavedAt { get; set; }

        private List<OutfitPresetAsset> _assets = new();
        public List<OutfitPresetAsset> Assets { get => _assets; set => _assets = value ?? new List<OutfitPresetAsset>(); }

        /// <summary>playerAvatarType as Roblox reports it (1 = R6, 3 = R15), 0 = unknown.</summary>
        public int PlayerAvatarType { get; set; }

        private Dictionary<string, long> _bodyColorIds = new();
        public Dictionary<string, long> BodyColorIds { get => _bodyColorIds; set => _bodyColorIds = value ?? new Dictionary<string, long>(); }

        private Dictionary<string, double> _scales = new();
        public Dictionary<string, double> Scales { get => _scales; set => _scales = value ?? new Dictionary<string, double>(); }
    }

    public class OutfitPresetAsset
    {
        public long Id { get; set; }

        private string _name = string.Empty;
        public string Name { get => _name; set => _name = value ?? string.Empty; }

        /// <summary>Raw JSON of the asset's "meta" object as Roblox returned
        /// it, or empty when there was none. Kept verbatim so applying the
        /// preset sends back exactly what Roblox gave us.</summary>
        private string _metaJson = string.Empty;
        public string MetaJson { get => _metaJson; set => _metaJson = value ?? string.Empty; }
    }

    /// <summary>
    /// Local-only account extras (AccountExtras.json): account group names,
    /// avatar outfit presets, and the friend-request notification baseline.
    /// Never holds cookies or any other credential.
    /// </summary>
    public class AccountExtrasStore
    {
        /// <summary>Group name per account, keyed by user id as a string (JSON).</summary>
        private Dictionary<string, string> _accountGroups = new();
        public Dictionary<string, string> AccountGroups { get => _accountGroups; set => _accountGroups = value ?? new Dictionary<string, string>(); }

        private List<OutfitPreset> _outfitPresets = new();
        public List<OutfitPreset> OutfitPresets { get => _outfitPresets; set => _outfitPresets = value ?? new List<OutfitPreset>(); }

        /// <summary>
        /// Sender ids of friend requests already seen, per account (user id
        /// as a string). A missing entry means "no baseline yet": the first
        /// poll for that account records silently instead of notifying for
        /// every long-pending request.
        /// </summary>
        private Dictionary<string, List<long>> _seenFriendRequestSenders = new();
        public Dictionary<string, List<long>> SeenFriendRequestSenders { get => _seenFriendRequestSenders; set => _seenFriendRequestSenders = value ?? new Dictionary<string, List<long>>(); }
    }
}
