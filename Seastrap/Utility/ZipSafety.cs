using ICSharpCode.SharpZipLib.Zip;

namespace Seastrap.Utility
{
    /// <summary>
    /// Pre-extraction safety validation for zip archives.
    ///
    /// This is defence-in-depth on top of whatever the extraction library does:
    /// before any entry is written to disk, the whole archive is enumerated and
    /// checked for zip-slip style entry names and zip-bomb style sizes.
    /// </summary>
    public static class ZipSafety
    {
        /// <summary>
        /// Enumerates the archive at <paramref name="zipPath"/> without extracting it.
        /// Returns false (and logs the reason under <paramref name="logIdent"/>) if any
        /// entry name is rooted/absolute or contains a ".." path segment, if the entry
        /// count exceeds <paramref name="maxEntries"/>, if the summed uncompressed size
        /// exceeds <paramref name="maxTotalUncompressedBytes"/>, or if the archive
        /// cannot be read at all. Never throws.
        /// </summary>
        public static bool ValidateArchive(string zipPath, int maxEntries, long maxTotalUncompressedBytes, string logIdent, bool allowLeadingRootSeparator = false)
            => ValidateArchive(zipPath, maxEntries, maxTotalUncompressedBytes, logIdent, allowLeadingRootSeparator, out _);

        public static bool ValidateArchive(string zipPath, int maxEntries, long maxTotalUncompressedBytes, string logIdent, bool allowLeadingRootSeparator, out long totalUncompressedBytes)
        {
            totalUncompressedBytes = 0;

            if (maxEntries <= 0 || maxTotalUncompressedBytes <= 0)
            {
                App.Logger.WriteLine(logIdent, $"Archive '{zipPath}' rejected: invalid validation limits");
                return false;
            }

            try
            {
                using var zipFile = new ZipFile(zipPath);

                int entryCount = 0;

                foreach (ZipEntry entry in zipFile)
                {
                    entryCount++;

                    if (entryCount > maxEntries)
                    {
                        App.Logger.WriteLine(logIdent, $"Archive '{zipPath}' rejected: entry count exceeds the limit of {maxEntries}");
                        return false;
                    }

                    string entryName = entry.Name;

                    // Roblox's own deployment packages use a leading
                    // backslash on directory entries (e.g. "\", "\plastic\").
                    // Rejecting those rejected every content package while
                    // RobloxApp.zip (no leading separator) extracted fine,
                    // producing a current-but-incomplete install missing
                    // PlatformContent\pc. When the caller opts in, a single
                    // leading separator is treated as relative; UNC/drive
                    // paths and ".." segments are still rejected below.
                    if (allowLeadingRootSeparator
                        && entryName.Length >= 1
                        && (entryName[0] == '/' || entryName[0] == '\\')
                        && !(entryName.Length >= 2 && (entryName[1] == '/' || entryName[1] == '\\')))
                    {
                        entryName = entryName[1..];
                    }

                    bool isRooted = Path.IsPathRooted(entryName)
                        || entryName.StartsWith('/')
                        || entryName.StartsWith('\\')
                        || (entryName.Length >= 2 && Char.IsLetter(entryName[0]) && entryName[1] == ':');

                    if (isRooted)
                    {
                        App.Logger.WriteLine(logIdent, $"Archive '{zipPath}' rejected: entry '{SanitizeForLog(entryName)}' is a rooted/absolute path");
                        return false;
                    }

                    string[] segments = entryName.Split(new char[] { '/', '\\' }, StringSplitOptions.None);

                    if (segments.Any(segment => segment == ".."))
                    {
                        App.Logger.WriteLine(logIdent, $"Archive '{zipPath}' rejected: entry '{SanitizeForLog(entryName)}' contains a '..' path segment");
                        return false;
                    }

                    // a ':' inside a segment is an NTFS alternate data
                    // stream ("file.txt:hidden") or a drive reference;
                    // neither can appear in a legitimate Windows package
                    // entry name, and extraction must never create one
                    if (segments.Any(segment => segment.Contains(':')))
                    {
                        App.Logger.WriteLine(logIdent, $"Archive '{zipPath}' rejected: entry '{SanitizeForLog(entryName)}' contains a ':' in a path segment");
                        return false;
                    }

                    // Windows strips trailing dots/spaces from each
                    // path component, so ".. " or "..." would reach
                    // the filesystem as ".." / "" even though the
                    // segment checks above saw neither; a segment
                    // ending in '.' or ' ' (other than "." itself)
                    // can never be a real Windows file name anyway.
                    // The other characters are invalid in Windows
                    // names and would only fail mid-extraction.
                    if (segments.Any(segment => segment != "."
                            && (segment.EndsWith('.') || segment.EndsWith(' ')
                                || segment.Any(c => c < 0x20 || c is '<' or '>' or '"' or '|' or '?' or '*'))))
                    {
                        App.Logger.WriteLine(logIdent, $"Archive '{zipPath}' rejected: entry '{SanitizeForLog(entryName)}' contains a segment Windows would normalize or reject");
                        return false;
                    }

                    // a Unix symlink entry (host system 3, file type
                    // 0xA000 in the high external attributes) must
                    // never be materialized inside an install folder,
                    // where a later entry or the client itself could
                    // follow it out of the folder
                    if (entry.HostSystem == 3
                        && ((entry.ExternalFileAttributes >> 16) & 0xF000) == 0xA000)
                    {
                        App.Logger.WriteLine(logIdent, $"Archive '{zipPath}' rejected: entry '{SanitizeForLog(entryName)}' is a symbolic link");
                        return false;
                    }

                    // an unknown uncompressed size (-1, e.g. a data
                    // descriptor the central directory does not
                    // resolve) must not slip past the total cap:
                    // extraction would write however much the entry
                    // actually expands to
                    if (entry.Size < 0)
                    {
                        App.Logger.WriteLine(logIdent, $"Archive '{zipPath}' rejected: entry '{SanitizeForLog(entryName)}' has an unknown uncompressed size");
                        return false;
                    }

                    // reserved DOS device names (CON, PRN, AUX, NUL,
                    // COM1-9, LPT1-9, with any extension) are not
                    // real files on Windows; extraction onto one
                    // fails or talks to a device instead
                    if (segments.Any(segment =>
                    {
                        string stem = segment.Split('.')[0];
                        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
                            || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
                            || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
                            || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
                            || (stem.Length == 4
                                && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                                    || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
                                && stem[3] >= '1' && stem[3] <= '9');
                    }))
                    {
                        App.Logger.WriteLine(logIdent, $"Archive '{zipPath}' rejected: entry '{SanitizeForLog(entryName)}' uses a reserved device name");
                        return false;
                    }

                    if (entry.Size > 0)
                    {
                        // compare before adding: a crafted entry size near
                        // long.MaxValue would overflow the running total
                        // back under the limit
                        if (entry.Size > maxTotalUncompressedBytes - totalUncompressedBytes)
                        {
                            App.Logger.WriteLine(logIdent, $"Archive '{zipPath}' rejected: total uncompressed size exceeds the limit of {maxTotalUncompressedBytes} bytes");
                            return false;
                        }

                        totalUncompressedBytes += entry.Size;
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(logIdent, $"Archive '{zipPath}' rejected: could not be validated");
                App.Logger.WriteException(logIdent, ex);
                return false;
            }
        }

        /// <summary>Entry names are archive-controlled; never let one
        /// forge extra log lines or flood the log.</summary>
        private static string SanitizeForLog(string entryName)
        {
            string cleaned = new string(entryName
                .Select(c => Char.IsControl(c) ? '?' : c)
                .ToArray());
            return cleaned.Length <= 200 ? cleaned : cleaned[..200] + "…";
        }
    }
}
