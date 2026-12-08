namespace Seastrap.Utility.Diagnostics
{
    public enum LogSourceKind
    {
        Tide,
        RobloxPlayer,
        RobloxStudio
    }

    public sealed class LogFileInfo
    {
        public LogSourceKind Source { get; init; }
        public string FullPath { get; init; } = String.Empty;
        public string Name { get; init; } = String.Empty;
        public long SizeBytes { get; init; }
        public DateTime LastWriteTime { get; init; }

        /// <summary>ComboBox display text; name only, never a full path with the user name.</summary>
        public string Display => $"{Name}  ({LastWriteTime:yyyy-MM-dd HH:mm})";
    }

    public sealed class LogTailResult
    {
        public IReadOnlyList<string> Lines { get; init; } = Array.Empty<string>();
        public bool Truncated { get; init; }
        public string? Error { get; init; }
    }

    public sealed class LogSummaryEntry
    {
        public string Category { get; init; } = String.Empty;
        public int Count { get; init; }
        public string Example { get; init; } = String.Empty;
    }

    public sealed class LogSummary
    {
        public int TotalLines { get; init; }
        public int ErrorLines { get; init; }
        public int WarningLines { get; init; }
        public IReadOnlyList<LogSummaryEntry> TopErrors { get; init; } = Array.Empty<LogSummaryEntry>();
        public string? Error { get; init; }
    }

    /// <summary>
    /// Items 81/82: list, tail, search and auto-summarise Tide's own
    /// logs and the Roblox client's logs
    /// (%LocalAppData%\Roblox\logs). Reads are bounded (tail of at
    /// most <see cref="MaxTailBytes"/> / <see cref="MaxTailLines"/>)
    /// so a multi-hundred-MB client log cannot hang the page, files
    /// are opened with FileShare.ReadWrite so a running client's
    /// live log can be read, and every line handed to the UI has
    /// already passed through <see cref="LogRedactor"/>.
    /// </summary>
    public static class ClientLogService
    {
        private const string LOG_IDENT = "ClientLogService";
        public const int MaxTailLines = 2000;
        private const long MaxTailBytes = 4L * 1024 * 1024;
        private const int MaxFilesPerSource = 30;

        public static string RobloxLogsDirectory =>
            Path.Combine(Paths.LocalAppData, "Roblox", "logs");

        public static IReadOnlyList<LogFileInfo> ListLogFiles()
        {
            var result = new List<LogFileInfo>();

            if (Paths.Initialized)
                AddFrom(result, Paths.Logs, LogSourceKind.Tide, "*.log");

            // Roblox names client logs like
            // 0.6xx.x_20240101T000000Z_Player_1234_last.log (and
            // _Studio_ for Studio). Match on that marker, newest first.
            AddFrom(result, RobloxLogsDirectory, LogSourceKind.RobloxPlayer, "*Player*.log");
            AddFrom(result, RobloxLogsDirectory, LogSourceKind.RobloxStudio, "*Studio*.log");

            return result
                .OrderByDescending(f => f.LastWriteTime)
                .ToList();
        }

        private static void AddFrom(List<LogFileInfo> result, string directory, LogSourceKind source, string pattern)
        {
            try
            {
                if (String.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                    return;

                foreach (FileInfo file in new DirectoryInfo(directory)
                             .GetFiles(pattern)
                             .OrderByDescending(f => f.LastWriteTime)
                             .Take(MaxFilesPerSource))
                {
                    result.Add(new LogFileInfo
                    {
                        Source = source,
                        FullPath = file.FullName,
                        Name = file.Name,
                        SizeBytes = file.Length,
                        LastWriteTime = file.LastWriteTime
                    });
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not list logs in {directory}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>
        /// Only files this service listed may be read: the path must
        /// sit directly inside Tide's Logs folder or the Roblox logs
        /// folder and end in .log. This keeps a tampered selection
        /// from turning the viewer into a general file reader.
        /// </summary>
        public static bool IsAllowedLogPath(string? path)
        {
            if (String.IsNullOrWhiteSpace(path))
                return false;

            try
            {
                string full = Path.GetFullPath(path);

                if (!full.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                    return false;

                string? dir = Path.GetDirectoryName(full);
                if (dir is null)
                    return false;

                foreach (string allowed in new[] { Paths.Initialized ? Paths.Logs : "", RobloxLogsDirectory })
                {
                    if (!String.IsNullOrEmpty(allowed)
                        && String.Equals(dir, Path.GetFullPath(allowed), StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        public static LogTailResult ReadTail(string path, int maxLines = MaxTailLines)
        {
            if (!IsAllowedLogPath(path))
                return new LogTailResult { Error = "Not an allowed log file." };

            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                bool truncated = stream.Length > MaxTailBytes;
                if (truncated)
                    stream.Seek(-MaxTailBytes, SeekOrigin.End);

                using var reader = new StreamReader(stream, Encoding.UTF8,
                    detectEncodingFromByteOrderMarks: true);

                if (truncated)
                    reader.ReadLine(); // drop the partial first line

                var lines = new Queue<string>();
                string? line;
                while ((line = reader.ReadLine()) is not null)
                {
                    lines.Enqueue(LogRedactor.Redact(line));
                    while (lines.Count > maxLines)
                    {
                        lines.Dequeue();
                        truncated = true;
                    }
                }

                return new LogTailResult { Lines = lines.ToList(), Truncated = truncated };
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not read log tail of {Path.GetFileName(path)}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new LogTailResult { Error = ex.Message };
            }
        }

        // ----------------------------------------------------------
        // Item 82: auto-summary. Heuristic, labelled as such in the
        // UI: count error/warning-looking lines and group repeated
        // errors by a normalised signature (timestamps, numbers and
        // hex ids stripped) so "the same failure 400 times" reads
        // as one entry with a count, with one redacted example.
        // ----------------------------------------------------------

        private static readonly string[] ErrorMarkers =
        {
            "error", "exception", "failed", "failure", "fatal", "crash",
            "エラー", "失敗", "例外"
        };

        private static readonly string[] WarningMarkers =
        {
            "warning", "warn", "警告"
        };

        public static LogSummary Summarize(IReadOnlyList<string> redactedLines)
        {
            int errors = 0, warnings = 0;
            var groups = new Dictionary<string, (int Count, string Example)>(StringComparer.OrdinalIgnoreCase);

            foreach (string line in redactedLines)
            {
                bool isError = ErrorMarkers.Any(m => line.Contains(m, StringComparison.OrdinalIgnoreCase));
                bool isWarning = !isError
                    && WarningMarkers.Any(m => line.Contains(m, StringComparison.OrdinalIgnoreCase));

                if (isWarning)
                    warnings++;

                if (!isError)
                    continue;

                errors++;
                string signature = NormalizeSignature(line);

                if (groups.TryGetValue(signature, out var existing))
                    groups[signature] = (existing.Count + 1, existing.Example);
                else
                    groups[signature] = (1, Truncate(line.Trim(), 300));
            }

            var top = groups
                .OrderByDescending(g => g.Value.Count)
                .Take(10)
                .Select(g => new LogSummaryEntry
                {
                    Category = Truncate(g.Key, 160),
                    Count = g.Value.Count,
                    Example = g.Value.Example
                })
                .ToList();

            return new LogSummary
            {
                TotalLines = redactedLines.Count,
                ErrorLines = errors,
                WarningLines = warnings,
                TopErrors = top
            };
        }

        private static string NormalizeSignature(string line)
        {
            string s = line;
            // timestamps / dates / times
            s = Regex.Replace(s, @"\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:?\d{2})?", "<time>");
            s = Regex.Replace(s, @"\b\d{2}:\d{2}:\d{2}(\.\d+)?\b", "<time>");
            // hex ids and plain numbers
            s = Regex.Replace(s, @"\b0x[0-9a-fA-F]+\b", "<hex>");
            s = Regex.Replace(s, @"\b[0-9a-fA-F]{8,}\b", "<id>");
            s = Regex.Replace(s, @"\b\d+\b", "<n>");
            s = Regex.Replace(s, @"\s+", " ").Trim();
            return s.Length == 0 ? line.Trim() : s;
        }

        private static string Truncate(string value, int max) =>
            value.Length <= max ? value : value.Substring(0, max) + "…";
    }
}
