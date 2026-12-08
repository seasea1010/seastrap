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
    /// The store is Instances.json in the Tide base folder. Every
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
            if (String.IsNullOrEmpty(value) || value.Length > 64)
                return false;

            if (!value.StartsWith("version-", StringComparison.OrdinalIgnoreCase))
                return false;

            if (value.Contains("..", StringComparison.Ordinal))
                return false;

            foreach (char c in value)
            {
                if (!Char.IsLetterOrDigit(c) && c is not '-' and not '_' and not '.')
                    return false;
            }

            return true;
        }

        private static bool IsUsableInstanceId(string? value)
        {
            if (String.IsNullOrEmpty(value) || value.Length > 64)
                return false;

            foreach (char c in value)
            {
                if (!Char.IsLetterOrDigit(c) && c is not '-' and not '_')
                    return false;
            }

            return true;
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
                return LoadAllCore();
            }
        }

        private static List<RobloxInstance> LoadAllCore()
        {
            var result = new List<RobloxInstance>();

            if (!Paths.Initialized)
                return result;

            try
            {
                Store.Load(alertFailure: false);

                if (Store.LoadFailed)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Instance store could not be read; treating it as empty");
                    return result;
                }

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var instance in Store.Prop.Instances ?? new List<RobloxInstance>())
                {
                    if (instance is null || !IsUsableInstanceId(instance.Id) || !seen.Add(instance.Id))
                        continue;

                    instance.Name = SanitizeName(instance.Name);
                    if (String.IsNullOrEmpty(instance.Name))
                        continue;

                    if (!IsUsableVersionGuid(instance.PinnedVersionGuid))
                        instance.PinnedVersionGuid = String.Empty;

                    result.Add(instance);

                    if (result.Count >= MaxInstances)
                        break;
                }
            }
            catch (Exception ex)
            {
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
            string trimmed = (name ?? String.Empty).Trim();

            if (trimmed.Length > MaxNameLength)
                trimmed = trimmed[..MaxNameLength].TrimEnd();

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
        /// (id or exact name) wins over the persisted selection. Null
        /// means the default install. Unknown ids/names fall back to
        /// the default instead of blocking the launch.
        /// </summary>
        public static RobloxInstance? ResolveActiveInstance()
        {
            try
            {
                var instances = LoadAll();

                if (instances.Count == 0)
                    return null;

                string? flagData = App.LaunchSettings.InstanceFlag.Active
                    ? App.LaunchSettings.InstanceFlag.Data
                    : null;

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
            var guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                string defaultPin = App.PlayerState.Prop.PinnedVersionGuid ?? String.Empty;
                if (IsUsableVersionGuid(defaultPin))
                    guids.Add(defaultPin);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the default version pin");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            foreach (var instance in LoadAll())
            {
                if (IsUsableVersionGuid(instance.PinnedVersionGuid))
                    guids.Add(instance.PinnedVersionGuid);
            }

            return guids;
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
                return IsUsableVersionGuid(pin) ? pin : String.Empty;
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
            {
                var instances = LoadAllCore();

                if (instances.Count >= MaxInstances)
                    return null;

                string cleanName = SanitizeName(name);
                if (String.IsNullOrEmpty(cleanName))
                    return null;

                var instance = new RobloxInstance
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = cleanName,
                    PinnedVersionGuid = IsUsableVersionGuid(pinnedVersionGuid) ? pinnedVersionGuid : String.Empty,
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
                    return null;
                }

                instances.Add(instance);

                if (!SaveAllCore(instances))
                    return null;

                App.Logger.WriteLine(LOG_IDENT, $"Created instance {instance.Id} ({instance.Name})");
                return instance;
            }
        }

        public static RobloxInstance? Duplicate(string id, string newName)
        {
            lock (Lock)
            {
                var instances = LoadAllCore();
                var source = instances.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

                if (source is null || instances.Count >= MaxInstances)
                    return null;

                string cleanName = SanitizeName(newName);
                if (String.IsNullOrEmpty(cleanName))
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
                    return null;
                }

                instances.Add(copy);

                if (!SaveAllCore(instances))
                    return null;

                return copy;
            }
        }

        public static bool Rename(string id, string newName)
        {
            lock (Lock)
            {
                var instances = LoadAllCore();
                var instance = instances.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
                string cleanName = SanitizeName(newName);

                if (instance is null || String.IsNullOrEmpty(cleanName))
                    return false;

                instance.Name = cleanName;
                return SaveAllCore(instances);
            }
        }

        public static bool SetPin(string id, string pinnedVersionGuid)
        {
            lock (Lock)
            {
                var instances = LoadAllCore();
                var instance = instances.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

                if (instance is null)
                    return false;

                instance.PinnedVersionGuid = IsUsableVersionGuid(pinnedVersionGuid) ? pinnedVersionGuid : String.Empty;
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
            {
                var instances = LoadAllCore();
                var instance = instances.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

                if (instance is null)
                    return false;

                instances.Remove(instance);

                if (!SaveAllCore(instances))
                    return false;

                if (String.Equals(App.Settings.Prop.SelectedInstanceId, instance.Id, StringComparison.OrdinalIgnoreCase))
                {
                    App.Settings.Prop.SelectedInstanceId = String.Empty;
                    App.Settings.Save();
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
                        Directory.Delete(fullPath, true);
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

        public static void TouchLastUsed(string id)
        {
            lock (Lock)
            {
                var instances = LoadAllCore();
                var instance = instances.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

                if (instance is null)
                    return;

                instance.LastUsedUtc = DateTime.UtcNow;
                SaveAllCore(instances);
            }
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);

            foreach (string file in Directory.GetFiles(source, "*.*", SearchOption.AllDirectories))
            {
                // lock files belong to a running process, never copy them
                if (file.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                    continue;

                string relative = file.Substring(source.Length + 1);
                string target = Path.Combine(destination, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, true);
            }
        }
    }
}
