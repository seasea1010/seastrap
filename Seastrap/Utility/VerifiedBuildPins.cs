using System.Security.Cryptography;

namespace Seastrap.Utility
{
    /// <summary>
    /// Hash pinning for verified builds (TOFU-style cross-source
    /// consistency): the first time a version GUID passes the full
    /// integrity verification, the SHA-256 of its key binaries
    /// (RobloxPlayerBeta.exe and every other root *.exe/*.dll) is
    /// recorded in Paths.VerifiedBuildPinsFile. If the same GUID is
    /// ever seen again -- re-downloaded, repaired, restored from an
    /// archive -- the binaries must hash to exactly the same values.
    /// A mismatch, a missing pinned file, or a newly-appeared root
    /// binary means the bytes for a supposedly identical version
    /// changed between sources, which is exactly what a tampered or
    /// substituted download looks like.
    ///
    /// Store format (JSON):
    ///   { "&lt;versionGuid&gt;": { "&lt;relativePath&gt;": "&lt;sha256hex&gt;", ... }, ... }
    ///
    /// Loading is tolerant: a missing file means "no pins yet" and a
    /// corrupt file is logged and treated the same way, never a crash.
    /// Writes are atomic (temp file + move over the original).
    /// </summary>
    public static class VerifiedBuildPins
    {
        private const string LOG_IDENT = "VerifiedBuildPins";

        private static readonly object StoreLock = new();

        /// <summary>
        /// Compares the key binaries under <paramref name="root"/>
        /// against the pin recorded for <paramref name="versionGuid"/>.
        /// Returns an empty list when no pin exists yet (first sight of
        /// this version -- nothing to compare against) or when
        /// everything matches.
        /// </summary>
        /// <summary>Whether a pin was recorded for this GUID (i.e. a
        /// copy of it passed full verification before).</summary>
        public static bool HasPin(string versionGuid)
        {
            if (String.IsNullOrEmpty(versionGuid))
                return false;

            lock (StoreLock)
            {
                var store = LoadStore();
                return store.TryGetValue(versionGuid, out var pin) && pin.Count > 0;
            }
        }

        public static List<IntegrityFinding> Check(string versionGuid, string root)
        {
            var findings = new List<IntegrityFinding>();

            if (String.IsNullOrEmpty(versionGuid) || String.IsNullOrEmpty(root))
                return findings;

            Dictionary<string, string>? pin;

            lock (StoreLock)
            {
                var store = LoadStore();
                store.TryGetValue(versionGuid, out pin);
            }

            if (pin is null || pin.Count == 0)
            {
                App.Logger.WriteLine(LOG_IDENT, $"No hash pin recorded for {versionGuid} yet; skipping pin check");
                return findings;
            }

            App.Logger.WriteLine(LOG_IDENT, $"Checking {pin.Count} pinned binaries for {versionGuid} under {root}");

            foreach (var (relativePath, expectedHash) in pin)
            {
                string fullPath = Path.Combine(root, relativePath);

                if (!File.Exists(fullPath))
                {
                    findings.Add(new IntegrityFinding(IntegrityLayer.HashPin, relativePath, "HashPinMismatch",
                        $"Pinned binary is missing (expected SHA-256 {Prefix(expectedHash)}...)."));
                    continue;
                }

                string? actualHash = TryHashFile(fullPath);

                if (actualHash is null)
                {
                    findings.Add(new IntegrityFinding(IntegrityLayer.HashPin, relativePath, "HashPinMismatch",
                        $"Pinned binary could not be read for hashing (expected SHA-256 {Prefix(expectedHash)}...)."));
                }
                else if (!String.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    findings.Add(new IntegrityFinding(IntegrityLayer.HashPin, relativePath, "HashPinMismatch",
                        $"SHA-256 mismatch: expected {Prefix(expectedHash)}..., actual {Prefix(actualHash)}.... " +
                        "The same version GUID produced different bytes than the previously verified build."));
                }
            }

            // a root binary that was not in the verified build is just
            // as suspicious as a changed one (dropped payload / DLL
            // sideloading next to the player).
            foreach (string relativePath in EnumerateKeyBinaries(root))
            {
                if (!pin.ContainsKey(relativePath))
                {
                    findings.Add(new IntegrityFinding(IntegrityLayer.HashPin, relativePath, "HashPinMismatch",
                        "Unexpected new binary: present in this build but not in the previously verified build for the same version GUID."));
                }
            }

            App.Logger.WriteLine(LOG_IDENT, findings.Count == 0
                ? $"Hash pin check passed for {versionGuid}"
                : $"Hash pin check found {findings.Count} problem(s) for {versionGuid}");

            return findings;
        }

        /// <summary>
        /// Records the current key-binary hashes for
        /// <paramref name="versionGuid"/>. Callers must only call this
        /// after the full verification passed, so a pin always describes
        /// a build that was actually verified. Failures are logged, not
        /// thrown: losing a pin must not break a verified deploy (the
        /// next sighting simply becomes first sight again).
        /// </summary>
        public static void Pin(string versionGuid, string root)
        {
            if (String.IsNullOrEmpty(versionGuid) || String.IsNullOrEmpty(root))
                return;

            try
            {
                var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (string relativePath in EnumerateKeyBinaries(root))
                {
                    string? hash = TryHashFile(Path.Combine(root, relativePath));

                    if (hash is not null)
                        hashes[relativePath] = hash;
                }

                if (hashes.Count == 0)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"No key binaries found under {root}; not pinning {versionGuid}");
                    return;
                }

                lock (StoreLock)
                {
                    var store = LoadStore();
                    store[versionGuid] = hashes;
                    SaveStore(store);
                }

                App.Logger.WriteLine(LOG_IDENT, $"Pinned {hashes.Count} binaries for {versionGuid}");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not pin hashes for {versionGuid}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>
        /// Relative paths of the key binaries: every *.exe/*.dll in the
        /// build root (RobloxPlayerBeta.exe included by construction).
        /// Root only, not recursive -- that is where the player and its
        /// sideloadable DLLs live.
        /// </summary>
        private static List<string> EnumerateKeyBinaries(string root)
        {
            var result = new List<string>();

            try
            {
                if (!Directory.Exists(root))
                    return result;

                foreach (string pattern in new[] { "*.exe", "*.dll" })
                {
                    foreach (string file in Directory.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly))
                        result.Add(Path.GetFileName(file));
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not enumerate key binaries under {root}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        private static string? TryHashFile(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 81920, options: FileOptions.SequentialScan);
                using var sha256 = SHA256.Create();
                return Convert.ToHexString(sha256.ComputeHash(stream)).ToLowerInvariant();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not hash {path}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static string Prefix(string hash)
            => hash.Length <= 12 ? hash : hash.Substring(0, 12);

        // caller must hold StoreLock
        private static Dictionary<string, Dictionary<string, string>> LoadStore()
        {
            var store = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

            try
            {
                string file = Paths.VerifiedBuildPinsFile;

                if (!Paths.Initialized || !File.Exists(file))
                    return store;

                string json = File.ReadAllText(file);

                if (String.IsNullOrWhiteSpace(json))
                    return store;

                var parsed = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(json);

                if (parsed is null)
                    return store;

                // rewrap with case-insensitive keys: GUIDs and Windows
                // file names must not miss on casing alone.
                foreach (var (guid, files) in parsed)
                {
                    if (files is null || !InstanceManager.IsUsableVersionGuid(guid))
                        continue;

                    // pin entries become paths under the build root
                    // and expected hashes: only plain root binary
                    // names with a well-formed SHA-256 may survive
                    // loading, so a tampered store cannot point the
                    // check at files outside the build folder
                    var clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var (name, hash) in files)
                    {
                        if (String.IsNullOrEmpty(name)
                            || !String.Equals(Path.GetFileName(name), name, StringComparison.Ordinal)
                            || name.IndexOfAny(new[] { '/', '\\', ':' }) >= 0
                            || !(name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                                || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                            || hash is null || hash.Length != 64
                            || hash.Any(c => !Uri.IsHexDigit(c)))
                            continue;

                        clean[name] = hash.ToLowerInvariant();
                    }

                    if (clean.Count > 0)
                        store[guid] = clean;
                }
            }
            catch (Exception ex)
            {
                // corrupt/unreadable store: log and behave as "no pins"
                // rather than crashing verification. the next successful
                // verification re-pins from scratch.
                App.Logger.WriteLine(LOG_IDENT, "Hash pin store is unreadable/corrupt; treating as no pins");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            }

            return store;
        }

        // caller must hold StoreLock
        private static void SaveStore(Dictionary<string, Dictionary<string, string>> store)
        {
            string file = Paths.VerifiedBuildPinsFile;
            string? directory = Path.GetDirectoryName(file);

            if (!String.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            string json = JsonSerializer.Serialize(store, new JsonSerializerOptions { WriteIndented = true });

            // atomic write: temp file in the same folder, then move over
            // the original, so a crash mid-write cannot corrupt the store.
            string tempFile = file + ".tmp";
            File.WriteAllText(tempFile, json);
            File.Move(tempFile, file, overwrite: true);
        }
    }
}
