using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Seastrap.Utility
{
    public enum SelfIntegrityVerdict
    {
        /// <summary>Signed, signature intact, signer matches the pin.</summary>
        Ok,

        /// <summary>
        /// First run: signed and intact, and the signer has just
        /// been pinned (trust on first use). Nothing was compared
        /// against yet, so this is weaker than Ok.
        /// </summary>
        FirstRunPinned,

        /// <summary>
        /// The signer changed since the pin was recorded, the
        /// signature no longer matches the file contents, or a
        /// previously signed Tide is now unsigned. Treat the
        /// running Tide as tampered/replaced until proven otherwise.
        /// </summary>
        Mismatch,

        /// <summary>
        /// Tide's own exe carries no Authenticode signature and no
        /// pin exists yet (e.g. a development build). Nothing is
        /// pinned in this state.
        /// </summary>
        Unsigned,

        /// <summary>The check itself could not run (Paths not
        /// initialised, pin file unwritable, unexpected failure).</summary>
        Error
    }

    public sealed record SelfIntegrityResult(
        SelfIntegrityVerdict Verdict,
        string Detail,
        string? SignerThumbprint,
        string? SignerSubject,
        bool SignatureIntact);

    /// <summary>
    /// Self-integrity check for Tide itself: is the running exe
    /// still the signed binary it claims to be?
    ///
    /// Tide releases are signed with a self-signed certificate, so
    /// chain-of-trust validation can never succeed; instead (the
    /// same model as SignatureVerifier / the updater self-pin):
    ///  - the Authenticode signature must be intact
    ///    (SignatureVerifier.VerifySignatureIntegrity: WinVerifyTrust
    ///    success, or only "untrusted root", which is expected for
    ///    a self-signed signer; a hash mismatch is never OK), and
    ///  - the signer certificate must be the exact one pinned on
    ///    first run in Paths.Base\SelfIntegrityPin.json (thumbprint
    ///    plus SHA-256 of the raw certificate). A different signer,
    ///    a broken signature, or a signature that disappeared
    ///    after pinning is a Mismatch.
    ///
    /// This is trust-on-first-use: it cannot detect a Tide that
    /// was already tampered with before the first run on this
    /// machine, and anyone who can rewrite the pin file can
    /// re-pin. What it does catch is the realistic case: Tide's
    /// exe being replaced or patched after it was installed,
    /// which matters because a tampered Tide must not be the one
    /// vouching for a downloaded build's integrity.
    ///
    /// Suggested integration (not wired here): call VerifySelf()
    /// once at App startup, after Paths.Initialize and logger
    /// setup and before any integrity verification or update
    /// check. If the verdict is Mismatch, warn the user in
    /// Japanese and do not let this Tide vouch for builds (treat
    /// integrity layers as skipped/failed rather than passed, or
    /// refuse the archive-deploy path) until a clean Tide is
    /// installed. Unsigned (development build) should warn at
    /// most, not hard-block. IsTrustworthy exposes the cached
    /// verdict for those call sites.
    ///
    /// Never throws.
    /// </summary>
    public static class SelfIntegrity
    {
        private const string LOG_IDENT = "SelfIntegrity";
        private const string PinFileName = "SelfIntegrityPin.json";

        private static readonly object Gate = new();
        private static SelfIntegrityResult? _lastResult;

        /// <summary>The most recent VerifySelf result, or null if it has not run yet.</summary>
        public static SelfIntegrityResult? LastResult
        {
            get { lock (Gate) return _lastResult; }
        }

        /// <summary>
        /// True only when Tide's own exe is signed, intact, and
        /// (after the first run) signed by the pinned signer.
        /// Runs VerifySelf() first if it has not run yet. A
        /// tampered Tide (Mismatch), an unsigned build, or a
        /// failed check must not vouch for other binaries.
        /// </summary>
        public static bool IsTrustworthy
        {
            get
            {
                SelfIntegrityResult result = LastResult ?? VerifySelf();
                return result.Verdict is SelfIntegrityVerdict.Ok or SelfIntegrityVerdict.FirstRunPinned;
            }
        }

        public static SelfIntegrityResult VerifySelf()
        {
            SelfIntegrityResult result;

            try
            {
                result = VerifySelfInternal();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Self-integrity check failed unexpectedly");
                App.Logger.WriteException(LOG_IDENT, ex);
                result = new SelfIntegrityResult(SelfIntegrityVerdict.Error,
                    $"Self-integrity check failed unexpectedly: {ex.Message}", null, null, false);
            }

            lock (Gate)
                _lastResult = result;

            App.Logger.WriteLine(LOG_IDENT, $"Self-integrity verdict: {result.Verdict}. {result.Detail}");
            return result;
        }

        private static SelfIntegrityResult VerifySelfInternal()
        {
            if (!Paths.Initialized)
            {
                return new SelfIntegrityResult(SelfIntegrityVerdict.Error,
                    "Paths.Base is not initialised yet; the signer pin cannot be read or written.",
                    null, null, false);
            }

            // verify the distributable (the signed native launcher
            // when launched through it): the extracted managed copy
            // is unsigned on its own, and its integrity is covered
            // by the launcher signature plus the SHA-256 footer the
            // launcher checks before extraction
            string exePath = Paths.DistributablePath;

            if (String.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                return new SelfIntegrityResult(SelfIntegrityVerdict.Error,
                    $"Tide's own executable could not be located ({exePath}).",
                    null, null, false);
            }

            PinFile? pin = LoadPin();

            using X509Certificate2? cert = SignatureVerifier.GetSignerCertificate(exePath);

            if (cert is null)
            {
                // no readable signer at all.
                if (pin is not null)
                {
                    return new SelfIntegrityResult(SelfIntegrityVerdict.Mismatch,
                        $"Tide's executable ({exePath}) is unsigned, but signer {pin.Thumbprint} was pinned on {pin.PinnedAtUtc:yyyy-MM-dd}. The signature was removed or the executable was replaced.",
                        null, null, false);
                }

                return new SelfIntegrityResult(SelfIntegrityVerdict.Unsigned,
                    $"Tide's executable ({exePath}) carries no Authenticode signature; no signer pin was recorded.",
                    null, null, false);
            }

            string thumbprint = cert.Thumbprint;
            string subject = cert.Subject;
            string signerHash = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()))
                .ToLowerInvariant();

            bool intact = SignatureVerifier.VerifySignatureIntegrity(exePath);

            if (!intact)
            {
                // signed, but the file contents no longer match the
                // signature: patched/tampered. Never pin this, even
                // on first run.
                return new SelfIntegrityResult(SelfIntegrityVerdict.Mismatch,
                    $"Tide's executable ({exePath}) is signed by '{subject}' ({thumbprint}) but its signature does not match the file contents; the executable may have been modified after signing.",
                    thumbprint, subject, false);
            }

            // The hardcoded pin is checked before trust-on-first-use:
            // a first run must never pin a foreign signer just because
            // no pin file exists yet. While the thumbprint pin is
            // unfilled this is a subject-name check only (see
            // TideSignerPin); once filled, an unpinned thumbprint is
            // a mismatch even on first run.
            bool pinnedSigner = TideSignerPin.IsPinnedSigner(cert);

            if (!pinnedSigner)
            {
                return new SelfIntegrityResult(SelfIntegrityVerdict.Mismatch,
                    $"Tide's executable ({exePath}) is signed by '{subject}' ({thumbprint}), which is not Tide's pinned signer. The executable was replaced or re-signed by someone else.",
                    thumbprint, subject, true);
            }

            if (pin is null)
            {
                var newPin = new PinFile
                {
                    Version = 1,
                    Thumbprint = thumbprint,
                    SignerSha256 = signerHash,
                    Subject = subject,
                    ExeName = Path.GetFileName(exePath),
                    PinnedAtUtc = DateTimeOffset.UtcNow
                };

                if (!SavePin(newPin))
                {
                    return new SelfIntegrityResult(SelfIntegrityVerdict.Error,
                        $"Tide's executable is signed by '{subject}' ({thumbprint}) and intact, but the signer pin could not be written; the signer will be re-checked (and re-pinned) next run.",
                        thumbprint, subject, true);
                }

                return new SelfIntegrityResult(SelfIntegrityVerdict.FirstRunPinned,
                    $"First run: Tide's executable is signed by '{subject}' ({thumbprint}), the signature is intact, and this signer has been pinned for future runs.",
                    thumbprint, subject, true);
            }

            bool signerMatches =
                String.Equals(pin.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase)
                && (String.IsNullOrEmpty(pin.SignerSha256)
                    || String.Equals(pin.SignerSha256, signerHash, StringComparison.OrdinalIgnoreCase));

            if (!signerMatches)
            {
                // Legitimate certificate rotation: the running signer
                // differs from the on-disk pin but matches the
                // hardcoded pin, so re-pin instead of warning forever.
                // Only once the thumbprint pin is actually filled --
                // a subject-name match alone must not rewrite the
                // on-disk pin.
                if (TideSignerPin.IsThumbprintPinFilled && pinnedSigner)
                {
                    var rotatedPin = new PinFile
                    {
                        Version = 1,
                        Thumbprint = thumbprint,
                        SignerSha256 = signerHash,
                        Subject = subject,
                        ExeName = Path.GetFileName(exePath),
                        PinnedAtUtc = DateTimeOffset.UtcNow
                    };

                    if (!SavePin(rotatedPin))
                    {
                        return new SelfIntegrityResult(SelfIntegrityVerdict.Error,
                            $"Tide's executable is signed by the pinned signer '{subject}' ({thumbprint}) after a certificate rotation, but the signer pin could not be updated; it will be retried next run.",
                            thumbprint, subject, true);
                    }

                    return new SelfIntegrityResult(SelfIntegrityVerdict.Ok,
                        $"Tide's executable is signed by '{subject}' ({thumbprint}), which matches the hardcoded signer pin; the on-disk pin was updated from the previous signer ({pin.Thumbprint}) for the certificate rotation.",
                        thumbprint, subject, true);
                }

                return new SelfIntegrityResult(SelfIntegrityVerdict.Mismatch,
                    $"Tide's executable is signed by '{subject}' ({thumbprint}), but the pinned signer is '{pin.Subject}' ({pin.Thumbprint}, pinned {pin.PinnedAtUtc:yyyy-MM-dd}). The executable was replaced or re-signed by someone else.",
                    thumbprint, subject, true);
            }

            return new SelfIntegrityResult(SelfIntegrityVerdict.Ok,
                $"Tide's executable is signed by the pinned signer '{subject}' ({thumbprint}) and the signature is intact.",
                thumbprint, subject, true);
        }

        // ---- Pin file (Paths.Base\SelfIntegrityPin.json) ----
        // A corrupt pin is treated as "no pin" (logged): the next
        // signed, intact run re-pins. That is a deliberate
        // availability choice; it is also why the pin is only a
        // tamper-evidence layer, not a root of trust.

        private sealed class PinFile
        {
            [JsonPropertyName("version")]
            public int Version { get; set; } = 1;

            [JsonPropertyName("thumbprint")]
            public string Thumbprint { get; set; } = "";

            [JsonPropertyName("signerSha256")]
            public string SignerSha256 { get; set; } = "";

            [JsonPropertyName("subject")]
            public string Subject { get; set; } = "";

            [JsonPropertyName("exeName")]
            public string ExeName { get; set; } = "";

            [JsonPropertyName("pinnedAtUtc")]
            public DateTimeOffset PinnedAtUtc { get; set; }
        }

        private static string PinPath => Path.Combine(Paths.Base, PinFileName);

        private static PinFile? LoadPin()
        {
            try
            {
                if (!File.Exists(PinPath))
                    return null;

                if (new FileInfo(PinPath).Length > 64 * 1024)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Signer pin file is unexpectedly large; ignoring it");
                    return null;
                }

                PinFile? pin = JsonSerializer.Deserialize<PinFile>(File.ReadAllText(PinPath));

                if (pin is null || String.IsNullOrWhiteSpace(pin.Thumbprint))
                    return null;

                return pin;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Signer pin could not be read ({ex.GetType().Name}); treating as first run");
                return null;
            }
        }

        private static bool SavePin(PinFile pin)
        {
            string? tempPath = null;

            try
            {
                Directory.CreateDirectory(Paths.Base);

                tempPath = PinPath + ".tmp-" + Guid.NewGuid().ToString("N");
                File.WriteAllText(tempPath,
                    JsonSerializer.Serialize(pin, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, PinPath, true);
                tempPath = null;
                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Signer pin could not be saved ({ex.GetType().Name})");
                return false;
            }
            finally
            {
                if (tempPath is not null)
                {
                    try { File.Delete(tempPath); }
                    catch { /* best-effort cleanup of our own temp file */ }
                }
            }
        }
    }
}
