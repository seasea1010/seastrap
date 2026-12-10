using System.Windows;

namespace Seastrap.Utility
{
    /// <summary>
    /// Launch-side extras for instances: account pinning, per-game
    /// instance auto-select, launch-argument presets, the
    /// pre-launch checklist, launch history, instance diffs,
    /// desktop shortcuts and bulk launching.
    ///
    /// State lives in InstanceLaunchStore.json / LaunchHistoryStore.json
    /// next to InstanceStore.json, reloaded from disk for every
    /// operation (settings window, bootstrapper and launch monitor
    /// processes can all be alive at once) and mutated only under
    /// a cross-process lock, mirroring InstanceManager.
    ///
    /// Nothing here ever handles a cookie or ticket directly:
    /// account pins are user ids, and actually launching as a
    /// pinned account goes through AccountManager.
    /// </summary>
    internal static class InstanceLaunchService
    {
        private const string LOG_IDENT = "InstanceLaunchService";

        public const int MaxPresets = 32;
        public const int MaxPlaceMappings = 256;
        public const int MaxHistoryEntries = 100;

        private static readonly object Lock = new();
        private static JsonManager<InstanceLaunchStore>? _store;
        private static JsonManager<LaunchHistoryStore>? _historyStore;

        private static JsonManager<InstanceLaunchStore> Store
        {
            get
            {
                _store ??= new JsonManager<InstanceLaunchStore>(nameof(InstanceLaunchStore))
                {
                    SuppressSaveFailureAlert = true
                };
                return _store;
            }
        }

        private static JsonManager<LaunchHistoryStore> HistoryStore
        {
            get
            {
                _historyStore ??= new JsonManager<LaunchHistoryStore>(nameof(LaunchHistoryStore))
                {
                    SuppressSaveFailureAlert = true
                };
                return _historyStore;
            }
        }

        // ------------------------------------------------ store plumbing

        /// <summary>
        /// Loads the extras store fresh. Returns null when the file
        /// exists but could not be read: callers that only read may
        /// treat that as "no extras", but a mutation must never
        /// save the empty guess back over the real store.
        /// </summary>
        private static InstanceLaunchStore? LoadStoreCore()
        {
            if (!Paths.Initialized)
                return new InstanceLaunchStore();

            try
            {
                Store.Load(alertFailure: false);

                if (Store.LoadFailed && !Store.RecoveredFromBackup)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Instance launch store could not be read; treating it as empty for reading only");
                    return null;
                }

                Sanitize(Store.Prop);
                return Store.Prop;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to load the instance launch store");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static void Sanitize(InstanceLaunchStore store)
        {
            // explicit JSON nulls override the property defaults:
            // without this, one null collection made every load
            // throw and every mutation fail for good
            store.Extras ??= new Dictionary<string, InstanceLaunchExtras>();
            store.Presets ??= new List<LaunchArgumentPreset>();
            store.PlaceInstanceMap ??= new Dictionary<string, string>();
            store.PlaceNames ??= new Dictionary<string, string>();
            // hand-edited/partial writes: drop entries that cannot
            // be real (unusable instance ids, duplicate preset ids,
            // non-numeric place ids) instead of acting on them
            foreach (string key in store.Extras.Keys
                .Where(k => !InstanceManager.IsUsableInstanceId(k) || store.Extras[k] is null)
                .ToList())
            {
                store.Extras.Remove(key);
            }

            var seenPresetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            store.Presets.RemoveAll(p => p is null
                || String.IsNullOrEmpty(p.Id)
                || !seenPresetIds.Add(p.Id));

            foreach (var preset in store.Presets)
            {
                preset.Name = InstanceManager.SanitizeName(preset.Name);
                if (!IsUsableChannel(preset.Channel))
                    preset.Channel = String.Empty;
                // -vng and -novng together are contradictory; the
                // explicit opt-out wins, matching the bootstrapper
                if (preset.Vng && preset.NoVng)
                    preset.Vng = false;
            }

            foreach (string key in store.PlaceInstanceMap.Keys
                .Where(k => !long.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out long placeId)
                    || placeId <= 0
                    || !InstanceManager.IsUsableInstanceId(store.PlaceInstanceMap[k]))
                .ToList())
            {
                store.PlaceInstanceMap.Remove(key);
                store.PlaceNames.Remove(key);
            }

            // caps on load, not just on mutation: a hand-edited or
            // synced store must not bloat memory or carry an
            // unbounded pin/preset/mapping set. Account pins are
            // user ids only; a negative id is not a pin.
            foreach (var extras in store.Extras.Values)
            {
                if (extras.PinnedAccountUserId < 0)
                    extras.PinnedAccountUserId = 0;
                if (extras.LaunchPresetId is null || extras.LaunchPresetId.Length > 64)
                    extras.LaunchPresetId = String.Empty;
            }

            if (store.Presets.Count > MaxPresets)
                store.Presets.RemoveRange(MaxPresets, store.Presets.Count - MaxPresets);

            foreach (var preset in store.Presets)
            {
                if (preset.Id.Length > 64)
                    preset.Id = preset.Id[..64];
            }

            if (store.PlaceInstanceMap.Count > MaxPlaceMappings)
            {
                foreach (string key in store.PlaceInstanceMap.Keys
                    .Skip(MaxPlaceMappings).ToList())
                {
                    store.PlaceInstanceMap.Remove(key);
                    store.PlaceNames.Remove(key);
                }
            }

            foreach (string key in store.PlaceNames.Keys.ToList())
            {
                if (!store.PlaceInstanceMap.ContainsKey(key))
                    store.PlaceNames.Remove(key);
                else
                    store.PlaceNames[key] = InstanceManager.SanitizeName(store.PlaceNames[key]);
            }
        }

        private static bool SaveStoreCore(InstanceLaunchStore store)
        {
            try
            {
                Store.Prop = store;
                Store.Save();
                return Store.LastSaveSucceeded;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to save the instance launch store");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        private static InterProcessLock? AcquireMutationLock()
        {
            try
            {
                var ipl = new InterProcessLock("InstanceLaunch", TimeSpan.FromSeconds(10));

                if (ipl.IsAcquired)
                    return ipl;

                ipl.Dispose();
                App.Logger.WriteLine(LOG_IDENT, "Could not acquire the instance launch store lock");
                return null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to acquire the instance launch store lock");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        /// <summary>Load-modify-save under both locks. The mutation returns false to abort without saving.</summary>
        private static bool Mutate(Func<InstanceLaunchStore, bool> mutation)
        {
            lock (Lock)
            using (var ipl = AcquireMutationLock())
            {
                if (ipl is null)
                    return false;

                var store = LoadStoreCore();

                if (store is null)
                    return false;

                if (!mutation(store))
                    return false;

                return SaveStoreCore(store);
            }
        }

        public static InstanceLaunchStore LoadSnapshot()
        {
            lock (Lock)
            {
                return LoadStoreCore() ?? new InstanceLaunchStore();
            }
        }

        public static InstanceLaunchExtras GetExtras(string instanceId)
        {
            var store = LoadSnapshot();

            return !String.IsNullOrEmpty(instanceId)
                && store.Extras.TryGetValue(instanceId, out var extras)
                ? extras
                : new InstanceLaunchExtras();
        }

        private static InstanceLaunchExtras ExtrasFor(InstanceLaunchStore store, string instanceId)
        {
            if (!store.Extras.TryGetValue(instanceId, out var extras) || extras is null)
            {
                extras = new InstanceLaunchExtras();
                store.Extras[instanceId] = extras;
            }

            return extras;
        }

        // ------------------------------------------------ account pinning (item 1)

        public static bool SetPinnedAccount(string instanceId, long userId)
        {
            if (!InstanceManager.IsUsableInstanceId(instanceId) || userId < 0)
                return false;

            // a pin names a registered account (user id only, never
            // a cookie); refuse ids Tide does not hold so a stale
            // or crafted value cannot silently bind the instance
            // to whatever account later registers with that id
            if (userId > 0
                && !App.Accounts.RegisteredAccounts.Any(x => x.UserId == userId))
            {
                App.Logger.WriteLine(LOG_IDENT,
                    "Refused to pin an instance to an account that is not registered");
                return false;
            }

            return Mutate(store =>
            {
                ExtrasFor(store, instanceId).PinnedAccountUserId = userId;
                return true;
            });
        }

        /// <summary>
        /// Switches the active account to the instance's pinned
        /// account when it has one and that account is still
        /// registered. Returns the account switched to (or already
        /// active), or null when there is no usable pin. This is
        /// the auto-switch half of account pinning: Tide-initiated
        /// launches additionally mint their ticket for the pinned
        /// account (see LaunchInstanceAsync), while a browser
        /// launch keeps the ticket the browser handed over and
        /// only the active-account marker moves.
        /// </summary>
        public static StoredAccount? ApplyPinnedAccount(string? instanceId)
        {
            if (String.IsNullOrEmpty(instanceId))
                return null;

            try
            {
                long userId = GetExtras(instanceId).PinnedAccountUserId;

                if (userId <= 0)
                    return null;

                var account = App.Accounts.RegisteredAccounts
                    .FirstOrDefault(x => x.UserId == userId);

                if (account is null)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Instance {instanceId} is pinned to account {userId}, which is no longer registered");
                    return null;
                }

                if (App.Accounts.ActiveAccount?.UserId != userId)
                {
                    App.Accounts.SetActiveAccount(userId);
                    App.Logger.WriteLine(LOG_IDENT, $"Switched the active account to {userId} for instance {instanceId}");
                }

                return account;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to apply the pinned account");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        // ------------------------------------------------ presets (item 8)

        /// <summary>Channel names become a -channel argument and part of deployment URLs.</summary>
        public static bool IsUsableChannel(string? channel)
        {
            if (String.IsNullOrEmpty(channel))
                return true;

            if (channel.Length > 64)
                return false;

            return channel.All(c => c is >= '0' and <= '9'
                or >= 'a' and <= 'z'
                or >= 'A' and <= 'Z'
                or '-' or '_');
        }

        public static LaunchArgumentPreset? CreatePreset(string name, string channel, bool force, bool vng, bool noVng, bool quiet)
        {
            string cleanName = InstanceManager.SanitizeName(name);
            string cleanChannel = (channel ?? String.Empty).Trim();

            if (String.IsNullOrEmpty(cleanName) || !IsUsableChannel(cleanChannel))
                return null;

            LaunchArgumentPreset? created = null;

            bool ok = Mutate(store =>
            {
                if (store.Presets.Count >= MaxPresets
                    || store.Presets.Any(p => String.Equals(p.Name, cleanName, StringComparison.OrdinalIgnoreCase)))
                    return false;

                created = new LaunchArgumentPreset
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = cleanName,
                    Channel = cleanChannel,
                    Force = force,
                    Vng = vng && !noVng,
                    NoVng = noVng,
                    Quiet = quiet
                };

                store.Presets.Add(created);
                return true;
            });

            return ok ? created : null;
        }

        public static bool DeletePreset(string presetId)
        {
            return Mutate(store =>
            {
                if (store.Presets.RemoveAll(p => String.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase)) == 0)
                    return false;

                // unassign everywhere so no instance points at a gone preset
                foreach (var extras in store.Extras.Values)
                {
                    if (String.Equals(extras.LaunchPresetId, presetId, StringComparison.OrdinalIgnoreCase))
                        extras.LaunchPresetId = String.Empty;
                }

                return true;
            });
        }

        public static bool AssignPreset(string instanceId, string presetId)
        {
            if (!InstanceManager.IsUsableInstanceId(instanceId))
                return false;

            return Mutate(store =>
            {
                if (!String.IsNullOrEmpty(presetId)
                    && !store.Presets.Any(p => String.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase)))
                    return false;

                ExtrasFor(store, instanceId).LaunchPresetId = presetId ?? String.Empty;
                return true;
            });
        }

        public static LaunchArgumentPreset? GetAssignedPreset(string? instanceId)
        {
            if (String.IsNullOrEmpty(instanceId))
                return null;

            var store = LoadSnapshot();
            string presetId = store.Extras.TryGetValue(instanceId, out var extras)
                ? extras.LaunchPresetId
                : String.Empty;

            return String.IsNullOrEmpty(presetId)
                ? null
                : store.Presets.FirstOrDefault(p => String.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Human-readable one-line summary of a preset's flags, e.g. "-channel zcanary -novng".</summary>
        public static string DescribePreset(LaunchArgumentPreset preset)
        {
            var parts = new List<string>();

            if (!String.IsNullOrEmpty(preset.Channel))
                parts.Add($"-channel {preset.Channel}");
            if (preset.Force)
                parts.Add("-force");
            if (preset.Vng)
                parts.Add("-vng");
            if (preset.NoVng)
                parts.Add("-novng");
            if (preset.Quiet)
                parts.Add("-quiet");

            return parts.Count == 0
                ? Strings.Menu_Manager_Launch_PresetNoFlags
                : String.Join(" ", parts);
        }

        /// <summary>
        /// Applies a preset to this process's launch flags. Flags
        /// already present on the command line win: a preset fills
        /// in what the launch did not specify, never overrides it.
        /// </summary>
        private static void ApplyPresetToLaunchFlags(LaunchArgumentPreset preset)
        {
            var flags = App.LaunchSettings;

            if (!String.IsNullOrEmpty(preset.Channel) && !flags.ChannelFlag.Active)
            {
                flags.ChannelFlag.Active = true;
                flags.ChannelFlag.Data = preset.Channel;
            }

            if (preset.Force)
                flags.ForceFlag.Active = true;

            if (preset.NoVng && !flags.VngFlag.Active)
                flags.NoVngFlag.Active = true;

            if (preset.Vng && !flags.NoVngFlag.Active)
                flags.VngFlag.Active = true;

            if (preset.Quiet)
                flags.QuietFlag.Active = true;

            App.Logger.WriteLine(LOG_IDENT, $"Applied launch preset '{preset.Name}' ({DescribePreset(preset)})");
        }

        // ------------------------------------------------ per-game auto-select (item 5)

        public static bool SetPlaceMapping(long placeId, string instanceId, string? gameName)
        {
            if (placeId <= 0 || !InstanceManager.IsUsableInstanceId(instanceId))
                return false;

            return Mutate(store =>
            {
                string key = placeId.ToString(CultureInfo.InvariantCulture);

                if (!store.PlaceInstanceMap.ContainsKey(key)
                    && store.PlaceInstanceMap.Count >= MaxPlaceMappings)
                    return false;

                store.PlaceInstanceMap[key] = instanceId;

                string cleanName = InstanceManager.SanitizeName(gameName);
                if (String.IsNullOrEmpty(cleanName))
                    store.PlaceNames.Remove(key);
                else
                    store.PlaceNames[key] = cleanName;

                return true;
            });
        }

        public static bool RemovePlaceMapping(long placeId)
        {
            return Mutate(store =>
            {
                string key = placeId.ToString(CultureInfo.InvariantCulture);
                store.PlaceNames.Remove(key);
                return store.PlaceInstanceMap.Remove(key);
            });
        }

        public static string? GetMappedInstanceId(long placeId)
        {
            if (placeId <= 0)
                return null;

            var store = LoadSnapshot();
            string key = placeId.ToString(CultureInfo.InvariantCulture);

            return store.PlaceInstanceMap.TryGetValue(key, out string? instanceId)
                ? instanceId
                : null;
        }

        // ------------------------------------------------ misc extras

        public static bool SetAutoRestart(string instanceId, bool enabled)
        {
            if (!InstanceManager.IsUsableInstanceId(instanceId))
                return false;

            return Mutate(store =>
            {
                ExtrasFor(store, instanceId).AutoRestartOnCrash = enabled;
                return true;
            });
        }

        public static bool SetPreLaunchChecklistEnabled(bool enabled)
            => Mutate(store =>
            {
                store.PreLaunchChecklistEnabled = enabled;
                return true;
            });

        /// <summary>
        /// Copies extras to a duplicated instance. The account pin
        /// and preset carry over (the copy is the same environment);
        /// per-game mappings do not -- a place auto-selects exactly
        /// one instance, and silently moving it would surprise.
        /// </summary>
        public static void CopyExtras(string sourceId, string destinationId)
        {
            if (!InstanceManager.IsUsableInstanceId(sourceId)
                || !InstanceManager.IsUsableInstanceId(destinationId))
                return;

            Mutate(store =>
            {
                if (!store.Extras.TryGetValue(sourceId, out var source) || source is null)
                    return true; // nothing to copy; not a failure

                store.Extras[destinationId] = new InstanceLaunchExtras
                {
                    PinnedAccountUserId = source.PinnedAccountUserId,
                    LaunchPresetId = source.LaunchPresetId,
                    AutoRestartOnCrash = source.AutoRestartOnCrash
                };
                return true;
            });
        }

        /// <summary>Removes a deleted instance's extras and any mappings pointing at it.</summary>
        public static void RemoveInstanceData(string instanceId)
        {
            Mutate(store =>
            {
                bool changed = store.Extras.Remove(instanceId);

                foreach (string key in store.PlaceInstanceMap
                    .Where(kv => String.Equals(kv.Value, instanceId, StringComparison.OrdinalIgnoreCase))
                    .Select(kv => kv.Key)
                    .ToList())
                {
                    store.PlaceInstanceMap.Remove(key);
                    store.PlaceNames.Remove(key);
                    changed = true;
                }

                return changed;
            });
        }

        // ------------------------------------------------ launch preparation hook

        /// <summary>
        /// Extracts the place id from a launch URI, decoding a
        /// bounded number of times (roblox-player URIs carry it
        /// URL-encoded inside placelauncherurl). The URI itself is
        /// never logged: it can carry tickets and access codes.
        /// </summary>
        public static long ParseLaunchPlaceId(string? launchArgs)
        {
            string text = launchArgs ?? String.Empty;

            for (int i = 0; i < 3; i++)
            {
                var match = Regex.Match(text, @"placeId\s*=\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

                if (match.Success && long.TryParse(match.Groups[1].Value, out long placeId) && placeId > 0)
                    return placeId;

                string decoded;

                try
                {
                    decoded = Uri.UnescapeDataString(text);
                }
                catch (Exception)
                {
                    break;
                }

                if (decoded == text)
                    break;

                text = decoded;
            }

            return 0;
        }

        /// <summary>
        /// Runs in LaunchHandler just before the bootstrapper is
        /// created for a Player launch. Order matters:
        /// 1. per-game auto-select (only when the launch did not
        ///    name an instance itself -- an explicit -instance,
        ///    including "-instance default", always wins),
        /// 2. the resolved instance's preset fills in unset flags,
        /// 3. the pinned account becomes the active account,
        /// 4. the optional pre-launch checklist asks the user.
        /// Returns false only when the user declines the checklist.
        /// Every step is best-effort: a failure here must never
        /// block a launch the user asked for.
        /// </summary>
        public static bool PreparePlayerLaunch()
        {
            try
            {
                long placeId = ParseLaunchPlaceId(App.LaunchSettings.RobloxLaunchArgs);

                if (!App.LaunchSettings.InstanceFlag.Active && placeId > 0)
                {
                    string? mappedId = GetMappedInstanceId(placeId);

                    if (!String.IsNullOrEmpty(mappedId)
                        && InstanceManager.LoadAll().Any(x => String.Equals(x.Id, mappedId, StringComparison.OrdinalIgnoreCase)))
                    {
                        // setting the flag (instead of the persisted
                        // selection) scopes the choice to this launch
                        App.LaunchSettings.InstanceFlag.Active = true;
                        App.LaunchSettings.InstanceFlag.Data = mappedId;
                        App.Logger.WriteLine(LOG_IDENT, $"Auto-selected instance {mappedId} for place {placeId}");
                    }
                }

                var instance = InstanceManager.ResolveActiveInstance();

                if (instance is not null)
                {
                    var preset = GetAssignedPreset(instance.Id);
                    if (preset is not null)
                        ApplyPresetToLaunchFlags(preset);

                    ApplyPinnedAccount(instance.Id);
                }

                if (LoadSnapshot().PreLaunchChecklistEnabled
                    && !App.LaunchSettings.QuietFlag.Active
                    && !App.LaunchSettings.NoLaunchFlag.Active)
                {
                    string checklist = BuildChecklist(instance, placeId);
                    var result = Frontend.ShowMessageBox(
                        checklist,
                        MessageBoxImage.Question,
                        MessageBoxButton.YesNo,
                        MessageBoxResult.Yes);

                    if (result != MessageBoxResult.Yes)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Launch cancelled at the pre-launch checklist");
                        return false;
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Launch preparation failed; continuing with the launch");
                App.Logger.WriteException(LOG_IDENT, ex);
                return true;
            }
        }

        // ------------------------------------------------ checklist (item 4)

        /// <summary>
        /// The pre-launch summary: instance, version pin, mod file
        /// count, FastFlag count, account and preset. Counts are
        /// of the files/flags that will actually be applied (the
        /// instance's own Modifications folder, or the shared one
        /// for the default install).
        /// </summary>
        public static string BuildChecklist(RobloxInstance? instance, long placeId = 0)
        {
            string instanceName = instance?.Name ?? Strings.Menu_Manager_Instance_DefaultName_Entry;
            string pin = InstanceManager.GetActivePin(instance);
            string modsRoot = instance is null
                ? Paths.Modifications
                : InstanceManager.ModificationsDirectory(instance);
            string fastFlagsPath = instance is null
                ? App.FastFlags.FileLocation
                : InstanceManager.FastFlagsPath(instance);

            int modFiles = CountModFiles(modsRoot);
            int flagCount = ReadFastFlags(fastFlagsPath).Count;

            string accountText = Strings.Menu_Manager_Launch_ChecklistAccountNone;

            try
            {
                var pinned = instance is null ? null : ApplyPinnedAccountPreview(instance.Id);
                var account = pinned ?? App.Accounts.ActiveAccount;

                if (account is not null)
                {
                    string display = !String.IsNullOrEmpty(account.DisplayName)
                        ? account.DisplayName
                        : account.Username;

                    accountText = pinned is not null
                        ? String.Format(Strings.Menu_Manager_Launch_ChecklistAccountPinned, display, account.Username)
                        : String.Format(Strings.Menu_Manager_Launch_ChecklistAccountActive, display, account.Username);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not read the account for the checklist");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            var preset = instance is null ? null : GetAssignedPreset(instance.Id);

            var lines = new List<string>
            {
                Strings.Menu_Manager_Launch_ChecklistTitle,
                String.Format(Strings.Menu_Manager_Launch_ChecklistInstance, instanceName),
                String.IsNullOrEmpty(pin)
                    ? Strings.Menu_Manager_Launch_ChecklistPinLatest
                    : String.Format(Strings.Menu_Manager_Launch_ChecklistPin, pin),
                String.Format(Strings.Menu_Manager_Launch_ChecklistMods, modFiles),
                String.Format(Strings.Menu_Manager_Launch_ChecklistFastFlags, flagCount),
                accountText,
                preset is null
                    ? Strings.Menu_Manager_Launch_ChecklistPresetNone
                    : String.Format(Strings.Menu_Manager_Launch_ChecklistPreset, preset.Name, DescribePreset(preset))
            };

            if (placeId > 0)
                lines.Add(String.Format(Strings.Menu_Manager_Launch_ChecklistPlace, placeId));

            lines.Add(String.Empty);
            lines.Add(Strings.Menu_Manager_Launch_ChecklistConfirm);

            return String.Join(Environment.NewLine, lines);
        }

        /// <summary>The pinned account if usable, without switching anything (checklist preview).</summary>
        private static StoredAccount? ApplyPinnedAccountPreview(string instanceId)
        {
            long userId = GetExtras(instanceId).PinnedAccountUserId;

            return userId <= 0
                ? null
                : App.Accounts.RegisteredAccounts.FirstOrDefault(x => x.UserId == userId);
        }

        internal static int CountModFiles(string modsRoot)
        {
            try
            {
                if (!Directory.Exists(modsRoot))
                    return 0;

                // the FastFlags file lives inside Modifications but
                // is reported on its own checklist line
                string fastFlagsRelative = Path.Combine("ClientSettings", "ClientAppSettings.json");

                return Directory.EnumerateFiles(modsRoot, "*", SearchOption.AllDirectories)
                    .Count(f => !String.Equals(
                        Path.GetRelativePath(modsRoot, f),
                        fastFlagsRelative,
                        StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not count mod files");
                App.Logger.WriteException(LOG_IDENT, ex);
                return 0;
            }
        }

        /// <summary>
        /// Reads a ClientAppSettings.json into name/value text.
        /// Values are rendered as their JSON text so numbers and
        /// booleans diff the same way they are stored. A missing
        /// or unreadable file reads as no flags.
        /// </summary>
        internal static Dictionary<string, string> ReadFastFlags(string path)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);

            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024)
                    return result;

                using var document = JsonDocument.Parse(File.ReadAllText(path));

                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return result;

                foreach (var property in document.RootElement.EnumerateObject())
                {
                    result[property.Name] = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString() ?? String.Empty
                        : property.Value.GetRawText();
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not read FastFlags for the checklist/diff");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return result;
        }

        // ------------------------------------------------ diff (item 3)

        /// <summary>
        /// Text diff between two environments (either may be the
        /// default install when null): version pin, mod files
        /// (only-in-one / size differs) and FastFlag keys
        /// (added / removed / changed). Long lists are capped with
        /// an honest "and N more" line.
        /// </summary>
        public static string BuildDiff(RobloxInstance? a, RobloxInstance? b)
        {
            const int maxListed = 50;

            string nameA = a?.Name ?? Strings.Menu_Manager_Instance_DefaultName_Entry;
            string nameB = b?.Name ?? Strings.Menu_Manager_Instance_DefaultName_Entry;
            string pinA = InstanceManager.GetActivePin(a);
            string pinB = InstanceManager.GetActivePin(b);
            string modsA = a is null ? Paths.Modifications : InstanceManager.ModificationsDirectory(a);
            string modsB = b is null ? Paths.Modifications : InstanceManager.ModificationsDirectory(b);
            string flagsPathA = a is null ? App.FastFlags.FileLocation : InstanceManager.FastFlagsPath(a);
            string flagsPathB = b is null ? App.FastFlags.FileLocation : InstanceManager.FastFlagsPath(b);

            var lines = new List<string>
            {
                String.Format(Strings.Menu_Manager_Launch_DiffHeader, nameA, nameB),
                String.Empty,
                String.Format(
                    Strings.Menu_Manager_Launch_DiffPin,
                    String.IsNullOrEmpty(pinA) ? Strings.Menu_Manager_Instance_FollowsLatest : pinA,
                    String.IsNullOrEmpty(pinB) ? Strings.Menu_Manager_Instance_FollowsLatest : pinB)
            };

            var filesA = ListModFiles(modsA);
            var filesB = ListModFiles(modsB);

            var onlyA = filesA.Keys.Except(filesB.Keys, StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            var onlyB = filesB.Keys.Except(filesA.Keys, StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            var sizeDiffers = filesA.Keys.Intersect(filesB.Keys, StringComparer.OrdinalIgnoreCase)
                .Where(k => filesA[k] != filesB[k])
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            int sameFiles = filesA.Keys.Intersect(filesB.Keys, StringComparer.OrdinalIgnoreCase).Count() - sizeDiffers.Count;

            lines.Add(String.Empty);
            lines.Add(String.Format(Strings.Menu_Manager_Launch_DiffModsHeader, filesA.Count, filesB.Count, sameFiles));
            AddCapped(lines, onlyA, f => String.Format(Strings.Menu_Manager_Launch_DiffOnlyIn, nameA, f), maxListed);
            AddCapped(lines, onlyB, f => String.Format(Strings.Menu_Manager_Launch_DiffOnlyIn, nameB, f), maxListed);
            AddCapped(lines, sizeDiffers,
                f => String.Format(Strings.Menu_Manager_Launch_DiffSizeDiffers, f, filesA[f], filesB[f]),
                maxListed);

            var flagsA = ReadFastFlags(flagsPathA);
            var flagsB = ReadFastFlags(flagsPathB);

            var flagsOnlyA = flagsA.Keys.Except(flagsB.Keys, StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal).ToList();
            var flagsOnlyB = flagsB.Keys.Except(flagsA.Keys, StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal).ToList();
            var flagsChanged = flagsA.Keys.Intersect(flagsB.Keys, StringComparer.Ordinal)
                .Where(k => !String.Equals(flagsA[k], flagsB[k], StringComparison.Ordinal))
                .OrderBy(x => x, StringComparer.Ordinal).ToList();

            lines.Add(String.Empty);
            lines.Add(String.Format(Strings.Menu_Manager_Launch_DiffFlagsHeader, flagsA.Count, flagsB.Count));
            // flag values are shown for comparison, except ones
            // whose key looks like it carries a credential
            string Shown(string key, string value) =>
                key.Contains("cookie", StringComparison.OrdinalIgnoreCase)
                || key.Contains("password", StringComparison.OrdinalIgnoreCase)
                || key.Contains("secret", StringComparison.OrdinalIgnoreCase)
                || key.Contains("token", StringComparison.OrdinalIgnoreCase)
                || key.Contains("credential", StringComparison.OrdinalIgnoreCase)
                || key.Contains("auth", StringComparison.OrdinalIgnoreCase)
                    ? "•••"
                    : value.Length > 120 ? value[..117] + "..." : value;

            AddCapped(lines, flagsOnlyA,
                k => String.Format(Strings.Menu_Manager_Launch_DiffFlagOnlyIn, nameA, k, Shown(k, flagsA[k])), maxListed);
            AddCapped(lines, flagsOnlyB,
                k => String.Format(Strings.Menu_Manager_Launch_DiffFlagOnlyIn, nameB, k, Shown(k, flagsB[k])), maxListed);
            AddCapped(lines, flagsChanged,
                k => String.Format(Strings.Menu_Manager_Launch_DiffFlagChanged, k, Shown(k, flagsA[k]), Shown(k, flagsB[k])), maxListed);

            if (onlyA.Count == 0 && onlyB.Count == 0 && sizeDiffers.Count == 0
                && flagsOnlyA.Count == 0 && flagsOnlyB.Count == 0 && flagsChanged.Count == 0
                && String.Equals(pinA, pinB, StringComparison.OrdinalIgnoreCase))
            {
                lines.Add(String.Empty);
                lines.Add(Strings.Menu_Manager_Launch_DiffIdentical);
            }

            return String.Join(Environment.NewLine, lines);
        }

        private static void AddCapped(List<string> lines, List<string> items, Func<string, string> format, int maxListed)
        {
            foreach (string item in items.Take(maxListed))
                lines.Add(format(item));

            if (items.Count > maxListed)
                lines.Add(String.Format(Strings.Menu_Manager_Launch_DiffMore, items.Count - maxListed));
        }

        /// <summary>Relative path (forward slashes) to size, for every mod file except the FastFlags file.</summary>
        internal static Dictionary<string, long> ListModFiles(string modsRoot)
        {
            var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            string fastFlagsRelative = Path.Combine("ClientSettings", "ClientAppSettings.json");

            try
            {
                if (!Directory.Exists(modsRoot))
                    return result;

                foreach (string file in Directory.EnumerateFiles(modsRoot, "*", SearchOption.AllDirectories))
                {
                    string relative = Path.GetRelativePath(modsRoot, file);

                    if (String.Equals(relative, fastFlagsRelative, StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        result[relative.Replace('\\', '/')] = new FileInfo(file).Length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // a file that vanished mid-scan is simply not listed
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not list mod files for the diff");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return result;
        }

        // ------------------------------------------------ launching (items 1, 9, 10)

        /// <summary>
        /// Launches one instance from Tide itself. With a usable
        /// pinned account the launch mints that account's ticket
        /// (and makes it the active account); without one it is a
        /// plain player launch scoped to the instance, relying on
        /// the client's own session like GameLauncher does.
        /// </summary>
        public static async Task LaunchInstanceAsync(RobloxInstance instance)
        {
            var account = ApplyPinnedAccount(instance.Id);

            if (account is not null)
            {
                await App.Accounts.LaunchAccountAsync(account, instance.Id);
                return;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = Paths.Process,
                UseShellExecute = false
            };

            startInfo.ArgumentList.Add("-player");
            startInfo.ArgumentList.Add("-instance");
            startInfo.ArgumentList.Add(instance.Id);

            using var launched = Process.Start(startInfo);

            if (launched is null)
                throw new InvalidOperationException($"The launch process for instance {instance.Id} did not start.");

            App.Logger.WriteLine(LOG_IDENT, $"Launched instance {instance.Id} ({instance.Name})");
        }

        /// <summary>
        /// Launches several instances one after another with a gap
        /// between them, so each bootstrapper can claim its
        /// multi-instance mutexes before the next starts. Returns
        /// how many launches were started; failures are counted
        /// separately instead of aborting the rest.
        /// </summary>
        public static async Task<(int Started, int Failed)> LaunchInstancesAsync(IReadOnlyList<RobloxInstance> instances)
        {
            int started = 0;
            int failed = 0;

            for (int i = 0; i < instances.Count; i++)
            {
                try
                {
                    await LaunchInstanceAsync(instances[i]);
                    started++;
                }
                catch (Exception ex)
                {
                    failed++;
                    App.Logger.WriteLine(LOG_IDENT, $"Bulk launch of instance {instances[i].Id} failed");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }

                if (i < instances.Count - 1)
                    await Task.Delay(TimeSpan.FromSeconds(3));
            }

            return (started, failed);
        }

        /// <summary>
        /// Creates (or overwrites) a desktop shortcut that launches
        /// this instance: Tide with "-player -instance &lt;id&gt;".
        /// The id is baked in, so renaming the instance or changing
        /// the selection does not retarget the shortcut; deleting
        /// the instance makes it fall back to the saved selection,
        /// like game shortcuts. Returns the shortcut path.
        /// </summary>
        public static string CreateInstanceShortcut(RobloxInstance instance)
        {
            // the id is baked into the shortcut argument string;
            // only the plain id shape Tide creates may go there
            if (!InstanceManager.IsUsableInstanceId(instance.Id))
                throw new InvalidOperationException("Instance id is not usable in a shortcut.");

            string fileName = SanitizeShortcutFileName(instance.Name);
            string path = Path.Combine(Paths.Desktop, fileName + ".lnk");

            string target = Paths.Initialized && !String.IsNullOrEmpty(Paths.Application) && File.Exists(Paths.Application)
                ? Paths.Application
                : Paths.DistributablePath;

            // ShellLink writes a fresh file; remove an existing
            // shortcut of the same name first so re-creating one
            // after a rename/pin change updates it in place
            if (File.Exists(path))
                File.Delete(path);

            ShellLink.Shortcut.CreateShortcut(
                target,
                $"-player -instance {instance.Id}",
                target,
                0).WriteToFile(path);

            App.Logger.WriteLine(LOG_IDENT, $"Created desktop shortcut for instance {instance.Id}");
            return path;
        }

        private static string SanitizeShortcutFileName(string name)
        {
            string cleaned = String.Join(" ", (name ?? String.Empty)
                .Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.', ' ');

            string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

            if (cleaned.Length > 100)
                cleaned = cleaned[..100].TrimEnd('.', ' ');

            if (String.IsNullOrWhiteSpace(cleaned) || reserved.Contains(cleaned, StringComparer.OrdinalIgnoreCase)
                || reserved.Contains(Path.GetFileNameWithoutExtension(cleaned), StringComparer.OrdinalIgnoreCase))
                cleaned = Strings.Menu_Manager_Instance_DefaultName_Entry;

            return String.Format(Strings.Menu_Manager_Launch_ShortcutFileName, cleaned);
        }

        // ------------------------------------------------ history (items 6, 7)

        private static LaunchHistoryStore? LoadHistoryCore()
        {
            if (!Paths.Initialized)
                return new LaunchHistoryStore();

            try
            {
                HistoryStore.Load(alertFailure: false);

                if (HistoryStore.LoadFailed && !HistoryStore.RecoveredFromBackup)
                    return null;

                HistoryStore.Prop.Entries ??= new List<LaunchHistoryEntry>();

                HistoryStore.Prop.Entries.RemoveAll(e => e is null || String.IsNullOrEmpty(e.Id)
                    || e.Id.Length > 64 || e.PlaceId < 0);

                if (HistoryStore.Prop.Entries.Count > MaxHistoryEntries)
                    HistoryStore.Prop.Entries.RemoveRange(0,
                        HistoryStore.Prop.Entries.Count - MaxHistoryEntries);

                foreach (var entry in HistoryStore.Prop.Entries)
                {
                    entry.InstanceName = InstanceManager.SanitizeName(entry.InstanceName);
                    entry.InstanceId ??= String.Empty;
                    entry.Outcome ??= String.Empty;
                    if (entry.Outcome.Length > 32)
                        entry.Outcome = entry.Outcome[..32];
                }

                return HistoryStore.Prop;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to load the launch history");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static bool MutateHistory(Func<LaunchHistoryStore, bool> mutation)
        {
            lock (Lock)
            using (var ipl = AcquireMutationLock())
            {
                if (ipl is null)
                    return false;

                var store = LoadHistoryCore();

                if (store is null || !mutation(store))
                    return false;

                if (store.Entries.Count > MaxHistoryEntries)
                    store.Entries.RemoveRange(0, store.Entries.Count - MaxHistoryEntries);

                try
                {
                    HistoryStore.Prop = store;
                    HistoryStore.Save();
                    return HistoryStore.LastSaveSucceeded;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to save the launch history");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return false;
                }
            }
        }

        public static bool AddHistoryEntry(LaunchHistoryEntry entry)
            => MutateHistory(store =>
            {
                store.Entries.Add(entry);
                return true;
            });

        public static bool UpdateHistoryEntry(string id, Action<LaunchHistoryEntry> update)
            => MutateHistory(store =>
            {
                var entry = store.Entries.FirstOrDefault(e => String.Equals(e.Id, id, StringComparison.Ordinal));

                if (entry is null)
                    return false;

                update(entry);
                return true;
            });

        public static List<LaunchHistoryEntry> LoadHistory()
        {
            lock (Lock)
            {
                return LoadHistoryCore()?.Entries.ToList() ?? new List<LaunchHistoryEntry>();
            }
        }

        public static bool ClearHistory()
            => MutateHistory(store =>
            {
                store.Entries.Clear();
                return true;
            });

        /// <summary>Auto-restarts already used for this instance/place inside the window (loop guard).</summary>
        public static int CountRecentRestarts(string instanceId, long placeId, TimeSpan window)
        {
            DateTime cutoff = DateTime.UtcNow - window;

            return LoadHistory().Count(e => e.Restarted
                && e.StartedUtc >= cutoff
                && String.Equals(e.InstanceId, instanceId ?? String.Empty, StringComparison.OrdinalIgnoreCase)
                && e.PlaceId == placeId);
        }
    }
}
