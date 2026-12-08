using System.Security.Cryptography;

namespace Seastrap.Utility
{
    internal sealed class VersionDiffResult
    {
        public string FromGuid { get; init; } = String.Empty;
        public string ToGuid { get; init; } = String.Empty;
        public int AddedCount { get; init; }
        public int RemovedCount { get; init; }
        public int ChangedCount { get; init; }
        public int UnchangedCount { get; init; }
        public long FromBytes { get; init; }
        public long ToBytes { get; init; }

        /// <summary>Sample lines ("+ path (size)", "- path", "~ path"),
        /// capped; the counts above are always complete.</summary>
        public List<string> Lines { get; init; } = new();

        public bool Truncated { get; init; }
    }

    /// <summary>
    /// Item 11: file-level diff between two installed version folders.
    /// Only folders already on disk are compared - Tide does not
    /// download a version just to diff it. Files are matched by
    /// relative path; a file counts as changed when its size differs,
    /// or, for executables/libraries (the files that decide behaviour),
    /// when its SHA-256 differs at the same size. Hashing every content
    /// asset would take minutes over several GB, so same-size content
    /// files count as unchanged; the UI wording says exactly that.
    /// Links are never followed.
    /// </summary>
    internal static class VersionDiffService
    {
        private const string LOG_IDENT = "VersionDiffService";
        private const int MaxLines = 200;
        private const long MaxHashBytes = 512L * 1024 * 1024;

        private sealed class FileEntry
        {
            public long Size;
            public string FullPath = String.Empty;
        }

        /// <summary>Installed version-* folders (complete or not), newest first.</summary>
        public static List<string> ListInstalledGuids()
        {
            var result = new List<string>();

            try
            {
                if (!Directory.Exists(Paths.Versions))
                    return result;

                foreach (string dir in Directory.GetDirectories(Paths.Versions))
                {
                    string name = Path.GetFileName(dir);

                    if (InstanceManager.IsUsableVersionGuid(name))
                        result.Add(name.ToLowerInvariant());
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to list installed version folders");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            result.Sort((a, b) =>
            {
                DateTime timeA = ExeTime(a);
                DateTime timeB = ExeTime(b);
                int byTime = timeB.CompareTo(timeA);
                return byTime != 0 ? byTime : String.Compare(a, b, StringComparison.Ordinal);
            });

            return result;
        }

        private static DateTime ExeTime(string guid)
        {
            try
            {
                string exe = Path.Combine(Paths.Versions, guid, "RobloxPlayerBeta.exe");

                if (!File.Exists(exe))
                    exe = Path.Combine(Paths.Versions, guid, "RobloxStudioBeta.exe");

                return File.Exists(exe) ? File.GetLastWriteTimeUtc(exe) : DateTime.MinValue;
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private static Dictionary<string, FileEntry> ScanFolder(string directory, CancellationToken cancellationToken)
        {
            var files = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>();
            pending.Push(directory);

            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string current = pending.Pop();

                IEnumerable<FileSystemInfo> entries;

                try
                {
                    entries = new DirectoryInfo(current).EnumerateFileSystemInfos().ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    try
                    {
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                            continue;

                        if ((entry.Attributes & FileAttributes.Directory) != 0)
                        {
                            pending.Push(entry.FullName);
                        }
                        else if (entry is FileInfo file)
                        {
                            string relative = Path.GetRelativePath(directory, file.FullName);
                            files[relative] = new FileEntry { Size = file.Length, FullPath = file.FullName };
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // unreadable entry: skipped, like the disk scan
                    }
                }
            }

            return files;
        }

        private static bool IsHashChecked(string relativePath)
        {
            string extension = Path.GetExtension(relativePath);
            return extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".dll", StringComparison.OrdinalIgnoreCase);
        }

        private static string? HashFile(string path, CancellationToken cancellationToken)
        {
            try
            {
                using var stream = File.OpenRead(path);
                using var sha = SHA256.Create();
                byte[] hash = sha.ComputeHash(stream);
                cancellationToken.ThrowIfCancellationRequested();
                return Convert.ToHexString(hash);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>
        /// Compares two installed folders. Synchronous heavy IO (and
        /// hashing of the executables): call on a background thread.
        /// Throws when either folder is missing.
        /// </summary>
        public static VersionDiffResult Diff(string fromGuid, string toGuid, CancellationToken cancellationToken = default)
        {
            if (!InstanceManager.IsUsableVersionGuid(fromGuid)
                || !InstanceManager.IsUsableVersionGuid(toGuid))
                throw new ArgumentException("Both versions must be usable version GUIDs");

            fromGuid = fromGuid.ToLowerInvariant();
            toGuid = toGuid.ToLowerInvariant();

            string fromDir = Path.Combine(Paths.Versions, fromGuid);
            string toDir = Path.Combine(Paths.Versions, toGuid);

            if (!Directory.Exists(fromDir) || !Directory.Exists(toDir))
                throw new DirectoryNotFoundException("Both versions must be installed to compare them");

            var fromFiles = ScanFolder(fromDir, cancellationToken);
            var toFiles = ScanFolder(toDir, cancellationToken);

            int added = 0, removed = 0, changed = 0, unchanged = 0;
            var lines = new List<string>();

            void AddLine(string line)
            {
                if (lines.Count < MaxLines)
                    lines.Add(line);
            }

            foreach (var pair in toFiles.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!fromFiles.TryGetValue(pair.Key, out var fromEntry))
                {
                    added++;
                    AddLine($"+ {pair.Key} ({FormatBytes(pair.Value.Size)})");
                    continue;
                }

                bool isChanged = fromEntry.Size != pair.Value.Size;

                if (!isChanged
                    && IsHashChecked(pair.Key)
                    && pair.Value.Size <= MaxHashBytes)
                {
                    string? fromHash = HashFile(fromEntry.FullPath, cancellationToken);
                    string? toHash = HashFile(pair.Value.FullPath, cancellationToken);

                    // an unreadable file proves nothing either way;
                    // only a definite hash mismatch counts as changed
                    isChanged = fromHash is not null && toHash is not null
                        && !String.Equals(fromHash, toHash, StringComparison.Ordinal);
                }

                if (isChanged)
                {
                    changed++;
                    AddLine($"~ {pair.Key} ({FormatBytes(fromEntry.Size)} -> {FormatBytes(pair.Value.Size)})");
                }
                else
                {
                    unchanged++;
                }
            }

            foreach (var pair in fromFiles.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (toFiles.ContainsKey(pair.Key))
                    continue;

                removed++;
                AddLine($"- {pair.Key} ({FormatBytes(pair.Value.Size)})");
            }

            return new VersionDiffResult
            {
                FromGuid = fromGuid,
                ToGuid = toGuid,
                AddedCount = added,
                RemovedCount = removed,
                ChangedCount = changed,
                UnchangedCount = unchanged,
                FromBytes = fromFiles.Values.Sum(x => x.Size),
                ToBytes = toFiles.Values.Sum(x => x.Size),
                Lines = lines,
                Truncated = added + removed + changed > lines.Count
            };
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 0)
                return "-" + FormatBytes(-bytes);

            if (bytes < 1024)
                return $"{bytes} B";

            if (bytes < 1024 * 1024)
                return $"{bytes / 1024.0:0.#} KB";

            if (bytes < 1024L * 1024 * 1024)
                return $"{bytes / (1024.0 * 1024):0.#} MB";

            return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
        }
    }
}
