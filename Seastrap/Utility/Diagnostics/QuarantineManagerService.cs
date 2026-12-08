namespace Seastrap.Utility.Diagnostics
{
    public sealed class QuarantineEntry
    {
        public string FolderName { get; init; } = String.Empty;
        public string FullPath { get; init; } = String.Empty;
        public DateTime LastWriteTime { get; init; }
        public long Bytes { get; init; }
        public bool HasBuild { get; init; }
        public bool HasReportText { get; init; }
        public bool HasReportJson { get; init; }
        /// <summary>First lines of report.txt (redacted), for a quick look without opening files.</summary>
        public string ReportPreview { get; init; } = String.Empty;
    }

    /// <summary>
    /// Item 87: quarantine folder management. Lists the entries
    /// BuildQuarantine created under Paths.Quarantine, shows their
    /// size and report preview, and can delete an entry after the
    /// UI confirms. Deletion is confined to a direct child folder
    /// of Paths.Quarantine, never follows reparse points, and
    /// there is deliberately no "restore" action: a quarantined
    /// build failed integrity verification, so putting it back
    /// into Versions from here would defeat the quarantine.
    /// </summary>
    public static class QuarantineManagerService
    {
        private const string LOG_IDENT = "QuarantineManagerService";
        private const int PreviewLines = 12;

        public static IReadOnlyList<QuarantineEntry> ListEntries()
        {
            var entries = new List<QuarantineEntry>();

            try
            {
                if (!Paths.Initialized || !Directory.Exists(Paths.Quarantine)
                    || DiskUsageService.IsReparsePoint(Paths.Quarantine))
                    return entries;

                foreach (string folder in Directory.EnumerateDirectories(Paths.Quarantine))
                {
                    if (DiskUsageService.IsReparsePoint(folder))
                        continue;

                    var info = new DirectoryInfo(folder);
                    entries.Add(new QuarantineEntry
                    {
                        FolderName = info.Name,
                        FullPath = info.FullName,
                        LastWriteTime = info.LastWriteTime,
                        Bytes = MeasureBytes(folder),
                        HasBuild = Directory.Exists(Path.Combine(folder, "build")),
                        HasReportText = File.Exists(Path.Combine(folder, "report.txt")),
                        HasReportJson = File.Exists(Path.Combine(folder, "report.json")),
                        ReportPreview = ReadReportPreview(folder)
                    });
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not list quarantine entries");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return entries.OrderByDescending(e => e.LastWriteTime).ToList();
        }

        private static long MeasureBytes(string folder)
        {
            long bytes = 0;
            try
            {
                foreach (string file in Directory.EnumerateFiles(
                             folder, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (!DiskUsageService.IsReparsePoint(file))
                            bytes += new FileInfo(file).Length;
                    }
                    catch
                    {
                        // unreadable file: size is a lower bound
                    }
                }
            }
            catch
            {
                // partial size is fine for display
            }
            return bytes;
        }

        private static string ReadReportPreview(string folder)
        {
            try
            {
                string reportPath = Path.Combine(folder, "report.txt");
                if (!File.Exists(reportPath))
                    return String.Empty;

                var lines = new List<string>();
                using var reader = new StreamReader(reportPath);
                string? line;
                while (lines.Count < PreviewLines && (line = reader.ReadLine()) is not null)
                    lines.Add(LogRedactor.Redact(line));

                return String.Join("\n", lines);
            }
            catch
            {
                return String.Empty;
            }
        }

        /// <summary>
        /// True only for a direct child folder of Paths.Quarantine.
        /// </summary>
        public static bool IsQuarantineEntryPath(string? path)
        {
            if (String.IsNullOrWhiteSpace(path) || !Paths.Initialized)
                return false;

            try
            {
                string full = Path.GetFullPath(path);
                string? parent = Path.GetDirectoryName(full);
                return parent is not null
                       && String.Equals(parent, Path.GetFullPath(Paths.Quarantine),
                           StringComparison.OrdinalIgnoreCase)
                       && !String.Equals(full, Path.GetFullPath(Paths.Quarantine),
                           StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Permanently deletes one quarantine entry. Returns false
        /// (and deletes nothing) for anything that is not a direct
        /// child folder of the quarantine root or is a link.
        /// </summary>
        public static bool DeleteEntry(string path)
        {
            if (!IsQuarantineEntryPath(path) || !Directory.Exists(path)
                || DiskUsageService.IsReparsePoint(path))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Refusing to delete non-quarantine path {path}");
                return false;
            }

            try
            {
                // Clear read-only attributes so evidence files do not
                // block deletion, without following links: a linked
                // child is left alone and will fail the delete,
                // which is reported instead of forced.
                foreach (string file in Directory.EnumerateFiles(
                             path, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (!DiskUsageService.IsReparsePoint(file))
                            File.SetAttributes(file, FileAttributes.Normal);
                    }
                    catch
                    {
                        // deletion below will surface the failure
                    }
                }

                Directory.Delete(path, recursive: true);
                bool gone = !Directory.Exists(path);
                App.Logger.WriteLine(LOG_IDENT,
                    $"Deleted quarantine entry {Path.GetFileName(path)}: {gone}");
                return gone;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not delete quarantine entry {path}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }
    }
}
