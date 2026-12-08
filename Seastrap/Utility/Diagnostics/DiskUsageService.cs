namespace Seastrap.Utility.Diagnostics
{
    public enum DiskCategoryKind
    {
        Versions,
        VersionsVng,
        Classic,
        Downloads,
        ImageCache,
        Logs,
        Quarantine,
        Modifications,
        Instances,
        CustomThemes,
        Fonts,
        Integrations,
        Temp,
        RobloxLogs,
        OtherBaseFiles
    }

    public sealed class DiskCategoryUsage
    {
        public DiskCategoryKind Kind { get; init; }
        public string Path { get; init; } = String.Empty;
        public long Bytes { get; init; }
        public int FileCount { get; init; }
        public bool Exists { get; init; }
        public bool IsPartial { get; init; }
    }

    public enum CacheCleanKind
    {
        OldVersionFolders,
        PackageDownloads,
        ImageCache,
        OldTideLogs,
        TempFiles,
        OldRobloxLogs
    }

    public sealed class CacheCleanCandidate
    {
        public CacheCleanKind Kind { get; init; }
        public long Bytes { get; init; }
        public int ItemCount { get; init; }
        /// <summary>Why this category is unavailable, or null when it can be cleaned.</summary>
        public string? UnavailableReason { get; init; }
        public bool IsAvailable => UnavailableReason is null && ItemCount > 0;
    }

    public sealed class CacheCleanResult
    {
        public long FreedBytes { get; init; }
        public int DeletedItems { get; init; }
        public int FailedItems { get; init; }
        public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Items 84/85: disk-usage breakdown and bulk cache cleaning.
    ///
    /// Safety rules for cleaning (all enforced here, not just in
    /// the UI):
    /// - Old version folders go through VersionDiskManager, which
    ///   re-validates every folder immediately before deletion and
    ///   never deletes the current, latest, pinned (default or
    ///   instance), incomplete-current, or in-use folder. The
    ///   category is only offered when the latest published GUID
    ///   for every product could be fetched; offline it is
    ///   unavailable rather than guessing.
    /// - Nothing is cleaned while a deployment is in progress.
    /// - Modifications, Instances, CustomThemes, Fonts, Classic,
    ///   Quarantine and settings/state files are never candidates.
    /// - Tide's current log file is never deleted; the newest few
    ///   logs are kept. Roblox logs are only touched when older
    ///   than 30 days and only inside the Roblox logs folder.
    /// - Symlinks/junctions are never followed or deleted through.
    /// </summary>
    public static class DiskUsageService
    {
        private const string LOG_IDENT = "DiskUsageService";
        private const int KeepNewestTideLogs = 5;
        private static readonly TimeSpan RobloxLogMinAge = TimeSpan.FromDays(30);

        public static string ImageCacheDirectory => Path.Combine(Paths.Base, "ImageCache");

        // ----------------------------------------------------------
        // Item 84: breakdown
        // ----------------------------------------------------------

        public static IReadOnlyList<DiskCategoryUsage> ScanUsage()
        {
            var categories = new List<DiskCategoryUsage>();

            if (!Paths.Initialized)
                return categories;

            (DiskCategoryKind Kind, string Path)[] folders =
            {
                (DiskCategoryKind.Versions, Paths.Versions),
                (DiskCategoryKind.VersionsVng, Paths.VersionsVng),
                (DiskCategoryKind.Classic, Paths.Classic),
                (DiskCategoryKind.Downloads, Paths.Downloads),
                (DiskCategoryKind.ImageCache, ImageCacheDirectory),
                (DiskCategoryKind.Logs, Paths.Logs),
                (DiskCategoryKind.Quarantine, Paths.Quarantine),
                (DiskCategoryKind.Modifications, Paths.Modifications),
                (DiskCategoryKind.Instances, Paths.Instances),
                (DiskCategoryKind.CustomThemes, Paths.CustomThemes),
                (DiskCategoryKind.Fonts, Paths.Fonts),
                (DiskCategoryKind.Integrations, Paths.Integrations),
                (DiskCategoryKind.Temp, Paths.Temp),
                (DiskCategoryKind.RobloxLogs, ClientLogService.RobloxLogsDirectory),
            };

            foreach ((DiskCategoryKind kind, string path) in folders)
                categories.Add(Measure(kind, path));

            // Loose files directly under Base (settings, state,
            // audit log, the exe, ...) as one bucket so the total
            // adds up without listing user data files individually.
            long otherBytes = 0;
            int otherCount = 0;
            bool otherPartial = false;
            try
            {
                foreach (string file in Directory.EnumerateFiles(Paths.Base))
                {
                    try
                    {
                        otherBytes += new FileInfo(file).Length;
                        otherCount++;
                    }
                    catch
                    {
                        otherPartial = true;
                    }
                }
            }
            catch
            {
                otherPartial = true;
            }

            categories.Add(new DiskCategoryUsage
            {
                Kind = DiskCategoryKind.OtherBaseFiles,
                Path = Paths.Base,
                Bytes = otherBytes,
                FileCount = otherCount,
                Exists = Directory.Exists(Paths.Base),
                IsPartial = otherPartial
            });

            return categories;
        }

        private static DiskCategoryUsage Measure(DiskCategoryKind kind, string path)
        {
            if (String.IsNullOrEmpty(path) || !Directory.Exists(path))
                return new DiskCategoryUsage { Kind = kind, Path = path ?? "", Exists = false };

            if (IsReparsePoint(path))
            {
                // Contents live outside the expected root; do not
                // walk (or later clean) through the link.
                return new DiskCategoryUsage
                {
                    Kind = kind, Path = path, Exists = true, IsPartial = true
                };
            }

            long bytes = 0;
            int count = 0;
            bool partial = false;
            MeasureRecursive(path, ref bytes, ref count, ref partial);

            return new DiskCategoryUsage
            {
                Kind = kind, Path = path, Bytes = bytes,
                FileCount = count, Exists = true, IsPartial = partial
            };
        }

        private static void MeasureRecursive(string directory, ref long bytes, ref int count, ref bool partial)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    try
                    {
                        if (IsReparsePoint(file))
                        {
                            partial = true;
                            continue;
                        }
                        bytes += new FileInfo(file).Length;
                        count++;
                    }
                    catch
                    {
                        partial = true;
                    }
                }

                foreach (string sub in Directory.EnumerateDirectories(directory))
                {
                    if (IsReparsePoint(sub))
                    {
                        partial = true;
                        continue;
                    }
                    MeasureRecursive(sub, ref bytes, ref count, ref partial);
                }
            }
            catch
            {
                partial = true;
            }
        }

        internal static bool IsReparsePoint(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                return true; // unreadable: treat as hands-off
            }
        }

        // ----------------------------------------------------------
        // Item 85: candidates + cleaning
        // ----------------------------------------------------------

        public static async Task<IReadOnlyList<CacheCleanCandidate>> ScanCleanCandidatesAsync(
            CancellationToken cancellationToken = default)
        {
            var candidates = new List<CacheCleanCandidate>();

            if (!Paths.Initialized)
                return candidates;

            bool deployment = VersionDiskManager.IsDeploymentInProgress();
            string? deploymentReason = deployment
                ? "A deployment/update is in progress."
                : null;

            // Old version folders (needs latest GUIDs; see class doc).
            candidates.Add(await ScanOldVersionsAsync(deploymentReason, cancellationToken));

            candidates.Add(FileCategory(CacheCleanKind.PackageDownloads,
                ListTopLevelFiles(Paths.Downloads), deploymentReason));
            candidates.Add(FileCategory(CacheCleanKind.ImageCache,
                ListAllFiles(ImageCacheDirectory), null));
            candidates.Add(FileCategory(CacheCleanKind.OldTideLogs,
                ListOldTideLogs(), null));
            candidates.Add(FileCategory(CacheCleanKind.TempFiles,
                ListTempFiles(), deploymentReason));
            candidates.Add(FileCategory(CacheCleanKind.OldRobloxLogs,
                ListOldRobloxLogs(), null));

            return candidates;
        }

        private static CacheCleanCandidate FileCategory(
            CacheCleanKind kind, List<FileInfo> files, string? unavailableReason)
        {
            long bytes = 0;
            foreach (FileInfo file in files)
            {
                try { bytes += file.Length; } catch { /* vanished mid-scan */ }
            }

            return new CacheCleanCandidate
            {
                Kind = kind,
                Bytes = bytes,
                ItemCount = files.Count,
                UnavailableReason = unavailableReason
            };
        }

        private static async Task<CacheCleanCandidate> ScanOldVersionsAsync(
            string? deploymentReason, CancellationToken cancellationToken)
        {
            if (deploymentReason is not null)
            {
                return new CacheCleanCandidate
                {
                    Kind = CacheCleanKind.OldVersionFolders,
                    UnavailableReason = deploymentReason
                };
            }

            Dictionary<VersionProduct, string?>? latest = await FetchLatestGuidsAsync(cancellationToken);
            if (latest is null)
            {
                return new CacheCleanCandidate
                {
                    Kind = CacheCleanKind.OldVersionFolders,
                    UnavailableReason =
                        "Could not check the latest published versions (offline?), so old folders are kept."
                };
            }

            VersionDiskScan scan = await Task.Run(() => VersionDiskManager.Scan(latest), cancellationToken);
            return new CacheCleanCandidate
            {
                Kind = CacheCleanKind.OldVersionFolders,
                Bytes = scan.SafeBytes,
                ItemCount = scan.SafeFolders.Count
            };
        }

        private static async Task<Dictionary<VersionProduct, string?>?> FetchLatestGuidsAsync(
            CancellationToken cancellationToken)
        {
            var latest = new Dictionary<VersionProduct, string?>();

            foreach (VersionProduct product in new[]
                     { VersionProduct.Player, VersionProduct.Studio, VersionProduct.Vng })
            {
                try
                {
                    latest[product] =
                        await VersionDiskManager.FetchLatestGuidAsync(product, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Latest-version check failed for {product}; old-version cleanup unavailable");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return null;
                }
            }

            return latest;
        }

        /// <summary>
        /// Deletes the selected categories. The candidate list is
        /// re-derived at delete time for file categories (only the
        /// same guarded listings are used), and old version folders
        /// are re-scanned + re-validated by VersionDiskManager, so
        /// a stale scan can never widen what gets deleted.
        /// </summary>
        public static async Task<CacheCleanResult> CleanAsync(
            IReadOnlyCollection<CacheCleanKind> selected,
            CancellationToken cancellationToken = default)
        {
            long freed = 0;
            int deleted = 0, failed = 0;
            var notes = new List<string>();

            if (!Paths.Initialized || selected.Count == 0)
                return new CacheCleanResult();

            if (VersionDiskManager.IsDeploymentInProgress()
                && selected.Any(k => k is CacheCleanKind.OldVersionFolders
                    or CacheCleanKind.PackageDownloads or CacheCleanKind.TempFiles))
            {
                notes.Add("A deployment/update is in progress; version/download/temp cleaning was skipped.");
                selected = selected
                    .Where(k => k is not (CacheCleanKind.OldVersionFolders
                        or CacheCleanKind.PackageDownloads or CacheCleanKind.TempFiles))
                    .ToList();
            }

            foreach (CacheCleanKind kind in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (kind == CacheCleanKind.OldVersionFolders)
                {
                    Dictionary<VersionProduct, string?>? latest =
                        await FetchLatestGuidsAsync(cancellationToken);
                    if (latest is null)
                    {
                        notes.Add("Old version folders were kept: the latest-version check failed.");
                        continue;
                    }

                    VersionCleanupResult result = await Task.Run(() =>
                    {
                        VersionDiskScan scan = VersionDiskManager.Scan(latest);
                        return VersionDiskManager.Cleanup(
                            scan.SafeFolders.Select(f => f.FullPath).ToList(), latest);
                    }, cancellationToken);

                    freed += result.FreedBytes;
                    deleted += result.DeletedCount;
                    failed += result.FailedCount;
                    if (result.SkippedCount > 0)
                        notes.Add($"{result.SkippedCount} version folder(s) were kept because they became protected (current/pinned/in use).");
                    continue;
                }

                List<FileInfo> files = kind switch
                {
                    CacheCleanKind.PackageDownloads => ListTopLevelFiles(Paths.Downloads),
                    CacheCleanKind.ImageCache => ListAllFiles(ImageCacheDirectory),
                    CacheCleanKind.OldTideLogs => ListOldTideLogs(),
                    CacheCleanKind.TempFiles => ListTempFiles(),
                    CacheCleanKind.OldRobloxLogs => ListOldRobloxLogs(),
                    _ => new List<FileInfo>()
                };

                foreach (FileInfo file in files)
                {
                    long size = 0;
                    try { size = file.Length; } catch { /* gone already */ }

                    if (TryDeleteFile(file.FullName))
                    {
                        freed += size;
                        deleted++;
                    }
                    else if (File.Exists(file.FullName))
                    {
                        failed++;
                    }
                }
            }

            App.Logger.WriteLine(LOG_IDENT,
                $"Cache clean finished: freed {freed} bytes, deleted {deleted}, failed {failed}");

            return new CacheCleanResult
            {
                FreedBytes = freed,
                DeletedItems = deleted,
                FailedItems = failed,
                Notes = notes
            };
        }

        private static bool TryDeleteFile(string path)
        {
            try
            {
                if (IsReparsePoint(path))
                    return false;

                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
                return !File.Exists(path);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not delete cache file {Path.GetFileName(path)}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        // Guarded listings: the only files cleaning may ever touch.

        private static List<FileInfo> ListTopLevelFiles(string directory)
        {
            var files = new List<FileInfo>();
            try
            {
                if (!Directory.Exists(directory) || IsReparsePoint(directory))
                    return files;

                foreach (FileInfo file in new DirectoryInfo(directory).GetFiles())
                {
                    if (!IsReparsePoint(file.FullName))
                        files.Add(file);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not list {directory}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            return files;
        }

        private static List<FileInfo> ListAllFiles(string directory)
        {
            var files = new List<FileInfo>();
            CollectFiles(directory, files);
            return files;
        }

        private static void CollectFiles(string directory, List<FileInfo> files)
        {
            try
            {
                if (!Directory.Exists(directory) || IsReparsePoint(directory))
                    return;

                foreach (FileInfo file in new DirectoryInfo(directory).GetFiles())
                {
                    if (!IsReparsePoint(file.FullName))
                        files.Add(file);
                }

                foreach (string sub in Directory.EnumerateDirectories(directory))
                    CollectFiles(sub, files);
            }
            catch
            {
                // partial listing is fine; what was not listed is kept
            }
        }

        private static List<FileInfo> ListOldTideLogs()
        {
            var files = new List<FileInfo>();
            try
            {
                if (!Paths.Initialized || !Directory.Exists(Paths.Logs) || IsReparsePoint(Paths.Logs))
                    return files;

                string? current = App.Logger.FileLocation;

                files = new DirectoryInfo(Paths.Logs)
                    .GetFiles($"{App.ProjectName}_*.log")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Skip(KeepNewestTideLogs)
                    .Where(f => current is null
                        || !String.Equals(f.FullName, current, StringComparison.OrdinalIgnoreCase))
                    .Where(f => !IsReparsePoint(f.FullName))
                    .ToList();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not list old Tide logs");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            return files;
        }

        private static List<FileInfo> ListTempFiles()
        {
            // Everything under Tide's own temp folder except the
            // current log (temp-log mode) and anything modified in
            // the last hour (another Tide process may be using it).
            string? currentLog = App.Logger.FileLocation;
            DateTime cutoff = DateTime.UtcNow.AddHours(-1);

            return ListAllFiles(Paths.Temp)
                .Where(f => f.LastWriteTimeUtc < cutoff)
                .Where(f => currentLog is null
                    || !String.Equals(f.FullName, currentLog, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        private static List<FileInfo> ListOldRobloxLogs()
        {
            var files = new List<FileInfo>();
            try
            {
                string directory = ClientLogService.RobloxLogsDirectory;
                if (!Directory.Exists(directory) || IsReparsePoint(directory))
                    return files;

                DateTime cutoff = DateTime.UtcNow - RobloxLogMinAge;
                files = new DirectoryInfo(directory)
                    .GetFiles("*.log")
                    .Where(f => f.LastWriteTimeUtc < cutoff)
                    .Where(f => !IsReparsePoint(f.FullName))
                    .ToList();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not list old Roblox logs");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            return files;
        }
    }
}
