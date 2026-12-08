namespace Seastrap.Utility
{
    /// <summary>
    /// File-inventory diff for a staged Roblox build tree.
    ///
    /// Two modes:
    ///
    /// 1. Manifest mode (<paramref name="expectedRelativePaths"/>
    ///    in Check is non-null): the caller supplies the package
    ///    manifest's file list, already mapped to tree-relative
    ///    deployed paths (that mapping is integration's job --
    ///    package-relative names are NOT tree paths, and feeding
    ///    them in raw would report the whole tree as unexpected).
    ///    Then:
    ///     - unexpected extra executable/script: Failure
    ///       UnexpectedFile. A genuine deploy contains exactly
    ///       the manifest's code; an extra .exe/.dll/.ps1/etc. is
    ///       a planted payload or sideload until proven otherwise.
    ///     - unexpected extra other file: Warning UnexpectedFile
    ///       (stray readmes and caches happen; still worth a
    ///       report line).
    ///     - expected but missing: Warning MissingExpectedFile.
    ///       Missing files are usually a truncated download, which
    ///       the completeness check / manifest hashes already
    ///       hard-fail; this layer names them.
    ///    Comparison is case-insensitive (Windows paths), '/'
    ///    and '\' are equivalent, and leading ".\" is ignored.
    ///    One deliberate exemption: root AppSettings.xml, which
    ///    Tide itself writes into every deployed version folder
    ///    and which therefore never appears in a Roblox manifest.
    ///    Without that exemption every genuine deploy would warn.
    ///
    /// 2. Sanity mode (expected list null -- integration may pass
    ///    null until manifest plumbing lands; still useful):
    ///     - executable/DLL outside the build root: Warning
    ///       UnexpectedFile. Genuine player builds keep code at
    ///       the root; content\ is assets. Warning, not failure,
    ///       because some genuine components (Studio, WebView2
    ///       runtimes in some eras) do ship subfolder code.
    ///     - script file anywhere (root included): Warning
    ///       UnexpectedFile. Genuine builds ship no .bat/.ps1/
    ///       .vbs/.hta/.jar droppers.
    ///     - no RobloxPlayerBeta.exe at the root: Warning
    ///       MissingExpectedFile.
    ///
    /// Calibration: manifest mode's only Failure is extra code,
    /// which a genuine manifest-faithful deploy cannot produce.
    /// The risk is a manifest list that is incomplete (e.g. it
    /// omits files a package legitimately generates at deploy
    /// time) -- that is why the exemption list exists and why
    /// integration must pass deployed paths, not package names.
    /// If that ever proves noisy in practice, demote extra-code
    /// to Warning here rather than teaching callers to ignore
    /// failures.
    ///
    /// Findings are capped per category (500) with a summary
    /// finding, so pointing this at the wrong root (whole tree
    /// "missing") cannot produce a 50,000-line quarantine report.
    /// The walk does not follow reparse points out of the tree
    /// and is capped at 50,000 files. Never throws.
    ///
    /// Diminishing returns: this layer cannot judge whether an
    /// expected file's *contents* are right (hash pin /
    /// Authenticode do that), and in sanity mode it is purely
    /// placement heuristics that overlap BuildHeuristics'
    /// content-folder DLL failure. Its unique value is manifest
    /// mode: exact-set accounting that no other layer does.
    /// </summary>
    public static class InventoryDiff
    {
        private const string LOG_IDENT = "InventoryDiff";

        private const int MaxFilesEnumerated = 50_000;
        private const int MaxFindingsPerCategory = 500;

        // Code that can execute (directly or via a loader). An
        // unexpected one of these in manifest mode is a Failure.
        // .lnk is included: a planted shortcut in a build root is
        // a launcher for something else, never a build artifact.
        private static readonly HashSet<string> ExecutableExtensions =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ".exe", ".dll", ".sys", ".ocx", ".cpl", ".scr", ".com",
                ".msi", ".lnk", ".jar"
            };

        private static readonly HashSet<string> ScriptExtensions =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse",
                ".wsf", ".wsh", ".hta", ".reg", ".inf"
            };

        // Files Tide itself writes into a deployed version folder;
        // never in a Roblox manifest, never a finding.
        private static readonly HashSet<string> AlwaysExpected =
            new(StringComparer.OrdinalIgnoreCase) { "AppSettings.xml" };

        /// <summary>
        /// Diffs the tree at <paramref name="root"/> against
        /// <paramref name="expectedRelativePaths"/> (deployed
        /// tree-relative paths), or runs inventory sanity only
        /// when the expected set is null. Never throws.
        /// </summary>
        public static HeuristicResult Check(string root,
            IReadOnlyCollection<string>? expectedRelativePaths)
        {
            var failures = new List<IntegrityFinding>();
            var warnings = new List<IntegrityFinding>();
            var result = new HeuristicResult(failures, warnings);

            if (String.IsNullOrEmpty(root) || !Directory.Exists(root))
                return result;

            List<string> actual;
            try
            {
                actual = EnumerateRelativeFiles(root);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Enumeration of '{root}' failed; inventory diff skipped");
                App.Logger.WriteException(LOG_IDENT, ex);
                return result;
            }

            if (expectedRelativePaths is null)
                SanityCheck(actual, warnings);
            else
                ManifestCheck(actual, expectedRelativePaths, failures, warnings);

            App.Logger.WriteLine(LOG_IDENT,
                $"Inventory diff over {actual.Count} file(s): {failures.Count} failure(s), {warnings.Count} warning(s)");
            return result;
        }

        private static void ManifestCheck(List<string> actual,
            IReadOnlyCollection<string> expectedRelativePaths,
            List<IntegrityFinding> failures, List<IntegrityFinding> warnings)
        {
            var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in expectedRelativePaths)
            {
                string normalized = NormalizeRelative(path);
                if (normalized.Length > 0)
                    expected.Add(normalized);
            }

            var actualSet = new HashSet<string>(actual, StringComparer.OrdinalIgnoreCase);

            int extraCode = 0, extraOther = 0, missing = 0;

            foreach (string relative in actual)
            {
                if (expected.Contains(relative) || AlwaysExpected.Contains(relative))
                    continue;

                string ext = Path.GetExtension(relative);
                if (ExecutableExtensions.Contains(ext) || ScriptExtensions.Contains(ext))
                {
                    extraCode++;
                    if (extraCode <= MaxFindingsPerCategory)
                    {
                        failures.Add(Finding(relative, "UnexpectedFile",
                            $"Executable/script '{relative}' is not in the package manifest file list. " +
                            "A genuine deploy contains exactly the manifest's code; extra code is a " +
                            "planted payload or sideload until proven otherwise."));
                    }
                }
                else
                {
                    extraOther++;
                    if (extraOther <= MaxFindingsPerCategory)
                    {
                        warnings.Add(Finding(relative, "UnexpectedFile",
                            $"File '{relative}' is not in the package manifest file list. " +
                            "Report-only: stray non-code files are usually harmless, but a genuine " +
                            "deploy should not contain them."));
                    }
                }
            }

            foreach (string relative in expected)
            {
                if (actualSet.Contains(relative))
                    continue;

                missing++;
                if (missing <= MaxFindingsPerCategory)
                {
                    warnings.Add(Finding(relative, "MissingExpectedFile",
                        $"Manifest file '{relative}' is missing from the staged tree. Usually a " +
                        "truncated download or incomplete extraction; named here for the report, " +
                        "the completeness/manifest-hash checks are the hard gate."));
                }
            }

            AddCapSummary(failures, extraCode, "UnexpectedFile",
                "unexpected executable/script file(s)");
            AddCapSummary(warnings, extraOther, "UnexpectedFile",
                "unexpected non-code file(s)");
            AddCapSummary(warnings, missing, "MissingExpectedFile",
                "missing manifest file(s)");
        }

        private static void SanityCheck(List<string> actual, List<IntegrityFinding> warnings)
        {
            int reported = 0;
            bool playerPresent = false;

            foreach (string relative in actual)
            {
                string name = Path.GetFileName(relative);
                string ext = Path.GetExtension(relative);
                bool atRoot = !relative.Contains('\\');

                if (atRoot && String.Equals(name, "RobloxPlayerBeta.exe", StringComparison.OrdinalIgnoreCase))
                    playerPresent = true;

                string? detail = null;
                if (ScriptExtensions.Contains(ext))
                {
                    detail = $"Script file '{relative}' in the build tree; genuine Roblox builds ship " +
                             "no scripts. (Inventory sanity only -- no manifest list was supplied.)";
                }
                else if (ExecutableExtensions.Contains(ext) && !atRoot)
                {
                    detail = $"Executable/DLL '{relative}' sits outside the build root; genuine player " +
                             "builds keep code at the root and content folders hold assets. " +
                             "(Inventory sanity only -- no manifest list was supplied.)";
                }

                if (detail is not null)
                {
                    reported++;
                    if (reported <= MaxFindingsPerCategory)
                        warnings.Add(Finding(relative, "UnexpectedFile", detail));
                }
            }

            AddCapSummary(warnings, reported, "UnexpectedFile",
                "inventory-sanity finding(s)");

            if (!playerPresent)
            {
                warnings.Add(Finding("RobloxPlayerBeta.exe", "MissingExpectedFile",
                    "No RobloxPlayerBeta.exe at the build root. Either this is not a player build " +
                    "tree or the deploy is incomplete. (Inventory sanity only -- no manifest list " +
                    "was supplied.)"));
            }
        }

        private static void AddCapSummary(List<IntegrityFinding> findings, int total,
            string reasonCode, string what)
        {
            if (total > MaxFindingsPerCategory)
            {
                findings.Add(Finding("", reasonCode,
                    $"...and {total - MaxFindingsPerCategory} more {what} " +
                    $"(report capped at {MaxFindingsPerCategory} per category; {total} total)."));
            }
        }

        private static IntegrityFinding Finding(string relative, string reasonCode, string detail) =>
            new(IntegrityLayer.PeAnomaly, relative, reasonCode, detail);

        private static string NormalizeRelative(string path)
        {
            string normalized = (path ?? "").Trim().Replace('/', '\\').TrimStart('\\');
            while (normalized.StartsWith(".\\", StringComparison.Ordinal))
                normalized = normalized.Substring(2);
            return normalized.TrimEnd('\\');
        }

        private static List<string> EnumerateRelativeFiles(string root)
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
                        // Do not follow reparse points out of the
                        // staged tree.
                        var attrs = File.GetAttributes(sub);
                        if ((attrs & FileAttributes.ReparsePoint) == 0)
                            pending.Push(sub);
                    }
                    foreach (string file in Directory.EnumerateFiles(dir))
                    {
                        files.Add(NormalizeRelative(Path.GetRelativePath(root, file)));
                        if (files.Count >= MaxFilesEnumerated)
                            break;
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
