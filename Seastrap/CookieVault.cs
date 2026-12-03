using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Seastrap
{
    /// <summary>
    /// Encryption for stored login cookies (.ROBLOSECURITY), stronger than
    /// plain DPAPI. Three schemes coexist, told apart by a prefix on the
    /// stored base64 string:
    ///
    /// - "TPM1:"   TPM-bound envelope encryption. A non-exportable RSA-2048
    ///             key lives in the TPM (Microsoft Platform Crypto Provider).
    ///             Each cookie is encrypted with a fresh random AES-256-GCM
    ///             key, and that AES key is wrapped with the TPM key using
    ///             RSA-OAEP-SHA256. The blob cannot be decrypted on any other
    ///             machine, and the private key never leaves the TPM.
    /// - "DPAPI1:" DPAPI (CurrentUser) with additional entropy. The 32-byte
    ///             entropy is itself kept in the Windows Credential Manager,
    ///             so a copy of Accounts.json alone is not enough to decrypt.
    /// - no prefix Legacy plain DPAPI (CurrentUser, null entropy). Kept only
    ///             so values written by older Tide builds stay readable and
    ///             can be migrated; new values are never written this way
    ///             unless nothing stronger is available.
    ///
    /// Plaintext cookies are never logged, included in exception messages,
    /// or written anywhere unencrypted.
    /// </summary>
    public static class CookieVault
    {
        private const string TpmPrefix = "TPM1:";
        private const string DpapiPrefix = "DPAPI1:";

        private const string TpmKeyName = "Tide.AccountKey.v1";
        private const string EntropyTargetName = "Tide/CookieEntropy/v1";

        private const int AesKeySize = 32;
        private const int NonceSize = 12;
        private const int TagSize = 16;
        private const int EntropySize = 32;

        private enum Scheme
        {
            Legacy = 0,
            DpapiEntropy = 1,
            Tpm = 2
        }

        private static readonly object _lock = new();

        // availability probes are cached for the lifetime of the process
        private static bool? _tpmAvailable;
        private static byte[]? _entropy;
        private static bool _entropyUnavailable;

        #region Public API

        /// <summary>
        /// Encrypt a plaintext cookie with the strongest scheme available on
        /// this machine. Throws only if every scheme fails.
        /// </summary>
        public static string Protect(string cookie)
        {
            if (cookie is null)
                throw new ArgumentNullException(nameof(cookie));

            byte[] plain = Encoding.UTF8.GetBytes(cookie);

            try
            {
                lock (_lock)
                {
                    return ProtectBytes(plain);
                }
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
            }
        }

        /// <summary>
        /// Decrypt a stored cookie value in any supported scheme.
        /// </summary>
        public static string Unprotect(string storedValue)
        {
            if (storedValue is null)
                throw new ArgumentNullException(nameof(storedValue));

            lock (_lock)
            {
                byte[] plain;

                switch (GetScheme(storedValue))
                {
                    case Scheme.Tpm:
                        plain = TpmDecrypt(Convert.FromBase64String(storedValue[TpmPrefix.Length..]));
                        break;

                    case Scheme.DpapiEntropy:
                    {
                        byte[] entropy = GetEntropy()
                            ?? throw new InvalidOperationException("The stored cookie entropy is unavailable");

                        plain = ProtectedData.Unprotect(
                            Convert.FromBase64String(storedValue[DpapiPrefix.Length..]),
                            entropy,
                            DataProtectionScope.CurrentUser);
                        break;
                    }

                    default:
                        plain = ProtectedData.Unprotect(
                            Convert.FromBase64String(storedValue),
                            null,
                            DataProtectionScope.CurrentUser);
                        break;
                }

                try
                {
                    return Encoding.UTF8.GetString(plain);
                }
                finally
                {
                    Array.Clear(plain, 0, plain.Length);
                }
            }
        }

        /// <summary>
        /// If the stored value uses a weaker scheme than the best one this
        /// machine supports, re-encrypt the (already decrypted) cookie with
        /// the best scheme and return the new stored value. Returns null when
        /// no migration is needed or re-encryption fails; migration must never
        /// break a launch or downgrade a value to a weaker scheme.
        /// </summary>
        public static string? TryMigrate(string storedValue, string plaintextCookie)
        {
            try
            {
                if (GetScheme(storedValue) >= GetBestScheme())
                    return null;

                return Protect(plaintextCookie);
            }
            catch
            {
                return null;
            }
        }

        #endregion

        #region Scheme selection

        private static Scheme GetScheme(string storedValue)
        {
            if (storedValue.StartsWith(TpmPrefix, StringComparison.Ordinal))
                return Scheme.Tpm;

            if (storedValue.StartsWith(DpapiPrefix, StringComparison.Ordinal))
                return Scheme.DpapiEntropy;

            return Scheme.Legacy;
        }

        private static Scheme GetBestScheme()
        {
            if (IsTpmAvailable())
                return Scheme.Tpm;

            if (GetEntropy() is not null)
                return Scheme.DpapiEntropy;

            return Scheme.Legacy;
        }

        private static string ProtectBytes(byte[] plain)
        {
            if (IsTpmAvailable())
            {
                try
                {
                    return TpmPrefix + Convert.ToBase64String(TpmEncrypt(plain));
                }
                catch
                {
                    // TPM present but the operation failed; fall through to
                    // the next scheme rather than failing the save entirely
                }
            }

            byte[]? entropy = GetEntropy();

            if (entropy is not null)
            {
                byte[] encrypted = ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);
                return DpapiPrefix + Convert.ToBase64String(encrypted);
            }

            return Convert.ToBase64String(ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
        }

        #endregion

        #region TPM envelope encryption (CNG / NCrypt)

        // "Microsoft Platform Crypto Provider"
        private const string PlatformCryptoProvider = "Microsoft Platform Crypto Provider";
        private const string RsaAlgorithm = "RSA"; // BCRYPT_RSA_ALGORITHM
        private const string Sha256Algorithm = "SHA256"; // BCRYPT_SHA256_ALGORITHM
        private const string LengthProperty = "Length"; // NCRYPT_LENGTH_PROPERTY

        private const uint BcryptPadOaep = 0x00000004; // BCRYPT_PAD_OAEP

        private const int NteBadKeyset = unchecked((int)0x80090016); // NTE_BAD_KEYSET
        private const int NteExists = unchecked((int)0x8009000F); // NTE_EXISTS

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct BCRYPT_OAEP_PADDING_INFO
        {
            public string pszAlgId;
            public IntPtr pbLabel;
            public uint cbLabel;
        }

        [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
        private static extern int NCryptOpenStorageProvider(out IntPtr phProvider, string pszProviderName, uint dwFlags);

        [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
        private static extern int NCryptOpenKey(IntPtr hProvider, out IntPtr phKey, string pszKeyName, uint dwLegacyKeySpec, uint dwFlags);

        [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
        private static extern int NCryptCreatePersistedKey(IntPtr hProvider, out IntPtr phKey, string pszAlgId, string pszKeyName, uint dwLegacyKeySpec, uint dwFlags);

        [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
        private static extern int NCryptSetProperty(IntPtr hObject, string pszProperty, byte[] pbInput, int cbInput, uint dwFlags);

        [DllImport("ncrypt.dll")]
        private static extern int NCryptFinalizeKey(IntPtr hKey, uint dwFlags);

        [DllImport("ncrypt.dll")]
        private static extern int NCryptEncrypt(IntPtr hKey, byte[]? pbInput, int cbInput, ref BCRYPT_OAEP_PADDING_INFO pPaddingInfo, byte[]? pbOutput, int cbOutput, out int pcbResult, uint dwFlags);

        [DllImport("ncrypt.dll")]
        private static extern int NCryptDecrypt(IntPtr hKey, byte[]? pbInput, int cbInput, ref BCRYPT_OAEP_PADDING_INFO pPaddingInfo, byte[]? pbOutput, int cbOutput, out int pcbResult, uint dwFlags);

        [DllImport("ncrypt.dll")]
        private static extern int NCryptFreeObject(IntPtr hObject);

        /// <summary>
        /// Probe whether the TPM-backed provider can be opened. The key is
        /// only created by an actual encrypt/decrypt operation, not here, so
        /// that merely checking for migration does not create keys.
        /// </summary>
        private static bool IsTpmAvailable()
        {
            if (_tpmAvailable.HasValue)
                return _tpmAvailable.Value;

            IntPtr provider = IntPtr.Zero;

            try
            {
                _tpmAvailable = NCryptOpenStorageProvider(out provider, PlatformCryptoProvider, 0) == 0;
            }
            catch
            {
                _tpmAvailable = false;
            }
            finally
            {
                if (provider != IntPtr.Zero)
                    NCryptFreeObject(provider);
            }

            return _tpmAvailable.Value;
        }

        /// <summary>
        /// Open the persistent TPM key, creating it (RSA-2048, non-exportable:
        /// the export policy is never touched, and CNG keys are non-exportable
        /// by default) when it does not exist yet. Caller must free both
        /// handles with NCryptFreeObject.
        /// </summary>
        private static void OpenOrCreateTpmKey(out IntPtr provider, out IntPtr key)
        {
            provider = IntPtr.Zero;
            key = IntPtr.Zero;

            int status = NCryptOpenStorageProvider(out provider, PlatformCryptoProvider, 0);

            if (status != 0)
                throw new CryptographicException("The TPM crypto provider could not be opened");

            try
            {
                status = NCryptOpenKey(provider, out key, TpmKeyName, 0, 0);

                if (status == 0)
                    return;

                if (status != NteBadKeyset)
                    throw new CryptographicException("The TPM account key could not be opened");

                status = NCryptCreatePersistedKey(provider, out key, RsaAlgorithm, TpmKeyName, 0, 0);

                if (status == NteExists)
                {
                    // another process created the key between our open and
                    // create attempts; just open it
                    status = NCryptOpenKey(provider, out key, TpmKeyName, 0, 0);

                    if (status != 0)
                        throw new CryptographicException("The TPM account key could not be opened");

                    return;
                }

                if (status != 0)
                    throw new CryptographicException("The TPM account key could not be created");

                byte[] lengthBytes = BitConverter.GetBytes(2048);
                status = NCryptSetProperty(key, LengthProperty, lengthBytes, lengthBytes.Length, 0);

                if (status != 0)
                    throw new CryptographicException("The TPM account key size could not be set");

                status = NCryptFinalizeKey(key, 0);

                if (status != 0)
                    throw new CryptographicException("The TPM account key could not be finalized");
            }
            catch
            {
                if (key != IntPtr.Zero)
                {
                    NCryptFreeObject(key);
                    key = IntPtr.Zero;
                }

                if (provider != IntPtr.Zero)
                {
                    NCryptFreeObject(provider);
                    provider = IntPtr.Zero;
                }

                throw;
            }
        }

        private static byte[] TpmEncrypt(byte[] plain)
        {
            byte[] aesKey = new byte[AesKeySize];
            byte[] nonce = new byte[NonceSize];

            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(aesKey);
                rng.GetBytes(nonce);
            }

            IntPtr provider = IntPtr.Zero;
            IntPtr key = IntPtr.Zero;

            try
            {
                OpenOrCreateTpmKey(out provider, out key);

                byte[] wrappedKey = TpmCrypt(key, aesKey, encrypt: true);

                byte[] ciphertext = new byte[plain.Length];
                byte[] tag = new byte[TagSize];

                using (var aes = new AesGcm(aesKey))
                {
                    aes.Encrypt(nonce, plain, ciphertext, tag);
                }

                // layout: wrappedKeyLength (int32 LE) | wrappedKey | nonce | tag | ciphertext
                byte[] blob = new byte[4 + wrappedKey.Length + NonceSize + TagSize + ciphertext.Length];

                BitConverter.GetBytes(wrappedKey.Length).CopyTo(blob, 0);
                wrappedKey.CopyTo(blob, 4);
                nonce.CopyTo(blob, 4 + wrappedKey.Length);
                tag.CopyTo(blob, 4 + wrappedKey.Length + NonceSize);
                ciphertext.CopyTo(blob, 4 + wrappedKey.Length + NonceSize + TagSize);

                return blob;
            }
            finally
            {
                Array.Clear(aesKey, 0, aesKey.Length);

                if (key != IntPtr.Zero)
                    NCryptFreeObject(key);

                if (provider != IntPtr.Zero)
                    NCryptFreeObject(provider);
            }
        }

        private static byte[] TpmDecrypt(byte[] blob)
        {
            if (blob.Length < 4 + NonceSize + TagSize)
                throw new CryptographicException("The stored cookie data is invalid");

            int wrappedLength = BitConverter.ToInt32(blob, 0);

            if (wrappedLength <= 0 || blob.Length < 4 + wrappedLength + NonceSize + TagSize)
                throw new CryptographicException("The stored cookie data is invalid");

            byte[] wrappedKey = new byte[wrappedLength];
            Array.Copy(blob, 4, wrappedKey, 0, wrappedLength);

            byte[] nonce = new byte[NonceSize];
            Array.Copy(blob, 4 + wrappedLength, nonce, 0, NonceSize);

            byte[] tag = new byte[TagSize];
            Array.Copy(blob, 4 + wrappedLength + NonceSize, tag, 0, TagSize);

            int ciphertextLength = blob.Length - (4 + wrappedLength + NonceSize + TagSize);
            byte[] ciphertext = new byte[ciphertextLength];
            Array.Copy(blob, 4 + wrappedLength + NonceSize + TagSize, ciphertext, 0, ciphertextLength);

            IntPtr provider = IntPtr.Zero;
            IntPtr key = IntPtr.Zero;
            byte[]? aesKey = null;

            try
            {
                OpenOrCreateTpmKey(out provider, out key);

                aesKey = TpmCrypt(key, wrappedKey, encrypt: false);

                if (aesKey.Length != AesKeySize)
                    throw new CryptographicException("The stored cookie data is invalid");

                byte[] plain = new byte[ciphertextLength];

                using (var aes = new AesGcm(aesKey))
                {
                    aes.Decrypt(nonce, ciphertext, tag, plain);
                }

                return plain;
            }
            finally
            {
                if (aesKey is not null)
                    Array.Clear(aesKey, 0, aesKey.Length);

                if (key != IntPtr.Zero)
                    NCryptFreeObject(key);

                if (provider != IntPtr.Zero)
                    NCryptFreeObject(provider);
            }
        }

        /// <summary>
        /// RSA-OAEP-SHA256 wrap (encrypt) or unwrap (decrypt) of the per-blob
        /// AES key. The RSA private key never leaves the TPM.
        /// </summary>
        private static byte[] TpmCrypt(IntPtr key, byte[] input, bool encrypt)
        {
            var padding = new BCRYPT_OAEP_PADDING_INFO
            {
                pszAlgId = Sha256Algorithm,
                pbLabel = IntPtr.Zero,
                cbLabel = 0
            };

            int resultSize;

            int status = encrypt
                ? NCryptEncrypt(key, input, input.Length, ref padding, null, 0, out resultSize, BcryptPadOaep)
                : NCryptDecrypt(key, input, input.Length, ref padding, null, 0, out resultSize, BcryptPadOaep);

            if (status != 0)
                throw new CryptographicException("The TPM key operation failed");

            byte[] output = new byte[resultSize];

            status = encrypt
                ? NCryptEncrypt(key, input, input.Length, ref padding, output, output.Length, out resultSize, BcryptPadOaep)
                : NCryptDecrypt(key, input, input.Length, ref padding, output, output.Length, out resultSize, BcryptPadOaep);

            if (status != 0)
                throw new CryptographicException("The TPM key operation failed");

            if (resultSize != output.Length)
                Array.Resize(ref output, resultSize);

            return output;
        }

        #endregion

        #region DPAPI entropy in Credential Manager (advapi32)

        private const uint CredTypeGeneric = 1; // CRED_TYPE_GENERIC
        private const uint CredPersistLocalMachine = 2; // CRED_PERSIST_LOCAL_MACHINE

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct CREDENTIAL
        {
            public uint Flags;
            public uint Type;
            public string TargetName;
            public string? Comment;
            public long LastWritten; // FILETIME
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public string? TargetAlias;
            public string UserName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CredWrite(ref CREDENTIAL credential, uint flags);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

        [DllImport("advapi32.dll")]
        private static extern void CredFree(IntPtr buffer);

        /// <summary>
        /// The DPAPI additional entropy: a random 32-byte value generated once
        /// and stored as a generic credential in the Windows Credential
        /// Manager, i.e. deliberately NOT in Accounts.json. Returns null when
        /// Credential Manager is unusable, in which case callers fall back to
        /// legacy plain DPAPI. The result is cached for the process lifetime.
        /// </summary>
        private static byte[]? GetEntropy()
        {
            if (_entropy is not null)
                return _entropy;

            if (_entropyUnavailable)
                return null;

            try
            {
                _entropy = ReadEntropy() ?? CreateEntropy();
            }
            catch
            {
                _entropy = null;
            }

            if (_entropy is null)
                _entropyUnavailable = true;

            return _entropy;
        }

        private static byte[]? ReadEntropy()
        {
            if (!CredRead(EntropyTargetName, CredTypeGeneric, 0, out IntPtr credentialPtr))
                return null;

            try
            {
                var credential = Marshal.PtrToStructure<CREDENTIAL>(credentialPtr);

                if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize != EntropySize)
                    return null;

                byte[] entropy = new byte[EntropySize];
                Marshal.Copy(credential.CredentialBlob, entropy, 0, EntropySize);
                return entropy;
            }
            finally
            {
                CredFree(credentialPtr);
            }
        }

        private static byte[]? CreateEntropy()
        {
            byte[] entropy = new byte[EntropySize];

            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(entropy);
            }

            IntPtr blobPtr = Marshal.AllocHGlobal(EntropySize);

            try
            {
                Marshal.Copy(entropy, 0, blobPtr, EntropySize);

                var credential = new CREDENTIAL
                {
                    Type = CredTypeGeneric,
                    TargetName = EntropyTargetName,
                    CredentialBlobSize = EntropySize,
                    CredentialBlob = blobPtr,
                    Persist = CredPersistLocalMachine,
                    UserName = Environment.UserName
                };

                if (!CredWrite(ref credential, 0))
                    return null;

                return entropy;
            }
            finally
            {
                Marshal.FreeHGlobal(blobPtr);
            }
        }

        #endregion
    }
}
