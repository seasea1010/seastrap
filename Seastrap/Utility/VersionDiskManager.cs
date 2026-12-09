using Microsoft.Win32;

namespace Seastrap.Utility
{
    internal enum VersionProduct
    {
        Player,
        Studio,
        Vng
    }

    internal enum VersionRootKind
    {
        Versions,
        VersionsVng
    }

    /// <summary>
    /// Why a version folder must be kept. <see cref="None"/> is the only
    /// value that makes a folder a cleanup candidate; every other value
    /// is a hard keep, re-checked immediately before deletion.
    /// </summary>
    internal enum VersionFolderProtection
    {
        None,

        /// <summary>Not a version-* folder at all.</summary>
        NonVersionFolder,

        /// <summary>The folder itself is a symlink/junction.</summary>
        ReparsePoint,

        /// <summary>The folder contains a symlink/junction somewhere inside.</summary>
        ContainsReparsePoint,

        /// <summary>
        /// A saved install state for this root could not be read, so the
        /// current version is unknown and nothing in the root is safe.
        /// </summary>
        StateUnavailable,

        /// <summary>A product's recorded current version (shared folders included).</summary>
        CurrentVersion,

        /// <summary>
        /// A product's recorded current version, but incomplete on disk:
        /// it is the repair target, never cleanup fodder.
        /// </summary>
        IncompleteCurrentVersion,

        /// <summary>
        /// The newest version published for a product in this root. It
        /// may be a deployment that has finished downloading but whose
        /// state save has not landed yet, so it is never "old".
        /// </summary>
        LatestVersion,

        /// <summary>A bootstrapper/background-updater deployment is running.</summary>
        DeploymentInProgress,

        /// <summary>A process is running from inside the folder (or cannot be ruled out).</summary>
        RunningProcess,

        /// <summary>
        /// Pinned by the version downgrader (default install) or by an
        /// instance. A deliberate install, never cleanup fodder; the
        /// pin must be removed first.
        /// </summary>
        PinnedVersion,

        /// <summary>Bookmarked as a favorite version (item 13).</summary>
        FavoriteVersion,

        /// <summary>Auto-archived before a version switch (item 14):
        /// kept so the previous version stays recoverable.</summary>
        ArchivedVersion
    }

    internal sealed class VersionFolderInfo
    {
        public VersionRootKind RootKind { get; init; }
        public string RootPath { get; init; } = String.Empty;
        public string Name { get; init; } = String.Empty;
        public string FullPath { get; init; } = String.Empty;
        public long SizeBytes { get; init; }

        /// <summary>
        /// False when part of the size could not be counted (links are
        /// never followed, unreadable entries are skipped), so the real
        /// usage is at least <see cref="SizeBytes"/>.
        /// </summary>
        public bool SizeIsPartial { get; init; }

        public bool HasPlayerExe { get; init; }
        public bool HasStudioExe { get; init; }

        /// <summary>
        /// Incomplete for every product whose executable is present (or
        /// no product executable is present at all).
        /// </summary>
        public bool IsIncomplete { get; init; }

        /// <summary>Products in this root whose recorded current GUID is this folder.</summary>
        public IReadOnlyList<VersionProduct> CurrentFor { get; init; } = Array.Empty<VersionProduct>();

        public VersionFolderProtection Protection { get; init; }

        public bool IsSafeToDelete => Protection == VersionFolderProtection.None;
    }

    internal sealed class VersionRootInfo
    {
        public VersionRootKind Kind { get; init; }
        public string RootPath { get; init; } = String.Empty;
        public bool Exists { get; init; }

        /// <summary>
        /// The root itself is a symlink/junction. Its contents live
        /// outside the exact root, so nothing under it is scanned for
        /// cleanup or counted.
        /// </summary>
        public bool IsReparsePoint { get; init; }

        /// <summary>Total counted usage: version folders plus everything else.</summary>
        public long TotalBytes { get; init; }

        /// <summary>Loose files and non-version folders, always kept as-is.</summary>
        public long OtherBytes { get; init; }

        public bool SizeIsPartial { get; init; }
        public IReadOnlyList<VersionFolderInfo> Folders { get; init; } = Array.Empty<VersionFolderInfo>();
    }

    internal sealed class VersionDiskScan
    {
        public IReadOnlyList<VersionRootInfo> Roots { get; init; } = Array.Empty<VersionRootInfo>();

        /// <summary>Every direct child folder of both roots, version-* or not.</summary>
        public IReadOnlyList<VersionFolderInfo> Folders { get; init; } = Array.Empty<VersionFolderInfo>();

        public bool DeploymentInProgress { get; init; }
        public bool StateLoadFailed { get; init; }

        public long TotalBytes => Roots.Sum(x => x.TotalBytes);
        public long OtherBytes => Roots.Sum(x => x.OtherBytes);
        public bool SizeIsPartial => Roots.Any(x => x.SizeIsPartial);
        public bool HasReparseRoot => Roots.Any(x => x.IsReparsePoint);

        public List<VersionFolderInfo> SafeFolders => Folders.Where(x => x.IsSafeToDelete).ToList();
        public long SafeBytes => Folders.Where(x => x.IsSafeToDelete).Sum(x => x.SizeBytes);
    }

    internal sealed class VersionCleanupResult
    {
        public int DeletedCount { get; init; }
        public int FailedCount { get; init; }

        /// <summary>
        /// Candidates that were kept because re-validation at delete
        /// time found a protection (became current, deployment started,
        /// process running, already gone, ...).
        /// </summary>
        public int SkippedCount { get; init; }

        public long FreedBytes { get; init; }
        public IReadOnlyList<string> Failures { get; init; } = Array.Empty<string>();
    }

    internal sealed class ProductUpdateInfo
    {
        public VersionProduct Product { get; init; }
        public string CurrentGuid { get; init; } = String.Empty;
        public string LatestGuid { get; init; } = String.Empty;
        public bool UpdateAvailable { get; init; }
    }

    /// <summary>
    /// New-version detection and disk management for the deployed
    /// Roblox version folders (Paths.Versions and Paths.VersionsVng).
    ///
    /// Safety model for cleanup, mirroring Bootstrapper.CleanupVersionsFolder
    /// but stricter: a folder is deletable only when it is a direct child
    /// of one of the two exact roots, its name is a well-formed version-*
    /// GUID, neither it nor anything inside it is a symlink/junction, no
    /// product in that root records it as current (a folder shared by
    /// Player and Studio is kept while either one points at it), it is
    /// not the latest published version for its root, no deployment is
    /// running, no process is running from it, and the saved install
    /// states for the root could actually be read. Every check is
    /// repeated immediately before each deletion, so a folder that
    /// became current (or started being deployed into) after the scan
    /// is kept.
    ///
    /// Scan and Cleanup do synchronous file IO over potentially several
    /// GB of installs; call them on a background thread.
    /// </summary>
    internal static class VersionDiskManager
    {
        private const string LOG_IDENT = "VersionDiskManager";
        private const string NoticeFileName = "version-update-notice.json";
        private const long MaxNoticeBytes = 64 * 1024;

        private static readonly Regex VersionFolderNameRegex =
            new(@"^version-[0-9a-zA-Z-]+$", RegexOptions.Compiled);

        private static readonly object NoticeLock = new();
        private static readonly SemaphoreSlim StartupNotifyLock = new(1, 1);

        // ----------------------------------------------------------------
        // Products, roots, state
        // ----------------------------------------------------------------

        public static string RootPathFor(VersionProduct product)
            => product == VersionProduct.Vng ? Paths.VersionsVng : Paths.Versions;

        public static VersionRootKind RootKindFor(VersionProduct product)
            => product == VersionProduct.Vng ? VersionRootKind.VersionsVng : VersionRootKind.Versions;

        private static VersionProduct[] ProductsForRoot(VersionRootKind kind)
            => kind == VersionRootKind.VersionsVng
                ? new[] { VersionProduct.Vng }
                : new[] { VersionProduct.Player, VersionProduct.Studio };

        private static string RootPathForKind(VersionRootKind kind)
            => kind == VersionRootKind.VersionsVng ? Paths.VersionsVng : Paths.Versions;

        private static LazyJsonManager<DistributionState> StateFor(VersionProduct product)
            => product switch
            {
                VersionProduct.Studio => App.StudioState,
                VersionProduct.Vng => App.VngState,
                _ => App.PlayerState
            };

        public static string ProductDisplayName(VersionProduct product)
            => product switch
            {
                VersionProduct.Studio => Strings.Menu_Manager_ProductStudio,
                VersionProduct.Vng => Strings.Menu_Manager_ProductVng,
                _ => Strings.Menu_Manager_ProductPlayer
            };

        /// <summary>
        /// Re-reads the three distribution states from disk. A deployment
        /// runs in a separate process and updates these files, so the
        /// in-memory copies can be stale while the Manager is open;
        /// deciding what is "current" from a stale copy could mark the
        /// freshly deployed version as old.
        /// </summary>
        public static void ReloadDistributionStates()
        {
            foreach (var product in new[] { VersionProduct.Player, VersionProduct.Studio, VersionProduct.Vng })
                ReadCurrentGuid(product);
        }

        /// <summary>
        /// The recorded current GUID for a product, freshly read from
        /// disk. LoadFailed means the state file exists but could not be
        /// read, so the GUID (empty) must not be trusted.
        /// </summary>
        public static (string Guid, bool LoadFailed) ReadCurrentGuid(VersionProduct product)
        {
            try
            {
                var state = StateFor(product);

                // Load() reports failures through LoadFailed instead of
                // throwing; alertFailure only controls a message box,
                // which distribution states never show.
                state.Load(alertFailure: false);

                return (state.Prop.VersionGuid ?? String.Empty, state.LoadFailed);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to read the current version GUID for {product}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return (String.Empty, true);
            }
        }

        public static bool IsVersionFolderName(string? name)
            => !String.IsNullOrEmpty(name) && VersionFolderNameRegex.IsMatch(name);

        /// <summary>
        /// Whether an install folder is missing pieces a complete deploy
        /// always has. This is the Manager's long-standing definition,
        /// shared so the broken/repair labelling and the update check
        /// cannot drift apart.
        /// </summary>
        public static bool IsIncompleteInstall(string directory, bool player)
        {
            try
            {
                if (!File.Exists(Path.Combine(directory, "AppSettings.xml")))
                    return true;

                string content = Path.Combine(directory, "content");
                if (!Directory.Exists(content) || !Directory.EnumerateFileSystemEntries(content).Any())
                    return true;

                if (player)
                {
                    string platform = Path.Combine(directory, "PlatformContent", "pc");
                    if (!Directory.Exists(platform) || !Directory.EnumerateFileSystemEntries(platform).Any())
                        return true;
                }

                return false;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// Whether a bootstrapper or background-updater deployment is
        /// running in another process. A deployment writes a version
        /// folder that is not recorded as current until it finishes, so
        /// cleanup must not run underneath one. The mutex names are the
        /// ones Bootstrapper/LaunchHandler create per launch mode.
        /// </summary>
        public static bool IsDeploymentInProgress()
        {
            string[] mutexNames =
            {
                "Seastrap-Bootstrapper-Player",
                "Seastrap-Bootstrapper-Studio",
                "Seastrap-Bootstrapper-StudioAuth",
                "Seastrap-Bootstrapper-Unknown",
                "Seastrap-BackgroundUpdater-Player",
                "Seastrap-BackgroundUpdater-Studio",
                "Seastrap-BackgroundUpdater-StudioAuth",
                "Seastrap-BackgroundUpdater-Unknown"
            };

            return mutexNames.Any(Utilities.DoesMutexExist);
        }

        // ----------------------------------------------------------------
        // New-version detection
        // ----------------------------------------------------------------

        /// <summary>
        /// The newest published version GUID for a product, honouring the
        /// channel recorded in the registry (VNG always tracks the
        /// production channel of the regular player endpoint). Throws on
        /// network failure or a malformed GUID; callers decide how to
        /// surface that.
        /// </summary>
        public static async Task<string> FetchLatestGuidAsync(
            VersionProduct product, CancellationToken cancellationToken = default)
        {
            string binaryType = product == VersionProduct.Studio ? "WindowsStudio64" : "WindowsPlayer";
            string registryName = product == VersionProduct.Player ? "RobloxPlayer" : "RobloxStudio";
            string channel = "production";

            if (product != VersionProduct.Vng)
            {
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\ROBLOX Corporation\Environments\" + registryName + @"\Channel");

                    if (key?.GetValue("www.roblox.com") is string value && !String.IsNullOrEmpty(value))
                        channel = value;
                }
                catch
                {
                    // fall back to the production channel
                }
            }

            string path = $"/v2/client-version/{binaryType}";

            if (!String.Equals(channel, "production", StringComparison.OrdinalIgnoreCase))
                path += $"/channel/{Uri.EscapeDataString(channel)}";

            string latest;

            try
            {
                var info = await Http.GetJson<ClientVersion>("https://clientsettingscdn.roblox.com" + path, cancellationToken);
                latest = info.VersionGuid;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Includes a timeout on the CDN endpoint, which surfaces
                // as a cancellation that is not the caller's.
                var info = await Http.GetJson<ClientVersion>("https://clientsettings.roblox.com" + path, cancellationToken);
                latest = info.VersionGuid;
            }

            if (!IsVersionFolderName(latest))
                throw new InvalidDataException($"The update check returned an invalid version GUID: {latest}");

            return latest;
        }

        /// <summary>
        /// Checks every product that is actually installed (recorded
        /// current version present on disk and complete) against the
        /// newest published version. Products that are not installed,
        /// incomplete (repair comes first), unreadable, or whose check
        /// fails are omitted; failures are logged, never thrown.
        /// </summary>
        public static async Task<List<ProductUpdateInfo>> CheckForUpdatesAsync(
            CancellationToken cancellationToken = default)
        {
            var results = new List<ProductUpdateInfo>();

            if (!Paths.Initialized)
                return results;

            foreach (var product in new[] { VersionProduct.Player, VersionProduct.Studio, VersionProduct.Vng })
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var (currentGuid, loadFailed) = ReadCurrentGuid(product);

                    if (loadFailed || !IsVersionFolderName(currentGuid))
                        continue;

                    string directory = Path.Combine(RootPathFor(product), currentGuid);

                    if (!Directory.Exists(directory) || IsReparsePoint(directory))
                        continue;

                    if (IsIncompleteInstall(directory, player: product != VersionProduct.Studio))
                        continue;

                    string latestGuid = await FetchLatestGuidAsync(product, cancellationToken);

                    // a pinned Player install is deliberately not on
                    // the latest version; announcing an "update" for
                    // it every launch would nag about a choice the
                    // user already made (and the update action would
                    // redeploy the pin, not update)
                    bool pinned = product == VersionProduct.Player
                        && InstanceManager.IsUsableVersionGuid(App.PlayerState.Prop.PinnedVersionGuid)
                        && String.Equals(App.PlayerState.Prop.PinnedVersionGuid, currentGuid, StringComparison.OrdinalIgnoreCase);

                    results.Add(new ProductUpdateInfo
                    {
                        Product = product,
                        CurrentGuid = currentGuid,
                        LatestGuid = latestGuid,
                        UpdateAvailable = !pinned
                            && !String.Equals(latestGuid, currentGuid, StringComparison.OrdinalIgnoreCase)
                    });
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to check for updates for {product}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            return results;
        }

        /// <summary>
        /// Startup entry point for the coordinator: checks for new
        /// versions and shows one balloon notification naming every
        /// product with an update that has not been announced yet.
        /// Announced versions are remembered in
        /// Paths.Base/version-update-notice.json, so each new version is
        /// announced once per product, not on every launch; a later,
        /// newer version is announced again.
        ///
        /// Call this once from the main-window/settings startup path
        /// (after Paths.Initialize and locale setup), fire-and-forget.
        /// Do not call it from bootstrapper, background-updater, or
        /// game-launch paths: the balloon belongs to opening Tide, not
        /// to launching a game. Returns the updates that were announced
        /// (empty when there is nothing new to announce).
        /// </summary>
        public static async Task<List<ProductUpdateInfo>> NotifyNewVersionsAtStartupAsync(
            CancellationToken cancellationToken = default)
        {
            if (!Paths.Initialized)
                return new List<ProductUpdateInfo>();

            // item 20 opt-out: the check itself is skipped, so a
            // version published while notifications were off is still
            // announced once if they are turned back on
            if (!App.Settings.Prop.NewVersionNotificationsEnabled)
                return new List<ProductUpdateInfo>();

            await StartupNotifyLock.WaitAsync(cancellationToken);

            try
            {
                var updates = (await CheckForUpdatesAsync(cancellationToken))
                    .Where(x => x.UpdateAvailable)
                    .ToList();

                // the change log (Manager page) records every observed
                // change, announced or not, so "what changed recently"
                // survives the one-time balloon
                foreach (var update in updates)
                {
                    VersionExtrasService.RecordVersionChange(
                        update.Product.ToString(), update.CurrentGuid, update.LatestGuid);
                }

                if (updates.Count == 0)
                    return updates;

                List<ProductUpdateInfo> unannounced;

                lock (NoticeLock)
                {
                    var notified = LoadNotifiedVersions();
                    unannounced = updates
                        .Where(x => !notified.TryGetValue(x.Product, out string? guid)
                            || !String.Equals(guid, x.LatestGuid, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }

                if (unannounced.Count == 0)
                    return unannounced;

                string productNames = String.Join(", ", unannounced.Select(x => ProductDisplayName(x.Product)));

                try
                {
                    Frontend.ShowBalloonTip(
                        Strings.Menu_Manager_UpdateBalloonTitle,
                        String.Format(Strings.Menu_Manager_UpdateBalloonMessage, productNames),
                        System.Windows.Forms.ToolTipIcon.Info);
                }
                catch (Exception ex)
                {
                    // The balloon never appeared, so do not record the
                    // versions as announced; the next launch retries.
                    App.Logger.WriteLine(LOG_IDENT, "Failed to show the new-version balloon notification");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return new List<ProductUpdateInfo>();
                }

                lock (NoticeLock)
                {
                    var notified = LoadNotifiedVersions();

                    foreach (var update in unannounced)
                        notified[update.Product] = update.LatestGuid;

                    SaveNotifiedVersions(notified);
                }

                return unannounced;
            }
            finally
            {
                StartupNotifyLock.Release();
            }
        }

        private static string NoticePath => Path.Combine(Paths.Base, NoticeFileName);

        private sealed class NoticeMarker
        {
            [JsonPropertyName("notified")]
            public Dictionary<string, string> Notified { get; set; } = new();
        }

        private static Dictionary<VersionProduct, string> LoadNotifiedVersions()
        {
            var result = new Dictionary<VersionProduct, string>();

            try
            {
                if (!File.Exists(NoticePath) || new FileInfo(NoticePath).Length > MaxNoticeBytes)
                    return result;

                var marker = JsonSerializer.Deserialize<NoticeMarker>(File.ReadAllText(NoticePath));

                if (marker?.Notified is null)
                    return result;

                foreach (var pair in marker.Notified)
                {
                    if (Enum.TryParse(pair.Key, ignoreCase: true, out VersionProduct product)
                        && Enum.IsDefined(typeof(VersionProduct), product)
                        && IsVersionFolderName(pair.Value))
                    {
                        result[product] = pair.Value;
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "The new-version notice marker could not be read; treating every update as unannounced");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return result;
        }

        private static void SaveNotifiedVersions(Dictionary<VersionProduct, string> notified)
        {
            string? tempPath = null;

            try
            {
                Directory.CreateDirectory(Paths.Base);
                tempPath = NoticePath + "." + Guid.NewGuid().ToString("N") + ".tmp";

                var marker = new NoticeMarker
                {
                    Notified = notified.ToDictionary(x => x.Key.ToString(), x => x.Value)
                };

                File.WriteAllText(tempPath, JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, NoticePath, overwrite: true);
                tempPath = null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "The new-version notice marker could not be saved");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            finally
            {
                if (tempPath is not null)
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        // ----------------------------------------------------------------
        // Disk scan
        // ----------------------------------------------------------------

        /// <summary>
        /// Scans both version roots: total usage per root, every direct
        /// child folder with its size, and which old version folders are
        /// safe to delete. <paramref name="latestGuids"/> carries the
        /// newest published GUID per product when known (from the update
        /// check); folders matching it are kept even before they become
        /// current. Pass null when the latest versions are not known
        /// yet -- callers should then not offer cleanup until they are.
        /// </summary>
        public static VersionDiskScan Scan(IReadOnlyDictionary<VersionProduct, string?>? latestGuids = null)
        {
            bool deploymentInProgress = IsDeploymentInProgress();
            var processes = SnapshotRobloxProcesses();
            var states = new Dictionary<VersionProduct, (string Guid, bool LoadFailed)>();

            foreach (var product in new[] { VersionProduct.Player, VersionProduct.Studio, VersionProduct.Vng })
                states[product] = ReadCurrentGuid(product);

            var roots = new List<VersionRootInfo>();
            var folders = new List<VersionFolderInfo>();

            foreach (var kind in new[] { VersionRootKind.Versions, VersionRootKind.VersionsVng })
            {
                var root = ScanRoot(kind, states, latestGuids, deploymentInProgress, processes);
                roots.Add(root);
                folders.AddRange(root.Folders);
            }

            return new VersionDiskScan
            {
                Roots = roots,
                Folders = folders,
                DeploymentInProgress = deploymentInProgress,
                StateLoadFailed = states.Values.Any(x => x.LoadFailed)
            };
        }

        private static VersionRootInfo ScanRoot(
            VersionRootKind kind,
            Dictionary<VersionProduct, (string Guid, bool LoadFailed)> states,
            IReadOnlyDictionary<VersionProduct, string?>? latestGuids,
            bool deploymentInProgress,
            ProcessSnapshot processes)
        {
            string rootPath = RootPathForKind(kind);

            if (String.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            {
                return new VersionRootInfo
                {
                    Kind = kind,
                    RootPath = rootPath ?? String.Empty,
                    Exists = false
                };
            }

            string rootFullPath = Path.GetFullPath(rootPath);

            if (IsReparsePoint(rootFullPath))
            {
                App.Logger.WriteLine(LOG_IDENT, $"The versions root {rootFullPath} is a symlink/junction; keeping its contents as-is");
                return new VersionRootInfo
                {
                    Kind = kind,
                    RootPath = rootFullPath,
                    Exists = true,
                    IsReparsePoint = true,
                    SizeIsPartial = true
                };
            }

            long otherBytes = 0;
            bool sizeIsPartial = false;
            var folders = new List<VersionFolderInfo>();

            try
            {
                foreach (string file in Directory.EnumerateFiles(rootFullPath))
                {
                    // Loose files in the root are never cleanup targets;
                    // they only count towards total usage. Links are not
                    // followed or counted.
                    if (IsReparsePoint(file))
                    {
                        sizeIsPartial = true;
                        continue;
                    }

                    try
                    {
                        otherBytes += new FileInfo(file).Length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        sizeIsPartial = true;
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to list loose files in {rootFullPath}");
                App.Logger.WriteException(LOG_IDENT, ex);
                sizeIsPartial = true;
            }

            try
            {
                foreach (string dir in Directory.EnumerateDirectories(rootFullPath))
                {
                    var folder = ClassifyFolder(kind, rootFullPath, dir, states, latestGuids, deploymentInProgress, processes);
                    folders.Add(folder);
                    sizeIsPartial |= folder.SizeIsPartial;

                    if (folder.Protection == VersionFolderProtection.NonVersionFolder)
                        otherBytes += folder.SizeBytes;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to scan the versions root {rootFullPath}");
                App.Logger.WriteException(LOG_IDENT, ex);
                sizeIsPartial = true;
            }

            return new VersionRootInfo
            {
                Kind = kind,
                RootPath = rootFullPath,
                Exists = true,
                TotalBytes = otherBytes + folders
                    .Where(x => x.Protection != VersionFolderProtection.NonVersionFolder)
                    .Sum(x => x.SizeBytes),
                OtherBytes = otherBytes,
                SizeIsPartial = sizeIsPartial,
                Folders = folders
            };
        }

        /// <summary>
        /// Classifies one direct child folder of a root. Used by both the
        /// scan and the delete-time re-validation, so the two can never
        /// disagree about what is safe.
        /// </summary>
        private static VersionFolderInfo ClassifyFolder(
            VersionRootKind kind,
            string rootFullPath,
            string directoryPath,
            Dictionary<VersionProduct, (string Guid, bool LoadFailed)> states,
            IReadOnlyDictionary<VersionProduct, string?>? latestGuids,
            bool deploymentInProgress,
            ProcessSnapshot processes)
        {
            string fullPath = Path.GetFullPath(directoryPath);
            string name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            bool isVersionFolder = IsVersionFolderName(name);
            bool isReparsePoint = IsReparsePoint(fullPath);

            bool hasPlayerExe = !isReparsePoint && File.Exists(Path.Combine(fullPath, "RobloxPlayerBeta.exe"));
            bool hasStudioExe = !isReparsePoint && File.Exists(Path.Combine(fullPath, "RobloxStudioBeta.exe"));

            var currentFor = new List<VersionProduct>();

            foreach (var product in ProductsForRoot(kind))
            {
                if (isVersionFolder
                    && !String.IsNullOrEmpty(states[product].Guid)
                    && String.Equals(states[product].Guid, name, StringComparison.OrdinalIgnoreCase))
                {
                    currentFor.Add(product);
                }
            }

            bool isIncomplete = IsFolderIncomplete(fullPath, hasPlayerExe, hasStudioExe, isReparsePoint);

            long sizeBytes = 0;
            bool sizeIsPartial = isReparsePoint;
            bool containsReparsePoint = false;

            if (!isReparsePoint && Directory.Exists(fullPath))
            {
                var measured = MeasureDirectory(fullPath);
                sizeBytes = measured.Bytes;
                sizeIsPartial = measured.IsPartial;
                containsReparsePoint = measured.ContainsReparsePoint;
            }

            VersionFolderProtection protection;

            if (!isVersionFolder)
            {
                protection = VersionFolderProtection.NonVersionFolder;
            }
            else if (isReparsePoint)
            {
                protection = VersionFolderProtection.ReparsePoint;
            }
            else if (ProductsForRoot(kind).Any(x => states[x].LoadFailed))
            {
                // The current version for this root is unknown; every
                // version folder in it might be the working install.
                protection = VersionFolderProtection.StateUnavailable;
            }
            else if (currentFor.Count > 0)
            {
                // Root-scoped on purpose: the VNG current GUID names a
                // folder in Versions-VNG, not the same-named folder in
                // Versions, and vice versa. Within the regular root a
                // folder shared by Player and Studio is current while
                // either product points at it.
                bool incompleteCurrent = currentFor.Any(product =>
                    IsIncompleteInstall(fullPath, player: product != VersionProduct.Studio));

                protection = incompleteCurrent
                    ? VersionFolderProtection.IncompleteCurrentVersion
                    : VersionFolderProtection.CurrentVersion;
            }
            else if (IsLatestForRoot(kind, name, latestGuids))
            {
                protection = VersionFolderProtection.LatestVersion;
            }
            else if (kind == VersionRootKind.Versions
                     && InstanceManager.IsStoreUnreadable())
            {
                // instance pins are unknown; every folder in this
                // root might be a pinned instance's version
                protection = VersionFolderProtection.StateUnavailable;
            }
            // archived/favorite before pinned: GetAllPinnedVersionGuids
            // also contains them (cleanup protection), and the reason
            // shown should name the actual deliberate choice
            else if (kind == VersionRootKind.Versions
                     && VersionExtrasService.IsArchived(name))
            {
                protection = VersionFolderProtection.ArchivedVersion;
            }
            else if (kind == VersionRootKind.Versions
                     && VersionExtrasService.IsFavorite(name))
            {
                protection = VersionFolderProtection.FavoriteVersion;
            }
            else if (kind == VersionRootKind.Versions
                     && InstanceManager.GetAllPinnedVersionGuids().Contains(name))
            {
                protection = VersionFolderProtection.PinnedVersion;
            }
            else if (deploymentInProgress)
            {
                protection = VersionFolderProtection.DeploymentInProgress;
            }
            else if (processes.IsRunningFrom(fullPath, hasPlayerExe, hasStudioExe,
                         File.Exists(Path.Combine(fullPath, "RobloxCrashHandler.exe"))))
            {
                protection = VersionFolderProtection.RunningProcess;
            }
            else if (containsReparsePoint)
            {
                protection = VersionFolderProtection.ContainsReparsePoint;
            }
            else
            {
                protection = VersionFolderProtection.None;
            }

            return new VersionFolderInfo
            {
                RootKind = kind,
                RootPath = rootFullPath,
                Name = name,
                FullPath = fullPath,
                SizeBytes = sizeBytes,
                SizeIsPartial = sizeIsPartial,
                HasPlayerExe = hasPlayerExe,
                HasStudioExe = hasStudioExe,
                IsIncomplete = isIncomplete,
                CurrentFor = currentFor,
                Protection = protection
            };
        }

        private static bool IsFolderIncomplete(string fullPath, bool hasPlayerExe, bool hasStudioExe, bool isReparsePoint)
        {
            if (isReparsePoint || (!hasPlayerExe && !hasStudioExe))
                return true;

            bool playerComplete = hasPlayerExe && !IsIncompleteInstall(fullPath, player: true);
            bool studioComplete = hasStudioExe && !IsIncompleteInstall(fullPath, player: false);
            return !playerComplete && !studioComplete;
        }

        private static bool IsLatestForRoot(
            VersionRootKind kind, string name, IReadOnlyDictionary<VersionProduct, string?>? latestGuids)
        {
            if (latestGuids is null)
                return false;

            foreach (var product in ProductsForRoot(kind))
            {
                if (latestGuids.TryGetValue(product, out string? latest)
                    && IsVersionFolderName(latest)
                    && String.Equals(latest, name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        // ----------------------------------------------------------------
        // Cleanup
        // ----------------------------------------------------------------

        /// <summary>
        /// Deletes the given candidate folders, re-validating every one
        /// immediately before deletion against fresh state, deployment,
        /// and process checks. Candidates outside the two exact roots,
        /// non-version-* folders, links, current/latest folders, and
        /// folders in use are kept and counted as skipped. Partial
        /// failures keep going with the remaining candidates and report
        /// the space actually freed.
        /// </summary>
        public static VersionCleanupResult Cleanup(
            IReadOnlyCollection<string> candidatePaths,
            IReadOnlyDictionary<VersionProduct, string?>? latestGuids = null)
        {
            int deleted = 0;
            int failed = 0;
            int skipped = 0;
            long freedBytes = 0;
            var failures = new List<string>();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string candidate in candidatePaths)
            {
                if (String.IsNullOrWhiteSpace(candidate) || !seen.Add(Path.GetFullPath(candidate)))
                    continue;

                string fullPath = Path.GetFullPath(candidate);

                if (!TryResolveCandidate(fullPath, out var kind, out string rootFullPath))
                {
                    // Not a direct version-* child of either exact root.
                    // Never delete it, and surface it as a failure rather
                    // than silently pretending it was cleaned.
                    failed++;
                    failures.Add($"{fullPath}: not a version folder inside the versions roots");
                    App.Logger.WriteLine(LOG_IDENT, $"Refusing to delete unexpected cleanup candidate {fullPath}");
                    continue;
                }

                if (!Directory.Exists(fullPath))
                {
                    skipped++;
                    continue;
                }

                // Fresh checks for every folder: a deployment may have
                // started, finished (making this folder current), or a
                // client may have launched since the scan.
                var states = new Dictionary<VersionProduct, (string Guid, bool LoadFailed)>();

                foreach (var product in new[] { VersionProduct.Player, VersionProduct.Studio, VersionProduct.Vng })
                    states[product] = ReadCurrentGuid(product);

                var folder = ClassifyFolder(
                    kind, rootFullPath, fullPath, states, latestGuids,
                    IsDeploymentInProgress(), SnapshotRobloxProcesses());

                if (!folder.IsSafeToDelete)
                {
                    skipped++;
                    App.Logger.WriteLine(LOG_IDENT, $"Keeping {fullPath} during cleanup: {folder.Protection}");
                    continue;
                }

                long sizeBefore = folder.SizeBytes;
                Exception? lastError = null;
                bool gone = false;

                for (int attempt = 0; attempt < 2 && !gone; attempt++)
                {
                    try
                    {
                        ClearReadOnlyAttributes(fullPath);
                        SafeDirectoryDelete.DeleteRecursive(fullPath);
                        gone = !Directory.Exists(fullPath);
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                        gone = !Directory.Exists(fullPath);

                        if (!gone && attempt == 0)
                            Thread.Sleep(500);
                    }
                }

                if (gone)
                {
                    deleted++;
                    freedBytes += sizeBefore;
                }
                else
                {
                    failed++;
                    failures.Add($"{folder.Name}: {lastError?.Message ?? "delete failed"}");

                    // A failed recursive delete may still have removed
                    // part of the folder; report only what is actually
                    // gone.
                    long remaining = MeasureDirectory(fullPath).Bytes;
                    freedBytes += Math.Max(0, sizeBefore - remaining);

                    App.Logger.WriteLine(LOG_IDENT, $"Failed to delete old version folder {fullPath}");
                    if (lastError is not null)
                        App.Logger.WriteException(LOG_IDENT, lastError);
                }
            }

            return new VersionCleanupResult
            {
                DeletedCount = deleted,
                FailedCount = failed,
                SkippedCount = skipped,
                FreedBytes = freedBytes,
                Failures = failures
            };
        }

        /// <summary>
        /// Strict candidate validation: the path must be a direct child
        /// of exactly Paths.Versions or Paths.VersionsVng (not nested,
        /// not a sibling with a shared prefix, not the root itself) with
        /// a well-formed version-* name, and the root must not be a link.
        /// </summary>
        private static bool TryResolveCandidate(string fullPath, out VersionRootKind kind, out string rootFullPath)
        {
            kind = VersionRootKind.Versions;
            rootFullPath = String.Empty;

            string name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            if (!IsVersionFolderName(name))
                return false;

            string? parent = Path.GetDirectoryName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            if (String.IsNullOrEmpty(parent))
                return false;

            foreach (var candidateKind in new[] { VersionRootKind.Versions, VersionRootKind.VersionsVng })
            {
                string root = RootPathForKind(candidateKind);

                if (String.IsNullOrWhiteSpace(root))
                    continue;

                string rootFull = Path.GetFullPath(root)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                if (String.Equals(parent, rootFull, StringComparison.OrdinalIgnoreCase)
                    && !IsReparsePoint(rootFull))
                {
                    kind = candidateKind;
                    rootFullPath = rootFull;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Clears read-only attributes so the delete cannot fail on them.
        /// Never descends into a link; candidates containing links were
        /// already refused, this is defence in depth.
        /// </summary>
        private static void ClearReadOnlyAttributes(string directoryPath)
        {
            var pending = new Stack<string>();
            pending.Push(directoryPath);

            while (pending.Count > 0)
            {
                string current = pending.Pop();

                try
                {
                    var directory = new DirectoryInfo(current);

                    if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;

                    if ((directory.Attributes & FileAttributes.ReadOnly) != 0)
                        directory.Attributes &= ~FileAttributes.ReadOnly;

                    foreach (var entry in directory.EnumerateFileSystemInfos())
                    {
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                            continue;

                        if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
                        {
                            try { entry.Attributes &= ~FileAttributes.ReadOnly; }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                        }

                        if ((entry.Attributes & FileAttributes.Directory) != 0)
                            pending.Push(entry.FullName);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // best effort; the delete itself reports real failures
                }
            }
        }

        // ----------------------------------------------------------------
        // Measuring and process detection
        // ----------------------------------------------------------------

        private static bool IsReparsePoint(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                // Unreadable attributes are treated as a link: when in
                // doubt, keep the folder.
                return true;
            }
        }

        private readonly struct DirectoryMeasurement
        {
            public long Bytes { get; init; }
            public bool IsPartial { get; init; }
            public bool ContainsReparsePoint { get; init; }
        }

        /// <summary>
        /// Sums regular files under a directory without ever following a
        /// symlink/junction. Links and unreadable entries mark the
        /// measurement partial instead of being guessed at.
        /// </summary>
        private static DirectoryMeasurement MeasureDirectory(string directoryPath)
        {
            long total = 0;
            bool isPartial = false;
            bool containsReparsePoint = false;
            var pending = new Stack<string>();
            pending.Push(directoryPath);

            while (pending.Count > 0)
            {
                string current = pending.Pop();
                IEnumerable<FileSystemInfo> entries;

                try
                {
                    entries = new DirectoryInfo(current).EnumerateFileSystemInfos().ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    isPartial = true;
                    continue;
                }

                foreach (var entry in entries)
                {
                    try
                    {
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            containsReparsePoint = true;
                            isPartial = true;
                            continue;
                        }

                        if ((entry.Attributes & FileAttributes.Directory) != 0)
                        {
                            pending.Push(entry.FullName);
                        }
                        else if (entry is FileInfo file)
                        {
                            total += file.Length;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        isPartial = true;
                    }
                }
            }

            return new DirectoryMeasurement
            {
                Bytes = total,
                IsPartial = isPartial,
                ContainsReparsePoint = containsReparsePoint
            };
        }

        private sealed class ProcessSnapshot
        {
            // Module paths that could be read, and process names whose
            // module path could not be read (elevated or other-user
            // processes). An unreadable path cannot rule a folder out,
            // so folders containing that executable are kept.
            public List<string> ModulePaths { get; } = new();
            public HashSet<string> UnknownProcessNames { get; } = new(StringComparer.OrdinalIgnoreCase);

            public bool IsRunningFrom(string folderFullPath, bool hasPlayerExe, bool hasStudioExe, bool hasCrashHandlerExe)
            {
                string prefix = folderFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;

                if (ModulePaths.Any(x => x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                    return true;

                if (hasPlayerExe && UnknownProcessNames.Contains("RobloxPlayerBeta"))
                    return true;

                if (hasStudioExe && UnknownProcessNames.Contains("RobloxStudioBeta"))
                    return true;

                if (hasCrashHandlerExe && UnknownProcessNames.Contains("RobloxCrashHandler"))
                    return true;

                return false;
            }
        }

        private static ProcessSnapshot SnapshotRobloxProcesses()
        {
            var snapshot = new ProcessSnapshot();

            foreach (string processName in new[] { "RobloxPlayerBeta", "RobloxStudioBeta", "RobloxCrashHandler" })
            {
                Process[] processes;

                try
                {
                    processes = Process.GetProcessesByName(processName);
                }
                catch
                {
                    snapshot.UnknownProcessNames.Add(processName);
                    continue;
                }

                foreach (var process in processes)
                {
                    try
                    {
                        string? modulePath = process.MainModule?.FileName;

                        if (!String.IsNullOrEmpty(modulePath))
                            snapshot.ModulePaths.Add(Path.GetFullPath(modulePath));
                        else
                            snapshot.UnknownProcessNames.Add(processName);
                    }
                    catch
                    {
                        snapshot.UnknownProcessNames.Add(processName);
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }
            }

            return snapshot;
        }
    }
}
