namespace Seastrap.Utility
{
    public enum DefenderVerdict
    {
        Clean,
        Infected,
        Unavailable,
        Timeout,
        Error
    }

    public sealed record DefenderScanResult(DefenderVerdict Verdict, string Detail, int? ExitCode);

    /// <summary>
    /// On-demand Microsoft Defender scan of a single file (or folder)
    /// through MpCmdRun.exe, used as one layer of build integrity
    /// verification.
    ///
    /// MpCmdRun exit codes (documented behaviour):
    ///   0 = scan completed, no threats found
    ///   2 = scan completed, threats found
    ///   anything else = the scan itself failed (Defender disabled or
    ///   tamper-protected, another antivirus registered, service not
    ///   running, ...), typically an HRESULT such as 0x80004005 surfacing
    ///   as a negative exit code.
    ///
    /// As a secondary signal the captured output is also scanned for
    /// explicit threat wording, so a threat reported in text is never
    /// waved through just because the exit code looked clean. The
    /// negated clean wording ("found no threats") is excluded first.
    ///
    /// This never throws to the caller: every failure mode comes back as
    /// a verdict with a human-readable Detail, and is logged. A scan
    /// that could not run is Unavailable/Error, never silently Clean.
    /// </summary>
    public static class DefenderScanner
    {
        private const string LOG_IDENT = "DefenderScanner";

        private static readonly TimeSpan ScanTimeout = TimeSpan.FromMinutes(5);

        // strong, unambiguous threat wording. deliberately phrase-based
        // (not bare "threat"/"found") so the clean output line
        // "Scanning ... found no threats." cannot match.
        private static readonly string[] ThreatIndicators =
        {
            "threat detected",
            "threats detected",
            "detected threat",
            "threat found",
            "threats found",
            "malware detected",
            "virus detected",
            "infected file",
            "file is infected"
        };

        public static async Task<DefenderScanResult> ScanAsync(string path, CancellationToken ct)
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
                return new DefenderScanResult(DefenderVerdict.Error, $"Unexpected Defender scan failure: {ex.Message}", null);
            }
        }

        private static async Task<DefenderScanResult> ScanInternalAsync(string path, CancellationToken ct)
        {
            App.Logger.WriteLine(LOG_IDENT, $"Starting Defender scan of {path}");

            if (String.IsNullOrEmpty(path) || (!File.Exists(path) && !Directory.Exists(path)))
            {
                string detail = $"Scan target does not exist: {path}";
                App.Logger.WriteLine(LOG_IDENT, detail);
                return new DefenderScanResult(DefenderVerdict.Error, detail, null);
            }

            string? exe = LocateMpCmdRun();

            if (exe is null)
            {
                string detail = "MpCmdRun.exe not found under Program Files\\Windows Defender or ProgramData\\Microsoft\\Windows Defender\\Platform; Microsoft Defender appears to be unavailable on this machine.";
                App.Logger.WriteLine(LOG_IDENT, detail);
                return new DefenderScanResult(DefenderVerdict.Unavailable, detail, null);
            }

            App.Logger.WriteLine(LOG_IDENT, $"Using MpCmdRun at {exe}");

            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            // -ScanType 3 = custom scan of the -File target.
            // -DisableRemediation = report only; never let Defender
            // delete/quarantine the evidence out from under us (the
            // build quarantine step preserves it for inspection).
            startInfo.ArgumentList.Add("-Scan");
            startInfo.ArgumentList.Add("-ScanType");
            startInfo.ArgumentList.Add("3");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(path);
            startInfo.ArgumentList.Add("-DisableRemediation");

            using var process = new Process { StartInfo = startInfo };

            try
            {
                process.Start();
            }
            catch (Exception ex)
            {
                // e.g. Defender service disabled / tamper protection /
                // policy blocking MpCmdRun: surface it, never hide it.
                App.Logger.WriteLine(LOG_IDENT, $"Could not start MpCmdRun ({exe})");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new DefenderScanResult(DefenderVerdict.Error,
                    $"Could not start MpCmdRun.exe ({exe}): {ex.Message}. Microsoft Defender may be disabled or tamper-protected.", null);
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
                    App.Logger.WriteLine(LOG_IDENT, "Failed to kill MpCmdRun after timeout/cancellation");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }

                string detail = callerCancelled
                    ? $"Defender scan of {path} was cancelled by the caller; MpCmdRun was terminated."
                    : $"Defender scan of {path} did not finish within {ScanTimeout.TotalMinutes:0} minutes; MpCmdRun was terminated.";

                App.Logger.WriteLine(LOG_IDENT, detail);
                return new DefenderScanResult(DefenderVerdict.Timeout, detail, null);
            }

            string stdout = await SafeReadAsync(stdoutTask).ConfigureAwait(false);
            string stderr = await SafeReadAsync(stderrTask).ConfigureAwait(false);
            string output = (stdout + "\n" + stderr).Trim();
            int exitCode = process.ExitCode;

            App.Logger.WriteLine(LOG_IDENT, $"MpCmdRun exited with code {exitCode} (0x{exitCode:X8}) for {path}");

            string? indicator = FindThreatIndicator(output);

            DefenderScanResult result;

            if (exitCode == 2 || indicator is not null)
            {
                // exit code 2 is Defender's documented "threats found".
                // the text signal can only upgrade a result to Infected
                // (fail closed), never downgrade one.
                string why = exitCode == 2
                    ? "MpCmdRun reported threats found (exit code 2)"
                    : $"MpCmdRun output contains threat wording (\"{indicator}\") despite exit code {exitCode}";

                result = new DefenderScanResult(DefenderVerdict.Infected,
                    $"{why} for {path}. Output tail: {Tail(output)}", exitCode);
            }
            else if (exitCode == 0)
            {
                result = new DefenderScanResult(DefenderVerdict.Clean,
                    $"Microsoft Defender found no threats in {path}.", exitCode);
            }
            else
            {
                // includes HRESULT-style failures (e.g. 0x80004005) seen
                // when Defender is disabled, tamper-protected, or
                // replaced by another antivirus.
                result = new DefenderScanResult(DefenderVerdict.Error,
                    $"MpCmdRun failed with exit code {exitCode} (0x{exitCode:X8}) scanning {path}; Microsoft Defender may be disabled or tamper-protected. Output tail: {Tail(output)}",
                    exitCode);
            }

            App.Logger.WriteLine(LOG_IDENT, $"Verdict for {path}: {result.Verdict} (exit code {exitCode})");
            return result;
        }

        /// <summary>
        /// Finds MpCmdRun.exe. The versioned platform folder under
        /// ProgramData holds the current engine and is preferred; the
        /// Program Files copy is the fallback. Returns null when neither
        /// exists (Defender not installed / removed).
        /// </summary>
        private static string? LocateMpCmdRun()
        {
            try
            {
                string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                string platformRoot = Path.Combine(programData, "Microsoft", "Windows Defender", "Platform");

                if (Directory.Exists(platformRoot))
                {
                    // platform folders are version-named
                    // (e.g. 4.18.24090.11-0); newest name first, then
                    // newest write time as a tiebreak.
                    var candidates = new DirectoryInfo(platformRoot)
                        .GetDirectories()
                        .OrderByDescending(d => d.Name, StringComparer.OrdinalIgnoreCase)
                        .ThenByDescending(d => d.LastWriteTimeUtc);

                    foreach (DirectoryInfo dir in candidates)
                    {
                        string candidate = Path.Combine(dir.FullName, "MpCmdRun.exe");

                        if (File.Exists(candidate))
                            return candidate;
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not enumerate the Defender platform folder");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            try
            {
                string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string candidate = Path.Combine(programFiles, "Windows Defender", "MpCmdRun.exe");

                if (File.Exists(candidate))
                    return candidate;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not check the Program Files Defender folder");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return null;
        }

        private static string? FindThreatIndicator(string output)
        {
            if (String.IsNullOrEmpty(output))
                return null;

            foreach (string rawLine in output.Split('\n'))
            {
                string line = rawLine.Trim().ToLowerInvariant();

                // clean-result wording must never count as a threat:
                // "found no threats", "no threats were detected", ...
                if (line.Contains("no threat") || line.Contains("no malware") || line.Contains("no virus"))
                    continue;

                foreach (string indicator in ThreatIndicators)
                {
                    if (line.Contains(indicator))
                        return indicator;
                }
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
                App.Logger.WriteLine(LOG_IDENT, "Could not read MpCmdRun output");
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
