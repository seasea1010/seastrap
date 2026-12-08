using System.Security.Cryptography;

namespace Seastrap.Utility
{
    /// <summary>
    /// Local known-bad / known-good SHA-256 lists:
    ///   Paths.Base\KnownBadHashes.txt   -- denylist
    ///   Paths.Base\KnownGoodHashes.txt  -- allowlist
    /// One hex hash per line, '#' comments and blank lines
    /// ignored, case-insensitive. Template files with an
    /// explanatory header are created on first use so the user
    /// can discover and edit them.
    ///
    /// This is the manual escape hatch in both directions: a hash
    /// the user (or a future threat feed) knows is malicious
    /// hard-fails even if every other layer passes, and
    /// <see cref="IsAllowlisted"/> lets the orchestrator skip
    /// expensive/noisy layers (e.g. VirusTotal) for binaries
    /// already known good. The allowlist never overrides a
    /// denylist hit -- if a hash is in both, bad wins.
    ///
    /// Hashing cost is accepted as-is: every exe/dll in the staged
    /// tree is hashed here even though pins/VirusTotal hash some
    /// of the same files. Staged-folder scale makes the duplicate
    /// work a second or two at most.
    /// </summary>
    public static class KnownBadHashes
    {
        private const string LOG_IDENT = "KnownBadHashes";

        private static string BadPath => Path.Combine(Paths.Base, "KnownBadHashes.txt");
        private static string GoodPath => Path.Combine(Paths.Base, "KnownGoodHashes.txt");

        private const string BadTemplate =
            "# Tide 既知の悪性ハッシュ一覧 (KnownBadHashes.txt)\n" +
            "# 1行に1つ、SHA-256 ハッシュ (16進64文字) を書いてください。\n" +
            "# '#' で始まる行と空行は無視されます。大文字・小文字は区別しません。\n" +
            "# ここに載ったハッシュの exe/dll を含むビルドは、他の検査を通っても\n" +
            "# 隔離されます。マルウェアとして知られているファイルのハッシュを\n" +
            "# 追加する場所です。\n" +
            "# 例:\n" +
            "# e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855\n";

        private const string GoodTemplate =
            "# Tide 既知の正常ハッシュ一覧 (KnownGoodHashes.txt)\n" +
            "# 1行に1つ、SHA-256 ハッシュ (16進64文字) を書いてください。\n" +
            "# '#' で始まる行と空行は無視されます。大文字・小文字は区別しません。\n" +
            "# ここに載ったハッシュは「既知の正常」として扱われ、重い検査\n" +
            "# (VirusTotal 照会など) を省略するために使われます。\n" +
            "# ただし KnownBadHashes.txt にも載っている場合は、悪い方が優先されます。\n" +
            "# 例:\n" +
            "# e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855\n";

        /// <summary>
        /// Hashes every exe/dll under <paramref name="root"/> and
        /// returns a failure finding (ReasonCode KnownBadHash) for
        /// each denylist hit. Returns failures only; allowlist
        /// hits are informational and exposed via
        /// <see cref="IsAllowlisted"/> instead. Never throws.
        /// </summary>
        public static List<IntegrityFinding> Check(string root)
        {
            var findings = new List<IntegrityFinding>();

            if (String.IsNullOrEmpty(root) || !Directory.Exists(root) ||
                String.IsNullOrEmpty(Paths.Base))
                return findings;

            HashSet<string> bad = LoadList(BadPath, BadTemplate);
            // Touch the allowlist too so its template exists for
            // the user even before anything queries it.
            _ = LoadList(GoodPath, GoodTemplate);

            if (bad.Count == 0)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    "KnownBadHashes.txt has no entries; denylist check is a no-op");
                return findings;
            }

            int hashed = 0;
            foreach (string path in EnumerateBinaries(root))
            {
                string relative = Path.GetRelativePath(root, path).Replace('/', '\\');
                try
                {
                    string hash = Sha256Hex(path);
                    hashed++;
                    if (bad.Contains(hash))
                    {
                        findings.Add(new IntegrityFinding(
                            IntegrityLayer.HashPin, relative, "KnownBadHash",
                            $"SHA-256 {hash} is listed in KnownBadHashes.txt (local denylist). This file is known-bad regardless of signature or other layers."));
                        App.Logger.WriteLine(LOG_IDENT,
                            $"DENYLIST HIT: {relative} sha256={hash}");
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Could not hash '{relative}': {ex.Message}");
                }
            }

            App.Logger.WriteLine(LOG_IDENT,
                $"Denylist check done: {hashed} binaries hashed, {findings.Count} hit(s)");
            return findings;
        }

        /// <summary>
        /// True when <paramref name="sha256"/> is on the allowlist
        /// and not on the denylist (bad wins ties). Intended as a
        /// hook for skipping VirusTotal / heuristic noise on
        /// binaries already known good. Never throws.
        /// </summary>
        public static bool IsAllowlisted(string sha256)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(sha256) || String.IsNullOrEmpty(Paths.Base))
                    return false;
                string normalized = sha256.Trim().ToLowerInvariant();
                if (LoadList(BadPath, BadTemplate).Contains(normalized))
                    return false;
                return LoadList(GoodPath, GoodTemplate).Contains(normalized);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>SHA-256 of a file as lowercase hex.</summary>
        public static string Sha256Hex(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
        }

        private static IEnumerable<string> EnumerateBinaries(string root)
        {
            var results = new List<string>();
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string dir = pending.Pop();
                try
                {
                    foreach (string sub in Directory.EnumerateDirectories(dir))
                    {
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0)
                            pending.Push(sub);
                    }
                    foreach (string file in Directory.EnumerateFiles(dir))
                    {
                        string ext = Path.GetExtension(file);
                        if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                            ext.Equals(".dll", StringComparison.OrdinalIgnoreCase))
                            results.Add(file);
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Could not enumerate '{dir}': {ex.Message}");
                }
            }
            return results;
        }

        private static HashSet<string> LoadList(string path, string template)
        {
            var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(path))
                {
                    Directory.CreateDirectory(Paths.Base);
                    File.WriteAllText(path, template);
                    App.Logger.WriteLine(LOG_IDENT, $"Created template {path}");
                    return hashes;
                }

                foreach (string line in File.ReadAllLines(path))
                {
                    string entry = line.Trim();
                    int comment = entry.IndexOf('#');
                    if (comment >= 0)
                        entry = entry[..comment].Trim();
                    if (entry.Length == 0)
                        continue;
                    // Accept "hash  filename" sha256sum-style lines
                    // by taking the first whitespace-separated token.
                    entry = entry.Split(new[] { ' ', '\t' },
                        StringSplitOptions.RemoveEmptyEntries)[0];
                    if (entry.Length == 64 && entry.All(Uri.IsHexDigit))
                        hashes.Add(entry.ToLowerInvariant());
                    else
                        App.Logger.WriteLine(LOG_IDENT,
                            $"Ignoring malformed line in {Path.GetFileName(path)}: '{line.Trim()}'");
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not load {path}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            return hashes;
        }
    }
}
