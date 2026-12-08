using System.ComponentModel;
using System.Text.Json.Nodes;

namespace Seastrap.Utility
{
    /// <summary>Outcome of <see cref="PerGameFastFlagService.ApplyForLaunch"/>.</summary>
    public enum PerGameFastFlagApplyStatus
    {
        /// <summary>The profile was merged into ClientAppSettings.json; a lease was issued.</summary>
        Applied,
        /// <summary>An identical session for the same game was already active; this launch joined it.</summary>
        JoinedExistingSession,
        /// <summary>No profile exists for the place; nothing was changed.</summary>
        NoProfile,
        /// <summary>A profile exists but is disabled; nothing was changed.</summary>
        ProfileDisabled,
        /// <summary>An enabled profile exists but contains no flags; nothing was changed.</summary>
        NoFlags,
        /// <summary>
        /// Another game's profile is currently merged into the shared
        /// ClientAppSettings.json. Launching now would make this game read
        /// the other game's flags, so the caller must wait for that session
        /// to be restored instead of launching.
        /// </summary>
        BlockedByActiveSession,
        /// <summary>Applying failed; see the result message.</summary>
        Failed
    }

    /// <summary>Outcome of a restore/recovery call.</summary>
    public enum PerGameFastFlagRestoreStatus
    {
        /// <summary>Global values were restored and the recovery file removed.</summary>
        Restored,
        /// <summary>
        /// Restored, except keys whose current value no longer matched the
        /// applied profile value (someone edited them during the session);
        /// those edits were kept instead of being clobbered.
        /// </summary>
        RestoredWithConflicts,
        /// <summary>This participant left, but other participants keep the session active.</summary>
        ParticipantRemoved,
        /// <summary>Nothing to restore for this lease (already restored).</summary>
        AlreadyRestored,
        /// <summary>No recovery file exists.</summary>
        NoRecovery,
        /// <summary>A session is still active; recovery was deferred.</summary>
        StillActive,
        /// <summary>Restore failed and the recovery file was kept for a later retry.</summary>
        Failed
    }

    /// <summary>
    /// Token for one launch that is using a per-game profile. The caller
    /// keeps it for the lifetime of the game session, optionally reports
    /// the Roblox client pid via
    /// <see cref="PerGameFastFlagService.MarkClientStarted"/>, and hands
    /// it back to <see cref="PerGameFastFlagService.Restore(PerGameFastFlagLease)"/>
    /// when the client/watcher exits.
    /// </summary>
    public sealed class PerGameFastFlagLease
    {
        public string SessionId { get; }
        public string ParticipantId { get; }
        public long PlaceId { get; }

        internal PerGameFastFlagLease(string sessionId, string participantId, long placeId)
        {
            SessionId = sessionId;
            ParticipantId = participantId;
            PlaceId = placeId;
        }
    }

    public sealed class PerGameFastFlagApplyResult
    {
        public PerGameFastFlagApplyStatus Status { get; internal set; }
        public PerGameFastFlagLease? Lease { get; internal set; }
        public PerGameFastFlagProfile? Profile { get; internal set; }

        /// <summary>The flags the client will effectively see (global merged with the profile).</summary>
        public IReadOnlyDictionary<string, string> EffectiveFlags { get; internal set; } = new Dictionary<string, string>();

        /// <summary>
        /// True when it is safe to launch without a profile lease (no
        /// profile, disabled, empty, or a failed apply that was fully
        /// rolled back). False means ClientAppSettings.json currently
        /// holds another game's merged flags (or is unreadable), so
        /// launching now would use the wrong flags: wait/retry instead.
        /// </summary>
        public bool CanLaunchWithoutProfile { get; internal set; }

        public string Message { get; internal set; } = string.Empty;

        public bool Success => Status is PerGameFastFlagApplyStatus.Applied
            or PerGameFastFlagApplyStatus.JoinedExistingSession
            or PerGameFastFlagApplyStatus.NoProfile
            or PerGameFastFlagApplyStatus.ProfileDisabled
            or PerGameFastFlagApplyStatus.NoFlags;
    }

    public sealed class PerGameFastFlagRestoreResult
    {
        public PerGameFastFlagRestoreStatus Status { get; internal set; }
        public int RestoredKeyCount { get; internal set; }
        public int ConflictKeyCount { get; internal set; }
        public int RemainingParticipants { get; internal set; }
        public string Message { get; internal set; } = string.Empty;

        public bool Success => Status is PerGameFastFlagRestoreStatus.Restored
            or PerGameFastFlagRestoreStatus.RestoredWithConflicts
            or PerGameFastFlagRestoreStatus.ParticipantRemoved
            or PerGameFastFlagRestoreStatus.AlreadyRestored
            or PerGameFastFlagRestoreStatus.NoRecovery;
    }

    /// <summary>Snapshot of a pending (not yet restored) profile session, for UI warnings.</summary>
    public sealed class PerGameFastFlagRecoveryInfo
    {
        public long PlaceId { get; internal set; }
        public string GameName { get; internal set; } = string.Empty;
        public DateTime CreatedUtc { get; internal set; }
        public int ParticipantCount { get; internal set; }
        public bool AnyParticipantAlive { get; internal set; }

        /// <summary>The recovery file exists but could not be parsed; manual intervention is needed.</summary>
        public bool IsCorrupt { get; internal set; }
    }

    /// <summary>
    /// Per-game FastFlag profiles: storage, validation, and the
    /// apply/restore machinery that merges a game's profile into the
    /// shared ClientAppSettings.json for one launch without permanently
    /// clobbering the global FastFlags.
    ///
    /// How a launch works:
    /// 1. ApplyForLaunch(placeId) takes the inter-process lock, first
    ///    recovers any orphaned session (see below), then snapshots the
    ///    current global value of every key the profile touches into
    ///    PerGameFastFlags.recovery.json (atomic write), and only then
    ///    writes the merged ClientAppSettings.json (atomic write). The
    ///    recovery file therefore always exists before the global file
    ///    changes, so a crash at any point leaves enough information to
    ///    undo the merge.
    /// 2. The caller launches Roblox, reports the client pid with
    ///    MarkClientStarted, and calls Restore(lease) when the
    ///    client/watcher exits.
    /// 3. Restore is a three-way merge per key: a key is put back to its
    ///    snapshotted global value (or removed, if it did not exist
    ///    before) only when its current value is still exactly what the
    ///    profile applied. If someone edited that key during the
    ///    session, their edit wins and is kept. Unrelated keys are
    ///    never touched, so global edits made during the session
    ///    survive. If ClientAppSettings.json did not exist before the
    ///    launch and nothing remains after restore, the file is deleted
    ///    again. The recovery file is removed last; restoring twice is
    ///    a harmless no-op.
    ///
    /// Concurrency: ClientAppSettings.json is a single shared file, so
    /// only one profile session may be merged at a time. A second launch
    /// of the same game with an identical profile joins the session
    /// (restore happens when the last participant leaves). A launch of
    /// a different game (or the same game after its profile was edited,
    /// or a game with no profile at all) while a session is active
    /// returns BlockedByActiveSession with CanLaunchWithoutProfile =
    /// false: the caller must delay that launch until the session is
    /// restored, because the file on disk currently contains the other
    /// game's flags and there is no safe way to serve two different
    /// flag sets from one file. This service never stacks profiles and
    /// never guesses when the client has finished reading the file.
    ///
    /// Crash recovery: every participant records the Tide pid that
    /// applied/adopted the session and, once known, the Roblox client
    /// pid (both with process start times, so pid reuse is detected).
    /// RecoverPendingRestore() restores the session only when every
    /// participant's client (or, before the client is known, its Tide
    /// process) is gone. Call it at Tide startup before
    /// App.FastFlags.Load() and whenever convenient afterwards; while a
    /// client is still running it defers (StillActive) instead of
    /// pulling the flags out from under it. If the caller never reports
    /// the client pid and never adopts the session in the watcher,
    /// recovery may restore the file while that client is still
    /// running; the running client already read its flags, so this is
    /// benign for it, but teleports/new processes would see global
    /// flags — report the pid or adopt to avoid that.
    ///
    /// All file writes are temp-file + flush + replace in the same
    /// directory, serialised across Tide processes with an
    /// InterProcessLock. A corrupt profile store is moved aside to a
    /// timestamped .corrupt-* backup and replaced with an empty store;
    /// a corrupt recovery file is never discarded automatically,
    /// because it is the only record of the pre-launch global values.
    /// </summary>
    public static class PerGameFastFlagService
    {
        private const string LOG_IDENT = "PerGameFastFlagService";
        private const string LockName = "PerGameFastFlags";

        public const int MaxProfiles = 200;
        public const int MaxFlagsPerProfile = 256;
        public const int MaxGameNameLength = 200;
        public const int MaxFlagNameLength = 128;
        public const int MaxFlagValueLength = 4096;
        public const int MaxFlagsJsonLength = 256 * 1024;

        private const int CurrentStoreVersion = 1;
        private const long MaxStoreFileBytes = 8 * 1024 * 1024;
        private const long MaxRecoveryFileBytes = 2 * 1024 * 1024;
        private const long MaxGlobalFileBytes = 5 * 1024 * 1024;

        private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };
        private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

        /// <summary>Raised after a profile is saved, deleted, or enabled/disabled (in this process).</summary>
        public static event EventHandler? ProfilesChanged;

        public static string StorePath => Path.Combine(Paths.Base, "PerGameFastFlags.json");

        public static string RecoveryPath => Path.Combine(Paths.Base, "PerGameFastFlags.recovery.json");

        /// <summary>
        /// The FastFlags file profiles are merged into for this launch:
        /// the active instance's own ClientAppSettings.json, or the
        /// shared one for the default install. The recovery file
        /// records the exact path merged into, so a restore always
        /// targets that file even if the selection changed meanwhile.
        /// </summary>
        public static string GlobalFlagsPath => InstanceManager.GetActiveFastFlagsPath();

        #region Validation

        /// <summary>
        /// Validate a flag set with exactly the rules the FastFlag editor
        /// and settings import use (known name prefix, word characters,
        /// value shape matching the flag type, including _PlaceFilter /
        /// _DataCenterFilter forms), via SettingsTransfer's validator.
        /// A null value (remove the global flag) is always shape-valid.
        /// Returns human-readable errors; empty means valid.
        /// </summary>
        public static IReadOnlyList<string> ValidateFlags(IReadOnlyDictionary<string, string?> flags)
        {
            var errors = new List<string>();

            if (flags.Count > MaxFlagsPerProfile)
                errors.Add($"Too many flags: {flags.Count} (maximum {MaxFlagsPerProfile})");

            var toCheck = new JsonObject();

            foreach (var pair in flags)
            {
                string name = pair.Key ?? string.Empty;

                if (String.IsNullOrWhiteSpace(name))
                {
                    errors.Add("A flag name is empty");
                    continue;
                }

                if (name.Length > MaxFlagNameLength)
                {
                    errors.Add($"{name}: flag name is too long (maximum {MaxFlagNameLength} characters)");
                    continue;
                }

                if (pair.Value is null)
                {
                    // removal entry: only the name shape matters, which
                    // the shared validator checks with a dummy value
                    // chosen to satisfy the flag's type
                    toCheck[name] = DummyValueFor(name);
                    continue;
                }

                if (pair.Value.Length > MaxFlagValueLength)
                {
                    errors.Add($"{name}: value is too long (maximum {MaxFlagValueLength} characters)");
                    continue;
                }

                if (pair.Value.Any(c => Char.IsControl(c) && c != '\t'))
                {
                    errors.Add($"{name}: value contains control characters");
                    continue;
                }

                toCheck[name] = pair.Value;
            }

            if (toCheck.Count > 0)
            {
                var accepted = new Dictionary<string, string>(StringComparer.Ordinal);
                var skipped = new List<string>();
                SettingsTransfer.ParseWrapperFastFlags(toCheck, accepted, skipped);

                foreach (string name in skipped)
                    errors.Add($"{name}: invalid flag name or value for its type");
            }

            return errors;
        }

        private static string DummyValueFor(string name)
        {
            // filter flags need "value;id" shapes; plain bool/int flags
            // need a parseable literal; string flags accept anything
            if (name.EndsWith("_PlaceFilter", StringComparison.Ordinal)
                || name.EndsWith("_DataCenterFilter", StringComparison.Ordinal))
            {
                if (IsBoolFlag(name))
                    return "true;0";
                if (IsIntFlag(name))
                    return "0;0";
                return ";0";
            }

            if (IsBoolFlag(name))
                return "True";
            if (IsIntFlag(name))
                return "0";
            return string.Empty;
        }

        private static bool IsBoolFlag(string name) =>
            name.StartsWith("FFlag", StringComparison.Ordinal)
            || name.StartsWith("DFFlag", StringComparison.Ordinal)
            || name.StartsWith("SFFlag", StringComparison.Ordinal);

        private static bool IsIntFlag(string name) =>
            name.StartsWith("FInt", StringComparison.Ordinal)
            || name.StartsWith("DFInt", StringComparison.Ordinal)
            || name.StartsWith("SFInt", StringComparison.Ordinal);

        private static bool IsFilterFlag(string name) =>
            name.EndsWith("_PlaceFilter", StringComparison.Ordinal)
            || name.EndsWith("_DataCenterFilter", StringComparison.Ordinal);

        /// <summary>
        /// Canonical form of a valid flag set: bool values become
        /// "True"/"False" and int values lose leading zeros/sign noise,
        /// matching how FastFlagManager stores them. String and filter
        /// values are kept verbatim. Assumes ValidateFlags passed.
        /// </summary>
        public static Dictionary<string, string?> CanonicalizeFlags(IReadOnlyDictionary<string, string?> flags)
        {
            var result = new Dictionary<string, string?>(StringComparer.Ordinal);

            foreach (var pair in flags)
            {
                string? value = pair.Value;

                if (value is not null && !IsFilterFlag(pair.Key))
                {
                    if (IsBoolFlag(pair.Key) && Boolean.TryParse(value, out bool boolValue))
                        value = boolValue ? "True" : "False";
                    else if (IsIntFlag(pair.Key) && Int32.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intValue))
                        value = intValue.ToString(CultureInfo.InvariantCulture);
                }

                result[pair.Key] = value;
            }

            return result;
        }

        /// <summary>
        /// Parse a JSON flag document ({"FFlagX": "True", "FIntY": 3,
        /// "FFlagZ": null}) into a validated flag set. Bool/number JSON
        /// values are accepted like the FastFlags page import; null
        /// means "remove the global flag". Duplicate keys and nested
        /// values are errors. Nothing is applied anywhere by this call.
        /// </summary>
        public static bool TryParseFlagsJson(string? json, out Dictionary<string, string?> flags, out IReadOnlyList<string> errors)
        {
            flags = new Dictionary<string, string?>(StringComparer.Ordinal);
            var errorList = new List<string>();
            errors = errorList;

            if (String.IsNullOrWhiteSpace(json))
            {
                errorList.Add("The JSON is empty");
                return false;
            }

            if (json.Length > MaxFlagsJsonLength)
            {
                errorList.Add($"The JSON is too large (maximum {MaxFlagsJsonLength} characters)");
                return false;
            }

            try
            {
                using var document = JsonDocument.Parse(json);

                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    errorList.Add("The JSON root is not an object");
                    return false;
                }

                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (flags.ContainsKey(property.Name))
                    {
                        errorList.Add($"{property.Name}: duplicate flag");
                        continue;
                    }

                    switch (property.Value.ValueKind)
                    {
                        case JsonValueKind.Null:
                            flags[property.Name] = null;
                            break;
                        case JsonValueKind.String:
                            flags[property.Name] = property.Value.GetString() ?? string.Empty;
                            break;
                        case JsonValueKind.True:
                            flags[property.Name] = "True";
                            break;
                        case JsonValueKind.False:
                            flags[property.Name] = "False";
                            break;
                        case JsonValueKind.Number:
                            flags[property.Name] = property.Value.GetRawText();
                            break;
                        default:
                            errorList.Add($"{property.Name}: value must be a string, number, boolean, or null");
                            break;
                    }
                }
            }
            catch (JsonException ex)
            {
                errorList.Add($"Invalid JSON: {ex.Message}");
                return false;
            }

            errorList.AddRange(ValidateFlags(flags));

            if (errorList.Count > 0)
                return false;

            flags = CanonicalizeFlags(flags);
            return true;
        }

        /// <summary>Serialise a flag set as indented JSON, keys sorted, nulls kept.</summary>
        public static string SerializeFlagsJson(IReadOnlyDictionary<string, string?> flags)
        {
            var ordered = new Dictionary<string, string?>(StringComparer.Ordinal);

            foreach (string key in flags.Keys.OrderBy(x => x, StringComparer.Ordinal))
                ordered[key] = flags[key];

            return JsonSerializer.Serialize(ordered, WriteOptions);
        }

        #endregion

        #region Profile CRUD

        /// <summary>All profiles (clones), sorted by game name then place id.</summary>
        public static IReadOnlyList<PerGameFastFlagProfile> GetProfiles()
        {
            using var ipl = AcquireLockOrThrow();
            var store = LoadStoreCore();

            return store.Profiles.Values
                .Select(x => x.Clone())
                .OrderBy(x => x.GameName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(x => x.PlaceId)
                .ToList();
        }

        public static bool TryGetProfile(long placeId, out PerGameFastFlagProfile? profile)
        {
            profile = null;

            if (placeId <= 0)
                return false;

            using var ipl = AcquireLockOrThrow();
            var store = LoadStoreCore();

            if (store.Profiles.TryGetValue(KeyFor(placeId), out var found))
            {
                profile = found.Clone();
                return true;
            }

            return false;
        }

        /// <summary>
        /// Create or replace the profile for its place id. Validates the
        /// flag set and throws ArgumentException listing every problem;
        /// the stored copy is canonicalised. Returns the saved clone.
        /// </summary>
        public static PerGameFastFlagProfile SaveProfile(PerGameFastFlagProfile profile)
        {
            if (profile is null)
                throw new ArgumentNullException(nameof(profile));

            if (profile.PlaceId <= 0)
                throw new ArgumentException("Place id must be a positive number", nameof(profile));

            var errors = ValidateFlags(profile.Flags);
            if (errors.Count > 0)
                throw new ArgumentException(String.Join("\n", errors), nameof(profile));

            PerGameFastFlagProfile saved;

            using (var ipl = AcquireLockOrThrow())
            {
                var store = LoadStoreCore();
                string key = KeyFor(profile.PlaceId);
                bool isNew = !store.Profiles.TryGetValue(key, out var existing);

                if (isNew && store.Profiles.Count >= MaxProfiles)
                    throw new InvalidOperationException($"Too many per-game profiles (maximum {MaxProfiles})");

                DateTime now = DateTime.UtcNow;
                saved = new PerGameFastFlagProfile
                {
                    PlaceId = profile.PlaceId,
                    GameName = SanitizeGameName(profile.GameName),
                    Enabled = profile.Enabled,
                    Flags = CanonicalizeFlags(profile.Flags),
                    CreatedUtc = existing?.CreatedUtc ?? (profile.CreatedUtc == default ? now : profile.CreatedUtc),
                    UpdatedUtc = now
                };

                store.Profiles[key] = saved;
                SaveStoreCore(store);
                saved = saved.Clone();
            }

            App.Logger.WriteLine(LOG_IDENT, $"Saved per-game FastFlag profile for place {saved.PlaceId} ({saved.Flags.Count} flags, enabled={saved.Enabled})");
            ProfilesChanged?.Invoke(null, EventArgs.Empty);
            return saved;
        }

        public static bool DeleteProfile(long placeId)
        {
            bool removed;

            using (var ipl = AcquireLockOrThrow())
            {
                var store = LoadStoreCore();
                removed = store.Profiles.Remove(KeyFor(placeId));

                if (removed)
                    SaveStoreCore(store);
            }

            if (removed)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Deleted per-game FastFlag profile for place {placeId}");
                ProfilesChanged?.Invoke(null, EventArgs.Empty);
            }

            return removed;
        }

        public static bool SetProfileEnabled(long placeId, bool enabled)
        {
            bool changed = false;

            using (var ipl = AcquireLockOrThrow())
            {
                var store = LoadStoreCore();

                if (store.Profiles.TryGetValue(KeyFor(placeId), out var profile) && profile.Enabled != enabled)
                {
                    profile.Enabled = enabled;
                    profile.UpdatedUtc = DateTime.UtcNow;
                    SaveStoreCore(store);
                    changed = true;
                }
            }

            if (changed)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Per-game FastFlag profile for place {placeId} enabled={enabled}");
                ProfilesChanged?.Invoke(null, EventArgs.Empty);
            }

            return changed;
        }

        #endregion

        #region Effective flags

        /// <summary>
        /// The enabled profile's flags for a place (clone), or an empty
        /// set when there is no profile or it is disabled.
        /// </summary>
        public static IReadOnlyDictionary<string, string?> GetProfileFlags(long placeId)
        {
            if (TryGetProfile(placeId, out var profile) && profile is not null && profile.Enabled)
                return profile.Flags;

            return new Dictionary<string, string?>();
        }

        /// <summary>Pure merge: profile values override globals, null profile values remove.</summary>
        public static Dictionary<string, string> MergeFlags(
            IReadOnlyDictionary<string, string> globalFlags,
            IReadOnlyDictionary<string, string?> profileFlags)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var pair in globalFlags)
            {
                if (pair.Value is not null)
                    result[pair.Key] = pair.Value;
            }

            foreach (var pair in profileFlags)
            {
                if (pair.Value is null)
                    result.Remove(pair.Key);
                else
                    result[pair.Key] = pair.Value;
            }

            return result;
        }

        /// <summary>
        /// Effective flags for a launch of this place. When
        /// <paramref name="globalFlags"/> is null the current
        /// ClientAppSettings.json is read; note that while a profile
        /// session is active that file already contains the merged
        /// flags, so pass an explicit global snapshot in that case.
        /// </summary>
        public static IReadOnlyDictionary<string, string> ComputeEffectiveFlags(
            long placeId,
            IReadOnlyDictionary<string, string>? globalFlags = null)
        {
            var globals = globalFlags ?? ReadGlobalFlagsAsStrings();
            return MergeFlags(globals, GetProfileFlags(placeId));
        }

        private static Dictionary<string, string> ReadGlobalFlagsAsStrings(string? flagsPath = null)
        {
            try
            {
                var obj = flagsPath is null
                    ? ReadGlobalFlagsObject(out _)
                    : ReadGlobalFlagsObject(flagsPath, out _);
                return ObjectToStringDictionary(obj);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not read the global FastFlags file for an effective-flags computation");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new Dictionary<string, string>();
            }
        }

        private static Dictionary<string, string> ObjectToStringDictionary(JsonObject obj)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var pair in obj)
            {
                switch (pair.Value)
                {
                    case JsonValue value when value.TryGetValue<string>(out string text):
                        result[pair.Key] = text;
                        break;
                    case JsonValue value when value.TryGetValue<bool>(out bool flag):
                        result[pair.Key] = flag ? "True" : "False";
                        break;
                    case JsonValue value:
                        // numbers and anything else scalar: keep the raw form
                        result[pair.Key] = value.ToJsonString();
                        break;
                    // JSON null / nested values are not flags; skip them
                }
            }

            return result;
        }

        #endregion

        #region Apply / restore

        /// <summary>
        /// Merge the place's enabled profile into ClientAppSettings.json
        /// for one launch, snapshotting the affected global values to
        /// the recovery file first. See the class summary for the full
        /// semantics, especially BlockedByActiveSession: when that (or
        /// CanLaunchWithoutProfile = false) is returned, the caller
        /// must not launch yet.
        /// </summary>
        public static PerGameFastFlagApplyResult ApplyForLaunch(long placeId)
        {
            var result = new PerGameFastFlagApplyResult();

            if (placeId <= 0)
            {
                result.Status = PerGameFastFlagApplyStatus.NoProfile;
                result.CanLaunchWithoutProfile = true;
                result.Message = "No place id; no per-game profile applies";
                return result;
            }

            try
            {
                EnsurePathsInitialized();

                using var ipl = new InterProcessLock(LockName, TimeSpan.FromSeconds(10));

                if (!ipl.IsAcquired)
                {
                    result.Status = PerGameFastFlagApplyStatus.Failed;
                    result.CanLaunchWithoutProfile = false;
                    result.Message = "Could not acquire the per-game FastFlags lock; another Tide process is applying or restoring a profile";
                    App.Logger.WriteLine(LOG_IDENT, result.Message);
                    return result;
                }

                return ApplyForLaunchCore(placeId, result);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to apply the per-game FastFlag profile for place {placeId}");
                App.Logger.WriteException(LOG_IDENT, ex);
                result.Status = PerGameFastFlagApplyStatus.Failed;
                result.CanLaunchWithoutProfile = false;
                result.Message = ex.Message;
                return result;
            }
        }

        private static PerGameFastFlagApplyResult ApplyForLaunchCore(long placeId, PerGameFastFlagApplyResult result)
        {
            // resolve the merge target once: GlobalFlagsPath follows
            // the selected instance, and re-resolving it between
            // snapshot, recovery record and write could merge one
            // instance's snapshot into another instance's file if
            // the selection changes mid-apply
            string flagsPath = GlobalFlagsPath;

            var store = LoadStoreCore();
            store.Profiles.TryGetValue(KeyFor(placeId), out var profile);
            result.Profile = profile?.Clone();

            // an existing session decides first: the shared file may
            // currently hold another game's flags
            var recovery = LoadRecoveryCore(out bool recoveryCorrupt);

            if (recoveryCorrupt)
            {
                result.Status = PerGameFastFlagApplyStatus.Failed;
                result.CanLaunchWithoutProfile = false;
                result.Message = $"The per-game FastFlags recovery file could not be read ({RecoveryPath}). " +
                    "It holds the pre-launch global values, so nothing was changed; restore or remove it manually.";
                App.Logger.WriteLine(LOG_IDENT, result.Message);
                return result;
            }

            if (recovery is not null)
            {
                if (recovery.Participants.Any(IsParticipantAlive))
                {
                    // joining is only valid when this launch merges
                    // into the same file the session already merged:
                    // a different instance has its own
                    // ClientAppSettings.json, which this session never
                    // touched, so joining would launch it without the
                    // profile while claiming the profile is active
                    bool sameProfile = profile is not null
                        && profile.Enabled
                        && recovery.PlaceId == placeId
                        && String.Equals(recovery.FlagsPath, flagsPath, StringComparison.OrdinalIgnoreCase)
                        && FlagSetsEqual(recovery.ProfileFlags, CanonicalizeFlags(profile.Flags));

                    if (sameProfile)
                    {
                        var participant = NewParticipant();
                        recovery.Participants.Add(participant);

                        try
                        {
                            SaveRecoveryCore(recovery);
                        }
                        catch (Exception ex)
                        {
                            App.Logger.WriteLine(LOG_IDENT, "Failed to register a joining participant");
                            App.Logger.WriteException(LOG_IDENT, ex);
                            result.Status = PerGameFastFlagApplyStatus.Failed;
                            result.CanLaunchWithoutProfile = false;
                            result.Message = ex.Message;
                            return result;
                        }

                        result.Status = PerGameFastFlagApplyStatus.JoinedExistingSession;
                        result.Lease = new PerGameFastFlagLease(recovery.SessionId, participant.ParticipantId, placeId);
                        result.CanLaunchWithoutProfile = true;
                        result.EffectiveFlags = ReadGlobalFlagsAsStrings(flagsPath);
                        result.Message = $"Joined the active per-game FastFlag session for place {placeId}";
                        App.Logger.WriteLine(LOG_IDENT, result.Message);
                        return result;
                    }

                    result.Status = PerGameFastFlagApplyStatus.BlockedByActiveSession;
                    result.CanLaunchWithoutProfile = false;
                    result.Message = $"A per-game FastFlag session for place {recovery.PlaceId} is still active; " +
                        "ClientAppSettings.json currently holds that game's flags, so this launch must wait for it to finish";
                    App.Logger.WriteLine(LOG_IDENT, result.Message);
                    return result;
                }

                // orphaned session: every participant is gone, so put the
                // globals back before doing anything else
                App.Logger.WriteLine(LOG_IDENT, $"Recovering orphaned per-game FastFlag session for place {recovery.PlaceId} before launch");
                var recovered = RestoreCore(recovery);

                if (!recovered.Success)
                {
                    result.Status = PerGameFastFlagApplyStatus.Failed;
                    result.CanLaunchWithoutProfile = false;
                    result.Message = $"Could not restore the previous per-game FastFlag session: {recovered.Message}";
                    return result;
                }
            }

            if (profile is null)
            {
                result.Status = PerGameFastFlagApplyStatus.NoProfile;
                result.CanLaunchWithoutProfile = true;
                result.EffectiveFlags = ReadGlobalFlagsAsStrings(flagsPath);
                result.Message = $"No per-game FastFlag profile for place {placeId}";
                return result;
            }

            if (!profile.Enabled)
            {
                result.Status = PerGameFastFlagApplyStatus.ProfileDisabled;
                result.CanLaunchWithoutProfile = true;
                result.EffectiveFlags = ReadGlobalFlagsAsStrings(flagsPath);
                result.Message = $"The per-game FastFlag profile for place {placeId} is disabled";
                return result;
            }

            var profileFlags = CanonicalizeFlags(profile.Flags);

            if (profileFlags.Count == 0)
            {
                result.Status = PerGameFastFlagApplyStatus.NoFlags;
                result.CanLaunchWithoutProfile = true;
                result.EffectiveFlags = ReadGlobalFlagsAsStrings(flagsPath);
                result.Message = $"The per-game FastFlag profile for place {placeId} contains no flags";
                return result;
            }

            JsonObject globalObject;
            bool globalExisted;

            try
            {
                globalObject = ReadGlobalFlagsObject(flagsPath, out globalExisted);
            }
            catch (Exception ex)
            {
                // never merge over a global file we cannot parse: the
                // snapshot would be incomplete and restore could lose data
                App.Logger.WriteLine(LOG_IDENT, "The global FastFlags file could not be parsed; refusing to apply a per-game profile over it");
                App.Logger.WriteException(LOG_IDENT, ex);
                result.Status = PerGameFastFlagApplyStatus.Failed;
                result.CanLaunchWithoutProfile = false;
                result.Message = $"ClientAppSettings.json could not be read ({ex.Message}); fix or remove it before launching with a per-game profile";
                return result;
            }

            var participantNew = NewParticipant();
            var state = new RecoveryState
            {
                Version = 1,
                SessionId = Guid.NewGuid().ToString("N"),
                PlaceId = placeId,
                GameName = profile.GameName,
                CreatedUtc = DateTime.UtcNow,
                OriginalFileExisted = globalExisted,
                FlagsPath = flagsPath,
                ProfileFlags = profileFlags,
                Participants = new List<RecoveryParticipant> { participantNew }
            };

            var merged = (JsonObject)JsonNode.Parse(globalObject.ToJsonString())!;

            foreach (var pair in profileFlags)
            {
                bool existed = globalObject.ContainsKey(pair.Key);
                JsonNode? current = existed ? globalObject[pair.Key] : null;
                bool alreadyEffective = pair.Value is null
                    ? !existed
                    : current is JsonValue currentValue
                        && currentValue.TryGetValue<string>(out string currentText)
                        && String.Equals(currentText, pair.Value, StringComparison.Ordinal);

                // keys that already hold the profile value need no
                // snapshot: restoring them would be a no-op, and leaving
                // them out means a later edit to them is never reverted
                if (!alreadyEffective)
                {
                    state.Entries.Add(new RecoveryEntry
                    {
                        Key = pair.Key,
                        ExistedBefore = existed,
                        OriginalRawJson = existed ? (current?.ToJsonString() ?? "null") : null,
                        AppliedValue = pair.Value
                    });
                }

                if (pair.Value is null)
                    merged.Remove(pair.Key);
                else
                    merged[pair.Key] = JsonValue.Create(pair.Value);
            }

            // recovery first, merged file second: a crash between the
            // two leaves a recovery file whose restore is a no-op,
            // never a merged file with no way back
            SaveRecoveryCore(state);

            try
            {
                WriteFileAtomic(flagsPath, merged.ToJsonString(WriteOptions));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to write the merged ClientAppSettings.json; rolling back");
                App.Logger.WriteException(LOG_IDENT, ex);

                var rollback = RestoreCore(state);
                result.Status = PerGameFastFlagApplyStatus.Failed;
                result.CanLaunchWithoutProfile = rollback.Success;
                result.Message = rollback.Success
                    ? $"Applying the per-game profile failed and was rolled back: {ex.Message}"
                    : $"Applying the per-game profile failed and rollback also failed ({rollback.Message}); the recovery file was kept";
                return result;
            }

            TryReloadGlobalFastFlags(flagsPath);

            result.Status = PerGameFastFlagApplyStatus.Applied;
            result.Lease = new PerGameFastFlagLease(state.SessionId, participantNew.ParticipantId, placeId);
            result.CanLaunchWithoutProfile = true;
            result.EffectiveFlags = ObjectToStringDictionary(merged);
            result.Message = $"Applied per-game FastFlag profile for place {placeId} ({state.Entries.Count} keys changed)";
            App.Logger.WriteLine(LOG_IDENT, result.Message);
            return result;
        }

        /// <summary>
        /// Report the Roblox client pid for a lease, so crash recovery
        /// can tell a still-running client from an orphaned session.
        /// </summary>
        public static bool MarkClientStarted(PerGameFastFlagLease lease, int clientProcessId)
        {
            if (lease is null || clientProcessId <= 0)
                return false;

            return UpdateParticipant(lease, participant =>
            {
                participant.ClientProcessId = clientProcessId;
                participant.ClientProcessStartUtc = TryGetProcessStartUtc(clientProcessId);
            });
        }

        /// <summary>
        /// Hand a lease over to the current Tide process (e.g. the
        /// watcher adopting a session the bootstrapper applied), so
        /// liveness checks track this process until the client is known.
        /// </summary>
        public static bool AdoptParticipant(PerGameFastFlagLease lease)
        {
            if (lease is null)
                return false;

            return UpdateParticipant(lease, participant =>
            {
                participant.TideProcessId = Environment.ProcessId;
                participant.TideProcessStartUtc = CurrentProcessStartUtc;
            });
        }

        private static bool UpdateParticipant(PerGameFastFlagLease lease, Action<RecoveryParticipant> update)
        {
            try
            {
                EnsurePathsInitialized();

                using var ipl = new InterProcessLock(LockName, TimeSpan.FromSeconds(10));

                if (!ipl.IsAcquired)
                    return false;

                var recovery = LoadRecoveryCore(out bool corrupt);

                if (corrupt || recovery is null || recovery.SessionId != lease.SessionId)
                    return false;

                var participant = recovery.Participants.FirstOrDefault(x => x.ParticipantId == lease.ParticipantId);

                if (participant is null)
                    return false;

                update(participant);
                SaveRecoveryCore(recovery);
                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to update a per-game FastFlag session participant");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        /// <summary>
        /// End one launch's participation. The global values are
        /// restored when the last participant leaves; see the class
        /// summary for the three-way restore semantics.
        /// </summary>
        public static PerGameFastFlagRestoreResult Restore(PerGameFastFlagLease? lease)
        {
            var result = new PerGameFastFlagRestoreResult();

            if (lease is null)
            {
                result.Status = PerGameFastFlagRestoreStatus.AlreadyRestored;
                result.Message = "No lease to restore";
                return result;
            }

            try
            {
                EnsurePathsInitialized();

                using var ipl = new InterProcessLock(LockName, TimeSpan.FromSeconds(10));

                if (!ipl.IsAcquired)
                {
                    result.Status = PerGameFastFlagRestoreStatus.Failed;
                    result.Message = "Could not acquire the per-game FastFlags lock; the recovery file was kept for a later retry";
                    App.Logger.WriteLine(LOG_IDENT, result.Message);
                    return result;
                }

                var recovery = LoadRecoveryCore(out bool corrupt);

                if (corrupt)
                {
                    result.Status = PerGameFastFlagRestoreStatus.Failed;
                    result.Message = $"The per-game FastFlags recovery file could not be read ({RecoveryPath}); it was kept for manual recovery";
                    return result;
                }

                if (recovery is null || recovery.SessionId != lease.SessionId)
                {
                    result.Status = PerGameFastFlagRestoreStatus.AlreadyRestored;
                    result.Message = "This per-game FastFlag session was already restored";
                    return result;
                }

                int removed = recovery.Participants.RemoveAll(x => x.ParticipantId == lease.ParticipantId);

                if (recovery.Participants.Count > 0)
                {
                    if (removed > 0)
                        SaveRecoveryCore(recovery);

                    result.Status = PerGameFastFlagRestoreStatus.ParticipantRemoved;
                    result.RemainingParticipants = recovery.Participants.Count;
                    result.Message = $"Participant left the per-game FastFlag session for place {recovery.PlaceId}; {recovery.Participants.Count} still active";
                    App.Logger.WriteLine(LOG_IDENT, result.Message);
                    return result;
                }

                return RestoreCore(recovery);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to restore the per-game FastFlag session");
                App.Logger.WriteException(LOG_IDENT, ex);
                result.Status = PerGameFastFlagRestoreStatus.Failed;
                result.Message = ex.Message;
                return result;
            }
        }

        /// <summary>
        /// Restore an orphaned session left behind by a crash. Defers
        /// (StillActive) while any participant's client/Tide process is
        /// alive, unless <paramref name="force"/> is set — only force
        /// when the user has confirmed no Roblox client is running.
        /// Call at startup before App.FastFlags.Load().
        /// </summary>
        public static PerGameFastFlagRestoreResult RecoverPendingRestore(bool force = false)
        {
            var result = new PerGameFastFlagRestoreResult();

            try
            {
                EnsurePathsInitialized();

                using var ipl = new InterProcessLock(LockName, TimeSpan.FromSeconds(10));

                if (!ipl.IsAcquired)
                {
                    result.Status = PerGameFastFlagRestoreStatus.Failed;
                    result.Message = "Could not acquire the per-game FastFlags lock";
                    return result;
                }

                var recovery = LoadRecoveryCore(out bool corrupt);

                if (corrupt)
                {
                    result.Status = PerGameFastFlagRestoreStatus.Failed;
                    result.Message = $"The per-game FastFlags recovery file could not be read ({RecoveryPath}); it was kept for manual recovery";
                    App.Logger.WriteLine(LOG_IDENT, result.Message);
                    return result;
                }

                if (recovery is null)
                {
                    result.Status = PerGameFastFlagRestoreStatus.NoRecovery;
                    result.Message = "No pending per-game FastFlag session";
                    return result;
                }

                if (!force && recovery.Participants.Any(IsParticipantAlive))
                {
                    result.Status = PerGameFastFlagRestoreStatus.StillActive;
                    result.RemainingParticipants = recovery.Participants.Count;
                    result.Message = $"The per-game FastFlag session for place {recovery.PlaceId} is still active; recovery deferred";
                    App.Logger.WriteLine(LOG_IDENT, result.Message);
                    return result;
                }

                App.Logger.WriteLine(LOG_IDENT, $"Recovering per-game FastFlag session for place {recovery.PlaceId} (force={force})");
                return RestoreCore(recovery);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to recover a pending per-game FastFlag session");
                App.Logger.WriteException(LOG_IDENT, ex);
                result.Status = PerGameFastFlagRestoreStatus.Failed;
                result.Message = ex.Message;
                return result;
            }
        }

        /// <summary>Pending session info for UI warnings, or null when none is pending.</summary>
        public static PerGameFastFlagRecoveryInfo? GetPendingRecovery()
        {
            try
            {
                EnsurePathsInitialized();

                using var ipl = new InterProcessLock(LockName, TimeSpan.FromSeconds(5));

                if (!ipl.IsAcquired)
                    return null;

                var recovery = LoadRecoveryCore(out bool corrupt);

                if (corrupt)
                    return new PerGameFastFlagRecoveryInfo { IsCorrupt = true };

                if (recovery is null)
                    return null;

                return new PerGameFastFlagRecoveryInfo
                {
                    PlaceId = recovery.PlaceId,
                    GameName = recovery.GameName,
                    CreatedUtc = recovery.CreatedUtc,
                    ParticipantCount = recovery.Participants.Count,
                    AnyParticipantAlive = recovery.Participants.Any(IsParticipantAlive)
                };
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the pending per-game FastFlag session");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        /// <summary>
        /// Three-way restore of one session. Caller holds the lock.
        /// On failure the recovery file is kept so a later call can retry.
        /// </summary>
        private static PerGameFastFlagRestoreResult RestoreCore(RecoveryState state)
        {
            var result = new PerGameFastFlagRestoreResult();

            JsonObject current;
            bool currentExisted;

            // restore into the file the profile was merged into, not
            // whatever instance happens to be selected now; recovery
            // files from before instances existed meant the shared file
            string flagsPath = String.IsNullOrEmpty(state.FlagsPath)
                ? App.FastFlags.FileLocation
                : state.FlagsPath;

            // the recovery file is data on disk: a tampered or
            // corrupt FlagsPath must not turn restore into writing
            // or deleting an arbitrary file. Only the shared file
            // and an instance's own ClientAppSettings.json are valid
            if (!IsUsableFlagsPath(flagsPath))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Refusing to restore into unexpected path '{flagsPath}'; keeping the recovery file");
                result.Status = PerGameFastFlagRestoreStatus.Failed;
                result.Message = "The per-game FastFlags recovery file points at an unexpected location; it was kept for manual recovery";
                return result;
            }

            // the instance was deleted while the session was active:
            // its file went with it, and recreating the folder here
            // would resurrect an orphan instance directory
            string? instanceDirectory = InstanceDirectoryForFlagsPath(flagsPath);

            if (instanceDirectory is not null && !Directory.Exists(instanceDirectory))
            {
                try
                {
                    if (File.Exists(RecoveryPath))
                        File.Delete(RecoveryPath);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to remove the recovery file for a deleted instance");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    result.Status = PerGameFastFlagRestoreStatus.Failed;
                    result.Message = ex.Message;
                    return result;
                }

                result.Status = PerGameFastFlagRestoreStatus.Restored;
                result.Message = "The instance for this per-game FastFlag session was deleted; nothing to restore";
                return result;
            }

            try
            {
                current = ReadGlobalFlagsObject(flagsPath, out currentExisted);
            }
            catch (Exception ex)
            {
                // overwriting an unreadable global file with only the
                // snapshotted keys would destroy whatever else is in it
                App.Logger.WriteLine(LOG_IDENT, "ClientAppSettings.json could not be parsed during restore; keeping the recovery file");
                App.Logger.WriteException(LOG_IDENT, ex);
                result.Status = PerGameFastFlagRestoreStatus.Failed;
                result.Message = $"ClientAppSettings.json could not be read ({ex.Message}); the recovery file was kept";
                return result;
            }

            int restored = 0;
            int conflicts = 0;

            foreach (var entry in state.Entries)
            {
                bool present = current.ContainsKey(entry.Key);
                JsonNode? node = present ? current[entry.Key] : null;

                bool stillApplied = entry.AppliedValue is null
                    ? !present
                    : node is JsonValue value
                        && value.TryGetValue<string>(out string text)
                        && String.Equals(text, entry.AppliedValue, StringComparison.Ordinal);

                if (!stillApplied)
                {
                    // edited (or deleted) during the session: that edit
                    // is newer than our snapshot, so it wins
                    conflicts++;
                    App.Logger.WriteLine(LOG_IDENT, $"Keeping the current value of '{entry.Key}': it changed while the per-game profile was applied");
                    continue;
                }

                if (entry.ExistedBefore)
                    current[entry.Key] = JsonNode.Parse(entry.OriginalRawJson ?? "null");
                else
                    current.Remove(entry.Key);

                restored++;
            }

            try
            {
                if (!state.OriginalFileExisted && current.Count == 0)
                {
                    if (currentExisted)
                        File.Delete(flagsPath);
                }
                else
                {
                    WriteFileAtomic(flagsPath, current.ToJsonString(WriteOptions));
                }

                // recovery file goes last: if deleting it fails, the
                // next recovery re-runs this restore, which is then a
                // no-op (values already match the snapshot or count as
                // kept edits), and retries the delete
                if (File.Exists(RecoveryPath))
                    File.Delete(RecoveryPath);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to write the restored ClientAppSettings.json; keeping the recovery file");
                App.Logger.WriteException(LOG_IDENT, ex);
                result.Status = PerGameFastFlagRestoreStatus.Failed;
                result.RestoredKeyCount = restored;
                result.ConflictKeyCount = conflicts;
                result.Message = ex.Message;
                return result;
            }

            TryReloadGlobalFastFlags(flagsPath);

            result.Status = conflicts > 0
                ? PerGameFastFlagRestoreStatus.RestoredWithConflicts
                : PerGameFastFlagRestoreStatus.Restored;
            result.RestoredKeyCount = restored;
            result.ConflictKeyCount = conflicts;
            result.Message = $"Restored global FastFlags after the per-game session for place {state.PlaceId} ({restored} keys restored, {conflicts} edits kept)";
            App.Logger.WriteLine(LOG_IDENT, result.Message);
            return result;
        }

        /// <summary>
        /// Keep App.FastFlags in sync with the file we just rewrote, so
        /// a later Save() in this process cannot resurrect the merged
        /// (or pre-restore) values. Unsaved edits are never discarded:
        /// when the in-memory set is dirty the caller owns reconciling
        /// it, and must not Save() while a session is active.
        /// </summary>
        /// <summary>
        /// Whether a recorded FlagsPath is one Tide itself writes:
        /// the shared ClientAppSettings.json, or
        /// Instances\&lt;id&gt;\Modifications\ClientSettings\ClientAppSettings.json
        /// for a usable instance id.
        /// </summary>
        private static bool IsUsableFlagsPath(string flagsPath)
        {
            try
            {
                string fullPath = Path.GetFullPath(flagsPath);

                if (String.Equals(fullPath, Path.GetFullPath(App.FastFlags.FileLocation), StringComparison.OrdinalIgnoreCase))
                    return true;

                return InstanceDirectoryForFlagsPath(fullPath) is not null;
            }
            catch
            {
                return false;
            }
        }

        private static string? InstanceDirectoryForFlagsPath(string flagsPath)
        {
            try
            {
                string fullPath = Path.GetFullPath(flagsPath);
                string instancesRoot = Path.GetFullPath(Paths.Instances)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;

                if (!fullPath.StartsWith(instancesRoot, StringComparison.OrdinalIgnoreCase))
                    return null;

                string[] segments = fullPath[instancesRoot.Length..]
                    .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                        StringSplitOptions.RemoveEmptyEntries);

                if (segments.Length != 4
                    || !InstanceManager.IsUsableInstanceId(segments[0])
                    || !String.Equals(segments[1], "Modifications", StringComparison.OrdinalIgnoreCase)
                    || !String.Equals(segments[2], "ClientSettings", StringComparison.OrdinalIgnoreCase)
                    || !String.Equals(segments[3], "ClientAppSettings.json", StringComparison.OrdinalIgnoreCase))
                    return null;

                return Path.Combine(Paths.Instances, segments[0]);
            }
            catch
            {
                return null;
            }
        }

        private static void TryReloadGlobalFastFlags(string flagsPath)
        {
            // App.FastFlags is the shared file only; rewriting an
            // instance's file must not reload (and potentially
            // discard the in-memory view of) the shared one
            if (!String.Equals(Path.GetFullPath(flagsPath), Path.GetFullPath(App.FastFlags.FileLocation), StringComparison.OrdinalIgnoreCase))
                return;

            try
            {
                if (App.FastFlags.Loaded && !App.FastFlags.Changed)
                    App.FastFlags.Load(false);
                else if (App.FastFlags.Loaded)
                    App.Logger.WriteLine(LOG_IDENT, "App.FastFlags has unsaved changes; not reloading it after rewriting ClientAppSettings.json");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to reload App.FastFlags after rewriting ClientAppSettings.json");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        #endregion

        #region Participants / liveness

        private static readonly DateTime CurrentProcessStartUtc = TryGetProcessStartUtc(Environment.ProcessId) ?? DateTime.UtcNow;

        private static RecoveryParticipant NewParticipant() => new()
        {
            ParticipantId = Guid.NewGuid().ToString("N"),
            TideProcessId = Environment.ProcessId,
            TideProcessStartUtc = CurrentProcessStartUtc,
            JoinedUtc = DateTime.UtcNow
        };

        private static bool IsParticipantAlive(RecoveryParticipant participant)
        {
            // once the client is known it is the process that matters;
            // before that, the Tide process that applied/adopted the
            // session stands in for a launch still in progress
            if (participant.ClientProcessId is int clientPid && clientPid > 0)
                return IsProcessAlive(clientPid, participant.ClientProcessStartUtc, "RobloxPlayer");

            return IsProcessAlive(participant.TideProcessId, participant.TideProcessStartUtc, null);
        }

        private static bool IsProcessAlive(int processId, DateTime? expectedStartUtc, string? expectedNamePrefix)
        {
            if (processId <= 0)
                return false;

            if (processId == Environment.ProcessId)
                return true;

            try
            {
                using var process = Process.GetProcessById(processId);

                if (process.HasExited)
                    return false;

                if (expectedStartUtc is DateTime expected)
                {
                    // pid reuse: a different start time is a different process
                    DateTime actual = process.StartTime.ToUniversalTime();
                    return Math.Abs((actual - expected).TotalSeconds) <= 2;
                }

                if (!String.IsNullOrEmpty(expectedNamePrefix))
                    return process.ProcessName.StartsWith(expectedNamePrefix, StringComparison.OrdinalIgnoreCase);

                return true;
            }
            catch (ArgumentException)
            {
                return false; // no such process
            }
            catch (InvalidOperationException)
            {
                return false; // exited between the checks
            }
            catch (Win32Exception)
            {
                return true; // exists but cannot be inspected; assume alive
            }
        }

        private static DateTime? TryGetProcessStartUtc(int processId)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                return process.StartTime.ToUniversalTime();
            }
            catch
            {
                return null;
            }
        }

        #endregion

        #region Store / recovery IO

        private static string KeyFor(long placeId) => placeId.ToString(CultureInfo.InvariantCulture);

        private static string SanitizeGameName(string? name)
        {
            if (String.IsNullOrWhiteSpace(name))
                return string.Empty;

            string cleaned = new(name.Where(c => !Char.IsControl(c)).ToArray());
            cleaned = cleaned.Trim();

            return cleaned.Length > MaxGameNameLength ? cleaned[..MaxGameNameLength] : cleaned;
        }

        private static bool FlagSetsEqual(IReadOnlyDictionary<string, string?> a, IReadOnlyDictionary<string, string?> b)
        {
            if (a.Count != b.Count)
                return false;

            foreach (var pair in a)
            {
                if (!b.TryGetValue(pair.Key, out string? other)
                    || !String.Equals(pair.Value, other, StringComparison.Ordinal))
                    return false;
            }

            return true;
        }

        private static InterProcessLock AcquireLockOrThrow()
        {
            EnsurePathsInitialized();

            var ipl = new InterProcessLock(LockName, TimeSpan.FromSeconds(10));

            if (!ipl.IsAcquired)
            {
                ipl.Dispose();
                throw new InvalidOperationException("Could not acquire the per-game FastFlags lock; another Tide process is using it");
            }

            return ipl;
        }

        private static void EnsurePathsInitialized()
        {
            if (!Paths.Initialized)
                throw new InvalidOperationException("Paths are not initialized yet; per-game FastFlag profiles are unavailable");
        }

        /// <summary>
        /// Load and sanitise the profile store. Caller holds the lock.
        /// A corrupt store is moved aside to a timestamped backup and an
        /// empty store returned; IO failures throw so callers never
        /// overwrite data they could not read.
        /// </summary>
        private static PerGameFastFlagStore LoadStoreCore()
        {
            if (!File.Exists(StorePath))
                return new PerGameFastFlagStore();

            var info = new FileInfo(StorePath);

            if (info.Length > MaxStoreFileBytes)
            {
                MoveCorruptStoreAside($"file is too large ({info.Length} bytes)");
                return new PerGameFastFlagStore();
            }

            string contents = Encoding.UTF8.GetString(File.ReadAllBytes(StorePath)).TrimStart('\uFEFF');

            PerGameFastFlagStore? store;

            try
            {
                store = JsonSerializer.Deserialize<PerGameFastFlagStore>(contents, ReadOptions);
            }
            catch (JsonException ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "The per-game FastFlag profile store is corrupt");
                App.Logger.WriteException(LOG_IDENT, ex);
                MoveCorruptStoreAside(ex.Message);
                return new PerGameFastFlagStore();
            }

            if (store is null)
            {
                MoveCorruptStoreAside("deserialization returned null");
                return new PerGameFastFlagStore();
            }

            if (store.Version > CurrentStoreVersion)
            {
                // written by a newer Tide; refusing is safer than
                // dropping fields this version does not understand
                throw new InvalidOperationException(
                    $"PerGameFastFlags.json has format version {store.Version}, newer than this Tide understands ({CurrentStoreVersion})");
            }

            store.Version = CurrentStoreVersion;
            SanitizeStore(store);
            return store;
        }

        private static void SanitizeStore(PerGameFastFlagStore store)
        {
            var clean = new Dictionary<string, PerGameFastFlagProfile>(StringComparer.Ordinal);
            int dropped = 0;

            foreach (var pair in store.Profiles)
            {
                if (pair.Value is null
                    || !Int64.TryParse(pair.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out long placeId)
                    || placeId <= 0)
                {
                    dropped++;
                    continue;
                }

                var profile = pair.Value;
                profile.PlaceId = placeId;
                profile.GameName = SanitizeGameName(profile.GameName);

                var flags = new Dictionary<string, string?>(StringComparer.Ordinal);

                foreach (var flag in profile.Flags.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    if (flags.Count >= MaxFlagsPerProfile)
                    {
                        dropped++;
                        continue;
                    }

                    var single = new Dictionary<string, string?> { { flag.Key, flag.Value } };

                    if (ValidateFlags(single).Count > 0)
                    {
                        dropped++;
                        continue;
                    }

                    flags[flag.Key] = CanonicalizeFlags(single)[flag.Key];
                }

                profile.Flags = flags;
                clean[KeyFor(placeId)] = profile;
            }

            if (clean.Count > MaxProfiles)
            {
                var kept = clean.Values
                    .OrderByDescending(x => x.UpdatedUtc)
                    .Take(MaxProfiles)
                    .ToList();

                dropped += clean.Count - kept.Count;
                clean = kept.ToDictionary(x => KeyFor(x.PlaceId), StringComparer.Ordinal);
            }

            if (dropped > 0)
                App.Logger.WriteLine(LOG_IDENT, $"Dropped {dropped} invalid entries while loading the per-game FastFlag profile store");

            store.Profiles = clean;
        }

        private static void MoveCorruptStoreAside(string reason)
        {
            string backupPath = StorePath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

            if (File.Exists(backupPath))
                backupPath += "-" + Guid.NewGuid().ToString("N")[..8];

            // move, not copy: the next load must not trip over the same
            // corrupt file (and spawn endless backups), and the original
            // bytes stay recoverable from the backup name
            File.Move(StorePath, backupPath);
            App.Logger.WriteLine(LOG_IDENT, $"Moved the unreadable per-game FastFlag profile store to {backupPath} ({reason})");
        }

        private static void SaveStoreCore(PerGameFastFlagStore store)
        {
            var ordered = new PerGameFastFlagStore
            {
                Version = CurrentStoreVersion,
                Profiles = store.Profiles.Values
                    .OrderBy(x => x.PlaceId)
                    .ToDictionary(x => KeyFor(x.PlaceId), x => x, StringComparer.Ordinal)
            };

            WriteFileAtomic(StorePath, JsonSerializer.Serialize(ordered, WriteOptions));
        }

        private static RecoveryState? LoadRecoveryCore(out bool corrupt)
        {
            corrupt = false;

            if (!File.Exists(RecoveryPath))
                return null;

            try
            {
                var info = new FileInfo(RecoveryPath);

                if (info.Length > MaxRecoveryFileBytes)
                    throw new InvalidDataException($"recovery file is too large ({info.Length} bytes)");

                string contents = Encoding.UTF8.GetString(File.ReadAllBytes(RecoveryPath)).TrimStart('\uFEFF');
                var state = JsonSerializer.Deserialize<RecoveryState>(contents, ReadOptions);

                if (state is null
                    || String.IsNullOrEmpty(state.SessionId)
                    || state.PlaceId <= 0
                    || state.Entries is null
                    || state.Participants is null
                    || state.ProfileFlags is null)
                {
                    throw new InvalidDataException("recovery file is missing required fields");
                }

                state.Entries.RemoveAll(x => x is null || String.IsNullOrEmpty(x.Key));
                state.Participants.RemoveAll(x => x is null || String.IsNullOrEmpty(x.ParticipantId));
                state.GameName = SanitizeGameName(state.GameName);
                state.FlagsPath ??= string.Empty;
                return state;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                App.Logger.WriteLine(LOG_IDENT, "The per-game FastFlag recovery file is corrupt; leaving it in place");
                App.Logger.WriteException(LOG_IDENT, ex);
                corrupt = true;
                return null;
            }
        }

        private static void SaveRecoveryCore(RecoveryState state) =>
            WriteFileAtomic(RecoveryPath, JsonSerializer.Serialize(state, WriteOptions));

        /// <summary>
        /// Read the global ClientAppSettings.json as a JsonObject so
        /// untouched keys (including non-string values from hand edits)
        /// survive an apply/restore byte-for-value. Throws on a corrupt
        /// or non-object file; a missing file is an empty object.
        /// </summary>
        private static JsonObject ReadGlobalFlagsObject(out bool existed) =>
            ReadGlobalFlagsObject(GlobalFlagsPath, out existed);

        private static JsonObject ReadGlobalFlagsObject(string flagsPath, out bool existed)
        {
            existed = File.Exists(flagsPath);

            if (!existed)
                return new JsonObject();

            var info = new FileInfo(flagsPath);

            if (info.Length > MaxGlobalFileBytes)
                throw new InvalidDataException($"ClientAppSettings.json is too large ({info.Length} bytes)");

            string contents = Encoding.UTF8.GetString(File.ReadAllBytes(flagsPath)).TrimStart('\uFEFF');

            if (String.IsNullOrWhiteSpace(contents))
                return new JsonObject();

            return JsonNode.Parse(contents) as JsonObject
                ?? throw new InvalidDataException("ClientAppSettings.json does not contain a JSON object");
        }

        /// <summary>
        /// Temp file in the same directory, flushed to disk, then
        /// replaced over the target: readers never see a torn file and
        /// a crash never truncates the previous contents.
        /// </summary>
        private static void WriteFileAtomic(string path, string contents)
        {
            string directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);

            string tempPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");

            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(contents);

                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(path))
                    File.Replace(tempPath, path, null);
                else
                    File.Move(tempPath, path);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // best effort cleanup only
                }
            }
        }

        #endregion

        #region Recovery file shape

        private sealed class RecoveryState
        {
            public int Version { get; set; } = 1;
            public string SessionId { get; set; } = string.Empty;
            public long PlaceId { get; set; }
            public string GameName { get; set; } = string.Empty;
            public DateTime CreatedUtc { get; set; }
            public bool OriginalFileExisted { get; set; }

            /// <summary>
            /// ClientAppSettings.json this snapshot belongs to (an
            /// instance's own file, or the shared one). Empty in
            /// recovery files written before instances existed, which
            /// always meant the shared file.
            /// </summary>
            public string FlagsPath { get; set; } = string.Empty;

            public Dictionary<string, string?> ProfileFlags { get; set; } = new();
            public List<RecoveryEntry> Entries { get; set; } = new();
            public List<RecoveryParticipant> Participants { get; set; } = new();
        }

        private sealed class RecoveryEntry
        {
            public string Key { get; set; } = string.Empty;

            /// <summary>Whether the key existed in the global file before apply.</summary>
            public bool ExistedBefore { get; set; }

            /// <summary>Raw JSON of the pre-apply value, so non-string globals restore exactly.</summary>
            public string? OriginalRawJson { get; set; }

            /// <summary>Value the profile applied; null means the key was removed.</summary>
            public string? AppliedValue { get; set; }
        }

        private sealed class RecoveryParticipant
        {
            public string ParticipantId { get; set; } = string.Empty;
            public int TideProcessId { get; set; }
            public DateTime? TideProcessStartUtc { get; set; }
            public int? ClientProcessId { get; set; }
            public DateTime? ClientProcessStartUtc { get; set; }
            public DateTime JoinedUtc { get; set; }
        }

        #endregion
    }
}
