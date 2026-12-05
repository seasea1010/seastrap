namespace Seastrap
{
    public enum ClassicRedirectResultKind
    {
        Success,
        ElevationRequired,
        Failed
    }

    public readonly struct ClassicRedirectResult
    {
        public ClassicRedirectResultKind Kind { get; }

        public string Message { get; }

        private ClassicRedirectResult(ClassicRedirectResultKind kind, string message)
        {
            Kind = kind;
            Message = message;
        }

        public static ClassicRedirectResult Success() => new(ClassicRedirectResultKind.Success, String.Empty);

        public static ClassicRedirectResult ElevationRequired() => new(ClassicRedirectResultKind.ElevationRequired, String.Empty);

        public static ClassicRedirectResult Failed(string message) => new(ClassicRedirectResultKind.Failed, message);
    }

    /// <summary>
    /// Points the old Roblox web domains at this PC through the Windows hosts
    /// file, so the classic clients talk to the local revival server instead
    /// of the real Roblox site. Every line Tide adds carries a marker comment
    /// so the change can be found and undone again.
    /// </summary>
    public static class ClassicHostRedirect
    {
        private const string LOG_IDENT = "ClassicHostRedirect";

        public const string Marker = "# TIDE-CLASSIC";

        public static readonly string[] Domains = { "www.roblox.com", "roblox.com" };

        public static string HostsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

        public static bool IsSet()
        {
            try
            {
                if (!File.Exists(HostsPath))
                    return false;

                return File.ReadAllLines(HostsPath).Any(line => line.Contains(Marker, StringComparison.Ordinal));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not read the hosts file");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        public static ClassicRedirectResult Set()
        {
            try
            {
                if (IsSet())
                    return ClassicRedirectResult.Success();

                var lines = ReadLinesWithoutMarker();

                if (lines.Count > 0 && !String.IsNullOrWhiteSpace(lines[^1]))
                    lines.Add(String.Empty);

                foreach (string domain in Domains)
                    lines.Add($"127.0.0.1 {domain} {Marker}");

                return WriteLines(lines);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                App.Logger.WriteLine(LOG_IDENT, "Writing the hosts file needs administrator rights");
                App.Logger.WriteException(LOG_IDENT, ex);
                return ClassicRedirectResult.ElevationRequired();
            }
            catch (Exception ex)
            {
                App.Logger.WriteException(LOG_IDENT, ex);
                return ClassicRedirectResult.Failed(ex.Message);
            }
        }

        public static ClassicRedirectResult Clear()
        {
            try
            {
                if (!File.Exists(HostsPath))
                    return ClassicRedirectResult.Success();

                string[] all = File.ReadAllLines(HostsPath);
                var kept = all.Where(line => !line.Contains(Marker, StringComparison.Ordinal)).ToList();

                if (kept.Count == all.Length)
                    return ClassicRedirectResult.Success();

                return WriteLines(kept);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                App.Logger.WriteLine(LOG_IDENT, "Writing the hosts file needs administrator rights");
                App.Logger.WriteException(LOG_IDENT, ex);
                return ClassicRedirectResult.ElevationRequired();
            }
            catch (Exception ex)
            {
                App.Logger.WriteException(LOG_IDENT, ex);
                return ClassicRedirectResult.Failed(ex.Message);
            }
        }

        /// <summary>
        /// Removes a redirect left behind by an earlier session, but only when
        /// nothing classic is running anymore.
        /// </summary>
        public static void CleanupStale()
        {
            try
            {
                if (!IsSet())
                    return;

                if (Process.GetProcessesByName("VoidstrapClient.WebServer").Length > 0)
                    return;

                if (Process.GetProcessesByName("Roblox").Length > 0)
                    return;

                App.Logger.WriteLine(LOG_IDENT, "Clearing the classic host redirect left behind by an earlier session");

                var result = Clear();

                if (result.Kind != ClassicRedirectResultKind.Success)
                    App.Logger.WriteLine(LOG_IDENT, $"Stale redirect cleanup did not complete: {result.Kind} {result.Message}");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Stale redirect cleanup failed");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static List<string> ReadLinesWithoutMarker()
        {
            if (!File.Exists(HostsPath))
                return new List<string>();

            return File.ReadAllLines(HostsPath)
                .Where(line => !line.Contains(Marker, StringComparison.Ordinal))
                .ToList();
        }

        private static ClassicRedirectResult WriteLines(List<string> lines)
        {
            // safety net: never write a hosts file that drops lines which were
            // already there and have nothing to do with Tide
            int existingUnrelated = 0;

            if (File.Exists(HostsPath))
                existingUnrelated = File.ReadAllLines(HostsPath).Count(line => !line.Contains(Marker, StringComparison.Ordinal));

            int keptUnrelated = lines.Count(line => !line.Contains(Marker, StringComparison.Ordinal));

            if (existingUnrelated > 0 && keptUnrelated < existingUnrelated)
            {
                string message = $"Refused to write the hosts file because it would have dropped {existingUnrelated - keptUnrelated} unrelated line(s)";
                App.Logger.WriteLine(LOG_IDENT, message);
                return ClassicRedirectResult.Failed(message);
            }

            try
            {
                File.WriteAllLines(HostsPath, lines);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                App.Logger.WriteLine(LOG_IDENT, "Writing the hosts file needs administrator rights");
                App.Logger.WriteException(LOG_IDENT, ex);
                return ClassicRedirectResult.ElevationRequired();
            }

            FlushDnsCache();
            return ClassicRedirectResult.Success();
        }

        private static void FlushDnsCache()
        {
            try
            {
                Process.Start(new ProcessStartInfo("ipconfig.exe", "/flushdns")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                })?.WaitForExit(5000);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not flush the DNS cache");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }
    }

    /// <summary>
    /// The one-shot elevated setup run (Tide.exe -classic-setup). It applies
    /// the classic host redirect and reserves the port 80 URL for the current
    /// user, then reports the outcome in a small text file in the temp folder
    /// because this process has no UI of its own.
    /// </summary>
    public static class ClassicSetupMode
    {
        private const string LOG_IDENT = "ClassicSetupMode";

        public static string ResultFilePath => Path.Combine(Path.GetTempPath(), "tide-classic-setup.txt");

        public static void Run()
        {
            var lines = new List<string>();

            try
            {
                var redirect = ClassicHostRedirect.Set();
                lines.Add(redirect.Kind == ClassicRedirectResultKind.Success
                    ? "hosts=OK"
                    : $"hosts=FAIL {redirect.Kind} {redirect.Message}");
            }
            catch (Exception ex)
            {
                lines.Add($"hosts=FAIL {ex.Message}");
            }

            try
            {
                string user = $"{Environment.UserDomainName}\\{Environment.UserName}";

                var startInfo = new ProcessStartInfo("netsh.exe", $"http add urlacl url=http://+:80/ user=\"{user}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var process = Process.Start(startInfo)!;
                string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
                process.WaitForExit();

                lines.Add(process.ExitCode == 0
                    ? "urlacl=OK"
                    : $"urlacl=FAIL exit code {process.ExitCode} {output.Trim()}");
            }
            catch (Exception ex)
            {
                lines.Add($"urlacl=FAIL {ex.Message}");
            }

            try
            {
                File.WriteAllLines(ResultFilePath, lines);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not write the setup result file");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }
    }
}
