namespace Seastrap.Utility
{
    public enum ClamAvVerdict
    {
        Clean,
        Infected,
        Unavailable,
        Timeout,
        Error
    }

    public sealed record ClamAvScanResult(ClamAvVerdict Verdict, string Detail, int? ExitCode);

    /// <summary>
    /// On-demand ClamAV scan of a single file (or folder) through
    /// clamscan.exe, used as an extra, independent layer of build
    /// integrity verification alongside DefenderScanner. ClamAV is
    /// not bundled with Tide and is not part of Windows: when it is
    /// not installed the verdict is Unavailable (the layer is
    /// skipped), never silently Clean.
    ///
    /// clamscan exit codes (documented behaviour):
    ///   0 = no virus found
    ///   1 = virus(es) found
    ///   2 = an error occurred (including a missing/outdated virus
    ///       database, which needs a freshclam run)
    ///
    /// As a secondary signal the captured output is also scanned
    /// for "FOUND" lines and a non-zero "Infected files:" summary
    /// count, so a detection reported in text is never waved
    /// through just because the exit code looked clean. The text
    /// signal can only upgrade a result to Infected (fail closed),
    /// never downgrade one.
    ///
    /// ClamAV is slow (it loads its whole signature database on
    /// every invocation), so the timeout is 10 minutes, twice the
    /// Defender one. This never throws to the caller: every
    /// failure mode comes back as a verdict with a human-readable
    /// Detail, and is logged.
    /// </summary>
    public static class ClamAvScanner
    {
        private const string LOG_IDENT = "ClamAvScanner";

        private static readonly TimeSpan ScanTimeout = TimeSpan.FromMinutes(10);

        // cap how many FOUND lines are quoted in Detail: a badly
        // infected tree could otherwise produce an unbounded string.
        private const int MaxFoundLinesInDetail = 20;

        /// <summary>True when a clamscan.exe can be located on this machine.</summary>
        public static bool IsAvailable => LocateClamScan() is not null;

        public static async Task<ClamAvScanResult> ScanAsync(string path, CancellationToken ct)
        {
            try
            {
                return await ScanInternalAsync(path, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // last-resort guard: the contract is "never throw".
                App.Logger.WriteLine(LOG_IDENT, $"Unexpected failure scanning {path}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new ClamAvScanResult(ClamAvVerdict.Error, $"Unexpected ClamAV scan failure: {ex.Message}", null);
            }
        }

        private static async Task<ClamAvScanResult> ScanInternalAsync(string path, CancellationToken ct)
        {
            App.Logger.WriteLine(LOG_IDENT, $"Starting ClamAV scan of {path}");

            if (String.IsNullOrEmpty(path) || (!File.Exists(path) && !Directory.Exists(path)))
            {
                string detail = $"Scan target does not exist: {path}";
                App.Logger.WriteLine(LOG_IDENT, detail);
                return new ClamAvScanResult(ClamAvVerdict.Error, detail, null);
            }

            string? exe = LocateClamScan();

            if (exe is null)
            {
                string detail = "clamscan.exe not found under Program Files\\ClamAV or on PATH; ClamAV appears to be unavailable on this machine.";
                App.Logger.WriteLine(LOG_IDENT, detail);
                return new ClamAvScanResult(ClamAvVerdict.Unavailable, detail, null);
            }

            App.Logger.WriteLine(LOG_IDENT, $"Using clamscan at {exe}");

            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            // -r = recurse into subdirectories (harmless for a file).
            // --infected = print only infected files, so a clean
            // tree does not produce one "OK" line per file.
            // The summary is deliberately kept (no --no-summary):
            // its "Infected files:" count is parsed as a secondary
            // signal. clamscan is report-only by default; it never
            // deletes/quarantines unless --remove/--move is passed,
            // so the evidence is preserved for inspection.
            startInfo.ArgumentList.Add("-r");
            startInfo.ArgumentList.Add("--infected");
            startInfo.ArgumentList.Add(path);

            using var process = new Process { StartInfo = startInfo };

            try
            {
                process.Start();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not start clamscan ({exe})");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new ClamAvScanResult(ClamAvVerdict.Error,
                    $"Could not start clamscan.exe ({exe}): {ex.Message}.", null);
            }

            // drain both streams concurrently so a chatty scan cannot
            // deadlock on a full pipe buffer.
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ScanTimeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                bool callerCancelled = ct.IsCancellationRequested;

                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to kill clamscan after timeout/cancellation");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }

                string detail = callerCancelled
                    ? $"ClamAV scan of {path} was cancelled by the caller; clamscan was terminated."
                    : $"ClamAV scan of {path} did not finish within {ScanTimeout.TotalMinutes:0} minutes; clamscan was terminated.";

                App.Logger.WriteLine(LOG_IDENT, detail);
                return new ClamAvScanResult(ClamAvVerdict.Timeout, detail, null);
            }

            string stdout = await SafeReadAsync(stdoutTask).ConfigureAwait(false);
            string stderr = await SafeReadAsync(stderrTask).ConfigureAwait(false);
            string output = (stdout + "\n" + stderr).Trim();
            int exitCode = process.ExitCode;

            App.Logger.WriteLine(LOG_IDENT, $"clamscan exited with code {exitCode} for {path}");

            List<string> foundLines = ParseFoundLines(output);
            int? infectedSummaryCount = ParseInfectedSummaryCount(output);
            bool textSaysInfected = foundLines.Count > 0 || (infectedSummaryCount ?? 0) > 0;

            ClamAvScanResult result;

            if (exitCode == 1 || textSaysInfected)
            {
                // exit code 1 is clamscan's documented "virus(es)
                // found". the text signal can only upgrade a result
                // to Infected (fail closed), never downgrade one.
                string why = exitCode == 1
                    ? "clamscan reported infected file(s) (exit code 1)"
                    : $"clamscan output reports infected file(s) despite exit code {exitCode}";

                string found = foundLines.Count == 0
                    ? ""
                    : " Detections: " + String.Join("; ", foundLines.Take(MaxFoundLinesInDetail))
                        + (foundLines.Count > MaxFoundLinesInDetail
                            ? $"; and {foundLines.Count - MaxFoundLinesInDetail} more"
                            : "");

                result = new ClamAvScanResult(ClamAvVerdict.Infected,
                    $"{why} for {path}.{found} Output tail: {Tail(output)}", exitCode);
            }
            else if (exitCode == 0)
            {
                result = new ClamAvScanResult(ClamAvVerdict.Clean,
                    $"ClamAV found no infected files in {path}.", exitCode);
            }
            else
            {
                // exit code 2 (and anything else) means the scan
                // itself failed; the commonest cause is a missing
                // virus database that freshclam has never populated.
                result = new ClamAvScanResult(ClamAvVerdict.Error,
                    $"clamscan failed with exit code {exitCode} scanning {path}; the ClamAV virus database may be missing or outdated (run freshclam). Output tail: {Tail(output)}",
                    exitCode);
            }

            App.Logger.WriteLine(LOG_IDENT, $"Verdict for {path}: {result.Verdict} (exit code {exitCode})");
            return result;
        }

        /// <summary>
        /// Finds clamscan.exe: the standard installer locations
        /// (Program Files\ClamAV, then the 32-bit Program Files)
        /// first, then every PATH entry. Returns null when ClamAV
        /// is not installed.
        /// </summary>
        private static string? LocateClamScan()
        {
            try
            {
                foreach (Environment.SpecialFolder folder in new[]
                {
                    Environment.SpecialFolder.ProgramFiles,
                    Environment.SpecialFolder.ProgramFilesX86
                })
                {
                    string root = Environment.GetFolderPath(folder);

                    if (String.IsNullOrEmpty(root))
                        continue;

                    string candidate = Path.Combine(root, "ClamAV", "clamscan.exe");

                    if (File.Exists(candidate))
                        return candidate;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not check the Program Files ClamAV folder");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            try
            {
                string? pathVariable = Environment.GetEnvironmentVariable("PATH");

                if (!String.IsNullOrEmpty(pathVariable))
                {
                    foreach (string entry in pathVariable.Split(';'))
                    {
                        string directory = entry.Trim().Trim('"');

                        if (directory.Length == 0)
                            continue;

                        string candidate = Path.Combine(directory, "clamscan.exe");

                        if (File.Exists(candidate))
                            return candidate;
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not search PATH for clamscan.exe");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return null;
        }

        /// <summary>
        /// Detection lines look like
        /// "C:\path\file.dll: Win.Trojan.Example FOUND".
        /// </summary>
        private static List<string> ParseFoundLines(string output)
        {
            var found = new List<string>();

            if (String.IsNullOrEmpty(output))
                return found;

            foreach (string rawLine in output.Split('\n'))
            {
                string line = rawLine.Trim();

                if (line.EndsWith(" FOUND", StringComparison.Ordinal))
                    found.Add(line);
            }

            return found;
        }

        /// <summary>Parses the summary's "Infected files: N" line, if present.</summary>
        private static int? ParseInfectedSummaryCount(string output)
        {
            if (String.IsNullOrEmpty(output))
                return null;

            foreach (string rawLine in output.Split('\n'))
            {
                string line = rawLine.Trim();

                if (!line.StartsWith("Infected files:", StringComparison.OrdinalIgnoreCase))
                    continue;

                string value = line.Substring("Infected files:".Length).Trim();

                if (Int32.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count))
                    return count;
            }

            return null;
        }

        private static async Task<string> SafeReadAsync(Task<string> readTask)
        {
            try
            {
                return await readTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not read clamscan output");
                App.Logger.WriteException(LOG_IDENT, ex);
                return "";
            }
        }

        private static string Tail(string text, int maxLength = 600)
        {
            if (String.IsNullOrEmpty(text))
                return "(no output)";

            string flat = text.Replace("\r", " ").Replace("\n", " | ").Trim();
            return flat.Length <= maxLength ? flat : "..." + flat.Substring(flat.Length - maxLength);
        }
    }
}
