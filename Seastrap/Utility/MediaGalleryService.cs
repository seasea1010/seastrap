using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;

namespace Seastrap.Utility
{
    public enum MediaKind
    {
        Image,
        Video
    }

    /// <summary>
    /// One screenshot or recording found under a discovered Roblox media
    /// folder. Instances only ever come from
    /// <see cref="MediaGalleryService.Scan"/>, and every file operation in
    /// the service re-validates the path against the discovered roots
    /// before touching it.
    /// </summary>
    public sealed class MediaItem
    {
        public string FullPath { get; }
        public string FileName { get; }
        public MediaKind Kind { get; }
        public long Length { get; }
        public DateTime LastWriteTime { get; }

        /// <summary>The discovered root this file was found under.</summary>
        public string Root { get; }

        public MediaItem(string fullPath, MediaKind kind, long length, DateTime lastWriteTime, string root)
        {
            FullPath = fullPath;
            FileName = Path.GetFileName(fullPath);
            Kind = kind;
            Length = length;
            LastWriteTime = lastWriteTime;
            Root = root;
        }
    }

    public sealed class MediaScanResult
    {
        public IReadOnlyList<MediaItem> Items { get; }
        public IReadOnlyList<string> Roots { get; }

        /// <summary>Matching files found before the display cap was applied.</summary>
        public int TotalFound { get; }

        public bool Truncated => TotalFound > Items.Count;

        /// <summary>Non-null when at least one root could not be read.</summary>
        public string? ErrorMessage { get; }

        public MediaScanResult(IReadOnlyList<MediaItem> items, IReadOnlyList<string> roots, int totalFound, string? errorMessage)
        {
            Items = items;
            Roots = roots;
            TotalFound = totalFound;
            ErrorMessage = errorMessage;
        }
    }

    /// <summary>
    /// Discovers and lists the screenshots and recordings Roblox saves
    /// locally, and performs the gallery's file operations (open, reveal,
    /// delete) with a hard path-safety rule: only files under a discovered
    /// Roblox media root are ever touched.
    ///
    /// Roblox saves in-game screenshots to Pictures\Roblox and recordings
    /// to Videos\Roblox under the user's known folders. The known folders
    /// can be redirected (OneDrive Known Folder Move), so discovery checks
    /// the resolved known folders first and then the plain profile-relative
    /// and OneDrive-relative variants, keeping only folders that exist.
    /// </summary>
    public static class MediaGalleryService
    {
        /// <summary>Newest files shown in the gallery; older ones are counted but not listed.</summary>
        public const int MaxItems = 300;

        // hard stop while scanning so a pathological folder (or a root
        // someone filled with unrelated media) cannot make the scan run
        // unbounded; far above MaxItems so the count stays meaningful
        private const int MaxScanned = 20000;

        private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp"
        };

        private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".webm", ".mov", ".mkv", ".avi", ".wmv"
        };

        /// <summary>
        /// Candidate Roblox media folders that actually exist, de-duplicated
        /// case-insensitively. Missing folders are simply absent from the
        /// result; an empty result means Roblox has not saved anything yet
        /// (or the folders were moved somewhere nonstandard).
        /// </summary>
        public static IReadOnlyList<string> DiscoverRoots()
        {
            var candidates = new List<string>();

            void Add(string? baseFolder)
            {
                if (!String.IsNullOrEmpty(baseFolder))
                    candidates.Add(Path.Combine(baseFolder, "Roblox"));
            }

            // resolved known folders first: these already follow OneDrive
            // Known Folder Move and other redirections
            Add(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
            Add(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));

            // plain profile-relative variants, in case the known folders
            // point somewhere else but Roblox wrote next to the profile
            string profile = Paths.UserProfile;
            if (!String.IsNullOrEmpty(profile))
            {
                Add(Path.Combine(profile, "Pictures"));
                Add(Path.Combine(profile, "Videos"));
            }

            // OneDrive variants for the case where the known folders were
            // not redirected but the folders live under OneDrive anyway
            string? oneDrive = Environment.GetEnvironmentVariable("OneDrive");
            if (!String.IsNullOrEmpty(oneDrive))
            {
                Add(Path.Combine(oneDrive, "Pictures"));
                Add(Path.Combine(oneDrive, "Videos"));
            }

            var roots = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string candidate in candidates)
            {
                string full;

                try
                {
                    full = Path.GetFullPath(candidate);
                }
                catch
                {
                    continue;
                }

                if (!seen.Add(full))
                    continue;

                try
                {
                    if (Directory.Exists(full))
                        roots.Add(full);
                }
                catch
                {
                    // an unreadable candidate is treated as absent; the
                    // scan reports errors for roots that do exist
                }
            }

            return roots;
        }

        /// <summary>
        /// True only when <paramref name="path"/> is a file strictly under
        /// one of <paramref name="roots"/> (the root itself does not count).
        /// Comparison is on fully normalized paths with a trailing
        /// separator on the root, so a sibling like "RobloxEvil" never
        /// matches the "Roblox" root.
        /// </summary>
        public static bool IsUnderRoots(string? path, IReadOnlyList<string> roots)
        {
            if (String.IsNullOrEmpty(path) || roots.Count == 0)
                return false;

            string full;

            try
            {
                full = Path.GetFullPath(path);
            }
            catch
            {
                return false;
            }

            foreach (string root in roots)
            {
                string normalizedRoot;

                try
                {
                    normalizedRoot = Path.GetFullPath(root);
                }
                catch
                {
                    continue;
                }

                if (!normalizedRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                    normalizedRoot += Path.DirectorySeparatorChar;

                if (full.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                    && full.Length > normalizedRoot.Length)
                    return true;
            }

            return false;
        }

        private static bool IsSafeFile(string path)
        {
            // re-validate against freshly discovered roots on every
            // operation: the item list may be stale, and nothing outside a
            // Roblox media folder may ever be opened or deleted from here
            if (!IsUnderRoots(path, DiscoverRoots()))
                return false;

            try
            {
                var info = new FileInfo(path);

                if (!info.Exists)
                    return false;

                // a symlink/junction inside the folder could point
                // anywhere; never follow one for open/delete
                if (info.LinkTarget is not null)
                    return false;

                // TryOpen hands the file to the shell, so re-check
                // the extension here as well as at scan time: only
                // the image/video types the gallery lists may be
                // opened, never an executable that appeared in (or
                // was swapped into) a media folder
                string extension = Path.GetExtension(path);

                return ImageExtensions.Contains(extension)
                    || VideoExtensions.Contains(extension);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Lists media under the discovered roots, newest first, capped at
        /// <see cref="MaxItems"/>. Safe to call on a background thread;
        /// per-root failures are reported in the result instead of thrown.
        /// </summary>
        public static MediaScanResult Scan(CancellationToken cancellationToken = default)
        {
            const string LOG_IDENT = "MediaGalleryService::Scan";

            var roots = DiscoverRoots();
            var items = new List<MediaItem>();
            string? errorMessage = null;
            int totalFound = 0;

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                // never descend through junctions/symlinks: they could
                // leave the discovered root
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
            };

            foreach (string root in roots)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    foreach (string path in Directory.EnumerateFiles(root, "*", options))
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        string extension = Path.GetExtension(path);
                        MediaKind kind;

                        if (ImageExtensions.Contains(extension))
                            kind = MediaKind.Image;
                        else if (VideoExtensions.Contains(extension))
                            kind = MediaKind.Video;
                        else
                            continue;

                        totalFound++;

                        if (items.Count >= MaxScanned)
                            continue;

                        try
                        {
                            var info = new FileInfo(path);

                            if (info.LinkTarget is not null)
                                continue;

                            items.Add(new MediaItem(path, kind, info.Length, info.LastWriteTime, root));
                        }
                        catch
                        {
                            // a file that vanished or cannot be stat'ed
                            // mid-scan is skipped, not fatal
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to scan '{root}'");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    errorMessage ??= ex.Message;
                }
            }

            var sorted = items
                .OrderByDescending(x => x.LastWriteTime)
                .ThenBy(x => x.FileName, StringComparer.CurrentCultureIgnoreCase)
                .Take(MaxItems)
                .ToList();

            return new MediaScanResult(sorted, roots, totalFound, errorMessage);
        }

        #region Thumbnails

        // decoded thumbnails keyed by path+size+mtime so a changed file
        // re-decodes; bounded by clearing wholesale when it grows too big
        // (thumbnails are cheap to rebuild and the gallery caps at 300)
        private static readonly Dictionary<string, BitmapSource> ThumbnailCache = new();
        private static readonly object ThumbnailCacheLock = new();
        private const int ThumbnailCacheLimit = 320;

        /// <summary>
        /// Decodes a downscaled thumbnail for an image without locking the
        /// file (shared read/write/delete, fully loaded into memory).
        /// Returns null for videos (no dependency-free frame extraction;
        /// the UI shows a placeholder) and for images WPF cannot decode.
        /// </summary>
        public static async Task<BitmapSource?> LoadThumbnailAsync(MediaItem item, int decodeWidth = 320, CancellationToken cancellationToken = default)
        {
            if (item.Kind != MediaKind.Image)
                return null;

            decodeWidth = Math.Clamp(decodeWidth, 16, 2048);

            string cacheKey = $"{item.FullPath}|{item.Length}|{item.LastWriteTime.Ticks}|{decodeWidth}";

            lock (ThumbnailCacheLock)
            {
                if (ThumbnailCache.TryGetValue(cacheKey, out var cached))
                    return cached;
            }

            BitmapSource? thumbnail = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    // read the bytes with sharing that permits Roblox (or
                    // the user) to overwrite/delete the file meanwhile
                    using var stream = new FileStream(item.FullPath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);

                    // a screenshot is never this big; do not pull an
                    // unbounded file into memory for a thumbnail
                    if (stream.Length > 64L * 1024 * 1024)
                        return null;

                    using var memory = new MemoryStream();
                    stream.CopyTo(memory);
                    memory.Position = 0;

                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.DecodePixelWidth = decodeWidth;
                    image.StreamSource = memory;
                    image.EndInit();
                    image.Freeze();
                    return (BitmapSource)image;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // corrupt or unsupported image (e.g. WebP without a
                    // codec): placeholder in the UI, not an error
                    return null;
                }
            }, cancellationToken).ConfigureAwait(false);

            if (thumbnail is not null)
            {
                lock (ThumbnailCacheLock)
                {
                    if (ThumbnailCache.Count >= ThumbnailCacheLimit)
                        ThumbnailCache.Clear();

                    ThumbnailCache[cacheKey] = thumbnail;
                }
            }

            return thumbnail;
        }

        public static void ClearThumbnailCache()
        {
            lock (ThumbnailCacheLock)
                ThumbnailCache.Clear();
        }

        #endregion

        #region File operations

        /// <summary>Opens the file with its default application.</summary>
        public static bool TryOpen(MediaItem item, out string? error)
        {
            error = null;

            if (!IsSafeFile(item.FullPath))
            {
                error = "File is no longer under a discovered Roblox media folder.";
                return false;
            }

            try
            {
                Process.Start(new ProcessStartInfo(item.FullPath) { UseShellExecute = true });
                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("MediaGalleryService::TryOpen", $"Failed to open '{item.FullPath}'");
                App.Logger.WriteException("MediaGalleryService::TryOpen", ex);
                error = ex.Message;
                return false;
            }
        }

        /// <summary>Shows the file selected in Explorer.</summary>
        public static bool TryReveal(MediaItem item, out string? error)
        {
            error = null;

            if (!IsSafeFile(item.FullPath))
            {
                error = "File is no longer under a discovered Roblox media folder.";
                return false;
            }

            try
            {
                Utilities.OpenInExplorer(item.FullPath, select: true);
                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("MediaGalleryService::TryReveal", $"Failed to reveal '{item.FullPath}'");
                App.Logger.WriteException("MediaGalleryService::TryReveal", ex);
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Sends the file to the Recycle Bin via SHFileOperation
        /// (FO_DELETE + FOF_ALLOWUNDO), with no shell confirmation or error
        /// UI of its own: the caller confirms with the user first and
        /// reports failures. Returns false when the shell refused or the
        /// operation was aborted, so the caller can offer an explicitly
        /// confirmed permanent delete instead.
        /// </summary>
        public static bool TryDeleteToRecycleBin(MediaItem item, out string? error)
        {
            error = null;

            if (!IsSafeFile(item.FullPath))
            {
                error = "File is no longer under a discovered Roblox media folder.";
                return false;
            }

            try
            {
                var operation = new SHFILEOPSTRUCTW
                {
                    hwnd = IntPtr.Zero,
                    wFunc = FO_DELETE,
                    // SHFileOperation expects a double-null-terminated list
                    pFrom = item.FullPath + "\0\0",
                    pTo = null,
                    fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT,
                    fAnyOperationsAborted = false,
                    hNameMappings = IntPtr.Zero,
                    lpszProgressTitle = null
                };

                int result = SHFileOperationW(ref operation);

                if (result != 0 || operation.fAnyOperationsAborted)
                {
                    error = $"SHFileOperation failed with code {result}.";
                    return false;
                }

                // the shell reported success; make sure the file is
                // actually gone before the UI drops the entry
                if (File.Exists(item.FullPath))
                {
                    error = "The file still exists after the recycle operation.";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("MediaGalleryService::TryDeleteToRecycleBin", $"Failed to recycle '{item.FullPath}'");
                App.Logger.WriteException("MediaGalleryService::TryDeleteToRecycleBin", ex);
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Permanently deletes the file. Only for the fallback path where
        /// the Recycle Bin refused and the user explicitly confirmed a
        /// permanent delete.
        /// </summary>
        public static bool TryDeletePermanently(MediaItem item, out string? error)
        {
            error = null;

            if (!IsSafeFile(item.FullPath))
            {
                error = "File is no longer under a discovered Roblox media folder.";
                return false;
            }

            try
            {
                File.Delete(item.FullPath);
                return !File.Exists(item.FullPath);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("MediaGalleryService::TryDeletePermanently", $"Failed to delete '{item.FullPath}'");
                App.Logger.WriteException("MediaGalleryService::TryDeletePermanently", ex);
                error = ex.Message;
                return false;
            }
        }

        // CsWin32 would need new NativeMethods.txt entries for these; the
        // manual declaration keeps this file self-contained.
        private const uint FO_DELETE = 0x0003;
        private const ushort FOF_SILENT = 0x0004;
        private const ushort FOF_NOCONFIRMATION = 0x0010;
        private const ushort FOF_ALLOWUNDO = 0x0040;
        private const ushort FOF_NOERRORUI = 0x0400;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEOPSTRUCTW
        {
            public IntPtr hwnd;
            public uint wFunc;

            [MarshalAs(UnmanagedType.LPWStr)]
            public string pFrom;

            [MarshalAs(UnmanagedType.LPWStr)]
            public string? pTo;

            public ushort fFlags;

            [MarshalAs(UnmanagedType.Bool)]
            public bool fAnyOperationsAborted;

            public IntPtr hNameMappings;

            [MarshalAs(UnmanagedType.LPWStr)]
            public string? lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

        #endregion
    }
}
