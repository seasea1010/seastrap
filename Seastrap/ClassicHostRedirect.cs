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

        /// <summary>
        /// HTTP.sys URL prefixes the classic web server may bind in
        /// its fallback mode, and the reservations the elevated
        /// setup grants for them: exactly the two redirected host
        /// names on port 80. The previous strong-wildcard prefix
        /// (http://+:80/) accepted every Host header on every
        /// network interface, exposing the revival server to the
        /// whole LAN; explicit host names at least confine it to
        /// requests addressed to the redirected domains. The
        /// primary mode binds loopback only and needs no
        /// reservation at all (see ClassicClients).
        /// </summary>
        public static readonly string[] UrlAclPrefixes =
        {
            "http://www.roblox.com:80/",
            "http://roblox.com:80/"
        };

        /// <summary>The strong-wildcard reservation older builds
        /// created. The elevated setup removes it (when it belongs
        /// to the current user alone) so it does not linger as a
        /// standing grant to bind port 80 for any host name.</summary>
        public const string LegacyUrlAclPrefix = "http://+:80/";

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
                if (IsClassicProcessRunning())
                    return ClassicRedirectResult.Success();

                if (!HasAnyMarker())
                {
                    // The hosts lines are gone but a port-80 URL
                    // reservation from an earlier session may still
                    // be standing. Removing it needs administrator
                    // rights, so surface the same warning/clear path
                    // as a leftover redirect instead of leaving the
                    // grant in place silently.
                    if (ClassicSetupMode.HasAnyTideUrlAcl())
                    {
                        App.Logger.WriteLine(LOG_IDENT, "A classic port-80 URL reservation is left behind; it needs administrator rights to remove");
                        return ClassicRedirectResult.ElevationRequired();
                    }

                    return ClassicRedirectResult.Success();
                }

                App.Logger.WriteLine(LOG_IDENT, "Clearing the classic host redirect left behind by an earlier session");

                var result = Clear();

                if (result.Kind != ClassicRedirectResultKind.Success)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Stale redirect cleanup did not complete: {result.Kind} {result.Message}");
                    return result;
                }

                if (ClassicSetupMode.HasAnyTideUrlAcl())
                {
                    App.Logger.WriteLine(LOG_IDENT, "Classic host redirect cleared, but a port-80 URL reservation remains; it needs administrator rights to remove");
                    return ClassicRedirectResult.ElevationRequired();
                }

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
                if (process is not null && !process.WaitForExit(5000))
                {
                    // disposing the Process object would not stop
                    // it; do not leave a hung ipconfig behind
                    try { process.Kill(true); } catch { }
                    App.Logger.WriteLine(LOG_IDENT, "ipconfig /flushdns timed out and was stopped");
                }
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
    /// the classic host redirect, reserves the two explicit-host-name
    /// port 80 URLs for the current user and removes the legacy
    /// strong-wildcard reservation, then reports the outcome in a small
    /// text file in the temp folder because this process has no UI of
    /// its own. With -classic-clear it instead removes the redirect and
    /// every URL reservation Tide created (the stale-redirect cleanup
    /// that needs administrator rights).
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

            // Both modes manage the URL reservations: setup grants
            // the two explicit-host-name reservations (and removes
            // the legacy strong-wildcard one), clear removes every
            // reservation Tide created so none is left standing
            // after the redirect is gone.
            try
            {
                lines.AddRange(clearOnly ? DeleteUrlAcls() : EnsureUrlAcls());
            }
            catch (Exception ex)
            {
                lines.Add($"urlacl=FAIL {ex.Message}");
            }

            WriteResultFile(lines);
        }

        private static string CurrentUser => $"{Environment.UserDomainName}\\{Environment.UserName}";

        /// <summary>
        /// Whether any Tide port-80 URL reservation (explicit host
        /// names or the legacy wildcard) currently grants the
        /// current user listen rights. Works without elevation
        /// when netsh allows it; when the query itself fails the
        /// answer is "unknown", reported as false and logged, so
        /// callers never prompt for elevation on a guess.
        /// </summary>
        public static bool HasAnyTideUrlAcl()
        {
            try
            {
                var (exit, output) = RunNetsh("http show urlacl");

                if (exit != 0)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not query URL reservations (netsh exit code {exit}); assuming none are left behind");
                    return false;
                }

                string[] prefixes = ClassicHostRedirect.UrlAclPrefixes
                    .Append(ClassicHostRedirect.LegacyUrlAclPrefix).ToArray();

                return prefixes.Any(prefix => ReservationBlockGrantsCurrentUser(output, prefix));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not query URL reservations");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        /// <summary>
        /// Whether the legacy strong-wildcard reservation is still
        /// standing and granted to the current user alone, i.e. the
        /// elevated setup can remove it. A shared legacy reservation
        /// is not reported here: prompting for elevation on every
        /// launch for a reservation Tide must not delete would only
        /// train the user to click through the prompt.
        /// </summary>
        public static bool HasDeletableLegacyUrlAcl()
        {
            try
            {
                var (exit, output) = RunNetsh(
                    $"http show urlacl url={ClassicHostRedirect.LegacyUrlAclPrefix}");

                if (exit != 0
                    || !output.Contains(ClassicHostRedirect.LegacyUrlAclPrefix, StringComparison.OrdinalIgnoreCase))
                    return false;

                bool mine = output.Contains(CurrentUser, StringComparison.OrdinalIgnoreCase)
                    || output.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase);
                int grantees = output.Split(new[] { "SDDL" }, StringSplitOptions.None).Length - 1;

                return mine && grantees <= 1;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not query the legacy URL reservation");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        /// <summary>Whether both explicit-host-name reservations
        /// the fallback web-server mode needs are already granted
        /// to the current user.</summary>
        public static bool HasHostnameUrlAcls()
        {
            try
            {
                var (exit, output) = RunNetsh("http show urlacl");

                if (exit != 0)
                    return false;

                return ClassicHostRedirect.UrlAclPrefixes.All(prefix =>
                    ReservationBlockGrantsCurrentUser(output, prefix));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not query URL reservations");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        /// <summary>
        /// Whether the reservation block for one prefix in
        /// "netsh http show urlacl" output grants the current user.
        /// Checked per blank-line-separated block so a prefix from
        /// one reservation and the user name from another cannot
        /// combine into a false positive.
        /// </summary>
        private static bool ReservationBlockGrantsCurrentUser(string showOutput, string prefix)
        {
            foreach (string block in showOutput.Split(
                new[] { "\r\n\r\n", "\n\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (block.Contains(prefix, StringComparison.OrdinalIgnoreCase)
                    && (block.Contains(CurrentUser, StringComparison.OrdinalIgnoreCase)
                        || block.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }

            return false;
        }

        private static List<string> EnsureUrlAcls()
        {
            var lines = new List<string>();

            foreach (string prefix in ClassicHostRedirect.UrlAclPrefixes)
                lines.Add(EnsureUrlAcl(prefix));

            // the legacy strong-wildcard grant is removed on every
            // setup run, not just on clear, so upgrading Tide is
            // enough to retire it
            lines.Add(DeleteUrlAcl(ClassicHostRedirect.LegacyUrlAclPrefix, legacy: true));

            return lines;
        }

        private static List<string> DeleteUrlAcls()
        {
            var lines = new List<string>();

            foreach (string prefix in ClassicHostRedirect.UrlAclPrefixes)
                lines.Add(DeleteUrlAcl(prefix, legacy: false));

            lines.Add(DeleteUrlAcl(ClassicHostRedirect.LegacyUrlAclPrefix, legacy: true));

            return lines;
        }

        private static string EnsureUrlAcl(string prefix)
        {
            string user = CurrentUser;

            // netsh fails when the reservation already exists, which made
            // every setup run after the first report urlacl=FAIL even
            // though port 80 was correctly reserved. Check first.
            var (showExit, showOutput) = RunNetsh($"http show urlacl url={prefix}");

            if (showExit == 0
                && showOutput.Contains(prefix, StringComparison.OrdinalIgnoreCase)
                && (showOutput.Contains(user, StringComparison.OrdinalIgnoreCase)
                    || showOutput.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase)))
            {
                return "urlacl=OK";
            }

            var (addExit, addOutput) = RunNetsh($"http add urlacl url={prefix} user=\"{user}\"");

            if (addExit == 0)
                return "urlacl=OK";

            // error 183: the reservation was created between the check and
            // the add (or for a spelling of the user the check missed)
            if (addOutput.Contains("183", StringComparison.Ordinal))
                return "urlacl=OK";

            return $"urlacl=FAIL {prefix} exit code {addExit} {addOutput.Trim()}";
        }

        /// <summary>
        /// Removes one URL reservation, but only when the current
        /// user is its sole grantee: deleting a reservation removes
        /// every user's grant on it, and a reservation shared with
        /// (or owned by) someone else may be another program's.
        /// A shared reservation is reported as KEPT (logged, not a
        /// setup failure) rather than silently left or forcibly
        /// taken away.
        /// </summary>
        private static string DeleteUrlAcl(string prefix, bool legacy)
        {
            string tag = legacy ? "urlacl-legacy" : "urlacl";
            var (showExit, showOutput) = RunNetsh($"http show urlacl url={prefix}");

            if (showExit != 0 || !showOutput.Contains(prefix, StringComparison.OrdinalIgnoreCase))
                return $"{tag}=OK";

            bool mine = showOutput.Contains(CurrentUser, StringComparison.OrdinalIgnoreCase)
                || showOutput.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase);

            // one SDDL block per grantee, in every netsh locale
            int grantees = showOutput.Split(new[] { "SDDL" }, StringSplitOptions.None).Length - 1;

            if (!mine || grantees > 1)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    $"Keeping URL reservation {prefix}: it is not granted to the current user alone ({grantees} grantee(s))");
                return $"{tag}=KEPT {prefix} is shared with or owned by another user";
            }

            var (deleteExit, deleteOutput) = RunNetsh($"http delete urlacl url={prefix}");

            if (deleteExit == 0)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Removed URL reservation {prefix}");
                return $"{tag}=OK";
            }

            return $"{tag}=FAIL {prefix} exit code {deleteExit} {deleteOutput.Trim()}";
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

            using var process = Process.Start(startInfo);

            if (process is null)
                return (-1, "netsh.exe did not start");

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();

            // bounded wait: this runs in the elevated setup
            // process while the UI waits for it, so a hung netsh
            // must not hang the whole setup (and its UAC-elevated
            // process) forever
            if (!process.WaitForExit(30000))
            {
                try { process.Kill(true); } catch { }
                App.Logger.WriteLine(LOG_IDENT, $"netsh timed out: {arguments}");
                return (-1, "netsh.exe timed out");
            }

            return (process.ExitCode, outputTask.GetAwaiter().GetResult() + errorTask.GetAwaiter().GetResult());
        }
    }
}
