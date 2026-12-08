namespace Seastrap.Utility
{
    /// <summary>
    /// Owner-extendable denylist of stealer/exfiltration endpoints
    /// (webhook receivers, paste sites, file-drop hosts, tunnel
    /// domains) scanned for as embedded strings in staged-build
    /// binaries.
    ///
    /// The list lives at Paths.Base\StealerDomains.txt, created
    /// from a built-in template on first use. Format: one
    /// substring per line, '#' comments, blank lines ignored.
    /// Matching is case-insensitive substring, so an entry may be
    /// a bare domain ("pastebin.com") or domain+path
    /// ("discord.com/api/webhooks" -- deliberately path-scoped,
    /// because discord.com itself is a legitimate thing for a
    /// game client to mention). Entries shorter than 4 chars or
    /// containing whitespace are ignored (a 2-char entry would
    /// match half the tree). If the file exists, its contents are
    /// authoritative: deleting a default line really removes it,
    /// which is the owner's prerogative. If the file is missing
    /// or unreadable, the built-in defaults are used (and the
    /// template is re-created when possible).
    ///
    /// <see cref="LoadDomains"/> is a stable API: ProcessWatch
    /// egress checking uses the same list, matching observed
    /// host/URL text against these substrings. Keep its shape:
    /// lower-cased, de-duplicated, file order preserved.
    ///
    /// Scan calibration: a denylist hit in a binary that is NOT
    /// Roblox-signed is a Failure (StealerDomainEmbedded) -- an
    /// unsigned helper carrying a Discord-webhook / Telegram-bot /
    /// paste-drop endpoint has no business in a Roblox build. A
    /// hit in a Roblox-signed binary is a Warning: the genuine
    /// client could in principle embed e.g. a GitHub raw URL, and
    /// signed-genuine must not hard-fail. One finding per file,
    /// listing the matched entries (capped in Detail).
    ///
    /// Scan mechanics: every *.exe/*.dll/*.sys/*.ocx/*.cpl/*.scr/
    /// *.com in the tree, streamed in 1 MiB chunks with overlap
    /// (the player binary alone exceeds any sane slurp cap, and
    /// it is the most important file to scan), searching both
    /// ASCII and UTF-16LE encodings, case-insensitively. Per-file
    /// catch; enumeration does not follow reparse points.
    ///
    /// Diminishing returns / known limits: substring string
    /// scanning only catches endpoints stored in plaintext.
    /// Anything XOR-obfuscated, built at runtime, fetched from a
    /// config, or resolved via DNS-over-HTTPS sails past this --
    /// which is why ProcessWatch egress (same list, live traffic)
    /// and the import heuristics exist. This layer's value is
    /// cheap, explainable detection of the lazy majority of
    /// stealers, plus an owner-editable list that needs no
    /// rebuild when a new drop host shows up. It overlaps
    /// BuildHeuristics' built-in webhook string scan; the
    /// difference is owner extensibility and the signed/unsigned
    /// failure split.
    /// </summary>
    public static class StealerDomainDenylist
    {
        private const string LOG_IDENT = "StealerDomainDenylist";

        private const int MinEntryLength = 4;
        private const int MaxFilesEnumerated = 50_000;
        private const int MaxDomainsInDetail = 8;
        private const int ChunkBytes = 1024 * 1024;

        private static readonly string[] BinaryExtensions =
            { ".exe", ".dll", ".sys", ".ocx", ".cpl", ".scr", ".com" };

        /// <summary>Denylist file location (Paths.Base\StealerDomains.txt).</summary>
        public static string FilePath => Path.Combine(Paths.Base, "StealerDomains.txt");

        /// <summary>
        /// Built-in defaults, also written as the template file.
        /// Path-scoped where the bare domain is legitimate
        /// (discord.com), bare where the whole service is a drop
        /// point in this context.
        /// </summary>
        public static IReadOnlyList<string> DefaultDomains { get; } = new[]
        {
            // Webhook / bot exfiltration endpoints
            "discord.com/api/webhooks",
            "discordapp.com/api/webhooks",
            "canary.discord.com/api/webhooks",
            "ptb.discord.com/api/webhooks",
            "api.telegram.org",
            "webhook.site",
            "requestbin.com",
            "pipedream.net",
            // Paste sites (config / stolen-data drops)
            "pastebin.com",
            "paste.ee",
            "hastebin.com",
            "dpaste.com",
            "ix.io",
            "sprunge.us",
            // File-drop hosts
            "transfer.sh",
            "file.io",
            "gofile.io",
            "anonfiles.com",
            "0x0.st",
            "catbox.moe",
            "litterbox.catbox.moe",
            "filebin.net",
            "tmpfiles.org",
            "uguu.se",
            "bayfiles.com",
            // Raw-content / tunnel hosts commonly abused as C2
            "raw.githubusercontent.com",
            "ngrok.io",
            "ngrok-free.app",
            "trycloudflare.com",
            "serveo.net",
            "localtunnel.me",
        };

        private const string TemplateHeader =
            "# Tide stealer-domain denylist\r\n" +
            "# One substring per line. Lines starting with # are comments.\r\n" +
            "# Matching is case-insensitive substring, against embedded strings\r\n" +
            "# in build binaries and (via ProcessWatch) observed egress URLs.\r\n" +
            "# An entry may be a domain (pastebin.com) or domain+path\r\n" +
            "# (discord.com/api/webhooks). Entries under 4 characters or\r\n" +
            "# containing spaces are ignored. Deleting a line below really\r\n" +
            "# removes that default. Delete this file to restore defaults.\r\n" +
            "\r\n";

        private static readonly object CacheLock = new();
        private static IReadOnlyList<string>? _cached;
        private static DateTime _cachedWriteTimeUtc;
        private static long _cachedLength = -1;

        /// <summary>
        /// Loads the denylist (creating the template on first
        /// use), lower-cased and de-duplicated, file order
        /// preserved. Cached against the file's mtime/length so
        /// ProcessWatch can call this freely; owner edits are
        /// picked up on the next call after the file changes.
        /// Never throws; falls back to <see cref="DefaultDomains"/>.
        /// </summary>
        public static IReadOnlyList<string> LoadDomains()
        {
            try
            {
                if (!Paths.Initialized)
                    return DefaultDomains;

                EnsureTemplate();

                var info = new FileInfo(FilePath);
                if (!info.Exists)
                    return DefaultDomains;

                lock (CacheLock)
                {
                    if (_cached is not null &&
                        _cachedWriteTimeUtc == info.LastWriteTimeUtc &&
                        _cachedLength == info.Length)
                        return _cached;

                    var domains = Parse(File.ReadAllLines(FilePath));
                    _cached = domains;
                    _cachedWriteTimeUtc = info.LastWriteTimeUtc;
                    _cachedLength = info.Length;
                    return domains;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not load stealer-domain denylist; using defaults");
                App.Logger.WriteException(LOG_IDENT, ex);
                return DefaultDomains;
            }
        }

        private static List<string> Parse(IEnumerable<string> lines)
        {
            var domains = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                    continue;

                // Tolerate a trailing comment after the entry.
                int hash = line.IndexOf(" #", StringComparison.Ordinal);
                if (hash > 0)
                    line = line.Substring(0, hash).Trim();

                string entry = line.ToLowerInvariant();
                if (entry.Length < MinEntryLength || entry.Any(Char.IsWhiteSpace))
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Ignoring denylist entry '{line}' (too short or contains whitespace)");
                    continue;
                }

                if (seen.Add(entry))
                    domains.Add(entry);
            }

            return domains;
        }

        private static void EnsureTemplate()
        {
            try
            {
                if (File.Exists(FilePath))
                    return;

                string? directory = Path.GetDirectoryName(FilePath);
                if (!String.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                // CreateNew: if another Tide instance won the race,
                // its template is just as good.
                using var stream = new FileStream(FilePath, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                writer.Write(TemplateHeader);
                foreach (string domain in DefaultDomains)
                    writer.Write(domain + "\r\n");

                App.Logger.WriteLine(LOG_IDENT, $"Created stealer-domain denylist template at {FilePath}");
            }
            catch (IOException)
            {
                // Already exists (race) or Base not writable yet;
                // LoadDomains falls back to defaults if unreadable.
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not create stealer-domain denylist template");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>
        /// Scans every binary in the tree at <paramref name="root"/>
        /// for embedded denylist substrings (ASCII + UTF-16LE).
        /// Non-Roblox-signed hit: Failure. Roblox-signed hit:
        /// Warning. Never throws.
        /// </summary>
        public static HeuristicResult ScanStrings(string root,
            IReadOnlySet<string> robloxSignedRelativePaths)
        {
            var failures = new List<IntegrityFinding>();
            var warnings = new List<IntegrityFinding>();
            var result = new HeuristicResult(failures, warnings);

            if (String.IsNullOrEmpty(root) || !Directory.Exists(root))
                return result;

            IReadOnlyList<string> domains = LoadDomains();
            if (domains.Count == 0)
                return result;

            var robloxSigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (robloxSignedRelativePaths is not null)
            {
                foreach (string p in robloxSignedRelativePaths)
                    robloxSigned.Add(p.Replace('/', '\\').TrimStart('\\'));
            }

            // Pre-encode both needle forms once for the whole scan.
            var needles = domains
                .Select(d => (Domain: d, Ascii: Encoding.ASCII.GetBytes(d), Utf16: Encoding.Unicode.GetBytes(d)))
                .ToList();
            int overlap = needles.Max(n => n.Utf16.Length);

            List<string> files;
            try
            {
                files = EnumerateBinaries(root);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Enumeration of '{root}' failed; denylist scan skipped");
                App.Logger.WriteException(LOG_IDENT, ex);
                return result;
            }

            foreach (string relative in files)
            {
                try
                {
                    List<string> hits = ScanFile(Path.Combine(root, relative), needles, overlap);
                    if (hits.Count == 0)
                        continue;

                    bool signed = robloxSigned.Contains(relative);
                    string listed = String.Join(", ", hits.Take(MaxDomainsInDetail));
                    if (hits.Count > MaxDomainsInDetail)
                        listed += $", +{hits.Count - MaxDomainsInDetail} more";

                    var finding = new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                        "StealerDomainEmbedded",
                        signed
                            ? $"Roblox-signed binary embeds denylisted exfiltration endpoint string(s): {listed}. " +
                              "Report-only for signed binaries (a genuine client may mention such a host), " +
                              "but worth eyeballing in the quarantine report."
                            : $"Non-Roblox-signed binary embeds denylisted exfiltration endpoint string(s): {listed}. " +
                              "Webhook/paste/file-drop endpoints in unsigned code inside a Roblox build are " +
                              "the stealer shape; quarantine-worthy.");

                    if (signed)
                        warnings.Add(finding);
                    else
                        failures.Add(finding);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Denylist scan of '{relative}' failed; skipping file");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            App.Logger.WriteLine(LOG_IDENT,
                $"Denylist scan over {files.Count} binaries ({domains.Count} entries): " +
                $"{failures.Count} failure(s), {warnings.Count} warning(s)");
            return result;
        }

        private static List<string> ScanFile(string fullPath,
            List<(string Domain, byte[] Ascii, byte[] Utf16)> needles, int overlap)
        {
            var remaining = new List<(string Domain, byte[] Ascii, byte[] Utf16)>(needles);
            var hits = new List<string>();

            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, bufferSize: 81920, options: FileOptions.SequentialScan);

            byte[] buffer = new byte[ChunkBytes + overlap];
            int carry = 0;

            while (remaining.Count > 0)
            {
                int read = stream.Read(buffer, carry, ChunkBytes);
                if (read <= 0)
                    break;

                int length = carry + read;
                // ASCII-lowercase in place: correct for both the
                // ASCII needles and UTF-16LE (letter bytes are
                // lowered, the interleaved zero bytes untouched).
                // Needles are already lower-cased by LoadDomains.
                for (int i = 0; i < length; i++)
                {
                    byte b = buffer[i];
                    if (b >= (byte)'A' && b <= (byte)'Z')
                        buffer[i] = (byte)(b + 32);
                }

                var span = buffer.AsSpan(0, length);
                for (int i = remaining.Count - 1; i >= 0; i--)
                {
                    var needle = remaining[i];
                    if (span.IndexOf(needle.Ascii) >= 0 || span.IndexOf(needle.Utf16) >= 0)
                    {
                        hits.Add(needle.Domain);
                        remaining.RemoveAt(i);
                    }
                }

                // Keep the tail so a needle straddling the chunk
                // boundary is still found whole in the next pass.
                carry = Math.Min(overlap, length);
                Array.Copy(buffer, length - carry, buffer, 0, carry);
            }

            hits.Sort(StringComparer.OrdinalIgnoreCase);
            return hits;
        }

        private static List<string> EnumerateBinaries(string root)
        {
            var files = new List<string>();
            var pending = new Stack<string>();
            pending.Push(root);

            while (pending.Count > 0 && files.Count < MaxFilesEnumerated)
            {
                string dir = pending.Pop();
                try
                {
                    foreach (string sub in Directory.EnumerateDirectories(dir))
                    {
                        var attrs = File.GetAttributes(sub);
                        if ((attrs & FileAttributes.ReparsePoint) == 0)
                            pending.Push(sub);
                    }
                    foreach (string file in Directory.EnumerateFiles(dir))
                    {
                        if (BinaryExtensions.Contains(Path.GetExtension(file),
                                StringComparer.OrdinalIgnoreCase))
                        {
                            files.Add(Path.GetRelativePath(root, file).Replace('/', '\\'));
                            if (files.Count >= MaxFilesEnumerated)
                                break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not enumerate '{dir}': {ex.Message}");
                }
            }

            files.Sort(StringComparer.OrdinalIgnoreCase);
            return files;
        }
    }
}
