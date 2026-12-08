namespace Seastrap.Utility
{
    /// <summary>
    /// TOFU pinning of the Roblox Corporation code-signing
    /// certificate thumbprint(s), stored as JSON at
    /// Paths.Base\RobloxCertPins.json.
    ///
    /// Why: layer 1 (Authenticode) proves "signed by a publicly
    /// trusted cert whose subject says ROBLOX CORPORATION". This
    /// layer adds continuity: the signer should be the same
    /// certificate (or a known successor) as every build verified
    /// before. A community archive signed with a *different*
    /// valid Roblox-looking certificate -- e.g. a lookalike
    /// organization that obtained a real OV cert, or a compromised
    /// / mis-issued cert -- is exactly what thumbprint continuity
    /// catches.
    ///
    /// Severity policy (deliberately soft): Roblox rotates its
    /// signing certificate legitimately every few years, so a
    /// changed thumbprint with the same organization identity is
    /// a WARNING (ReasonCode CertThumbprintChanged), is learned
    /// as an additional pin, and must never hard-reject a build.
    /// Only when the organization identity itself differs from
    /// every pinned cert (different O=, or different country)
    /// is it a FAILURE, and such a cert is NOT learned.
    ///
    /// Learning safety: a thumbprint is only ever learned when
    /// the certificate subject contains ROBLOX CORPORATION.
    /// Callers must still run layer 1 first -- this layer reads
    /// the embedded signer cert but does not itself validate the
    /// chain, so learning is only meaningful for certs layer 1
    /// already chain-validated.
    ///
    /// API for the orchestrator:
    ///   Check(root)         -- combined findings (warnings and
    ///                          failures in one list); learns
    ///                          same-organization rotations.
    ///   CheckDetailed(root) -- same work, split into
    ///                          HeuristicResult Failures/Warnings.
    ///                          Prefer this when wiring severity.
    ///   PinCurrent(root)    -- learn current Roblox cert(s)
    ///                          without reporting; no-op-safe,
    ///                          call after an overall pass.
    /// </summary>
    public static class CertThumbprintPins
    {
        private const string LOG_IDENT = "CertThumbprintPins";

        private static readonly object StoreLock = new();

        private sealed class PinRecord
        {
            public string Thumbprint { get; set; } = "";
            public string Subject { get; set; } = "";
            public string Issuer { get; set; } = "";
            public string FirstSeenUtc { get; set; } = "";
            public string LastSeenUtc { get; set; } = "";
        }

        private static string StorePath => Path.Combine(Paths.Base, "RobloxCertPins.json");

        /// <summary>
        /// Checks the signer thumbprint of RobloxPlayerBeta.exe
        /// and every other root *.exe against the pinned set.
        /// Returns combined findings; use
        /// <see cref="CheckDetailed"/> to distinguish the warning
        /// (rotation) from the failure (organization change).
        /// </summary>
        public static List<IntegrityFinding> Check(string root)
        {
            HeuristicResult detailed = CheckDetailed(root);
            var combined = new List<IntegrityFinding>(detailed.Failures);
            combined.AddRange(detailed.Warnings);
            return combined;
        }

        public static HeuristicResult CheckDetailed(string root)
        {
            var failures = new List<IntegrityFinding>();
            var warnings = new List<IntegrityFinding>();
            var result = new HeuristicResult(failures, warnings);

            if (String.IsNullOrEmpty(root) || !Directory.Exists(root) ||
                String.IsNullOrEmpty(Paths.Base))
                return result;

            List<(string Relative, string Thumbprint, string Subject, string Issuer)> signers =
                ReadRobloxSigners(root);
            if (signers.Count == 0)
            {
                // No Roblox-signed root exe at all: layer 1 owns
                // that verdict; nothing to pin against here.
                App.Logger.WriteLine(LOG_IDENT,
                    "No Roblox-signed root executable found; cert pin check skipped");
                return result;
            }

            lock (StoreLock)
            {
                List<PinRecord> pins = LoadStore();
                bool dirty = false;
                string now = DateTime.UtcNow.ToString("o");

                foreach (var signer in signers)
                {
                    PinRecord? known = pins.FirstOrDefault(p =>
                        String.Equals(p.Thumbprint, signer.Thumbprint,
                            StringComparison.OrdinalIgnoreCase));
                    if (known is not null)
                    {
                        known.LastSeenUtc = now;
                        dirty = true;
                        continue;
                    }

                    if (pins.Count == 0)
                    {
                        // First sight ever: learn silently (TOFU).
                        // Layer 1 already chain-validated this cert.
                        pins.Add(NewPin(signer, now));
                        dirty = true;
                        App.Logger.WriteLine(LOG_IDENT,
                            $"Learned first Roblox signing cert pin {signer.Thumbprint} ({signer.Subject}) from {signer.Relative}");
                        continue;
                    }

                    bool sameOrganization = pins.Any(p =>
                        SameOrganizationIdentity(p.Subject, signer.Subject));

                    if (sameOrganization)
                    {
                        // Legitimate rotation: warn, learn, move on.
                        warnings.Add(new IntegrityFinding(
                            IntegrityLayer.Authenticode, signer.Relative,
                            "CertThumbprintChanged",
                            $"Roblox signing certificate thumbprint changed to {signer.Thumbprint} (subject '{signer.Subject}', issuer '{signer.Issuer}'), not seen before; organization identity matches the pinned cert(s), so this is treated as a legitimate rotation and has been learned. Pinned thumbprint(s): {String.Join(", ", pins.Select(p => p.Thumbprint))}."));
                        pins.Add(NewPin(signer, now));
                        dirty = true;
                        App.Logger.WriteLine(LOG_IDENT,
                            $"Learned rotated Roblox signing cert pin {signer.Thumbprint} from {signer.Relative}");
                    }
                    else
                    {
                        // Different organization identity: not a
                        // rotation. Failure, and never learned.
                        failures.Add(new IntegrityFinding(
                            IntegrityLayer.Authenticode, signer.Relative,
                            "CertThumbprintChanged",
                            $"Signing certificate thumbprint {signer.Thumbprint} has subject '{signer.Subject}' whose organization identity differs from every pinned Roblox cert ({String.Join("; ", pins.Select(p => $"'{p.Subject}'"))}). This is not a certificate rotation; the cert was not learned."));
                        App.Logger.WriteLine(LOG_IDENT,
                            $"REJECTED unknown-organization signer {signer.Thumbprint} ({signer.Subject}) on {signer.Relative}");
                    }
                }

                if (dirty)
                    SaveStore(pins);
            }

            return result;
        }

        /// <summary>
        /// Learns the current Roblox signing certificate(s) under
        /// <paramref name="root"/> without reporting findings.
        /// No-op-safe: missing root, unsigned binaries and
        /// non-Roblox subjects are all silently ignored. Intended
        /// to be called after an overall verification pass; safe
        /// to call repeatedly (known thumbprints just refresh
        /// LastSeenUtc). A cert whose organization identity
        /// differs from existing pins is still not learned here --
        /// pinning must never launder a lookalike.
        /// </summary>
        public static void PinCurrent(string root)
        {
            try
            {
                if (String.IsNullOrEmpty(root) || !Directory.Exists(root) ||
                    String.IsNullOrEmpty(Paths.Base))
                    return;

                var signers = ReadRobloxSigners(root);
                if (signers.Count == 0)
                    return;

                lock (StoreLock)
                {
                    List<PinRecord> pins = LoadStore();
                    bool dirty = false;
                    string now = DateTime.UtcNow.ToString("o");

                    foreach (var signer in signers)
                    {
                        PinRecord? known = pins.FirstOrDefault(p =>
                            String.Equals(p.Thumbprint, signer.Thumbprint,
                                StringComparison.OrdinalIgnoreCase));
                        if (known is not null)
                        {
                            known.LastSeenUtc = now;
                            dirty = true;
                        }
                        else if (pins.Count == 0 ||
                                 pins.Any(p => SameOrganizationIdentity(p.Subject, signer.Subject)))
                        {
                            pins.Add(NewPin(signer, now));
                            dirty = true;
                            App.Logger.WriteLine(LOG_IDENT,
                                $"Pinned Roblox signing cert {signer.Thumbprint} from {signer.Relative}");
                        }
                        else
                        {
                            App.Logger.WriteLine(LOG_IDENT,
                                $"Refusing to pin different-organization signer {signer.Thumbprint} ({signer.Subject})");
                        }
                    }

                    if (dirty)
                        SaveStore(pins);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "PinCurrent failed (ignored)");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static PinRecord NewPin(
            (string Relative, string Thumbprint, string Subject, string Issuer) signer, string now) =>
            new()
            {
                Thumbprint = signer.Thumbprint,
                Subject = signer.Subject,
                Issuer = signer.Issuer,
                FirstSeenUtc = now,
                LastSeenUtc = now,
            };

        /// <summary>
        /// Reads signer certs of RobloxPlayerBeta.exe plus every
        /// other root *.exe, keeping only ROBLOX CORPORATION
        /// subjects, deduplicated by thumbprint.
        /// </summary>
        private static List<(string Relative, string Thumbprint, string Subject, string Issuer)>
            ReadRobloxSigners(string root)
        {
            var signers = new List<(string, string, string, string)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            IEnumerable<string> candidates;
            try
            {
                candidates = Directory.EnumerateFiles(root, "*.exe")
                    .OrderByDescending(p => String.Equals(Path.GetFileName(p),
                        "RobloxPlayerBeta.exe", StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return signers;
            }

            foreach (string path in candidates)
            {
                try
                {
                    using var cert = SignatureVerifier.GetSignerCertificate(path);
                    if (cert is null)
                        continue;
                    if (!cert.Subject.Contains("ROBLOX CORPORATION",
                            StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!seen.Add(cert.Thumbprint))
                        continue;
                    signers.Add((Path.GetFileName(path), cert.Thumbprint,
                        cert.Subject, cert.Issuer));
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Could not read signer of '{path}': {ex.Message}");
                }
            }

            return signers;
        }

        /// <summary>
        /// Organization identity = O= and C= RDNs. Rotation keeps
        /// both; a lookalike organization differs in at least one.
        /// Locality/state/street are deliberately ignored (offices
        /// move; EV certs also shuffle those fields between CAs).
        /// </summary>
        private static bool SameOrganizationIdentity(string subjectA, string subjectB)
        {
            string? orgA = RdnValue(subjectA, "O");
            string? orgB = RdnValue(subjectB, "O");
            string? countryA = RdnValue(subjectA, "C");
            string? countryB = RdnValue(subjectB, "C");

            if (orgA is null || orgB is null)
            {
                // Fall back to the CN organization fragment both
                // subjects already passed the ROBLOX CORPORATION
                // filter with; without O= we cannot prove a
                // difference, so treat as rotation (warning path).
                return true;
            }
            if (!String.Equals(orgA, orgB, StringComparison.OrdinalIgnoreCase))
                return false;
            if (countryA is not null && countryB is not null &&
                !String.Equals(countryA, countryB, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        private static string? RdnValue(string subject, string key)
        {
            // Minimal RDN parser: split on unquoted commas, match
            // "KEY=value", strip surrounding quotes. Sufficient
            // for O=/C= comparison; not a general DN parser.
            foreach (string part in SplitDn(subject))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0)
                    continue;
                if (!String.Equals(part[..eq].Trim(), key,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                string value = part[(eq + 1)..].Trim();
                if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                    value = value[1..^1];
                return value;
            }
            return null;
        }

        private static IEnumerable<string> SplitDn(string dn)
        {
            var parts = new List<string>();
            var current = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < dn.Length; i++)
            {
                char c = dn[i];
                if (c == '"' && (i == 0 || dn[i - 1] != '\\'))
                    inQuotes = !inQuotes;
                if (c == ',' && !inQuotes)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                }
                else
                {
                    current.Append(c);
                }
            }
            if (current.Length > 0)
                parts.Add(current.ToString());
            return parts;
        }

        private static List<PinRecord> LoadStore()
        {
            try
            {
                if (!File.Exists(StorePath))
                    return new List<PinRecord>();
                string json = File.ReadAllText(StorePath);
                return JsonSerializer.Deserialize<List<PinRecord>>(json)
                       ?? new List<PinRecord>();
            }
            catch (Exception ex)
            {
                // Corrupt store = no pins (re-learn on next pass),
                // never a crash and never a false failure.
                App.Logger.WriteLine(LOG_IDENT,
                    "RobloxCertPins.json unreadable; treating as no pins");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new List<PinRecord>();
            }
        }

        private static void SaveStore(List<PinRecord> pins)
        {
            try
            {
                Directory.CreateDirectory(Paths.Base);
                string temp = StorePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(pins,
                    new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, StorePath, overwrite: true);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not save RobloxCertPins.json");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }
    }
}
