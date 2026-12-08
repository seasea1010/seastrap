namespace Seastrap.Utility
{
    /// <summary>
    /// Persistence for <see cref="AccountExtrasStore"/> (groups, outfit
    /// presets, friend-request baseline). Same rules as the account store:
    /// if the file on disk could not be read, mutations are refused rather
    /// than overwriting it with defaults, and a failed save rolls the
    /// in-memory value back so the UI never shows state that will vanish
    /// on restart. Contains no credentials.
    /// </summary>
    internal sealed class AccountExtrasManager : JsonManager<AccountExtrasStore>
    {
        public override string ClassName => "AccountExtras";

        public override string LOG_IDENT_CLASS => ClassName;

        public const int MaxGroupNameLength = 40;
        public const int MaxPresetNameLength = 60;
        public const int MaxPresetsPerAccount = 50;
        private const int MaxSeenSendersPerAccount = 500;

        private static readonly object Gate = new();
        private static AccountExtrasManager? _shared;

        /// <summary>Process-wide instance, loaded on first use. The file is
        /// small and every mutation saves immediately, so separate Tide
        /// processes stay close enough; last writer wins per whole file,
        /// which is acceptable for group names/presets.</summary>
        public static AccountExtrasManager Shared
        {
            get
            {
                lock (Gate)
                {
                    _shared ??= new AccountExtrasManager();
                    _shared.EnsureLoaded();
                    return _shared;
                }
            }
        }

        private void EnsureLoaded()
        {
            if (!Loaded)
                Load(false);
            else if (LoadFailed)
                Load(false); // transient read failure may have cleared

            Sanitize();
        }

        private void Sanitize()
        {
            Prop.OutfitPresets.RemoveAll(x => x is null || x.UserId <= 0 || String.IsNullOrEmpty(x.Id));
            foreach (var preset in Prop.OutfitPresets)
                preset.Assets.RemoveAll(a => a is null || a.Id <= 0);
        }

        private void ThrowIfUnreadable()
        {
            if (LoadFailed && !RecoveredFromBackup)
                throw new InvalidOperationException("The saved account extras could not be loaded, so they were not modified");
        }

        private void SaveOrThrow()
        {
            Save();
            if (!LastSaveSucceeded)
                throw new IOException("The account extras could not be saved");
        }

        public string GetGroup(long userId)
        {
            lock (Gate)
            {
                EnsureLoaded();
                return Prop.AccountGroups.TryGetValue(userId.ToString(CultureInfo.InvariantCulture), out string? group)
                    ? group ?? string.Empty
                    : string.Empty;
            }
        }

        /// <summary>Accounts in display/hotkey order: group name first
        /// (ungrouped last), then display name. Grouping is a Tide-local
        /// label only; Roblox knows nothing about it.</summary>
        public List<StoredAccount> OrderAccounts(IReadOnlyList<StoredAccount> accounts)
        {
            lock (Gate)
            {
                EnsureLoaded();
                return accounts
                    .OrderBy(a => String.IsNullOrWhiteSpace(GetGroupLocked(a.UserId)) ? 1 : 0)
                    .ThenBy(a => GetGroupLocked(a.UserId), StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(a => String.IsNullOrEmpty(a.DisplayName) ? a.Username : a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
            }
        }

        private string GetGroupLocked(long userId)
            => Prop.AccountGroups.TryGetValue(userId.ToString(CultureInfo.InvariantCulture), out string? group)
                ? group ?? string.Empty
                : string.Empty;

        public void SetGroups(IReadOnlyDictionary<long, string> groups)
        {
            lock (Gate)
            {
                EnsureLoaded();
                ThrowIfUnreadable();

                var previous = new Dictionary<string, string>(Prop.AccountGroups);

                foreach (var pair in groups)
                {
                    string key = pair.Key.ToString(CultureInfo.InvariantCulture);
                    string name = (pair.Value ?? string.Empty).Trim();
                    if (name.Length > MaxGroupNameLength)
                        name = name[..MaxGroupNameLength].TrimEnd();

                    if (String.IsNullOrEmpty(name))
                        Prop.AccountGroups.Remove(key);
                    else
                        Prop.AccountGroups[key] = name;
                }

                try
                {
                    SaveOrThrow();
                }
                catch
                {
                    Prop.AccountGroups = previous;
                    throw;
                }
            }
        }

        public List<OutfitPreset> GetPresets(long userId)
        {
            lock (Gate)
            {
                EnsureLoaded();
                return Prop.OutfitPresets
                    .Where(x => x.UserId == userId)
                    .OrderByDescending(x => x.SavedAt)
                    .ToList();
            }
        }

        public void AddPreset(OutfitPreset preset)
        {
            lock (Gate)
            {
                EnsureLoaded();
                ThrowIfUnreadable();

                if (Prop.OutfitPresets.Count(x => x.UserId == preset.UserId) >= MaxPresetsPerAccount)
                    throw new InvalidOperationException("Too many outfit presets for this account");

                Prop.OutfitPresets.Add(preset);
                try
                {
                    SaveOrThrow();
                }
                catch
                {
                    Prop.OutfitPresets.Remove(preset);
                    throw;
                }
            }
        }

        public void RemovePreset(string presetId)
        {
            lock (Gate)
            {
                EnsureLoaded();
                ThrowIfUnreadable();

                var snapshot = Prop.OutfitPresets.ToList();
                if (Prop.OutfitPresets.RemoveAll(x => x.Id == presetId) == 0)
                    return;

                try
                {
                    SaveOrThrow();
                }
                catch
                {
                    Prop.OutfitPresets = snapshot;
                    throw;
                }
            }
        }

        /// <summary>Seen friend-request sender ids for an account, or null
        /// when no baseline exists yet.</summary>
        public List<long>? GetSeenFriendRequestSenders(long userId)
        {
            lock (Gate)
            {
                EnsureLoaded();
                return Prop.SeenFriendRequestSenders.TryGetValue(userId.ToString(CultureInfo.InvariantCulture), out var seen)
                    ? new List<long>(seen ?? new List<long>())
                    : null;
            }
        }

        public void SetSeenFriendRequestSenders(long userId, IReadOnlyCollection<long> senderIds)
        {
            lock (Gate)
            {
                EnsureLoaded();
                if (LoadFailed && !RecoveredFromBackup)
                    return; // notification state is best-effort; never clobber

                string key = userId.ToString(CultureInfo.InvariantCulture);
                var previous = Prop.SeenFriendRequestSenders.TryGetValue(key, out var old) ? old : null;

                Prop.SeenFriendRequestSenders[key] = senderIds
                    .Where(x => x > 0)
                    .Distinct()
                    .Take(MaxSeenSendersPerAccount)
                    .ToList();

                Save();
                if (!LastSaveSucceeded)
                {
                    if (previous is null)
                        Prop.SeenFriendRequestSenders.Remove(key);
                    else
                        Prop.SeenFriendRequestSenders[key] = previous;
                }
            }
        }
    }
}
