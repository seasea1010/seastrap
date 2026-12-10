using System.Diagnostics;

namespace Seastrap.Utility
{
    /// <summary>
    /// Security check for a Tide update executable, run before the
    /// update is applied (automatic download, the downloaded
    /// process's swap, and manual replacement). This is on top of
    /// the existing gates (SHA-256 against the feed, same-signer
    /// Authenticode): signature integrity, certificate revocation,
    /// PE structure sanity, version-resource identity, sane size,
    /// and Microsoft Defender / ClamAV scans when available.
    ///
    /// Hard failures reject the update. A scanner that cannot run
    /// (Defender disabled, ClamAV absent) is logged as unavailable
    /// and does not block the update, matching the build-integrity
    /// layers; a scanner that reports infection always blocks.
    /// The Roblox-build heuristics are deliberately not reused
    /// here: Tide legitimately contains cookie/DPAPI/TPM code and
    /// the stealer-domain denylist itself, so those layers would
    /// false-positive on a genuine Tide binary.
    /// </summary>
    public static class UpdateSecurityChecker
    {
        private const string LOG_IDENT = "UpdateSecurityChecker";

        private const long MinSaneBytes = 1024 * 1024;
        private const long MaxSaneBytes = 64L * 1024 * 1024;

        public sealed record Result(bool Passed, string Detail);

        public static async Task<Result> CheckAsync(
            string exePath, string? expectedVersion, CancellationToken cancellationToken = default)
        {
            var notes = new List<string>();

            Result Fail(string detail)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Update security check FAILED for {exePath}: {detail}");
                return new Result(false, detail);
            }

            try
            {
                var info = new FileInfo(exePath);
                if (!info.Exists)
                    return Fail("update file does not exist");
                if (info.Length < MinSaneBytes || info.Length > MaxSaneBytes)
                    return Fail($"implausible update size: {info.Length} bytes");
                notes.Add($"size {info.Length} bytes");

                if (!SignatureVerifier.VerifySignatureIntegrity(exePath))
                    return Fail("Authenticode signature integrity check failed");
                notes.Add("signature integrity ok");

                RevocationStatus revocation = DeepPeChecks.CheckRevocation(exePath);
                if (revocation == RevocationStatus.Revoked)
                    return Fail("signing certificate is revoked");
                notes.Add($"revocation: {revocation}");

                string? peError = CheckPeStructure(exePath);
                if (peError is not null)
                    return Fail(peError);
                notes.Add("PE structure ok");

                var versionInfo = FileVersionInfo.GetVersionInfo(exePath);
                string product = versionInfo.ProductName ?? "";
                if (!product.Contains("Tide", StringComparison.OrdinalIgnoreCase))
                    return Fail($"unexpected product name in version resource: '{product}'");

                if (!String.IsNullOrWhiteSpace(expectedVersion))
                {
                    string fileVersion = versionInfo.FileVersion ?? "";
                    if (!fileVersion.StartsWith(expectedVersion, StringComparison.Ordinal))
                        return Fail($"version resource '{fileVersion}' does not match expected update version '{expectedVersion}'");
                    notes.Add($"version {fileVersion}");
                }

                DefenderScanResult defender = await DefenderScanner.ScanAsync(exePath, cancellationToken)
                    .ConfigureAwait(false);
                if (defender.Verdict == DefenderVerdict.Infected)
                    return Fail($"Microsoft Defender reported a threat: {defender.Detail}");
                notes.Add($"Defender: {defender.Verdict}");

                if (ClamAvScanner.IsAvailable)
                {
                    ClamAvScanResult clam = await ClamAvScanner.ScanAsync(exePath, cancellationToken)
                        .ConfigureAwait(false);
                    if (clam.Verdict == ClamAvVerdict.Infected)
                        return Fail($"ClamAV reported a threat: {clam.Detail}");
                    notes.Add($"ClamAV: {clam.Verdict}");
                }
                else
                {
                    notes.Add("ClamAV: unavailable");
                }

                string detail = String.Join(", ", notes);
                App.Logger.WriteLine(LOG_IDENT, $"Update security check passed for {exePath}: {detail}");
                return new Result(true, detail);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Update security check errored for {exePath}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return Fail($"security check error: {ex.Message}");
            }
        }

        /// <summary>
        /// Minimal defensive PE sanity: MZ + PE signatures, x64
        /// machine type, plausible section count. Returns an error
        /// description, or null when sane.
        /// </summary>
        private static string? CheckPeStructure(string exePath)
        {
            using var stream = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream);

            if (stream.Length < 0x40)
                return "file too small to be a PE executable";
            if (reader.ReadUInt16() != 0x5A4D) // MZ
                return "missing MZ header";

            stream.Seek(0x3C, SeekOrigin.Begin);
            int peOffset = reader.ReadInt32();
            if (peOffset < 0x40 || peOffset > stream.Length - 24)
                return "PE header offset out of range";

            stream.Seek(peOffset, SeekOrigin.Begin);
            if (reader.ReadUInt32() != 0x00004550) // PE\0\0
                return "missing PE signature";

            ushort machine = reader.ReadUInt16();
            if (machine != 0x8664) // AMD64
                return $"unexpected PE machine type 0x{machine:X4} (expected x64)";

            ushort sections = reader.ReadUInt16();
            if (sections < 1 || sections > 32)
                return $"implausible PE section count: {sections}";

            return null;
        }
    }
}
