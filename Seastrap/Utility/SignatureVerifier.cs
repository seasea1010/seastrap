using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Seastrap.Utility
{
    /// <summary>
    /// Detailed outcome of a strict publisher signature check.
    /// Anything other than <see cref="Ok"/> is a rejection; the
    /// distinction exists so callers can report *why* a binary
    /// was refused instead of a bare pass/fail.
    /// </summary>
    public enum PublisherCheck
    {
        /// <summary>Trusted chain, intact hash, expected publisher.</summary>
        Ok,

        /// <summary>No embedded Authenticode signature at all.</summary>
        Unsigned,

        /// <summary>Signed, but not by one of the expected publishers.</summary>
        WrongPublisher,

        /// <summary>
        /// Signer certificate is self-signed (subject == issuer).
        /// Anyone can mint one claiming any publisher name.
        /// </summary>
        SelfSigned,

        /// <summary>
        /// Chain does not terminate in a root from the machine
        /// trust store (CERT_E_UNTRUSTEDROOT / CERT_E_CHAINING).
        /// </summary>
        UntrustedChain,

        /// <summary>CERT_E_REVOKED.</summary>
        Revoked,

        /// <summary>
        /// CERT_E_EXPIRED. A genuine old build whose certificate
        /// expired after signing does NOT land here when the
        /// signature carries a trusted timestamp: WinVerifyTrust
        /// validates the chain as of the timestamp and returns 0.
        /// Reaching this value means there is no usable trusted
        /// timestamp proving the signature predates expiry.
        /// </summary>
        Expired,

        /// <summary>
        /// TRUST_E_BAD_DIGEST: the file contents no longer match
        /// the hash embedded in the signature (tampered file).
        /// </summary>
        HashMismatch,

        /// <summary>
        /// Any other WinVerifyTrust failure (including
        /// CRYPT_E_NO_MATCH and a thrown interop call). Fail
        /// closed: treat exactly like a rejection.
        /// </summary>
        Error
    }

    /// <summary>
    /// Authenticode verification used to self-pin Tide updates.
    ///
    /// Tide releases are signed with a self-signed certificate, so the usual
    /// chain-of-trust validation can never succeed. Instead we check two things:
    ///  - the file's signature is intact (the embedded hash matches the file), and
    ///  - the signer certificate is the exact same certificate that signed the
    ///    executable we are already running / have installed.
    /// </summary>
    /// <summary>
    /// Hardcoded pin for Tide's own signing certificate.
    ///
    /// Tide is signed with a self-signed certificate (subject name
    /// "seasea1019"), so there is no chain of trust to validate: the
    /// same-signer comparison in <see cref="SignatureVerifier"/> only
    /// proves an update was signed by whoever signed the running copy,
    /// which is worthless if the running copy itself was replaced by a
    /// build signed with an attacker's self-signed certificate. The
    /// pin anchors that comparison to the one certificate Tide is
    /// actually released with.
    ///
    /// FILLING THE PIN (one-time, before the next release):
    /// <see cref="PinnedThumbprints"/> is intentionally empty in this
    /// change because the real thumbprint was not available in the
    /// source tree and must never be guessed. Take it from a trusted
    /// source -- the "Verify signature" step of the release workflow
    /// already prints "Signature OK: signer &lt;thumbprint&gt; matches
    /// the signing PFX", or run Get-AuthenticodeSignature on a known
    /// good Tide.exe -- and paste the 40 hex characters into the array
    /// below. Until that is done, only the subject-name check is
    /// enforced (anyone can mint a self-signed certificate claiming
    /// the name, so this is a tripwire, not a pin) and every check
    /// logs that the thumbprint pin is not filled in yet.
    ///
    /// ROTATION PROCEDURE (when the signing certificate changes):
    /// 1. Add the NEW certificate's thumbprint to
    ///    <see cref="PinnedThumbprints"/> next to the old one.
    /// 2. Ship a release containing both pins, signed with the OLD
    ///    certificate. This order matters: the updater only accepts
    ///    a download signed by the same signer as the running copy,
    ///    so the build that teaches installed copies to trust the new
    ///    certificate must itself arrive under the old one.
    /// 3. Switch the signing secret to the new certificate and ship
    ///    the next release signed with it. Installed copies that took
    ///    step 2 accept it; copies that skipped step 2 reject the
    ///    auto-update (same-signer check) and need a manual update,
    ///    where the signer-mismatch warning is shown instead.
    /// 4. Once the old certificate is no longer needed for updates,
    ///    remove its thumbprint in a release signed with the new
    ///    certificate. SelfIntegrity's on-disk pin file re-pins
    ///    itself when the running signer matches this hardcoded pin,
    ///    so a legitimate rotation does not leave a permanent
    ///    mismatch warning behind.
    /// </summary>
    /// <summary>
    /// Exact signer-name matching. A substring test on the whole
    /// subject DN is not a publisher check: an attacker-controlled
    /// OU/emailAddress value (or a CN that merely contains the
    /// expected name, e.g. "ROBLOX CORPORATION EVIL") would pass
    /// it. The expected name must be the complete value of the
    /// CN or O RDN.
    /// </summary>
    internal static class CertificateSubjectName
    {
        public static bool Matches(X509Certificate2 cert, string expectedName)
        {
            if (String.Equals(cert.GetNameInfo(X509NameType.SimpleName, false),
                    expectedName, StringComparison.OrdinalIgnoreCase))
                return true;

            return SubjectNamesPublisher(cert.Subject, expectedName);
        }

        public static bool SubjectNamesPublisher(string subject, string expectedName)
        {
            foreach ((string key, string value) in ParseSubject(subject))
            {
                if ((key.Equals("CN", StringComparison.OrdinalIgnoreCase)
                        || key.Equals("O", StringComparison.OrdinalIgnoreCase))
                    && String.Equals(value.Trim(), expectedName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        // Splits a DN into RDN key/value pairs, honouring quoted
        // values and backslash escapes so a comma inside a value
        // cannot forge a following RDN.
        private static IEnumerable<(string Key, string Value)> ParseSubject(string subject)
        {
            var parts = new List<string>();
            var current = new System.Text.StringBuilder();
            bool inQuotes = false;

            for (int i = 0; i < subject.Length; i++)
            {
                char c = subject[i];

                if (c == '\\' && i + 1 < subject.Length)
                {
                    current.Append(c);
                    current.Append(subject[++i]);
                    continue;
                }

                if (c == '"')
                    inQuotes = !inQuotes;

                if (c == ',' && !inQuotes)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                    continue;
                }

                current.Append(c);
            }

            if (current.Length > 0)
                parts.Add(current.ToString());

            foreach (string part in parts)
            {
                int equals = part.IndexOf('=');

                if (equals <= 0)
                    continue;

                string key = part[..equals].Trim();
                string rawValue = part[(equals + 1)..].Trim();

                if (rawValue.Length >= 2 && rawValue[0] == '"' && rawValue[^1] == '"')
                    rawValue = rawValue[1..^1];

                var value = new System.Text.StringBuilder();

                for (int i = 0; i < rawValue.Length; i++)
                {
                    if (rawValue[i] == '\\' && i + 1 < rawValue.Length)
                        value.Append(rawValue[++i]);
                    else
                        value.Append(rawValue[i]);
                }

                yield return (key, value.ToString());
            }
        }
    }

    public static class TideSignerPin
    {
        private const string LOG_IDENT = "TideSignerPin";

        /// <summary>
        /// Fragment the signer certificate subject must contain
        /// (case-insensitive). Enforced even while the thumbprint
        /// pin below is unfilled.
        /// </summary>
        public const string ExpectedSubjectFragment = "seasea1019";

        /// <summary>
        /// SHA-1 thumbprints (40 hex characters each, spaces/colons
        /// tolerated) of the certificate(s) Tide releases are signed
        /// with. Empty = pin not filled in yet (see class summary);
        /// subject-name check only. During a rotation this holds
        /// both the old and the new thumbprint.
        /// </summary>
        private static readonly string[] PinnedThumbprints =
        {
            // TODO(owner): paste the current signing certificate's
            // thumbprint here, e.g. "0123456789ABCDEF0123456789ABCDEF01234567".
            // Source: the release workflow's "Verify signature" log
            // line, or Get-AuthenticodeSignature on a known-good
            // Tide.exe. Never copy it from an untrusted download.
        };

        /// <summary>True once at least one thumbprint pin is filled in.</summary>
        public static bool IsThumbprintPinFilled => ValidPins().Count > 0;

        /// <summary>
        /// Whether a signer certificate is Tide's pinned signer:
        /// subject names the expected signer and, once filled in,
        /// the thumbprint is one of the pinned ones. A pin array
        /// that contains entries but none of them parse as a
        /// thumbprint fails closed instead of silently disabling
        /// the pin through a typo.
        /// </summary>
        public static bool IsPinnedSigner(X509Certificate2? cert)
        {
            if (cert is null)
                return false;

            if (!CertificateSubjectName.Matches(cert, ExpectedSubjectFragment))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Signer subject '{cert.Subject}' does not name the expected Tide signer; rejecting");
                return false;
            }

            List<string> pins = ValidPins();

            if (pins.Count == 0)
            {
                if (PinnedThumbprints.Length > 0)
                {
                    App.Logger.WriteLine(LOG_IDENT, "The hardcoded signer thumbprint pin contains no valid thumbprint; failing closed");
                    return false;
                }

                App.Logger.WriteLine(LOG_IDENT, $"Signer thumbprint pin is not filled in yet; accepting signer {cert.Thumbprint} on subject name only");
                return true;
            }

            string thumbprint = NormalizeThumbprint(cert.Thumbprint);

            if (!pins.Contains(thumbprint))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Signer thumbprint {thumbprint} is not one of the pinned Tide signer thumbprints; rejecting");
                return false;
            }

            return true;
        }

        private static List<string> ValidPins()
        {
            var pins = new List<string>();

            foreach (string entry in PinnedThumbprints)
            {
                string normalized = NormalizeThumbprint(entry);

                if (normalized.Length == 40 && normalized.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'))
                    pins.Add(normalized);
                else
                    App.Logger.WriteLine(LOG_IDENT, "Ignoring a malformed entry in the hardcoded signer thumbprint pin");
            }

            return pins;
        }

        private static string NormalizeThumbprint(string? thumbprint)
            => new((thumbprint ?? "").Where(c => c != ' ' && c != ':' && c != '-')
                .Select(Char.ToUpperInvariant).ToArray());
    }

    public static class SignatureVerifier
    {
        private const string LOG_IDENT = "SignatureVerifier";

        // CERT_E_UNTRUSTEDROOT - expected for a self-signed certificate whose
        // root is not in the machine trust store. The signature itself is intact.
        private const int CERT_E_UNTRUSTEDROOT = unchecked((int)0x800B0109);
        private const int CERT_E_REVOKED = unchecked((int)0x800B010C);
        private const int CERT_E_EXPIRED = unchecked((int)0x800B0101);
        private const int CERT_E_CHAINING = unchecked((int)0x800B010A);
        private const int TRUST_E_BAD_DIGEST = unchecked((int)0x80096010);
        private const int TRUST_E_NOSIGNATURE = unchecked((int)0x800B0100);

        /// <summary>
        /// Gets the Authenticode signer certificate of a file, or null if the
        /// file is unsigned or its certificate cannot be read.
        /// </summary>
        public static X509Certificate2? GetSignerCertificate(string filePath)
            => TryGetSignerCertificate(filePath, logFailure: true);

        // Full-tree verification reads the signer of hundreds of
        // files, some legitimately unsigned; logging a full
        // exception for every one of those would bury the log.
        // The detailed check below uses the quiet path and
        // reports the outcome itself.
        private static X509Certificate2? TryGetSignerCertificate(string filePath, bool logFailure)
        {
            try
            {
                using X509Certificate cert = X509Certificate.CreateFromSignedFile(filePath);
                return new X509Certificate2(cert.GetRawCertData());
            }
            catch (Exception ex)
            {
                if (logFailure)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not read signer certificate of '{filePath}' (file is unsigned or unreadable)");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }

                return null;
            }
        }

        /// <summary>
        /// Verifies the integrity of a file's Authenticode signature via WinVerifyTrust.
        /// No revocation check is performed (this must work offline, and the
        /// self-signed certificate has no revocation infrastructure anyway).
        /// "Integrity OK" means WinVerifyTrust reported success, or only reported
        /// that the root is untrusted (expected for self-signed). A tampered file
        /// or hash mismatch is never OK.
        /// </summary>
        public static bool VerifySignatureIntegrity(string filePath)
        {
            int result = WinVerifyTrustResult(filePath);

            bool ok = result == 0 || result == CERT_E_UNTRUSTEDROOT;

            App.Logger.WriteLine(LOG_IDENT, $"WinVerifyTrust for '{filePath}' returned 0x{result:X8} (integrity {(ok ? "OK" : "FAILED")})");

            return ok;
        }

        /// <summary>
        /// Strict publisher check for binaries that are supposed to
        /// carry a publicly trusted Authenticode signature (e.g.
        /// RobloxPlayerBeta.exe from a community archive).
        ///
        /// Unlike <see cref="VerifySignatureIntegrity"/>, an
        /// untrusted root is a failure here: anyone can mint a
        /// self-signed certificate claiming to be "ROBLOX
        /// CORPORATION", so the chain must validate all the way to
        /// a root in the machine trust store, the embedded hash
        /// must match the file, and the signer subject must
        /// contain one of <paramref name="expectedSubjectFragments"/>
        /// (case-insensitive). A certificate that expired after
        /// signing still passes when the signature carries a
        /// trusted timestamp, which is how genuine old Roblox
        /// builds verify.
        ///
        /// With no expected fragments, any publicly trusted
        /// publisher is accepted (still never unsigned,
        /// self-signed, untrusted-chain or hash-mismatched).
        /// </summary>
        public static bool VerifyPublisherSignature(string filePath, params string[] expectedSubjectFragments)
            => CheckPublisherSignature(filePath, out _, expectedSubjectFragments) == PublisherCheck.Ok;

        /// <summary>
        /// Detailed form of <see cref="VerifyPublisherSignature"/>:
        /// same strictness, but reports why a binary was rejected.
        /// <paramref name="subject"/> receives the signer subject
        /// (empty when the file carries no readable signature).
        ///
        /// Timestamp sanity: the embedded PKCS#7 countersignature
        /// signing time is not statically available here (the
        /// Pkcs package is not referenced and there is no managed
        /// API for the embedded signature blob), so this relies on
        /// WinVerifyTrust semantics: result 0 with an already
        /// expired signer certificate means a trusted timestamp
        /// proved signing happened while the certificate was
        /// valid, and is accepted; CERT_E_EXPIRED means no such
        /// proof exists and is rejected. Revocation is likewise
        /// only as strong as the offline, cache-only policy in
        /// <see cref="WinVerifyTrustResult"/>: a revocation known
        /// to the local cache surfaces as CERT_E_REVOKED, but no
        /// network revocation fetch is attempted.
        /// </summary>
        public static PublisherCheck CheckPublisherSignature(string filePath, out string subject, params string[] expectedSubjectFragments)
            => CheckPublisherSignature(filePath, out subject, out _, expectedSubjectFragments);

        /// <summary>
        /// As <see cref="CheckPublisherSignature(string, out string, string[])"/>,
        /// additionally returning the raw WinVerifyTrust HRESULT
        /// (0 when the call was not reached or succeeded, -1 when
        /// the interop call itself threw) for diagnostics.
        /// </summary>
        public static PublisherCheck CheckPublisherSignature(string filePath, out string subject, out int hresult, params string[] expectedSubjectFragments)
        {
            subject = "";
            hresult = 0;

            using X509Certificate2? cert = TryGetSignerCertificate(filePath, logFailure: false);

            if (cert is null)
            {
                // No readable signer: distinguish "genuinely
                // unsigned" from "something is wrong with this
                // file" via WinVerifyTrust. TRUST_E_NOSIGNATURE
                // is the unsigned answer; anything else (subject
                // form unknown, unreadable file, interop throw)
                // is an error, and both are rejections.
                hresult = WinVerifyTrustResult(filePath);

                PublisherCheck unsignedResult = hresult == TRUST_E_NOSIGNATURE
                    ? PublisherCheck.Unsigned
                    : PublisherCheck.Error;

                App.Logger.WriteLine(LOG_IDENT, $"'{filePath}' has no readable signer certificate (WinVerifyTrust 0x{hresult:X8}); rejecting as {unsignedResult}");
                return unsignedResult;
            }

            // Local copy: 'subject' is an out parameter and
            // cannot be captured by the lambda below (CS1628).
            string signerSubject = cert.Subject;
            subject = signerSubject;

            if (expectedSubjectFragments.Length > 0
                && !expectedSubjectFragments.Any(fragment =>
                    CertificateSubjectName.Matches(cert, fragment)))
            {
                App.Logger.WriteLine(LOG_IDENT, $"'{filePath}' is signed by '{subject}', not an expected publisher; rejecting");
                return PublisherCheck.WrongPublisher;
            }

            if (String.Equals(cert.Subject, cert.Issuer, StringComparison.OrdinalIgnoreCase))
            {
                // Checked before WinVerifyTrust on purpose: a
                // self-signed root the user (or an installer) put
                // in the trust store would otherwise verify as 0.
                App.Logger.WriteLine(LOG_IDENT, $"'{filePath}' carries a self-signed certificate for '{subject}'; rejecting");
                return PublisherCheck.SelfSigned;
            }

            hresult = WinVerifyTrustResult(filePath);

            PublisherCheck result = hresult switch
            {
                0 => PublisherCheck.Ok,
                CERT_E_REVOKED => PublisherCheck.Revoked,
                CERT_E_EXPIRED => PublisherCheck.Expired,
                CERT_E_UNTRUSTEDROOT => PublisherCheck.UntrustedChain,
                CERT_E_CHAINING => PublisherCheck.UntrustedChain,
                TRUST_E_BAD_DIGEST => PublisherCheck.HashMismatch,
                TRUST_E_NOSIGNATURE => PublisherCheck.Unsigned,
                // CRYPT_E_NO_MATCH (0x8009200D), TRUST_E_TIME_STAMP
                // (0x80096005), CERT_E_WRONG_USAGE, -1 (interop
                // threw) and everything else: fail closed.
                _ => PublisherCheck.Error
            };

            App.Logger.WriteLine(LOG_IDENT, $"Strict WinVerifyTrust for '{filePath}' (signer '{subject}') returned 0x{hresult:X8} -> {result}");

            if (result == PublisherCheck.Ok && cert.NotAfter < DateTime.Now)
            {
                // Expired signer + WinVerifyTrust success can only
                // mean a trusted timestamp countersignature proved
                // the signature predates expiry (genuine old
                // builds). Accepted, but worth a log line.
                App.Logger.WriteLine(LOG_IDENT, $"'{filePath}' signer certificate expired {cert.NotAfter:yyyy-MM-dd} but the timestamped signature verifies; accepting");
            }

            return result;
        }

        /// <summary>
        /// Raw WinVerifyTrust result for a file: 0 means the
        /// signature is intact and chains to a trusted root.
        /// Returns -1 if the call itself threw.
        /// </summary>
        private static int WinVerifyTrustResult(string filePath)
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = filePath,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };

            IntPtr fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());

            try
            {
                Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

                var trustData = new WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                    pPolicyCallbackData = IntPtr.Zero,
                    pSIPClientData = IntPtr.Zero,
                    dwUIChoice = WTD_UI_NONE,
                    fdwRevocationChecks = WTD_REVOKE_NONE,
                    dwUnionChoice = WTD_CHOICE_FILE,
                    pFile = fileInfoPtr,
                    dwStateAction = WTD_STATEACTION_VERIFY,
                    hWVTStateData = IntPtr.Zero,
                    pwszURLReference = null,
                    // never go to the network for this check
                    dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL,
                    dwUIContext = 0,
                    pSignatureSettings = IntPtr.Zero
                };

                int result = WinVerifyTrust(IntPtr.Zero, WINTRUST_ACTION_GENERIC_VERIFY_V2, trustData);

                // release the state data allocated by the verify call
                trustData.dwStateAction = WTD_STATEACTION_CLOSE;
                WinVerifyTrust(IntPtr.Zero, WINTRUST_ACTION_GENERIC_VERIFY_V2, trustData);

                return result;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"WinVerifyTrust for '{filePath}' threw an exception");
                App.Logger.WriteException(LOG_IDENT, ex);
                return -1;
            }
            finally
            {
                // DestroyStructure releases the marshalled string;
                // FreeHGlobal alone leaked it on every verification
                Marshal.DestroyStructure<WINTRUST_FILE_INFO>(fileInfoPtr);
                Marshal.FreeHGlobal(fileInfoPtr);
            }
        }

        /// <summary>
        /// Returns true only if both files carry an Authenticode signature from
        /// the same signer certificate (thumbprints equal), that signer is
        /// Tide's pinned signer (<see cref="TideSignerPin"/>), and the
        /// candidate file's signature integrity verifies. The pin matters
        /// because same-signer alone proves nothing when the reference
        /// (running/installed) copy itself was replaced by a foreign-signed
        /// build: both files would then agree with each other and still not
        /// be Tide. Only ever call this for Tide's own executable.
        /// </summary>
        public static bool IsSignedBySameSignerAs(string candidatePath, string referencePath)
        {
            using X509Certificate2? candidateCert = GetSignerCertificate(candidatePath);
            using X509Certificate2? referenceCert = GetSignerCertificate(referencePath);

            if (candidateCert is null)
            {
                App.Logger.WriteLine(LOG_IDENT, $"'{candidatePath}' has no readable signer certificate");
                return false;
            }

            if (!TideSignerPin.IsPinnedSigner(candidateCert))
            {
                App.Logger.WriteLine(LOG_IDENT, $"'{candidatePath}' is not signed by the pinned Tide signer; rejecting");
                return false;
            }

            if (referenceCert is null)
            {
                App.Logger.WriteLine(LOG_IDENT, $"'{referencePath}' has no readable signer certificate");
                return false;
            }

            if (!String.Equals(candidateCert.Thumbprint, referenceCert.Thumbprint, StringComparison.OrdinalIgnoreCase))
            {
                // Certificate rotation: a candidate signed with the new
                // certificate is accepted over a reference signed with
                // the old one only when BOTH thumbprints are in the
                // hardcoded pin (the transition build shipped under the
                // old certificate taught installed copies both). While
                // the pin is unfilled this exception never applies:
                // subject-name matching alone must not waive the
                // same-signer requirement.
                bool rotation = TideSignerPin.IsThumbprintPinFilled
                    && TideSignerPin.IsPinnedSigner(referenceCert);

                if (!rotation)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Signer mismatch: '{candidatePath}' is signed by {candidateCert.Thumbprint}, '{referencePath}' is signed by {referenceCert.Thumbprint}");
                    return false;
                }

                App.Logger.WriteLine(LOG_IDENT, $"Signer rotation accepted: '{candidatePath}' is signed by pinned signer {candidateCert.Thumbprint}, '{referencePath}' by pinned signer {referenceCert.Thumbprint}");
            }

            return VerifySignatureIntegrity(candidatePath);
        }

        #region WinVerifyTrust interop
        private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

        private const uint WTD_UI_NONE = 2;
        private const uint WTD_REVOKE_NONE = 0;
        private const uint WTD_CHOICE_FILE = 1;
        private const uint WTD_STATEACTION_VERIFY = 1;
        private const uint WTD_STATEACTION_CLOSE = 2;
        private const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x1000;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            public string pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private class WINTRUST_DATA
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
        private static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID, [In, Out] WINTRUST_DATA pWVTData);
        #endregion
    }
}
