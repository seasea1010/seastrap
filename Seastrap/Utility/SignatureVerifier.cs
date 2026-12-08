using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Seastrap.Utility
{
    /// <summary>
    /// Authenticode verification used to self-pin Tide updates.
    ///
    /// Tide releases are signed with a self-signed certificate, so the usual
    /// chain-of-trust validation can never succeed. Instead we check two things:
    ///  - the file's signature is intact (the embedded hash matches the file), and
    ///  - the signer certificate is the exact same certificate that signed the
    ///    executable we are already running / have installed.
    /// </summary>
    public static class SignatureVerifier
    {
        private const string LOG_IDENT = "SignatureVerifier";

        // CERT_E_UNTRUSTEDROOT - expected for a self-signed certificate whose
        // root is not in the machine trust store. The signature itself is intact.
        private const int CERT_E_UNTRUSTEDROOT = unchecked((int)0x800B0109);

        /// <summary>
        /// Gets the Authenticode signer certificate of a file, or null if the
        /// file is unsigned or its certificate cannot be read.
        /// </summary>
        public static X509Certificate2? GetSignerCertificate(string filePath)
        {
            try
            {
                using X509Certificate cert = X509Certificate.CreateFromSignedFile(filePath);
                return new X509Certificate2(cert.GetRawCertData());
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not read signer certificate of '{filePath}' (file is unsigned or unreadable)");
                App.Logger.WriteException(LOG_IDENT, ex);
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
        /// </summary>
        public static bool VerifyPublisherSignature(string filePath, params string[] expectedSubjectFragments)
        {
            using X509Certificate2? cert = GetSignerCertificate(filePath);

            if (cert is null)
            {
                App.Logger.WriteLine(LOG_IDENT, $"'{filePath}' has no readable signer certificate; rejecting");
                return false;
            }

            string subject = cert.Subject;

            if (!expectedSubjectFragments.Any(fragment =>
                    subject.Contains(fragment, StringComparison.OrdinalIgnoreCase)))
            {
                App.Logger.WriteLine(LOG_IDENT, $"'{filePath}' is signed by '{subject}', not an expected publisher; rejecting");
                return false;
            }

            if (String.Equals(cert.Subject, cert.Issuer, StringComparison.OrdinalIgnoreCase))
            {
                App.Logger.WriteLine(LOG_IDENT, $"'{filePath}' carries a self-signed certificate for '{subject}'; rejecting");
                return false;
            }

            int result = WinVerifyTrustResult(filePath);

            App.Logger.WriteLine(LOG_IDENT, $"Strict WinVerifyTrust for '{filePath}' (signer '{subject}') returned 0x{result:X8}");

            return result == 0;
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
        /// the same signer certificate (thumbprints equal) and the candidate
        /// file's signature integrity verifies.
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

            if (referenceCert is null)
            {
                App.Logger.WriteLine(LOG_IDENT, $"'{referencePath}' has no readable signer certificate");
                return false;
            }

            if (!String.Equals(candidateCert.Thumbprint, referenceCert.Thumbprint, StringComparison.OrdinalIgnoreCase))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Signer mismatch: '{candidatePath}' is signed by {candidateCert.Thumbprint}, '{referencePath}' is signed by {referenceCert.Thumbprint}");
                return false;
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
