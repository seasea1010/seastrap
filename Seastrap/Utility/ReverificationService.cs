namespace Seastrap.Utility
{
    /// <summary>
    /// Re-verification of the *already installed* Player build:
    /// the version Tide would launch right now (the active pin --
    /// instance pin first, then the default-install pin -- else
    /// the current DistributionState version; the VNG install
    /// when UseVng is on).
    ///
    /// This is the cheap, focused counterpart to
    /// BuildIntegrityVerifier's full five-layer pass over a
    /// staged tree. It answers "has the installed folder been
    /// tampered with since it was deployed?" with two layers:
    ///
    ///  1. Authenticode: RobloxPlayerBeta.exe must carry a
    ///     publicly trusted ROBLOX CORPORATION signature, and
    ///     every other root *.exe/*.dll must be Roblox- or
    ///     Microsoft-signed. The root is where DLL sideloading
    ///     next to the player happens, so that is where this
    ///     check concentrates; subfolders are the full
    ///     verifier's job, not this one's.
    ///  2. HashPin: VerifiedBuildPins.Check against the pin
    ///     recorded when this GUID first passed full
    ///     verification. No pin yet is not a failure (first
    ///     sight -- nothing to compare against) and is reported
    ///     as a Skipped layer so the report never claims a
    ///     check that did not run. VerifiedBuildPins.Check
    ///     itself returns no findings in that case, so the
    ///     layer detail says so explicitly.
    ///
    /// Calibration note: a genuine root DLL that ships unsigned
    /// (some vendor redistributables do) will be reported as
    /// UnsignedBinary here even though the full verifier has a
    /// documented exception list for those. That is deliberate
    /// for this service -- it is a tamper alarm for the
    /// installed folder, and callers that need the calibrated
    /// verdict should run BuildIntegrityVerifier instead. The
    /// finding Detail names the signer (or its absence) so a
    /// human can tell "unsigned vendor DLL" from "replaced by
    /// a stranger's binary" at a glance.
    ///
    /// Never throws: every failure mode becomes a finding or a
    /// null return, because callers run this on startup /
    /// settings-page paths where a crash would be worse than
    /// the tampering it is looking for.
    /// </summary>
    public static class ReverificationService
    {
        private const string LOG_IDENT = "ReverificationService";

        private const string PlayerExecutableName = "RobloxPlayerBeta.exe";

        // Publisher subject fragments accepted for root
        // binaries. RobloxPlayerBeta.exe itself is held to the
        // Roblox fragment only (see CheckRootBinaries).
        private static readonly string[] RobloxFragments = { "ROBLOX CORPORATION" };
        private static readonly string[] RootBinaryFragments = { "ROBLOX CORPORATION", "Microsoft Corporation", "Microsoft Windows" };

        /// <summary>
        /// Checks the currently installed (or pinned) Player
        /// build. Returns null when nothing is installed -- no
        /// version GUID is recorded at all -- so callers can
        /// distinguish "nothing to check" from "checked and
        /// failed". A recorded GUID whose folder has vanished
        /// is *not* null: that is exactly the kind of
        /// disappearance this service exists to surface, so it
        /// returns a failed report.
        /// </summary>
        public static async Task<IntegrityReport?> CheckInstalledAsync()
        {
            try
            {
                if (!Paths.Initialized)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Paths not initialized yet; nothing to re-verify");
                    return null;
                }

                (string versionGuid, string root) = ResolveInstalledBuild();

                if (String.IsNullOrEmpty(versionGuid))
                {
                    App.Logger.WriteLine(LOG_IDENT, "No installed Player version recorded; nothing to re-verify");
                    return null;
                }

                App.Logger.WriteLine(LOG_IDENT, $"Re-verifying installed build {versionGuid} at {root}");

                // Signature checks (WinVerifyTrust per binary)
                // and pin hashing are CPU/IO work over the whole
                // root; keep them off the caller's thread so a
                // settings page or startup path never stalls.
                return await Task.Run(() => CheckInstalled(versionGuid, root));
            }
            catch (Exception ex)
            {
                // Fail visible, not silent and not crashing: a
                // report that says the check itself broke.
                App.Logger.WriteLine(LOG_IDENT, "Re-verification could not run");
                App.Logger.WriteException(LOG_IDENT, ex);

                var report = new IntegrityReport
                {
                    VersionGuid = "",
                    CheckedAt = DateTimeOffset.Now
                };
                report.Layers.Add(new IntegrityLayerResult(IntegrityLayer.Authenticode,
                    IntegrityVerdict.Failed, "LayerCheckFailed", 0,
                    $"Re-verification could not run ({ex.GetType().Name}: {ex.Message})."));
                report.Findings.Add(new IntegrityFinding(IntegrityLayer.Authenticode, ".",
                    "LayerCheckFailed",
                    $"Re-verification could not run ({ex.GetType().Name}: {ex.Message}); the installed build cannot be vouched for."));
                return report;
            }
        }

        /// <summary>
        /// The GUID + folder Tide would launch now. The active
        /// pin wins over the recorded current version because a
        /// pinned install launches the pinned folder even while
        /// DistributionState still names a newer one; checking
        /// the newer folder would vouch for bytes that never
        /// run. VNG has no pin concept and its own Versions
        /// root, so it resolves from VngState directly.
        /// </summary>
        private static (string VersionGuid, string Root) ResolveInstalledBuild()
        {
            if (App.Settings.Prop.UseVng)
            {
                string vngGuid = App.VngState.Prop.VersionGuid ?? "";
                return (vngGuid, Path.Combine(Paths.VersionsVng, vngGuid));
            }

            string pin = InstanceManager.GetActivePin(InstanceManager.ResolveActiveInstance());

            if (!String.IsNullOrEmpty(pin))
                return (pin, Path.Combine(Paths.Versions, pin));

            string current = App.PlayerState.Prop.VersionGuid ?? "";
            return (current, Path.Combine(Paths.Versions, current));
        }

        private static IntegrityReport CheckInstalled(string versionGuid, string root)
        {
            var report = new IntegrityReport
            {
                VersionGuid = versionGuid,
                CheckedAt = DateTimeOffset.Now
            };

            if (!Directory.Exists(root))
            {
                string detail = $"Installed build folder is missing: {root}. " +
                    "The version is recorded as installed but its files are gone (deleted, moved, or quarantined by antivirus).";

                report.Layers.Add(new IntegrityLayerResult(IntegrityLayer.Authenticode,
                    IntegrityVerdict.Failed, "RootUnreadable", 0, detail));
                report.Layers.Add(new IntegrityLayerResult(IntegrityLayer.HashPin,
                    IntegrityVerdict.Skipped, "RootUnreadable", 0,
                    "Skipped: build folder is missing, so there is nothing to hash."));
                report.Findings.Add(new IntegrityFinding(IntegrityLayer.Authenticode, ".",
                    "LayerCheckFailed", detail));

                App.Logger.WriteLine(LOG_IDENT, detail);
                return report;
            }

            // Layer 1: Authenticode over the player + root binaries.
            var authenticodeFindings = new List<IntegrityFinding>();
            int filesChecked = CheckRootBinaries(root, authenticodeFindings);

            report.Findings.AddRange(authenticodeFindings);
            report.Layers.Add(new IntegrityLayerResult(IntegrityLayer.Authenticode,
                authenticodeFindings.Count == 0 ? IntegrityVerdict.Passed : IntegrityVerdict.Failed,
                authenticodeFindings.Count == 0 ? "Ok" : "PublisherCheckFailed",
                filesChecked,
                authenticodeFindings.Count == 0
                    ? $"RobloxPlayerBeta.exe and {filesChecked - 1} other root binaries carry trusted Roblox/Microsoft signatures."
                    : $"{authenticodeFindings.Count} root binary check(s) failed; see findings."));

            // Layer 2: hash pin recorded at first full verification.
            List<IntegrityFinding> pinFindings;

            try
            {
                pinFindings = VerifiedBuildPins.Check(versionGuid, root);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Hash pin check threw");
                App.Logger.WriteException(LOG_IDENT, ex);
                pinFindings = new List<IntegrityFinding>
                {
                    new(IntegrityLayer.HashPin, ".", "LayerCheckFailed",
                        $"Hash pin check could not run ({ex.GetType().Name}: {ex.Message}).")
                };
            }

            report.Findings.AddRange(pinFindings);
            report.Layers.Add(new IntegrityLayerResult(IntegrityLayer.HashPin,
                pinFindings.Count == 0 ? IntegrityVerdict.Passed : IntegrityVerdict.Failed,
                pinFindings.Count == 0 ? "Ok" : "HashPinMismatch",
                0,
                pinFindings.Count == 0
                    ? "Root binaries match the hash pin recorded at first verification (or no pin exists yet for this version)."
                    : $"{pinFindings.Count} pinned binary check(s) failed; the installed bytes differ from the previously verified build."));

            App.Logger.WriteLine(LOG_IDENT,
                $"Re-verification of {versionGuid}: {(report.Passed ? "PASSED" : "FAILED")} " +
                $"({filesChecked} root binaries signature-checked, {report.Findings.Count} finding(s))");

            foreach (IntegrityFinding finding in report.Findings)
                App.Logger.WriteLine(LOG_IDENT, $"  [{finding.ReasonCode}] {finding.RelativePath}: {finding.Detail}");

            return report;
        }

        /// <summary>
        /// Signature-checks RobloxPlayerBeta.exe (Roblox only)
        /// and every other root *.exe/*.dll (Roblox or
        /// Microsoft). Returns how many files were checked;
        /// problems are appended to <paramref name="findings"/>
        /// with the existing reason-code vocabulary:
        /// UnsignedBinary (no signer at all), WrongPublisher
        /// (signed, but by somebody else), and
        /// SignatureHashMismatch (right publisher name, but the
        /// strict chain/hash verification failed -- tampered
        /// bytes or an untrusted chain claiming that name).
        /// </summary>
        private static int CheckRootBinaries(string root, List<IntegrityFinding> findings)
        {
            var binaries = new List<string>();

            foreach (string pattern in new[] { "*.exe", "*.dll" })
            {
                try
                {
                    binaries.AddRange(Directory.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly));
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not enumerate {pattern} under {root}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    findings.Add(new IntegrityFinding(IntegrityLayer.Authenticode, ".",
                        "LayerCheckFailed",
                        $"Could not list root {pattern} files ({ex.GetType().Name}: {ex.Message}); root binaries cannot be vouched for."));
                }
            }

            binaries.Sort(StringComparer.OrdinalIgnoreCase);

            string playerPath = Path.Combine(root, PlayerExecutableName);

            if (!File.Exists(playerPath))
            {
                findings.Add(new IntegrityFinding(IntegrityLayer.Authenticode, PlayerExecutableName,
                    "UnsignedBinary",
                    "RobloxPlayerBeta.exe is missing from the installed build folder."));
            }

            int filesChecked = 0;

            foreach (string path in binaries)
            {
                string name = Path.GetFileName(path);
                bool isPlayer = String.Equals(name, PlayerExecutableName, StringComparison.OrdinalIgnoreCase);
                string[] fragments = isPlayer ? RobloxFragments : RootBinaryFragments;

                filesChecked++;

                if (SignatureVerifier.VerifyPublisherSignature(path, fragments))
                    continue;

                // Distinguish *why* it failed so the report is
                // actionable: no signer, wrong signer, or the
                // right name with a broken chain/hash.
                string? subject = null;

                try
                {
                    using var cert = SignatureVerifier.GetSignerCertificate(path);
                    subject = cert?.Subject;
                }
                catch
                {
                    subject = null;
                }

                if (subject is null)
                {
                    findings.Add(new IntegrityFinding(IntegrityLayer.Authenticode, name,
                        "UnsignedBinary",
                        isPlayer
                            ? "RobloxPlayerBeta.exe carries no Authenticode signature; a genuine Roblox build is always ROBLOX CORPORATION-signed."
                            : "Root binary carries no Authenticode signature. Genuine vendor redistributables can ship unsigned, " +
                              "but an unsigned binary beside RobloxPlayerBeta.exe is also the classic DLL-sideloading position."));
                }
                else if (!fragments.Any(fragment => subject.Contains(fragment, StringComparison.OrdinalIgnoreCase)))
                {
                    findings.Add(new IntegrityFinding(IntegrityLayer.Authenticode, name,
                        "WrongPublisher",
                        $"Signed by '{subject}', not by {(isPlayer ? "ROBLOX CORPORATION" : "Roblox or Microsoft")}."));
                }
                else
                {
                    findings.Add(new IntegrityFinding(IntegrityLayer.Authenticode, name,
                        "SignatureHashMismatch",
                        $"Signer subject '{subject}' matches an expected publisher, but strict WinVerifyTrust verification failed " +
                        "(file contents no longer match the signature, or the chain does not reach a trusted root)."));
                }
            }

            return filesChecked;
        }
    }
}
