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

        /// <summary>
        /// Whether the redirect is fully in place: every domain has its own
        /// 127.0.0.1 marker line. A single leftover marker line (a partial
        /// edit, or one domain removed by hand) is not "set" - treating it
        /// as set left the other domain pointing at the real site while the
        /// launch proceeded as if the redirect were complete.
        /// </summary>
        public static bool IsSet()
        {
            try
            {
                if (!File.Exists(HostsPath))
                    return false;

                string[] lines = File.ReadAllLines(HostsPath);

                return Domains.All(domain => lines.Any(line =>
                    line.Contains(Marker, StringComparison.Ordinal)
                    && line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                        .Any(part => String.Equals(part, domain, StringComparison.OrdinalIgnoreCase))
                    && line.TrimStart().StartsWith("127.0.0.1", StringComparison.Ordinal)));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not read the hosts file");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        /// <summary>Whether any Tide marker line is present, complete or not.</summary>
        public static bool HasAnyMarker()
        {
            try
            {
                return File.Exists(HostsPath)
                    && File.ReadAllLines(HostsPath).Any(line => line.Contains(Marker, StringComparison.Ordinal));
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

                var (lines, encoding) = ReadLinesWithoutMarker();

                if (lines.Count > 0 && !String.IsNullOrWhiteSpace(lines[^1]))
                    lines.Add(String.Empty);

                foreach (string domain in Domains)
                    lines.Add($"127.0.0.1 {domain} {Marker}");

                return WriteLines(lines, encoding);
            }
            catch (UnauthorizedAccessException ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Writing the hosts file needs administrator rights");
                App.Logger.WriteException(LOG_IDENT, ex);
                return ClassicRedirectResult.ElevationRequired();
            }
            catch (Exception ex)
            {
                // An IOException here is usually the file being locked by
                // antivirus software, not a rights problem: reporting it as
                // "needs administrator rights" sent the user through an
                // elevation prompt that could not fix it either.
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

                var (all, encoding) = ReadHostsLines();
                var kept = all.Where(line => !line.Contains(Marker, StringComparison.Ordinal)).ToList();

                if (kept.Count == all.Count)
                    return ClassicRedirectResult.Success();

                return WriteLines(kept, encoding);
            }
            catch (UnauthorizedAccessException ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Writing the hosts file needs administrator rights");
                App.Logger.WriteException(LOG_IDENT, ex);
                return ClassicRedirectResult.ElevationRequired();
            }
            catch (Exception ex)
            {
                // An IOException here is usually the file being locked by
                // antivirus software, not a rights problem: reporting it as
                // "needs administrator rights" sent the user through an
                // elevation prompt that could not fix it either.
                App.Logger.WriteException(LOG_IDENT, ex);
                return ClassicRedirectResult.Failed(ex.Message);
            }
        }

        /// <summary>
        /// Removes a redirect left behind by an earlier session, but only when
        /// nothing classic is running anymore. The result is returned so the
        /// caller can surface a cleanup that needs administrator rights
        /// instead of silently leaving roblox.com pointing at this PC.
        /// </summary>
        public static ClassicRedirectResult CleanupStale()
        {
            try
            {
                if (!HasAnyMarker())
                    return ClassicRedirectResult.Success();

                if (IsClassicProcessRunning())
                    return ClassicRedirectResult.Success();

                App.Logger.WriteLine(LOG_IDENT, "Clearing the classic host redirect left behind by an earlier session");

                var result = Clear();

                if (result.Kind != ClassicRedirectResultKind.Success)
                    App.Logger.WriteLine(LOG_IDENT, $"Stale redirect cleanup did not complete: {result.Kind} {result.Message}");

                return result;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Stale redirect cleanup failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                return ClassicRedirectResult.Failed(ex.Message);
            }
        }

        private static bool IsClassicProcessRunning()
        {
            foreach (string name in new[] { "VoidstrapClient.WebServer", "Roblox" })
            {
                var processes = Process.GetProcessesByName(name);

                try
                {
                    if (processes.Length > 0)
                        return true;
                }
                finally
                {
                    foreach (var process in processes)
                        process.Dispose();
                }
            }

            return false;
        }

        private static (List<string> Lines, Encoding Encoding) ReadLinesWithoutMarker()
        {
            var (lines, encoding) = ReadHostsLines();
            return (lines.Where(line => !line.Contains(Marker, StringComparison.Ordinal)).ToList(), encoding);
        }

        /// <summary>
        /// Reads the hosts file preserving its encoding. The default
        /// File.ReadAllLines/WriteAllLines pair silently rewrites a
        /// non-UTF-8 (e.g. ANSI Japanese comment) hosts file with
        /// replacement characters; decoding non-UTF-8 bytes as Latin-1
        /// round-trips every byte exactly.
        /// </summary>
        private static (List<string> Lines, Encoding Encoding) ReadHostsLines()
        {
            if (!File.Exists(HostsPath))
                return (new List<string>(), new UTF8Encoding(false));

            byte[] bytes = File.ReadAllBytes(HostsPath);

            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return (SplitLines(new UTF8Encoding(true).GetString(bytes)), new UTF8Encoding(true));

            try
            {
                return (SplitLines(new UTF8Encoding(false, true).GetString(bytes)), new UTF8Encoding(false));
            }
            catch (DecoderFallbackException)
            {
                return (SplitLines(Encoding.Latin1.GetString(bytes)), Encoding.Latin1);
            }
        }

        private static List<string> SplitLines(string text)
        {
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();

            // a trailing newline produces a final empty element that is
            // not a real line; WriteAllLines adds the newline back
            if (lines.Count > 0 && lines[^1].Length == 0)
                lines.RemoveAt(lines.Count - 1);

            return lines;
        }

        private static ClassicRedirectResult WriteLines(List<string> lines, Encoding encoding)
        {
            // safety net: never write a hosts file that drops lines which were
            // already there and have nothing to do with Tide
            int existingUnrelated = 0;

            if (File.Exists(HostsPath))
                existingUnrelated = ReadHostsLines().Lines.Count(line => !line.Contains(Marker, StringComparison.Ordinal));

            int keptUnrelated = lines.Count(line => !line.Contains(Marker, StringComparison.Ordinal));

            if (existingUnrelated > 0 && keptUnrelated < existingUnrelated)
            {
                string message = $"Refused to write the hosts file because it would have dropped {existingUnrelated - keptUnrelated} unrelated line(s)";
                App.Logger.WriteLine(LOG_IDENT, message);
                return ClassicRedirectResult.Failed(message);
            }

            try
            {
                File.WriteAllLines(HostsPath, lines, encoding);
            }
            catch (UnauthorizedAccessException ex)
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

            FlushDnsCache();
            return ClassicRedirectResult.Success();
        }

        private static void FlushDnsCache()
        {
            try
            {
                // absolute System32 path: a bare "ipconfig.exe" would
                // be resolved through the working directory/PATH, and
                // this runs in the elevated setup process too
                using var process = Process.Start(new ProcessStartInfo(
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "ipconfig.exe"), "/flushdns")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
                process?.WaitForExit(5000);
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
    /// because this process has no UI of its own. With -classic-clear it
    /// instead removes the redirect (the stale-redirect cleanup that needs
    /// administrator rights).
    /// </summary>
    public static class ClassicSetupMode
    {
        private const string LOG_IDENT = "ClassicSetupMode";

        public static string ResultFilePath => Path.Combine(Path.GetTempPath(), "tide-classic-setup.txt");

        // First line of every result file this build writes. The
        // elevated writer and the non-elevated reader are the same
        // executable (the setup run is Tide.exe -classic-setup), so
        // requiring the marker keeps the two sides in step while
        // making a planted or stale-format file recognisable as
        // "not a result" instead of a fake success.
        private const string ResultMagic = "tide-classic-setup-result-v2";

        private const long MaxResultFileBytes = 64 * 1024;

        /// <summary>Deletes a result file left by an earlier run so the
        /// caller never reads a stale success. Deleting a planted
        /// symlink removes the link itself, never its target.</summary>
        public static void DeleteStaleResult()
        {
            try
            {
                if (File.Exists(ResultFilePath) || new FileInfo(ResultFilePath).LinkTarget is not null)
                    File.Delete(ResultFilePath);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not delete the stale setup result file");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>
        /// Whether the result path currently names something other
        /// than a plain regular file: a symlink/junction (reparse
        /// point, including a dangling one File.Exists reports as
        /// missing) or a directory. Neither side of the result
        /// protocol may follow such an entry: the writer runs
        /// elevated, so following a planted link would overwrite
        /// whatever it points at with administrator rights, and the
        /// reader would report a planted file as the setup outcome.
        /// </summary>
        private static bool IsReparsePointOrDirectory(string path)
        {
            try
            {
                if (new FileInfo(path).LinkTarget is not null)
                    return true;

                if (Directory.Exists(path))
                    return true;

                return File.Exists(path)
                    && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception ex)
            {
                // cannot tell what this entry is: refuse to treat it
                // as a plain result file
                App.Logger.WriteLine(LOG_IDENT, "Could not inspect the setup result file");
                App.Logger.WriteException(LOG_IDENT, ex);
                return true;
            }
        }

        /// <summary>
        /// The failure lines of the last setup run ("hosts=FAIL ...",
        /// "urlacl=FAIL ..."), or an empty list when it succeeded or no
        /// result file was written. A result path that is a reparse
        /// point/directory, oversized, or missing the marker line
        /// the elevated writer always writes is reported as a
        /// failure instead of being trusted.
        /// </summary>
        public static List<string> ReadFailures()
        {
            try
            {
                if (IsReparsePointOrDirectory(ResultFilePath))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Refusing to read the setup result: the result path is not a regular file");
                    return new List<string> { "result=FAIL the setup result file is not a regular file" };
                }

                if (!File.Exists(ResultFilePath))
                    return new List<string>();

                var lines = new List<string>();

                using (var stream = new FileStream(ResultFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length > MaxResultFileBytes)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Refusing to read the setup result: the result file is too large");
                        return new List<string> { "result=FAIL the setup result file is too large" };
                    }

                    using var reader = new StreamReader(stream, new UTF8Encoding(false));

                    while (reader.ReadLine() is string line)
                        lines.Add(line);
                }

                if (lines.Count == 0 || lines[0] != ResultMagic)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Refusing to trust the setup result: the marker line is missing");
                    return new List<string> { "result=FAIL the setup result file was not written by the setup run" };
                }

                return lines
                    .Skip(1)
                    .Where(line => line.Contains("=FAIL", StringComparison.Ordinal))
                    .ToList();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not read the setup result file");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new List<string>();
            }
        }

        /// <summary>
        /// Writes the result file from the elevated setup process.
        /// The file is created with FileMode.CreateNew and an
        /// existing reparse point is refused outright, so a symlink
        /// or hardlink planted at the predictable temp path is never
        /// followed or overwritten with administrator rights: a
        /// stale regular file (or a hardlink name, whose removal
        /// leaves the linked file untouched) is deleted first and
        /// the result is then created as a brand-new file, and if
        /// anything reappears at the path in between, CreateNew
        /// fails instead of writing through it.
        /// </summary>
        private static void WriteResultFile(List<string> lines)
        {
            try
            {
                if (IsReparsePointOrDirectory(ResultFilePath))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Refusing to write the setup result: the result path is not a regular file");
                    return;
                }

                if (File.Exists(ResultFilePath))
                    File.Delete(ResultFilePath);

                using var stream = new FileStream(ResultFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);

                if ((File.GetAttributes(ResultFilePath) & FileAttributes.ReparsePoint) != 0)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Refusing to write the setup result: the created file is a reparse point");
                    return;
                }

                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                writer.WriteLine(ResultMagic);

                foreach (string line in lines)
                    writer.WriteLine(line);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not write the setup result file");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public static void Run()
        {
            var lines = new List<string>();
            bool clearOnly = Environment.GetCommandLineArgs()
                .Any(arg => String.Equals(arg, "-classic-clear", StringComparison.OrdinalIgnoreCase));

            try
            {
                var redirect = clearOnly ? ClassicHostRedirect.Clear() : ClassicHostRedirect.Set();
                lines.Add(redirect.Kind == ClassicRedirectResultKind.Success
                    ? "hosts=OK"
                    : $"hosts=FAIL {redirect.Kind} {redirect.Message}");
            }
            catch (Exception ex)
            {
                lines.Add($"hosts=FAIL {ex.Message}");
            }

            if (!clearOnly)
            {
                try
                {
                    lines.Add(EnsureUrlAcl());
                }
                catch (Exception ex)
                {
                    lines.Add($"urlacl=FAIL {ex.Message}");
                }
            }

            WriteResultFile(lines);
        }

        private static string EnsureUrlAcl()
        {
            string user = $"{Environment.UserDomainName}\\{Environment.UserName}";

            // netsh fails when the reservation already exists, which made
            // every setup run after the first report urlacl=FAIL even
            // though port 80 was correctly reserved. Check first.
            var (showExit, showOutput) = RunNetsh("http show urlacl url=http://+:80/");

            if (showExit == 0
                && showOutput.Contains("http://+:80/", StringComparison.OrdinalIgnoreCase)
                && (showOutput.Contains(user, StringComparison.OrdinalIgnoreCase)
                    || showOutput.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase)))
            {
                return "urlacl=OK";
            }

            var (addExit, addOutput) = RunNetsh($"http add urlacl url=http://+:80/ user=\"{user}\"");

            if (addExit == 0)
                return "urlacl=OK";

            // error 183: the reservation was created between the check and
            // the add (or for a spelling of the user the check missed)
            if (addOutput.Contains("183", StringComparison.Ordinal))
                return "urlacl=OK";

            return $"urlacl=FAIL exit code {addExit} {addOutput.Trim()}";
        }

        private static (int ExitCode, string Output) RunNetsh(string arguments)
        {
            // absolute System32 path: a bare "netsh.exe" would be
            // resolved through the working directory/PATH, and this
            // process runs elevated
            var startInfo = new ProcessStartInfo(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "netsh.exe"), arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = Process.Start(startInfo)!;
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            process.WaitForExit();

            return (process.ExitCode, outputTask.GetAwaiter().GetResult() + errorTask.GetAwaiter().GetResult());
        }
    }
}
