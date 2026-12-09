namespace Seastrap.Utility
{
    /// <summary>
    /// Named Roblox Player instances (Prism Launcher style). Each
    /// instance pins its own version (or follows latest) and keeps its
    /// own Modifications folder (mods + FastFlags) under
    /// Instances\&lt;id&gt;\Modifications. Version folders stay in the
    /// shared Versions pool; accounts, Tide settings, classic clients
    /// and VNG are shared and unaffected.
    ///
    /// The store is InstanceStore.json in the Tide base folder. Every
    /// operation reloads from disk first: the settings window, a
    /// bootstrapper process and a watcher can all be alive at once, and
    /// acting on a stale copy could resurrect a deleted instance or
    /// drop a pin another process just set.
    /// </summary>
    internal static class InstanceManager
    {
        private const string LOG_IDENT = "InstanceManager";

        public const int MaxInstances = 64;
        public const int MaxNameLength = 64;

        private static readonly object Lock = new();
        private static JsonManager<InstanceStore>? _store;

        private static JsonManager<InstanceStore> Store
        {
            get
            {
                _store ??= new JsonManager<InstanceStore>(nameof(InstanceStore))
                {
                    SuppressSaveFailureAlert = true
                };
                return _store;
            }
        }

        /// <summary>
        /// Whether a string is usable as a version GUID everywhere Tide
        /// turns one into a directory name: plain name, no separators,
        /// no traversal. Same rule the bootstrapper applies to launch
        /// arguments and deployment responses.
        /// </summary>
        public static bool IsUsableVersionGuid(string? value)
        {
            // real GUIDs are "version-" plus a hex hash (16 chars in
            // practice). Anything else -- "version-" alone, dots,
            // underscores, non-hex text a user pasted by mistake --
            // must never become a pin or a directory name: it would
            // pin the install to a version that can never deploy.
            if (String.IsNullOrEmpty(value) || value.Length > 40)
                return false;

            if (!value.StartsWith("version-", StringComparison.OrdinalIgnoreCase))
                return false;

            string suffix = value["version-".Length..];

            if (suffix.Length < 8 || suffix.Length > 32)
                return false;

            foreach (char c in suffix)
            {
                bool isHex = c is >= '0' and <= '9'
                    or >= 'a' and <= 'f'
                    or >= 'A' and <= 'F';

                if (!isHex)
                    return false;
            }

            return true;
        }

        public static bool IsUsableInstanceId(string? value)
        {
            if (String.IsNullOrEmpty(value) || value.Length > 64)
                return false;

            // ids become folder names and -instance arguments.
            // Created ids are GUIDs ("N" format); anything else only
            // arrives via a hand-edited store. ASCII only: a Unicode
            // id can collide with another after filesystem
            // normalisation/case folding, and reserved device names
            // (CON, AUX, COM1, ...) cannot be folders at all.
            foreach (char c in value)
            {
                bool usable = c is >= '0' and <= '9'
                    or >= 'a' and <= 'z'
                    or >= 'A' and <= 'Z'
                    or '-' or '_';

                if (!usable)
                    return false;
            }

            string upper = value.ToUpperInvariant();

            if (upper is "CON" or "PRN" or "AUX" or "NUL")
                return false;

            if (upper.Length == 4
                && (upper.StartsWith("COM", StringComparison.Ordinal)
                    || upper.StartsWith("LPT", StringComparison.Ordinal))
                && upper[3] is >= '1' and <= '9')
                return false;

            return true;
        }

        /// <summary>
        /// Whether a sanitized name may be given to an instance:
        /// names are an -instance lookup key alongside ids, so a
        /// name must not duplicate another name, shadow another
        /// instance's id, or be "default" (which forces the
        /// default install and would make the instance unreachable
        /// by name).
        /// </summary>
        private static bool IsNameAvailable(List<RobloxInstance> instances, string cleanName, RobloxInstance? exclude = null)
        {
            if (String.IsNullOrEmpty(cleanName)
                || String.Equals(cleanName, "default", StringComparison.OrdinalIgnoreCase))
                return false;

            return !instances.Any(x => x != exclude
                && (String.Equals(x.Name, cleanName, StringComparison.OrdinalIgnoreCase)
                    || String.Equals(x.Id, cleanName, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>
        /// Loads the store fresh from disk and returns sanitized
        /// instances (usable unique ids, non-empty names, usable pins).
        /// A corrupt store yields an empty list rather than throwing:
        /// instances are an overlay, never a launch blocker.
        /// </summary>
        public static List<RobloxInstance> LoadAll()
        {
            lock (Lock)
            {
                return LoadAllCore(out _);
            }
        }

        /// <summary>
        /// Cross-process lock for load-modify-save mutations. The
        /// in-process lock alone cannot stop the settings window and
        /// a bootstrapper process from loading the same store,
        /// mutating different copies, and the later save silently
        /// dropping the earlier one's change (a created instance, a
        /// pin). Returns null when the lock could not be taken in
        /// time; callers must then fail visibly instead of writing.
        /// </summary>
        private static InterProcessLock? AcquireMutationLock(TimeSpan timeout)
        {
            try
            {
                var ipl = new InterProcessLock("Instances", timeout);

                if (ipl.IsAcquired)
                    return ipl;

                ipl.Dispose();
                App.Logger.WriteLine(LOG_IDENT, "Could not acquire the instance store lock; another Tide process is modifying instances");
                return null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to acquire the instance store lock");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static List<RobloxInstance> LoadAllCore(out bool loadFailed)
            => LoadAllCore(out loadFailed, out _);

        private static List<RobloxInstance> LoadAllCore(out bool loadFailed, out bool truncated)
        {
            var result = new List<RobloxInstance>();
            loadFailed = false;
            truncated = false;

            if (!Paths.Initialized)
                return result;

            try
            {
                Store.Load(alertFailure: false);

                if (Store.LoadFailed && !Store.RecoveredFromBackup)
                {
                    // the file exists but could not be read (corrupt,
                    // or locked mid-write by another process). The
                    // empty list is a guess, not the truth: readers
                    // may fall back to it, but a mutation must never
                    // save it back over the real store. Values
                    // recovered from the .bak copy are real data, so
                    // those proceed (saving then heals the main file).
                    loadFailed = true;
                    App.Logger.WriteLine(LOG_IDENT, "Instance store could not be read; treating it as empty for reading only");
                    return result;
                }

                var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var instance in Store.Prop.Instances ?? new List<RobloxInstance>())
                {
                    if (instance is null || !IsUsableInstanceId(instance.Id))
                        continue;

                    instance.Name = SanitizeName(instance.Name);

                    // validate before claiming the id/name: an
                    // invalid first entry must not shadow a valid
                    // later one, and duplicate names (hand-edited
                    // store) would make -instance lookup ambiguous,
                    // so only the first of each survives
                    if (String.IsNullOrEmpty(instance.Name)
                        || seenIds.Contains(instance.Id)
                        || seenNames.Contains(instance.Name))
                        continue;

                    seenIds.Add(instance.Id);
                    seenNames.Add(instance.Name);

                    instance.PinnedVersionGuid = IsUsableVersionGuid(instance.PinnedVersionGuid)
                        ? instance.PinnedVersionGuid.ToLowerInvariant()
                        : String.Empty;

                    result.Add(instance);

                    if (result.Count >= MaxInstances)
                    {
                        // more entries may exist beyond the cap:
                        // readers may use the truncated list, but a
                        // mutation must never save it back, or the
                        // instances past the cap are deleted for good
                        truncated = Store.Prop.Instances is not null
                            && Store.Prop.Instances.Count > result.Count;
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                loadFailed = true;
                App.Logger.WriteLine(LOG_IDENT, "Failed to load instances");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return result;
        }

        private static bool SaveAllCore(List<RobloxInstance> instances)
        {
            try
            {
                Store.Prop.Instances = instances;
                Store.Save();
                return Store.LastSaveSucceeded;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to save instances");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        public static string SanitizeName(string? name)
        {
            // Control characters (newlines from a paste, etc.) break
            // the list UI and the -instance argument; bidi overrides
            // and zero-width characters make two different names
            // look identical (or one name look like another).
            // Unpaired surrogates (from truncating or a hand-edited
            // store) must not reach JSON or the command line.
            var builder = new StringBuilder();
            string raw = name ?? String.Empty;

            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];

                if (Char.IsHighSurrogate(c))
                {
                    if (i + 1 < raw.Length && Char.IsLowSurrogate(raw[i + 1]))
                    {
                        builder.Append(c);
                        builder.Append(raw[++i]);
                    }

                    continue;
                }

                if (Char.IsLowSurrogate(c) || Char.IsControl(c)
                    || c is '\u200B' or '\u200E' or '\u200F' or '\u2060' or '\uFEFF'
                    || c is >= '\u202A' and <= '\u202E'
                    || c is >= '\u2066' and <= '\u2069')
                    continue;

                builder.Append(c);
            }

            // NFC, so a name pasted in decomposed form still matches
            // the composed form typed into -instance later
            string trimmed = builder.ToString().Normalize().Trim();

            if (trimmed.Length > MaxNameLength)
            {
                int length = MaxNameLength;

                // never split a surrogate pair (emoji) at the cap
                if (Char.IsHighSurrogate(trimmed[length - 1]))
                    length--;

                trimmed = trimmed[..length].TrimEnd();
            }

            return trimmed;
        }

        public static string InstanceDirectory(RobloxInstance instance)
            => Path.Combine(Paths.Instances, instance.Id);

        public static string ModificationsDirectory(RobloxInstance instance)
            => Path.Combine(InstanceDirectory(instance), "Modifications");

        public static string FastFlagsPath(RobloxInstance instance)
            => Path.Combine(ModificationsDirectory(instance), "ClientSettings", "ClientAppSettings.json");

        /// <summary>
        /// The instance a Player launch should use: the -instance flag
        /// (id or exact name) wins over the persisted selection, and
        /// "-instance default" forces the default install even when an
        /// instance is selected (manager repair/update deployments and
        /// the background updater rely on this to act on the install
        /// they were started for, not whatever is selected now). Null
        /// means the default install. Unknown ids/names fall back to
        /// the saved selection instead of blocking the launch.
        /// </summary>
        public static RobloxInstance? ResolveActiveInstance()
        {
            try
            {
                string? flagData = App.LaunchSettings.InstanceFlag.Active
                    ? App.LaunchSettings.InstanceFlag.Data
                    : null;

                if (String.Equals(flagData?.Trim(), "default", StringComparison.OrdinalIgnoreCase))
                    return null;

                var instances = LoadAll();

                if (instances.Count == 0)
                    return null;

                if (!String.IsNullOrWhiteSpace(flagData))
                {
                    var byFlag = instances.FirstOrDefault(x =>
                        String.Equals(x.Id, flagData.Trim(), StringComparison.OrdinalIgnoreCase)
                        || String.Equals(x.Name, flagData.Trim(), StringComparison.OrdinalIgnoreCase));

                    if (byFlag is not null)
                        return byFlag;

                    App.Logger.WriteLine(LOG_IDENT, "The -instance argument did not match any instance; using the saved selection");
                }

                string selectedId = App.Settings.Prop.SelectedInstanceId ?? String.Empty;

                if (String.IsNullOrEmpty(selectedId))
                    return null;

                return instances.FirstOrDefault(x =>
                    String.Equals(x.Id, selectedId, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to resolve the active instance");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        /// <summary>
        /// Modifications root for the active instance, or the shared
        /// folder for the default install.
        /// </summary>
        public static string GetActiveModificationsRoot()
        {
            var instance = ResolveActiveInstance();
            return instance is null ? Paths.Modifications : ModificationsDirectory(instance);
        }

        /// <summary>
        /// ClientAppSettings.json the active instance launches with.
        /// </summary>
        public static string GetActiveFastFlagsPath()
        {
            var instance = ResolveActiveInstance();
            return instance is null ? App.FastFlags.FileLocation : FastFlagsPath(instance);
        }

        /// <summary>
        /// Every version GUID pinned by the default install or any
        /// instance. Cleanup paths must keep these folders: deleting
        /// one would silently break the pin/instance that needs it.
        /// </summary>
        public static HashSet<string> GetAllPinnedVersionGuids()
        {
            TryGetAllPinnedVersionGuids(out var guids);
            return guids;
        }

        /// <summary>
        /// Same as <see cref="GetAllPinnedVersionGuids"/>, but false
        /// when the instance store could not be read: the returned
        /// set may then be missing instance pins, so cleanup paths
        /// must keep everything instead of trusting it. The default
        /// pin is read from the in-memory PlayerState; callers that
        /// need it fresh reload that state first.
        /// </summary>
        public static bool TryGetAllPinnedVersionGuids(out HashSet<string> guids)
        {
            guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                string defaultPin = App.PlayerState.Prop.PinnedVersionGuid ?? String.Empty;
                if (IsUsableVersionGuid(defaultPin))
                    guids.Add(defaultPin.ToLowerInvariant());
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the default version pin");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }

            List<RobloxInstance> instances;
            bool loadFailed;
            bool truncated;

            lock (Lock)
            {
                instances = LoadAllCore(out loadFailed, out truncated);
            }

            foreach (var instance in instances)
            {
                if (IsUsableVersionGuid(instance.PinnedVersionGuid))
                    guids.Add(instance.PinnedVersionGuid);
            }

            // Favorite bookmarks (item 13) and auto-archived versions
            // (item 14) are deliberate installs too: every cleanup
            // path that consults this set - including the
            // bootstrapper's post-deploy cleanup, which has no other
            // hook for them - must keep their folders. They are not
            // pins (launches do not hold them), only cleanup-protected.
            try
            {
                foreach (string guid in VersionExtrasService.GetFavorites())
                    guids.Add(guid);

                foreach (string guid in VersionExtrasService.GetArchived())
                    guids.Add(guid);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read favorite/archived version GUIDs");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            // a truncated list is missing pins past the cap, so
            // cleanup must keep everything just like a load failure
            return !loadFailed && !truncated;
        }

        /// <summary>
        /// The pin that applies to a Player launch right now: the
        /// active instance's pin, else the default install's pin.
        /// Empty means follow latest.
        /// </summary>
        public static string GetActivePin(RobloxInstance? activeInstance)
        {
            if (activeInstance is not null)
                return IsUsableVersionGuid(activeInstance.PinnedVersionGuid)
                    ? activeInstance.PinnedVersionGuid
                    : String.Empty;

            try
            {
                string pin = App.PlayerState.Prop.PinnedVersionGuid ?? String.Empty;
                return IsUsableVersionGuid(pin) ? pin.ToLowerInvariant() : String.Empty;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the default version pin");
                App.Logger.WriteException(LOG_IDENT, ex);
                return String.Empty;
            }
        }

        public static RobloxInstance? Create(string name, string pinnedVersionGuid, bool copyCurrentModifications)
        {
            lock (Lock)
            using (var ipl = AcquireMutationLock(TimeSpan.FromSeconds(30)))
            {
                if (ipl is null)
                    return null;

                var instances = LoadAllCore(out bool loadFailed, out bool truncated);

                if (loadFailed || truncated || instances.Count >= MaxInstances)
                    return null;

                string cleanName = SanitizeName(name);

                if (!IsNameAvailable(instances, cleanName))
                    return null;

                var instance = new RobloxInstance
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = cleanName,
                    PinnedVersionGuid = IsUsableVersionGuid(pinnedVersionGuid) ? pinnedVersionGuid.ToLowerInvariant() : String.Empty,
                    CreatedUtc = DateTime.UtcNow,
                    LastUsedUtc = DateTime.UtcNow
                };

                try
                {
                    Directory.CreateDirectory(ModificationsDirectory(instance));

                    if (copyCurrentModifications && Directory.Exists(Paths.Modifications))
                        CopyDirectory(Paths.Modifications, ModificationsDirectory(instance));
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to create the instance folder");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    TryDeleteInstanceFolder(instance);
                    return null;
                }

                instances.Add(instance);

                if (!SaveAllCore(instances))
                {
                    // no record was saved, so the folder just created
                    // is an orphan nothing will ever reference
                    TryDeleteInstanceFolder(instance);
                    return null;
                }

                App.Logger.WriteLine(LOG_IDENT, $"Created instance {instance.Id} ({instance.Name})");
                return instance;
            }
        }

        private static void TryDeleteInstanceFolder(RobloxInstance instance)
        {
            try
            {
                string directory = InstanceDirectory(instance);

                if (IsUsableInstanceId(instance.Id) && Directory.Exists(directory))
                    SafeDirectoryDelete.DeleteRecursive(directory);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to remove the orphaned instance folder");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public static RobloxInstance? Duplicate(string id, string newName)
        {
            lock (Lock)
            using (var ipl = AcquireMutationLock(TimeSpan.FromSeconds(30)))
            {
                if (ipl is null)
                    return null;

                var instances = LoadAllCore(out bool loadFailed, out bool truncated);
                var source = instances.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

                if (loadFailed || truncated || source is null || instances.Count >= MaxInstances)
                    return null;

                string cleanName = SanitizeName(newName);
                if (!IsNameAvailable(instances, cleanName))
                    return null;

                var copy = new RobloxInstance
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = cleanName,
                    PinnedVersionGuid = source.PinnedVersionGuid,
                    CreatedUtc = DateTime.UtcNow,
                    LastUsedUtc = DateTime.UtcNow
                };

                try
                {
                    Directory.CreateDirectory(ModificationsDirectory(copy));

                    string sourceMods = ModificationsDirectory(source);
                    if (Directory.Exists(sourceMods))
                        CopyDirectory(sourceMods, ModificationsDirectory(copy));
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to duplicate the instance folder");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    TryDeleteInstanceFolder(copy);
                    return null;
                }

                instances.Add(copy);

                if (!SaveAllCore(instances))
                {
                    TryDeleteInstanceFolder(copy);
                    return null;
                }

                return copy;
            }
        }

        public static bool Rename(string id, string newName)
        {
            lock (Lock)
            using (var ipl = AcquireMutationLock(TimeSpan.FromSeconds(10)))
            {
                if (ipl is null)
                    return false;

                var instances = LoadAllCore(out bool loadFailed, out bool truncated);
                var instance = instances.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
                string cleanName = SanitizeName(newName);

                if (loadFailed || truncated || instance is null
                    || !IsNameAvailable(instances, cleanName, exclude: instance))
                    return false;

                instance.Name = cleanName;
                return SaveAllCore(instances);
            }
        }

        public static bool SetPin(string id, string pinnedVersionGuid)
        {
            lock (Lock)
            using (var ipl = AcquireMutationLock(TimeSpan.FromSeconds(10)))
            {
                if (ipl is null)
                    return false;

                var instances = LoadAllCore(out bool loadFailed, out bool truncated);
                var instance = instances.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

                if (loadFailed || truncated || instance is null)
                    return false;

                // an unusable non-empty GUID must fail visibly, not
                // silently clear the pin the user meant to set
                if (!String.IsNullOrEmpty(pinnedVersionGuid) && !IsUsableVersionGuid(pinnedVersionGuid))
                    return false;

                instance.PinnedVersionGuid = IsUsableVersionGuid(pinnedVersionGuid)
                    ? pinnedVersionGuid.ToLowerInvariant()
                    : String.Empty;
                return SaveAllCore(instances);
            }
        }

        /// <summary>
        /// Deletes the instance record and its folder. The shared
        /// version folders are never touched: a pinned version stays
        /// installed for whoever else uses it. Returns false when the
        /// record could not be removed; a leftover folder is logged
        /// but does not resurrect the instance.
        /// </summary>
        public static bool Delete(string id)
        {
            lock (Lock)
            using (var ipl = AcquireMutationLock(TimeSpan.FromSeconds(10)))
            {
                if (ipl is null)
                    return false;

                var instances = LoadAllCore(out bool loadFailed, out bool truncated);
                var instance = instances.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

                if (loadFailed || truncated || instance is null)
                    return false;

                instances.Remove(instance);

                if (!SaveAllCore(instances))
                    return false;

                if (String.Equals(App.Settings.Prop.SelectedInstanceId, instance.Id, StringComparison.OrdinalIgnoreCase))
                {
                    App.Settings.Prop.SelectedInstanceId = String.Empty;
                    App.Settings.Save();

                    if (!App.Settings.LastSaveSucceeded)
                        App.Logger.WriteLine(LOG_IDENT, "Could not clear the deleted instance from the settings; the stale id resolves to the default install");
                }

                try
                {
                    string directory = InstanceDirectory(instance);

                    // only ever delete a direct child of the instances
                    // root named by a usable id
                    string rootFullPath = Path.GetFullPath(Paths.Instances).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    string fullPath = Path.GetFullPath(directory);

                    if (IsUsableInstanceId(instance.Id)
                        && fullPath.StartsWith(rootFullPath, StringComparison.OrdinalIgnoreCase)
                        && Directory.Exists(fullPath))
                    {
                        SafeDirectoryDelete.DeleteRecursive(fullPath);
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to delete the instance folder; the instance record is already gone");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }

                return true;
            }
        }

        /// <summary>
        /// True when InstanceStore.json exists but could not be read, so
        /// the pins it holds are unknown. Cleanup paths must treat
        /// that like an unreadable install state and keep every
        /// version folder: LoadAll returning empty here would
        /// otherwise make pinned folders look like stale leftovers.
        /// </summary>
        public static bool IsStoreUnreadable()
        {
            if (!Paths.Initialized)
                return false;

            lock (Lock)
            {
                try
                {
                    Store.Load(alertFailure: false);
                    return Store.LoadFailed;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to check the instance store");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return true;
                }
            }
        }

        public static void TouchLastUsed(string id)
        {
            lock (Lock)
            using (var ipl = AcquireMutationLock(TimeSpan.FromSeconds(2)))
            {
                if (ipl is null)
                    return;

                var instances = LoadAllCore(out bool loadFailed, out bool truncated);
                var instance = instances.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

                if (loadFailed || truncated || instance is null)
                    return;

                // this runs on every launch and rewrites the whole
                // store; an hour's granularity is plenty for a
                // last-used stamp and keeps a launch from racing
                // (or truncating, via the sanitized subset) a store
                // another process is editing
                TimeSpan sinceLastUsed = DateTime.UtcNow - instance.LastUsedUtc;

                if (sinceLastUsed >= TimeSpan.Zero && sinceLastUsed < TimeSpan.FromHours(1))
                    return;

                instance.LastUsedUtc = DateTime.UtcNow;
                SaveAllCore(instances);
            }
        }

        private static void CopyDirectory(string source, string destination)
        {
            // fail before copying gigabytes into a nearly full disk:
            // filling it completely hurts every other app, and the
            // half-copied folder is deleted on failure anyway
            long requiredBytes = EstimateCopySize(source);
            long freeBytes = Filesystem.GetFreeDiskSpace(Paths.Base);

            if (freeBytes < requiredBytes + 64L * 1024 * 1024)
                throw new IOException($"Not enough free disk space to copy modifications ({freeBytes} free, {requiredBytes} needed)");

            Directory.CreateDirectory(destination);

            // walk manually so symlinks/junctions inside the mods
            // folder are never followed into copying files from
            // outside it, and empty folders survive the copy
            var pending = new Stack<string>();
            pending.Push(source);

            while (pending.Count > 0)
            {
                string current = pending.Pop();

                foreach (string dir in Directory.GetDirectories(current))
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                        continue;

                    Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
                    pending.Push(dir);
                }

                foreach (string file in Directory.GetFiles(current))
                {
                    // lock files belong to a running process, never copy them
                    if (file.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                        continue;

                    string target = Path.Combine(destination, Path.GetRelativePath(source, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target, true);
                }
            }
        }

        /// <summary>
        /// Total size CopyDirectory would write, following the same
        /// reparse-point/lock-file exclusions. Best effort: an
        /// unreadable entry counts as zero here and fails (or is
        /// skipped) in the copy itself.
        /// </summary>
        private static long EstimateCopySize(string source)
        {
            long total = 0;
            var pending = new Stack<string>();
            pending.Push(source);

            while (pending.Count > 0)
            {
                string current = pending.Pop();

                try
                {
                    foreach (string dir in Directory.GetDirectories(current))
                    {
                        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0)
                            pending.Push(dir);
                    }

                    foreach (string file in Directory.GetFiles(current))
                    {
                        if (file.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
                            || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                            continue;

                        total += new FileInfo(file).Length;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not size {current} before copying");
                }
            }

            return total;
        }
    }
}
