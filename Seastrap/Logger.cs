namespace Seastrap
{
    public class Logger
    {
        // All state below is guarded by _lock. Log lines are written
        // synchronously under that lock: the previous async-void writer
        // could lose the tail of the log on Environment.Exit (exactly the
        // lines that explain a crash), let FlushAsync race the next write
        // on the same FileStream, and crash the process if a write failed
        // (an exception escaping async void is unhandled). History was
        // also mutated and enumerated from arbitrary threads without any
        // synchronisation.
        private readonly object _lock = new();
        private FileStream? _filestream;
        private bool _writeFailed = false;

        private const int MaxHistoryLines = 20000;

        public readonly List<string> History = new();
        public bool Initialized = false;
        public bool NoWriteMode = false;
        public string? FileLocation;

        public string AsDocument
        {
            get
            {
                lock (_lock)
                    return String.Join('\n', History);
            }
        }

        public void Initialize(bool useTempDir = false)
        {
            const string LOG_IDENT = "Logger::Initialize";

            string directory = useTempDir ? Paths.TempLogs : Path.Combine(Paths.Base, "Logs");
            string timestamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'");
            string filename = $"{App.ProjectName}_{timestamp}.log";
            string location = Path.Combine(directory, filename);

            bool showNoWriteDialog = false;

            lock (_lock)
            {
                WriteLineLocked(LOG_IDENT, $"Initializing at {location}");

                if (Initialized)
                {
                    WriteLineLocked(LOG_IDENT, "Failed to initialize because logger is already initialized");
                    return;
                }

                try
                {
                    Directory.CreateDirectory(directory);

                    // second-resolution timestamps collide when two Tide
                    // processes start in the same second; fall back to a
                    // suffixed name instead of giving up on file logging
                    // (App treats an uninitialized logger as a duplicate
                    // launch and terminates)
                    for (int attempt = 0; ; attempt++)
                    {
                        try
                        {
                            _filestream = new FileStream(location, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                            break;
                        }
                        catch (IOException) when (attempt < 2 && File.Exists(location))
                        {
                            string suffix = attempt == 0
                                ? Environment.ProcessId.ToString(CultureInfo.InvariantCulture)
                                : Guid.NewGuid().ToString("N")[..8];
                            location = Path.Combine(directory, $"{App.ProjectName}_{timestamp}-{suffix}.log");
                        }
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    if (NoWriteMode)
                        return;

                    WriteLineLocked(LOG_IDENT, $"Failed to initialize because cannot write to {directory}");
                    NoWriteMode = true;
                    showNoWriteDialog = true;
                }
                catch (Exception ex)
                {
                    // a logger that cannot open its file must not take
                    // startup down with it; History still works
                    WriteLineLocked(LOG_IDENT, "Failed to initialize log file");
                    WriteExceptionLocked(LOG_IDENT, ex);
                    return;
                }

                if (showNoWriteDialog)
                {
                    // shown after releasing the lock below
                }
                else
                {
                    FileLocation = location;
                    Initialized = true;
                    _writeFailed = false;

                    if (History.Count > 0)
                        WriteToLogLocked(string.Join("\r\n", History));

                    WriteLineLocked(LOG_IDENT, "Finished initializing!");
                }
            }

            if (showNoWriteDialog)
            {
                Frontend.ShowMessageBox(
                    String.Format(Strings.Logger_NoWriteMode, directory),
                    System.Windows.MessageBoxImage.Warning,
                    System.Windows.MessageBoxButton.OK
                );
                return;
            }

            CleanupOldLogs();
        }

        private void CleanupOldLogs()
        {
            const string LOG_IDENT = "Logger::Initialize";

            // delete older logs if there are more than 15; only ever
            // consider Tide's own log files, never anything else the
            // user may have put in the Logs folder
            if (!Paths.Initialized || !Directory.Exists(Paths.Logs))
                return;

            const int maxLogs = 15;

            FileInfo[] logs;

            try
            {
                logs = new DirectoryInfo(Paths.Logs).GetFiles($"{App.ProjectName}_*.log");
            }
            catch (Exception ex)
            {
                WriteLine(LOG_IDENT, "Failed to list old log files for cleanup");
                WriteException(LOG_IDENT, ex);
                return;
            }

            if (logs.Length <= maxLogs)
                return;

            foreach (FileInfo log in logs.OrderByDescending(log => log.LastWriteTimeUtc).Skip(maxLogs))
            {
                if (String.Equals(log.FullName, FileLocation, StringComparison.OrdinalIgnoreCase))
                    continue;

                WriteLine(LOG_IDENT, $"Cleaning up old log file '{log.Name}'");

                try
                {
                    log.Delete();
                }
                catch (Exception ex)
                {
                    WriteLine(LOG_IDENT, "Failed to delete log!");
                    WriteException(LOG_IDENT, ex);
                }
            }
        }

        private void WriteLineLocked(string identifier, string message)
        {
            // redact at write time, not only when sharing: the log
            // file, the in-memory history, the debug output and every
            // later export/gist/clipboard path all inherit this, so a
            // single careless caller logging a cookie/ticket/key
            // cannot put the raw secret on disk. Callers must still
            // never log secrets on purpose; this is the safety net.
            message = Utility.Diagnostics.LogRedactor.Redact(message);

            string timestamp = DateTime.UtcNow.ToString("s") + "Z";
            string outcon = $"{timestamp} [{identifier}] {message}";
            string outlog = outcon.Replace(Paths.UserProfile, "%UserProfile%", StringComparison.InvariantCultureIgnoreCase);

            Debug.WriteLine(outcon);

            History.Add(outlog);

            if (History.Count > MaxHistoryLines)
                History.RemoveRange(0, History.Count - MaxHistoryLines);

            WriteToLogLocked(outlog);
        }

        public void WriteLine(string identifier, string message)
        {
            lock (_lock)
                WriteLineLocked(identifier, message);
        }

        private void WriteExceptionLocked(string identifier, Exception ex)
        {
            var previousCulture = Thread.CurrentThread.CurrentUICulture;

            try
            {
                Thread.CurrentThread.CurrentUICulture = CultureInfo.InvariantCulture;

                string hresult = "0x" + ex.HResult.ToString("X8");

                WriteLineLocked(identifier, $"({hresult}) {ex}");
            }
            finally
            {
                Thread.CurrentThread.CurrentUICulture = previousCulture;
            }
        }

        public void WriteException(string identifier, Exception ex)
        {
            lock (_lock)
                WriteExceptionLocked(identifier, ex);
        }

        private void WriteToLogLocked(string message)
        {
            if (!Initialized || _writeFailed || _filestream is null)
                return;

            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes($"{message}\r\n");
                _filestream.Write(bytes, 0, bytes.Length);
                _filestream.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // stop trying to write to a broken stream (disk full,
                // folder deleted, ...) instead of failing on every line;
                // History keeps recording for the exception dialog
                _writeFailed = true;
                Debug.WriteLine($"Logger file write failed, continuing in memory only: {ex.Message}");
            }
        }
    }
}
