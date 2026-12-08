using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Seastrap.Utility
{
    /// <summary>Outcome of an Authenticode revocation probe.</summary>
    public enum RevocationStatus
    {
        /// <summary>Chain validated and no cached revocation data says revoked.</summary>
        Ok,

        /// <summary>CERT_E_REVOKED: the signing certificate is revoked.</summary>
        Revoked,

        /// <summary>
        /// Revocation could not be determined (offline with no
        /// cached CRL/OCSP, chain problems, other WinVerifyTrust
        /// errors). Never a hard failure by itself.
        /// </summary>
        Unknown,

        /// <summary>No Authenticode signature to check.</summary>
        Unsigned
    }

    /// <summary>
    /// Deep PE / Authenticode-adjacent checks over the root
    /// binaries of a staged Roblox build: exploit-mitigation
    /// flags, compile timestamp vs the claimed version date, Rich
    /// header + debug-directory PDB path, delay-load / bound
    /// imports, certificate revocation + countersignature
    /// evidence, and Mark-of-the-Web.
    ///
    /// Calibration contract: a genuine Roblox-signed build must
    /// not hard-fail here. The only Failure this layer emits is
    /// RevokedCertificate (a revoked signing cert is never
    /// legitimate). Everything else is a Warning, because every
    /// other signal has a plausible genuine explanation:
    /// reproducible builds zero the compile timestamp, some
    /// third-party DLLs legitimately lack CFG, Explorer extraction
    /// propagates Mark-of-the-Web onto genuine files, and
    /// revocation data is usually unavailable offline.
    ///
    /// Scope: root *.exe/*.dll for the PE checks (that is where
    /// the player and its sideloadable DLLs live; BuildHeuristics
    /// already walks the whole tree structurally), revocation /
    /// countersignature for the Roblox-signed set (falling back to
    /// root *.exe with a signer when that set is empty, so the
    /// layer still does something if integration passes nothing),
    /// Mark-of-the-Web for root binaries.
    ///
    /// Thresholds, in one place:
    ///  - MitigationFlagsMissing: exe missing BOTH ASLR
    ///    (DYNAMIC_BASE) and DEP (NX_COMPAT). Missing only one, or
    ///    missing CFG/GS/SafeSEH alone, is listed in Detail when
    ///    the warning fires but never fires it alone -- genuine
    ///    and third-party binaries vary there. DLLs are not
    ///    warned on: too many legitimate helpers ship with
    ///    partial flags, and the exe is the process that matters.
    ///  - CompileTimestampAnomaly: COFF timestamp &gt; claimed
    ///    date + 30 days (built after the version it claims to
    ///    be) or &lt; claimed date - 3 years (recycled ancient
    ///    binary). Zero / 0xFFFFFFFF timestamps are the
    ///    reproducible-build placeholder and are not warned on.
    ///    No claimed date: check skipped entirely.
    ///  - DebugInfoAnomaly: PDB path under a user profile /
    ///    Desktop / Downloads / Temp, containing stealer-ish
    ///    words, or claiming "Roblox" while the file is not in
    ///    the Roblox-signed set (only judged when that set is
    ///    non-empty). No Rich header in a binary that otherwise
    ///    looks MSVC-built (Roblox-signed, or carrying a PDB
    ///    path) is also a warning; unsigned non-MSVC helpers
    ///    (Go/Rust/MinGW) legitimately have no Rich header and
    ///    are not warned on.
    ///  - DelayLoadAnomaly: delay-loaded network/process APIs in
    ///    a binary that is NOT Roblox-signed (the genuine client
    ///    delay-loads plenty legitimately, so signed binaries are
    ///    exempt), or a bound-import entry naming a DLL that is
    ///    in neither the normal nor the delay import table
    ///    (stale/forged binding; modern MSVC emits no bound
    ///    imports at all, so presence alone is not warned on).
    ///  - RevokedCertificate: Failure. RevocationUnknown:
    ///    Warning, aggregated into a single finding (offline,
    ///    *every* signed file is unknown; twenty identical
    ///    warnings would bury the report). Never hard-fail
    ///    offline.
    ///  - CountersignatureAnomaly: signer cert NotAfter is before
    ///    the claimed version date AND the PKCS#7 carries neither
    ///    a countersignature (OID 1.2.840.113549.1.9.6) nor an
    ///    RFC 3161 timestamp token (OID
    ///    1.2.840.113549.1.9.16.2.14). Presence is detected by
    ///    scanning the certificate blob for the DER-encoded OID;
    ///    that is evidence-of-presence only, not timestamp
    ///    validation (WinVerifyTrust in the Authenticode layer
    ///    already validates the timestamp for expiry purposes).
    ///    A crafted file could plant the OID bytes to suppress
    ///    this warning -- acceptable, because it only suppresses
    ///    a warning on a file that still has to pass signature,
    ///    hash-pin and every other layer. Proper SignedCms
    ///    parsing was rejected: Authenticode's SPC content type
    ///    makes SignedCms decoding brittle across runtimes for
    ///    zero gate value.
    ///  - MarkOfTheWeb: Zone.Identifier ADS with ZoneId &gt;= 3
    ///    (Internet / restricted) on root binaries, aggregated
    ///    into one warning. Absence is normal and expected:
    ///    archives downloaded by Tide and extracted
    ///    programmatically do not propagate the zone mark, so
    ///    absence proves nothing and is never reported. Presence
    ///    means the binary (or its archive) came through a
    ///    browser/Explorer path -- worth a report line, not a
    ///    failure, since Explorer extraction of a genuine archive
    ///    does exactly this. Deliberately no
    ///    PropagateZoneIdentifier helper: stamping MOTW onto our
    ///    own staged, signature-verified files would make every
    ///    genuine install warn here and buys only SmartScreen
    ///    prompts we do not want; report-only is the right shape.
    ///
    /// Revocation feasibility: WinVerifyTrust with
    /// fdwRevocationChecks = WTD_REVOKE_WHOLECHAIN and
    /// dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL |
    /// WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT. Cache-only means
    /// Windows consults only CRL/OCSP data it already has; this
    /// layer never touches the network, never blocks on a dead
    /// OCSP responder, and degrades to RevocationUnknown offline.
    /// The trade-off is real: a freshly revoked cert whose CRL
    /// has never been cached on this machine reads as Unknown,
    /// not Revoked. That is the correct bias for a launcher --
    /// the alternative (online revocation with timeouts in the
    /// install path, hard-failing when a responder is down) is
    /// worse than the marginal detection. Diminishing returns
    /// beyond this point are steep.
    ///
    /// Defensive parsing throughout: every offset bounds-checked,
    /// descriptor/entry counts capped, per-file catch (a file
    /// that cannot be parsed is logged and skipped here;
    /// BuildHeuristics owns the MalformedPe finding).
    /// </summary>
    public static class DeepPeChecks
    {
        private const string LOG_IDENT = "DeepPeChecks";

        private const int MaxRootBinaries = 512;
        private const int MaxDelayDescriptors = 256;
        private const int MaxBoundDescriptors = 512;
        private const int MaxDebugEntries = 64;
        private const int MaxThunksPerDll = 4096;
        private const long MaxCertificateBlobBytes = 4L * 1024 * 1024;

        // DllCharacteristics bits
        private const ushort DllCharDynamicBase = 0x0040;   // ASLR
        private const ushort DllCharNxCompat = 0x0100;      // DEP
        private const ushort DllCharGuardCf = 0x4000;       // CFG
        private const ushort DllCharNoSeh = 0x0400;

        private static readonly string[] SuspiciousDelayDlls =
            { "wininet.dll", "winhttp.dll", "urlmon.dll", "ws2_32.dll" };

        private static readonly string[] SuspiciousDelayApis =
        {
            "internetopen", "httpsendrequest", "urldownloadtofile", "winhttpopen",
            "socket", "connect", "send", "cryptencrypt", "shellexecute",
            "createremotethread", "virtualallocex", "writeprocessmemory",
            "setwindowshookex", "getasynckeystate"
        };

        private static readonly string[] SuspiciousPdbFragments =
        {
            "\\users\\", "\\desktop\\", "\\downloads\\", "\\appdata\\", "\\temp\\",
            "stealer", "grabber", "keylog", "injector", "bypass", "crack",
            "cheat", "ratclient", "payload", "dropper"
        };

        /// <summary>
        /// Runs every deep check over <paramref name="root"/>.
        /// <paramref name="robloxSignedRelativePaths"/> are the
        /// relative paths the Authenticode layer verified as
        /// Roblox-signed. <paramref name="claimedVersionDate"/> is
        /// when this version supposedly shipped, or null if
        /// unknown (timestamp/countersignature checks then skip).
        /// Never throws.
        /// </summary>
        public static HeuristicResult Check(string root,
            IReadOnlySet<string> robloxSignedRelativePaths,
            DateTimeOffset? claimedVersionDate)
        {
            var failures = new List<IntegrityFinding>();
            var warnings = new List<IntegrityFinding>();
            var result = new HeuristicResult(failures, warnings);

            if (String.IsNullOrEmpty(root) || !Directory.Exists(root))
                return result;

            var robloxSigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (robloxSignedRelativePaths is not null)
            {
                foreach (string p in robloxSignedRelativePaths)
                    robloxSigned.Add(NormalizeRelative(p));
            }

            List<string> rootBinaries = EnumerateRootBinaries(root);

            // Aggregated warnings (see class summary): collected
            // here, emitted once at the end.
            var motwFiles = new List<string>();
            var revocationUnknown = new List<(string Relative, int RawResult)>();

            foreach (string relative in rootBinaries)
            {
                string fullPath = Path.Combine(root, relative);
                bool signed = robloxSigned.Contains(relative);
                try
                {
                    CheckMarkOfTheWeb(fullPath, relative, motwFiles);
                    CheckPeFile(fullPath, relative, signed, robloxSigned.Count > 0,
                        claimedVersionDate, warnings);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Deep PE check of '{relative}' failed; skipping file");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            // Revocation + countersignature: Roblox-signed files
            // wherever they sit; fallback to signed root exes when
            // the caller gave us no signed set.
            var revocationTargets = new List<string>();
            if (robloxSigned.Count > 0)
            {
                revocationTargets.AddRange(robloxSigned);
            }
            else
            {
                foreach (string relative in rootBinaries)
                {
                    if (relative.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        revocationTargets.Add(relative);
                }
            }

            foreach (string relative in revocationTargets)
            {
                try
                {
                    string fullPath = Path.Combine(root, relative);
                    if (!File.Exists(fullPath))
                        continue;

                    RevocationStatus status = CheckRevocation(fullPath, out int rawResult);
                    switch (status)
                    {
                        case RevocationStatus.Revoked:
                            failures.Add(new IntegrityFinding(IntegrityLayer.Authenticode, relative,
                                "RevokedCertificate",
                                $"WinVerifyTrust reports the signing certificate as REVOKED " +
                                $"(0x{rawResult:X8}). A revoked Roblox signing certificate is never " +
                                "legitimate; this build must not run."));
                            break;
                        case RevocationStatus.Unknown:
                            revocationUnknown.Add((relative, rawResult));
                            break;
                        // Ok / Unsigned: nothing here. Unsigned is
                        // the Authenticode layer's finding, not a
                        // revocation one.
                    }

                    if (claimedVersionDate is not null)
                        CheckCountersignature(fullPath, relative, claimedVersionDate.Value, warnings);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Revocation check of '{relative}' failed; skipping file");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            if (motwFiles.Count > 0)
            {
                warnings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, motwFiles[0],
                    "MarkOfTheWeb",
                    $"{motwFiles.Count} root binary/binaries carry a Zone.Identifier mark with " +
                    $"ZoneId >= 3 (Internet/restricted): {Preview(motwFiles)}. Programmatic extraction " +
                    "of a Tide-downloaded archive does not propagate this mark, so its presence means " +
                    "the binary or its archive arrived via a browser/Explorer path. Report-only: " +
                    "Explorer extraction of a genuine archive produces the same mark."));
            }

            if (revocationUnknown.Count > 0)
            {
                warnings.Add(new IntegrityFinding(IntegrityLayer.Authenticode, revocationUnknown[0].Relative,
                    "RevocationUnknown",
                    $"Certificate revocation could not be determined for {revocationUnknown.Count} " +
                    $"signed file(s) ({Preview(revocationUnknown.Select(u => $"{u.Relative} (0x{u.RawResult:X8})").ToList())}). " +
                    "Revocation is probed cache-only (no network), so offline / never-cached CRL data " +
                    "lands here. Report-only: unknown revocation never hard-fails a build."));
            }

            App.Logger.WriteLine(LOG_IDENT,
                $"Deep PE checks done: {failures.Count} failure(s), {warnings.Count} warning(s)");
            return result;
        }

        private static string Preview(List<string> items)
        {
            const int max = 8;
            string joined = String.Join(", ", items.Take(max));
            return items.Count > max ? joined + $", +{items.Count - max} more" : joined;
        }

        private static string NormalizeRelative(string path) =>
            path.Replace('/', '\\').TrimStart('\\');

        private static List<string> EnumerateRootBinaries(string root)
        {
            var result = new List<string>();
            try
            {
                foreach (string pattern in new[] { "*.exe", "*.dll" })
                {
                    foreach (string file in Directory.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly))
                    {
                        result.Add(Path.GetFileName(file));
                        if (result.Count >= MaxRootBinaries)
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not enumerate root binaries under {root}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        // ============================================================
        // Mark-of-the-Web
        // ============================================================

        private static void CheckMarkOfTheWeb(string fullPath, string relative, List<string> motwFiles)
        {
            int? zoneId = ReadZoneId(fullPath);
            if (zoneId is >= 3)
                motwFiles.Add(relative);
        }

        /// <summary>
        /// ZoneId from the Zone.Identifier alternate data stream,
        /// or null when there is no stream / no parseable ZoneId.
        /// Opening "path:Zone.Identifier" is the standard Win32
        /// ADS read; on non-NTFS volumes it simply throws and we
        /// report null.
        /// </summary>
        private static int? ReadZoneId(string fullPath)
        {
            try
            {
                string text = File.ReadAllText(fullPath + ":Zone.Identifier");
                foreach (string line in text.Split('\n'))
                {
                    string trimmed = line.Trim();
                    if (trimmed.StartsWith("ZoneId=", StringComparison.OrdinalIgnoreCase) &&
                        Int32.TryParse(trimmed.Substring("ZoneId=".Length),
                            NumberStyles.None, CultureInfo.InvariantCulture, out int zoneId))
                        return zoneId;
                }
            }
            catch
            {
                // No ADS / not NTFS / unreadable: absence is normal.
            }
            return null;
        }

        // ============================================================
        // PE structural checks
        // ============================================================

        private static void CheckPeFile(string fullPath, string relative, bool robloxSigned,
            bool signedSetKnown, DateTimeOffset? claimedVersionDate,
            List<IntegrityFinding> warnings)
        {
            using var pe = new PeImage(fullPath);
            if (!pe.IsPe)
                return; // BuildHeuristics owns malformed-PE reporting

            bool isExe = relative.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

            CheckMitigations(pe, relative, isExe, warnings);
            CheckCompileTimestamp(pe, relative, claimedVersionDate, warnings);

            string? pdbPath = pe.ReadPdbPath();
            CheckDebugInfo(pe, relative, pdbPath, robloxSigned, signedSetKnown, warnings);
            CheckDelayAndBoundImports(pe, relative, robloxSigned, warnings);
        }

        private static void CheckMitigations(PeImage pe, string relative, bool isExe,
            List<IntegrityFinding> warnings)
        {
            if (!isExe)
                return; // see thresholds in class summary

            bool aslr = (pe.DllCharacteristics & DllCharDynamicBase) != 0;
            bool dep = (pe.DllCharacteristics & DllCharNxCompat) != 0;
            if (aslr || dep)
                return;

            var missing = new List<string> { "ASLR (DYNAMIC_BASE)", "DEP (NX_COMPAT)" };
            if ((pe.DllCharacteristics & DllCharGuardCf) == 0)
                missing.Add("CFG (GUARD_CF)");

            var loadConfig = pe.ReadLoadConfig();
            if (loadConfig is null || loadConfig.Value.SecurityCookie == 0)
                missing.Add("GS stack cookie (no load-config security cookie)");

            // SafeSEH is x86-only; x64 uses the exception
            // directory instead and must not be judged on it.
            if (!pe.Is64 && (pe.DllCharacteristics & DllCharNoSeh) == 0 &&
                (loadConfig is null || loadConfig.Value.SeHandlerTable == 0 ||
                 loadConfig.Value.SeHandlerCount == 0))
                missing.Add("SafeSEH (no SE handler table)");

            warnings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                "MitigationFlagsMissing",
                $"Executable is missing both ASLR and DEP; also missing: {String.Join(", ", missing)}. " +
                "Genuine Roblox builds ship with ASLR+DEP (and CFG/GS); a build without them was " +
                "linked with nonstandard flags or post-processed. Warning only -- the Authenticode " +
                "layer decides trust."));
        }

        private static void CheckCompileTimestamp(PeImage pe, string relative,
            DateTimeOffset? claimedVersionDate, List<IntegrityFinding> warnings)
        {
            if (claimedVersionDate is null)
                return;

            uint raw = pe.TimeDateStamp;
            if (raw == 0 || raw == 0xFFFFFFFF)
                return; // reproducible-build placeholder

            DateTimeOffset compiled = DateTimeOffset.FromUnixTimeSeconds(raw);
            DateTimeOffset claimed = claimedVersionDate.Value;

            if (compiled > claimed.AddDays(30) || compiled < claimed.AddYears(-3))
            {
                warnings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                    "CompileTimestampAnomaly",
                    $"PE compile timestamp {compiled:yyyy-MM-dd} is far from the claimed version date " +
                    $"{claimed:yyyy-MM-dd} (allowed window: claimed -3 years .. claimed +30 days). " +
                    "Caveat: reproducible/deterministic builds and some linkers stamp this field " +
                    "arbitrarily, so this is a report-only signal."));
            }
        }

        private static void CheckDebugInfo(PeImage pe, string relative, string? pdbPath,
            bool robloxSigned, bool signedSetKnown, List<IntegrityFinding> warnings)
        {
            if (!String.IsNullOrEmpty(pdbPath))
            {
                string lower = pdbPath.ToLowerInvariant();
                string? hit = SuspiciousPdbFragments.FirstOrDefault(f => lower.Contains(f));

                if (hit is not null)
                {
                    warnings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                        "DebugInfoAnomaly",
                        $"Debug PDB path '{pdbPath}' contains '{hit.Trim('\\')}'. Genuine Roblox " +
                        "binaries are built on CI machines with neutral paths; a user-profile / " +
                        "stealer-ish build path suggests a home-built binary."));
                }
                else if (signedSetKnown && !robloxSigned && lower.Contains("roblox"))
                {
                    warnings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                        "DebugInfoAnomaly",
                        $"Debug PDB path '{pdbPath}' claims a Roblox build, but this file is not in " +
                        "the Roblox-signed set. Claimed provenance and actual signer disagree."));
                }
            }

            // Rich header: MSVC linkers embed one; its absence in a
            // binary that otherwise looks MSVC-built (Roblox-signed
            // or PDB-carrying) means the header was stripped or the
            // binary was relinked. Warning only.
            if (!pe.HasRichHeader && (robloxSigned || !String.IsNullOrEmpty(pdbPath)))
            {
                warnings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                    "DebugInfoAnomaly",
                    "No Rich header in a binary that otherwise looks MSVC-built " +
                    (robloxSigned ? "(Roblox-signed)" : "(carries a PDB path)") +
                    ". Genuine MSVC-linked Roblox binaries carry a Rich header; absence suggests " +
                    "header stripping or a non-MSVC relink. Report-only."));
            }
        }

        private static void CheckDelayAndBoundImports(PeImage pe, string relative,
            bool robloxSigned, List<IntegrityFinding> warnings)
        {
            var delayImports = pe.ReadDelayImports();       // dll -> functions
            var boundDlls = pe.ReadBoundImportDlls();
            var normalDlls = pe.ReadImportDlls();

            if (!robloxSigned && delayImports.Count > 0)
            {
                var hits = new List<string>();
                foreach (var (dll, functions) in delayImports)
                {
                    if (SuspiciousDelayDlls.Contains(dll, StringComparer.OrdinalIgnoreCase))
                        hits.Add(dll);

                    foreach (string function in functions)
                    {
                        string lower = function.ToLowerInvariant();
                        // Short generic names (send/connect/socket)
                        // must match exactly -- prefix matching would
                        // flag SendMessage/ConnectNamedPipe. Longer
                        // names prefix-match to catch A/W variants.
                        if (SuspiciousDelayApis.Any(api => api.Length <= 7
                                ? lower == api
                                : lower.StartsWith(api, StringComparison.Ordinal)))
                            hits.Add($"{dll}!{function}");
                    }
                }

                if (hits.Count > 0)
                {
                    warnings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                        "DelayLoadAnomaly",
                        $"Unsigned/non-Roblox binary delay-loads suspicious network/process APIs: " +
                        $"{Preview(hits.Distinct(StringComparer.OrdinalIgnoreCase).ToList())}. " +
                        "Delay-loading keeps these out of the normal import table, where import-based " +
                        "heuristics look first. Report-only."));
                }
            }

            if (boundDlls.Count > 0)
            {
                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string dll in normalDlls)
                    known.Add(dll);
                foreach (string dll in delayImports.Keys)
                    known.Add(dll);

                var orphaned = boundDlls.Where(d => !known.Contains(d)).ToList();
                if (orphaned.Count > 0)
                {
                    warnings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                        "DelayLoadAnomaly",
                        $"Bound-import table names DLL(s) absent from both the import and delay-import " +
                        $"tables: {Preview(orphaned)}. Modern MSVC emits no bound imports; a stale or " +
                        "forged binding table suggests post-link editing. Report-only."));
                }
            }
        }

        // ============================================================
        // Countersignature evidence
        // ============================================================

        // DER encodings of the two timestamp-evidence OIDs.
        private static readonly byte[] CountersignatureOidDer =
            { 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x09, 0x06 };
        private static readonly byte[] TimestampTokenOidDer =
            { 0x06, 0x0B, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x09, 0x10, 0x02, 0x0E };

        private static void CheckCountersignature(string fullPath, string relative,
            DateTimeOffset claimedVersionDate, List<IntegrityFinding> warnings)
        {
            using X509Certificate2? cert = SignatureVerifier.GetSignerCertificate(fullPath);
            if (cert is null)
                return; // unsigned: Authenticode layer's finding

            DateTimeOffset notAfter = new(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero);
            if (notAfter >= claimedVersionDate)
                return; // cert was still valid on the claimed date

            bool hasTimestampEvidence = false;
            try
            {
                using var pe = new PeImage(fullPath);
                byte[]? blob = pe.ReadCertificateBlob(MaxCertificateBlobBytes);
                if (blob is not null)
                {
                    hasTimestampEvidence =
                        ContainsBytes(blob, CountersignatureOidDer) ||
                        ContainsBytes(blob, TimestampTokenOidDer);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    $"Could not inspect certificate blob of '{relative}': {ex.Message}");
            }

            if (!hasTimestampEvidence)
            {
                warnings.Add(new IntegrityFinding(IntegrityLayer.Authenticode, relative,
                    "CountersignatureAnomaly",
                    $"Signing certificate '{cert.Subject}' expired {notAfter:yyyy-MM-dd}, before the " +
                    $"claimed version date {claimedVersionDate:yyyy-MM-dd}, and the signature carries " +
                    "no countersignature / RFC 3161 timestamp evidence. Without a trusted timestamp " +
                    "there is no proof the signature predates expiry. Report-only: WinVerifyTrust " +
                    "in the Authenticode layer is the expiry authority."));
            }
        }

        private static bool ContainsBytes(byte[] haystack, byte[] needle) =>
            haystack.AsSpan().IndexOf(needle) >= 0;

        // ============================================================
        // Revocation (WinVerifyTrust, cache-only)
        // ============================================================

        private const int CertERevoked = unchecked((int)0x800B010C);
        private const int TrustENoSignature = unchecked((int)0x800B0100);
        private const int TrustESubjectFormUnknown = unchecked((int)0x800B0003);

        /// <summary>
        /// Cache-only revocation probe for one signed file. Never
        /// touches the network and never throws; see the class
        /// summary for the feasibility trade-off.
        /// </summary>
        public static RevocationStatus CheckRevocation(string path) =>
            CheckRevocation(path, out _);

        /// <summary>As <see cref="CheckRevocation(string)"/>, with the raw WinVerifyTrust result.</summary>
        public static RevocationStatus CheckRevocation(string path, out int rawResult)
        {
            rawResult = -1;
            try
            {
                rawResult = WinVerifyTrustRevocation(path);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Revocation probe of '{path}' threw");
                App.Logger.WriteException(LOG_IDENT, ex);
                return RevocationStatus.Unknown;
            }

            return rawResult switch
            {
                0 => RevocationStatus.Ok,
                CertERevoked => RevocationStatus.Revoked,
                TrustENoSignature or TrustESubjectFormUnknown => RevocationStatus.Unsigned,
                // Includes CRYPT_E_REVOCATION_OFFLINE (0x80092013),
                // CERT_E_REVOCATION_FAILURE (0x800B010E), untrusted
                // root, expiry, hash mismatch: revocation itself is
                // undetermined here; other layers own those verdicts.
                _ => RevocationStatus.Unknown
            };
        }

        private static readonly Guid WinTrustActionGenericVerifyV2 =
            new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

        private const uint WtdUiNone = 2;
        private const uint WtdRevokeWholeChain = 1;
        private const uint WtdChoiceFile = 1;
        private const uint WtdStateActionVerify = 1;
        private const uint WtdStateActionClose = 2;
        private const uint WtdCacheOnlyUrlRetrieval = 0x1000;
        private const uint WtdRevocationCheckChainExcludeRoot = 0x80;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WinTrustFileInfo
        {
            public uint cbStruct;
            public string pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private class WinTrustData
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public string? pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
        private static extern int WinVerifyTrust(IntPtr hwnd,
            [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID, [In, Out] WinTrustData pWVTData);

        private static int WinVerifyTrustRevocation(string filePath)
        {
            var fileInfo = new WinTrustFileInfo
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                pcwszFilePath = filePath,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };

            IntPtr fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
            try
            {
                Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

                var trustData = new WinTrustData
                {
                    cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                    pPolicyCallbackData = IntPtr.Zero,
                    pSIPClientData = IntPtr.Zero,
                    dwUIChoice = WtdUiNone,
                    fdwRevocationChecks = WtdRevokeWholeChain,
                    dwUnionChoice = WtdChoiceFile,
                    pFile = fileInfoPtr,
                    dwStateAction = WtdStateActionVerify,
                    hWVTStateData = IntPtr.Zero,
                    pwszURLReference = null,
                    // Cache-only: CRL/OCSP only if Windows already
                    // has it. No network, no responder timeouts in
                    // the install path, offline = Unknown.
                    dwProvFlags = WtdCacheOnlyUrlRetrieval | WtdRevocationCheckChainExcludeRoot,
                    dwUIContext = 0,
                    pSignatureSettings = IntPtr.Zero
                };

                int result = WinVerifyTrust(IntPtr.Zero, WinTrustActionGenericVerifyV2, trustData);

                trustData.dwStateAction = WtdStateActionClose;
                WinVerifyTrust(IntPtr.Zero, WinTrustActionGenericVerifyV2, trustData);

                return result;
            }
            finally
            {
                Marshal.DestroyStructure<WinTrustFileInfo>(fileInfoPtr);
                Marshal.FreeHGlobal(fileInfoPtr);
            }
        }

        // ============================================================
        // Defensive PE image reader (ranges only, never slurps)
        // ============================================================

        private sealed class PeImage : IDisposable
        {
            private readonly FileStream _stream;
            private readonly List<(uint VirtualAddress, uint VirtualSize, uint RawPointer, uint RawSize)> _sections = new();
            private readonly (uint Rva, uint Size)[] _directories = new (uint, uint)[16];
            private long _peOffset;

            // private set (not get-only): assigned inside the
            // constructor's try/catch, where get-only auto-properties
            // trip definite-assignment rules.
            public bool IsPe { get; private set; }
            public bool Is64 { get; private set; }
            public uint TimeDateStamp { get; private set; }
            public ushort DllCharacteristics { get; private set; }
            public bool HasRichHeader { get; private set; }

            public PeImage(string path)
            {
                _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                Length = _stream.Length;

                try
                {
                    if (Length < 64 || U16(0) != 0x5A4D)
                        return;

                    _peOffset = I32(0x3C);
                    if (_peOffset < 64 || _peOffset > Length - 24 || U32(_peOffset) != 0x00004550)
                        return;

                    long coff = _peOffset + 4;
                    TimeDateStamp = U32(coff + 4);
                    int sectionCount = U16(coff + 2);
                    int optionalSize = U16(coff + 16);
                    if (sectionCount > 96)
                        return;

                    long optional = coff + 20;
                    ushort magic = U16(optional);
                    if (magic == 0x20B)
                        Is64 = true;
                    else if (magic != 0x10B)
                        return;

                    // DllCharacteristics sits at optional+70 in
                    // both PE32 and PE32+.
                    DllCharacteristics = U16(optional + 70);

                    uint directoryCount = U32(optional + (Is64 ? 108 : 92));
                    long directories = optional + (Is64 ? 112 : 96);
                    for (int i = 0; i < _directories.Length && i < directoryCount; i++)
                    {
                        if (directories + i * 8 + 8 > optional + optionalSize)
                            break;
                        _directories[i] = (U32(directories + i * 8), U32(directories + i * 8 + 4));
                    }

                    long sectionTable = optional + optionalSize;
                    for (int i = 0; i < sectionCount; i++)
                    {
                        long s = sectionTable + (long)i * 40;
                        _sections.Add((U32(s + 12), U32(s + 8), U32(s + 20), U32(s + 16)));
                    }

                    HasRichHeader = DetectRichHeader();
                    IsPe = true;
                }
                catch
                {
                    IsPe = false;
                }
            }

            public long Length { get; }

            public void Dispose() => _stream.Dispose();

            // Rich header lives in the DOS stub between offset
            // 0x40 and e_lfanew: a "DanS" block XORed with a key,
            // terminated by "Rich" + key in plaintext. Presence of
            // the "Rich" signature with a matching XORed "DanS"
            // earlier is the standard detection.
            private bool DetectRichHeader()
            {
                long stubLength = Math.Min(_peOffset, 64 * 1024);
                if (stubLength < 0x40 + 8)
                    return false;

                byte[] stub = ReadAt(0, (int)stubLength);
                for (int i = 0x40; i + 8 <= stub.Length; i += 4)
                {
                    if (stub[i] != (byte)'R' || stub[i + 1] != (byte)'i' ||
                        stub[i + 2] != (byte)'c' || stub[i + 3] != (byte)'h')
                        continue;

                    uint key = BitConverter.ToUInt32(stub, i + 4);
                    // Search backwards for "DanS" XOR key.
                    for (int j = 0x40; j < i; j += 4)
                    {
                        uint value = BitConverter.ToUInt32(stub, j) ^ key;
                        if (value == 0x536E6144) // "DanS" little-endian
                            return true;
                    }
                    return false; // "Rich" present but no valid DanS: forged/stripped
                }
                return false;
            }

            public (ulong SecurityCookie, ulong SeHandlerTable, ulong SeHandlerCount)? ReadLoadConfig()
            {
                try
                {
                    var (rva, size) = _directories[10]; // load config
                    if (rva == 0 || size < 4)
                        return null;

                    long offset = RvaToOffset(rva);
                    uint declaredSize = U32(offset);
                    long available = Math.Min(size, declaredSize == 0 ? size : declaredSize);

                    // Field offsets differ PE32 vs PE32+ (see
                    // IMAGE_LOAD_CONFIG_DIRECTORY32/64).
                    long cookieAt = Is64 ? 88 : 60;
                    long seTableAt = Is64 ? 96 : 64;
                    long seCountAt = Is64 ? 104 : 68;
                    int pointerSize = Is64 ? 8 : 4;

                    ulong ReadPointer(long fieldOffset) =>
                        fieldOffset + pointerSize <= available
                            ? (Is64 ? U64(offset + fieldOffset) : U32(offset + fieldOffset))
                            : 0;

                    return (ReadPointer(cookieAt), ReadPointer(seTableAt), ReadPointer(seCountAt));
                }
                catch
                {
                    return null;
                }
            }

            /// <summary>PDB path from the CodeView debug entry, or null.</summary>
            public string? ReadPdbPath()
            {
                try
                {
                    var (rva, size) = _directories[6]; // debug
                    if (rva == 0 || size < 28)
                        return null;

                    long offset = RvaToOffset(rva);
                    int entries = (int)Math.Min(size / 28, MaxDebugEntries);

                    for (int i = 0; i < entries; i++)
                    {
                        long entry = offset + (long)i * 28;
                        uint type = U32(entry + 12);
                        uint dataSize = U32(entry + 16);
                        uint rawPointer = U32(entry + 24);
                        if (type != 2 || dataSize < 24 || rawPointer == 0) // CodeView only
                            continue;

                        byte[] header = ReadAt(rawPointer, 4);
                        string signature = Encoding.ASCII.GetString(header);
                        int pathOffset = signature switch
                        {
                            "RSDS" => 24, // sig + GUID(16) + age(4)
                            "NB10" => 16, // sig + offset(4) + timestamp(4) + age(4)
                            _ => -1
                        };
                        if (pathOffset < 0 || dataSize <= pathOffset)
                            continue;

                        int maxPath = (int)Math.Min(dataSize - pathOffset, 1024);
                        return CString(rawPointer + pathOffset, maxPath);
                    }
                }
                catch
                {
                    // Unparseable debug directory: no PDB evidence.
                }
                return null;
            }

            /// <summary>Delay-loaded DLL -> imported function names.</summary>
            public Dictionary<string, List<string>> ReadDelayImports()
            {
                var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    var (rva, _) = _directories[13]; // delay import
                    if (rva == 0)
                        return result;

                    long descriptor = RvaToOffset(rva);
                    for (int d = 0; d < MaxDelayDescriptors; d++, descriptor += 32)
                    {
                        uint nameRva = U32(descriptor + 4);
                        uint nameTableRva = U32(descriptor + 16); // DelayImportNameTable (INT)
                        if (nameRva == 0 && nameTableRva == 0)
                            break;

                        string dll = CString(RvaToOffset(nameRva), 256);
                        var functions = ReadThunkNames(nameTableRva);
                        if (dll.Length > 0)
                            result[dll] = functions;
                    }
                }
                catch
                {
                    // Partial results are still useful evidence.
                }
                return result;
            }

            /// <summary>DLL names from the normal import table.</summary>
            public List<string> ReadImportDlls()
            {
                var result = new List<string>();
                try
                {
                    var (rva, _) = _directories[1]; // import
                    if (rva == 0)
                        return result;

                    long descriptor = RvaToOffset(rva);
                    for (int d = 0; d < MaxBoundDescriptors; d++, descriptor += 20)
                    {
                        uint nameRva = U32(descriptor + 12);
                        if (U32(descriptor) == 0 && nameRva == 0 && U32(descriptor + 16) == 0)
                            break;
                        if (nameRva != 0)
                            result.Add(CString(RvaToOffset(nameRva), 256));
                    }
                }
                catch
                {
                }
                return result;
            }

            /// <summary>DLL names from the bound-import table.</summary>
            public List<string> ReadBoundImportDlls()
            {
                var result = new List<string>();
                try
                {
                    var (rva, size) = _directories[11]; // bound import
                    if (rva == 0 || size < 8)
                        return result;

                    long start = RvaToOffset(rva);
                    long end = Math.Min(start + size, Length);
                    long descriptor = start;

                    for (int d = 0; d < MaxBoundDescriptors && descriptor + 8 <= end; d++)
                    {
                        uint timeDateStamp = U32(descriptor);
                        ushort nameOffset = U16(descriptor + 4);
                        ushort forwarderRefs = U16(descriptor + 6);
                        if (timeDateStamp == 0 && nameOffset == 0 && forwarderRefs == 0)
                            break;

                        if (nameOffset > 0 && start + nameOffset < end)
                            result.Add(CString(start + nameOffset, 256));

                        descriptor += 8 + (long)forwarderRefs * 8;
                    }
                }
                catch
                {
                }
                return result;
            }

            /// <summary>
            /// Raw PKCS#7 blob from the security directory, or
            /// null. The security directory's "RVA" is a file
            /// offset by definition. Capped; the caller only scans
            /// it for OID evidence.
            /// </summary>
            public byte[]? ReadCertificateBlob(long capBytes)
            {
                var (offset, size) = _directories[4]; // security (file offset, not RVA)
                if (offset == 0 || size <= 8)
                    return null;

                // WIN_CERTIFICATE: dwLength, wRevision,
                // wCertificateType (0x0002 = PKCS_SIGNED_DATA).
                uint length = U32(offset);
                ushort certType = U16(offset + 6);
                if (certType != 0x0002 || length <= 8)
                    return null;

                long blobLength = Math.Min(Math.Min(length, size) - 8, capBytes);
                if (blobLength <= 0 || offset + 8 + blobLength > Length)
                    return null;

                return ReadAt(offset + 8, (int)blobLength);
            }

            private List<string> ReadThunkNames(uint thunkRva)
            {
                var names = new List<string>();
                if (thunkRva == 0)
                    return names;

                long thunk = RvaToOffset(thunkRva);
                int thunkSize = Is64 ? 8 : 4;
                ulong ordinalFlag = Is64 ? 0x8000000000000000UL : 0x80000000UL;

                for (int t = 0; t < MaxThunksPerDll; t++, thunk += thunkSize)
                {
                    ulong value = Is64 ? U64(thunk) : U32(thunk);
                    if (value == 0)
                        break;
                    if ((value & ordinalFlag) != 0)
                        continue; // ordinal imports carry no name to judge

                    uint hintNameRva = (uint)(value & 0x7FFFFFFF);
                    names.Add(CString(RvaToOffset(hintNameRva) + 2, 512));
                }
                return names;
            }

            private long RvaToOffset(uint rva)
            {
                foreach (var section in _sections)
                {
                    uint span = Math.Max(section.VirtualSize, section.RawSize);
                    if (rva >= section.VirtualAddress && rva < section.VirtualAddress + span)
                    {
                        long offset = (long)section.RawPointer + (rva - section.VirtualAddress);
                        if (offset < 0 || offset >= Length)
                            throw new InvalidDataException("RVA maps outside file");
                        return offset;
                    }
                }
                if (rva < Length)
                    return rva; // header-resident
                throw new InvalidDataException("RVA not in any section");
            }

            private byte[] ReadAt(long offset, int count)
            {
                if (offset < 0 || count < 0 || offset > Length - count)
                    throw new InvalidDataException("Read past end of file");

                byte[] buffer = new byte[count];
                _stream.Seek(offset, SeekOrigin.Begin);
                int done = 0;
                while (done < count)
                {
                    int read = _stream.Read(buffer, done, count - done);
                    if (read <= 0)
                        throw new InvalidDataException("Short read");
                    done += read;
                }
                return buffer;
            }

            private ushort U16(long offset)
            {
                byte[] b = ReadAt(offset, 2);
                return (ushort)(b[0] | (b[1] << 8));
            }

            private uint U32(long offset)
            {
                byte[] b = ReadAt(offset, 4);
                return (uint)(b[0] | (b[1] << 8) | (b[2] << 16) | (b[3] << 24));
            }

            private int I32(long offset) => unchecked((int)U32(offset));

            private ulong U64(long offset)
            {
                byte[] b = ReadAt(offset, 8);
                ulong value = 0;
                for (int i = 7; i >= 0; i--)
                    value = (value << 8) | b[i];
                return value;
            }

            private string CString(long offset, int maxLength)
            {
                if (offset < 0 || offset >= Length)
                    throw new InvalidDataException("String offset outside file");

                int count = (int)Math.Min(maxLength, Length - offset);
                byte[] bytes = ReadAt(offset, count);
                int end = Array.IndexOf(bytes, (byte)0);
                if (end < 0)
                    end = bytes.Length;
                return Encoding.ASCII.GetString(bytes, 0, end);
            }
        }
    }
}
