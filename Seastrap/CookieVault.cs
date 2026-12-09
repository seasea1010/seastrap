using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Seastrap
{
    /// <summary>
    /// Encryption for stored login cookies (.ROBLOSECURITY). Three schemes
    /// coexist, told apart by a prefix on the stored base64 string:
    ///
    /// - "TPM1:"   TPM-bound envelope encryption — the primary mechanism.
    ///             A non-exportable RSA-2048 key lives in the TPM (Microsoft
    ///             Platform Crypto Provider). Each cookie is encrypted with
    ///             a fresh random AES-256-GCM key, and that AES key is
    ///             wrapped with the TPM key using RSA-OAEP-SHA256. The blob
    ///             cannot be decrypted on any other machine, and the
    ///             private key never leaves the TPM.
    /// - "DPAPI1:" DPAPI (CurrentUser) with additional entropy — the
    ///             fallback when no TPM is usable. The 32-byte entropy is
    ///             itself kept in the Windows Credential Manager, so a copy
    ///             of Accounts.json alone is not enough to decrypt.
    /// - no prefix Legacy plain DPAPI (CurrentUser, null entropy). Kept only
    ///             so values written by older Tide builds stay readable and
    ///             can be migrated; new values are never written this way
    ///             unless nothing stronger is available.
    ///
    /// Threat model, stated accurately: the DPAPI fallback (and the legacy
    /// scheme) protects ONLY against theft of the Accounts.json file on its
    /// own. It does NOT protect against malware running as the same Windows
    /// user, or against theft of the whole user profile or machine: such an
    /// attacker can also read the Credential Manager entropy and the user's
    /// DPAPI master key, and — for the TPM scheme — can ask this user's TPM
    /// key to unwrap a stolen blob, since the key has no per-use
    /// authentication. What the TPM scheme does guarantee is that the key
    /// itself cannot be exported or used on another machine. Protection
    /// against a same-user attacker is out of scope for every scheme here.
    ///
    /// Plaintext cookies are never logged, included in exception messages,
    /// or written anywhere unencrypted.
    /// </summary>
    /// <summary>
    /// A cookie storage method the user can explicitly choose for an
    /// account. Unlike the automatic best-available selection, an
    /// explicit choice is strict: if the chosen method cannot be used,
    /// protecting fails loudly instead of silently storing the cookie
    /// with a different method than the one shown in the UI.
    /// </summary>
    public enum CookieProtectionMethod
    {
        Tpm,
        Dpapi
    }

    public static class CookieVault
    {
        private const string TpmPrefix = "TPM1:";
        private const string DpapiPrefix = "DPAPI1:";

        private const string TpmKeyName = "Tide.AccountKey.v1";
        private const string EntropyTargetName = "Tide/CookieEntropy/v1";

        // named inter-process mutex that serializes first-time entropy
        // generation across all Tide processes of this user/session, so two
        // processes starting together cannot generate competing entropies
        private const string EntropyMutexName = "Tide.CookieEntropyGen";

        private static readonly TimeSpan EntropyMutexTimeout = TimeSpan.FromSeconds(10);

        private const int AesKeySize = 32;
        private const int NonceSize = 12;
        private const int TagSize = 16;
        private const int EntropySize = 32;
        private const int ErrorNotFound = 1168; // ERROR_NOT_FOUND

        private enum Scheme
        {
            Legacy = 0,
            DpapiEntropy = 1,
            Tpm = 2
        }

        private static readonly object _lock = new();

        // availability probes are cached for the lifetime of the process
        private static bool? _tpmAvailable;
        private static DateTime _tpmRetryAfter = DateTime.MinValue;
        private static byte[]? _entropy;

        // scheme name of the most recent Protect() that had to fall
        // back below the best scheme this machine appeared to support
        // (TPM present but failing, or Credential Manager entropy
        // unavailable). A downgrade must never be silent: the log line
        // alone is not user-visible, so the accounts page consumes
        // this after an add and shows it. Guarded by _lock.
        private static string? _pendingDowngradeNotice;
        private static DateTime _entropyRetryAfter = DateTime.MinValue;

        #region Public API

        /// <summary>
        /// Whether a decrypted cookie may be put into a Cookie header.
        /// Senders use TryAddWithoutValidation (the value contains
        /// characters the header parser would reject), so a corrupt or
        /// crafted account store must not be able to turn the cookie
        /// into header injection: no whitespace, control characters,
        /// ';' (a second cookie) or quotes, and a sane length cap.
        /// Every cookie sender must check this before attaching the
        /// header; the check lives here so they cannot drift apart.
        /// </summary>
        public static bool IsSendableCookie(string? cookie)
            => !String.IsNullOrEmpty(cookie)
                && cookie.Length <= 8192
                && !cookie.Any(c => Char.IsControl(c) || Char.IsWhiteSpace(c)
                    || c == ';' || c == '"' || c == '\'');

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
                    string stored = ProtectBytes(plain);

                    // verify before this value is allowed to replace a
                    // stored one: a blob that cannot be decrypted again
                    // (transient TPM/DPAPI fault) must fail here, while the
                    // previously stored value is still intact, instead of
                    // being persisted over it
                    byte[] roundTrip = DecryptStoredValue(stored);

                    try
                    {
                        if (!roundTrip.SequenceEqual(plain))
                            throw new CryptographicException("The protected cookie value failed verification");
                    }
                    finally
                    {
                        Array.Clear(roundTrip, 0, roundTrip.Length);
                    }

                    return stored;
                }
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
            }
        }

        /// <summary>
        /// Whether TPM-backed protection can be offered as a choice on
        /// this machine. The add-account dialog uses this to disable
        /// (not silently skip) the TPM option when no TPM is usable.
        /// </summary>
        public static bool IsTpmProtectionAvailable()
        {
            lock (_lock)
            {
                return IsTpmAvailable();
            }
        }

        /// <summary>
        /// Encrypt with an explicitly chosen method, strictly: TPM
        /// chosen but unavailable/failing, or DPAPI chosen but its
        /// Credential Manager entropy unavailable, throws instead of
        /// falling back, so the stored value always matches the method
        /// the user picked (and the badge the account list shows).
        /// </summary>
        public static string Protect(string cookie, CookieProtectionMethod method)
        {
            if (cookie is null)
                throw new ArgumentNullException(nameof(cookie));

            byte[] plain = Encoding.UTF8.GetBytes(cookie);

            try
            {
                lock (_lock)
                {
                    string stored = ProtectBytes(plain, method);
                    byte[] roundTrip = DecryptStoredValue(stored);

                    try
                    {
                        if (!roundTrip.SequenceEqual(plain))
                            throw new CryptographicException("The protected cookie value failed verification");
                    }
                    finally
                    {
                        Array.Clear(roundTrip, 0, roundTrip.Length);
                    }

                    return stored;
                }
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
            }
        }

        /// <summary>
        /// Re-encrypt an already-stored value with an explicitly chosen
        /// method (account list "change storage method"). Decrypts
        /// without the read-path migration, so changing an account to
        /// DPAPI is not immediately undone by an opportunistic upgrade
        /// back to TPM. Throws on failure; the caller keeps the old
        /// stored value in that case. The plaintext never leaves this
        /// method.
        /// </summary>
        public static string Reprotect(string storedValue, CookieProtectionMethod method)
        {
            if (storedValue is null)
                throw new ArgumentNullException(nameof(storedValue));

            if (storedValue.Length == 0 || storedValue.Length > 65536)
                throw new InvalidDataException("The stored cookie value is invalid");

            lock (_lock)
            {
                byte[] plain = DecryptStoredValue(storedValue);

                try
                {
                    string stored = ProtectBytes(plain, method);
                    byte[] roundTrip = DecryptStoredValue(stored);

                    try
                    {
                        if (!roundTrip.SequenceEqual(plain))
                            throw new CryptographicException("The protected cookie value failed verification");
                    }
                    finally
                    {
                        Array.Clear(roundTrip, 0, roundTrip.Length);
                    }

                    App.Logger.WriteLine("CookieVault::Reprotect",
                        $"Re-protected a stored cookie from scheme {SchemeName(GetScheme(storedValue))} to scheme {SchemeName(GetScheme(stored))} at the user's request");

                    return stored;
                }
                finally
                {
                    Array.Clear(plain, 0, plain.Length);
                }
            }
        }

        /// <summary>
        /// Short identifier of the scheme a stored value is protected with:
        /// "TPM", "DPAPI" or "Legacy". Derived only from the stored prefix,
        /// so it is safe to show in the UI and in logs. Used by the accounts
        /// settings page to surface how stored cookies are protected.
        /// </summary>
        /// <summary>
        /// Returns (and clears) the scheme a recent Protect() was
        /// forced to fall back to, or null when no downgrade happened
        /// since the last call. For the UI to surface; see
        /// _pendingDowngradeNotice.
        /// </summary>
        public static string? ConsumeDowngradeNotice()
        {
            lock (_lock)
            {
                string? notice = _pendingDowngradeNotice;
                _pendingDowngradeNotice = null;
                return notice;
            }
        }

        public static string GetProtectionScheme(string storedValue)
        {
            if (storedValue is null)
                return "Legacy";

            return SchemeName(GetScheme(storedValue));
        }

        private static string SchemeName(Scheme scheme) => scheme switch
        {
            Scheme.Tpm => "TPM",
            Scheme.DpapiEntropy => "DPAPI",
            _ => "Legacy"
        };

        /// <summary>
        /// Decrypt a stored cookie value in any supported scheme.
        ///
        /// Migration lives here, in the read path itself: on every successful
        /// decrypt this attempts to upgrade a value stored with a weaker
        /// scheme to the best scheme this machine supports, and persists the
        /// upgraded value to the account store when the stored value belongs
        /// to a registered account. Every consumer of this method — including
        /// ones that call Unprotect directly, such as FriendsService — gets
        /// the upgrade opportunistically; no consumer has to remember to call
        /// TryMigrate itself. Migration failures never break the read.
        /// </summary>
        public static string Unprotect(string storedValue)
        {
            if (storedValue is null)
                throw new ArgumentNullException(nameof(storedValue));

            // an empty stored value (hand-edited or partially migrated
            // store) is corrupt data, not a legacy value: fail with a clear
            // error instead of a raw DPAPI CryptographicException
            if (storedValue.Length == 0)
                throw new InvalidDataException("The stored cookie value is empty");

            // a real stored value is well under a kilobyte; refuse
            // absurd hand-edited blobs before base64-decoding them
            // into a huge allocation
            if (storedValue.Length > 65536)
                throw new InvalidDataException("The stored cookie value is unexpectedly large");

            lock (_lock)
            {
                byte[] plain = DecryptStoredValue(storedValue);

                string result;

                try
                {
                    result = Encoding.UTF8.GetString(plain);
                }
                finally
                {
                    Array.Clear(plain, 0, plain.Length);
                }

                // opportunistic upgrade of legacy/weaker values; this is the
                // single migration trigger every consumer goes through
                TryMigrateOnRead(storedValue, result);

                return result;
            }
        }

        /// <summary>
        /// Decrypt a stored value with no migration side effects. Caller
        /// must hold _lock.
        /// </summary>
        private static byte[] DecryptStoredValue(string storedValue)
        {
            switch (GetScheme(storedValue))
            {
                case Scheme.Tpm:
                    return TpmDecrypt(Convert.FromBase64String(storedValue[TpmPrefix.Length..]));

                case Scheme.DpapiEntropy:
                {
                    byte[] entropy = GetEntropy()
                        ?? throw new InvalidOperationException("The stored cookie entropy is unavailable");

                    return ProtectedData.Unprotect(
                        Convert.FromBase64String(storedValue[DpapiPrefix.Length..]),
                        entropy,
                        DataProtectionScope.CurrentUser);
                }

                default:
                    return ProtectedData.Unprotect(
                        Convert.FromBase64String(storedValue),
                        null,
                        DataProtectionScope.CurrentUser);
            }
        }

        /// <summary>
        /// The migration attempt run by Unprotect after a successful decrypt:
        /// re-encrypt with the best available scheme and, when the old value
        /// belongs to a registered account, persist the upgraded value so the
        /// weaker one does not linger on disk. Never throws.
        /// </summary>
        private static void TryMigrateOnRead(string storedValue, string plaintextCookie)
        {
            const string LOG_IDENT = "CookieVault::Unprotect";

            try
            {
                // An account whose storage method the user explicitly
                // chose (e.g. DPAPI on a TPM machine) must keep that
                // method: the opportunistic upgrade below would
                // otherwise silently move it back to TPM on the next
                // read and the account list badge would lie. Only a
                // value weaker than the chosen method (legacy) is
                // brought up to the chosen one.
                foreach (var account in App.Accounts.RegisteredAccounts.ToList())
                {
                    if (!String.Equals(account.EncryptedCookie, storedValue, StringComparison.Ordinal))
                        continue;

                    CookieProtectionMethod? chosen = account.ChosenProtectionMethod;

                    if (chosen is null)
                        break;

                    Scheme chosenScheme = chosen == CookieProtectionMethod.Tpm ? Scheme.Tpm : Scheme.DpapiEntropy;

                    if (GetScheme(storedValue) >= chosenScheme)
                        return;

                    try
                    {
                        account.EncryptedCookie = Protect(plaintextCookie, chosen.Value);
                        App.Accounts.Save();
                        App.Logger.WriteLine(LOG_IDENT,
                            $"Migrated a stored cookie to its chosen scheme {SchemeName(chosenScheme)} (persisted: {App.Accounts.LastSaveSucceeded})");
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Could not migrate a stored cookie to its chosen scheme {SchemeName(chosenScheme)}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }

                    return;
                }

                string? migrated = TryMigrate(storedValue, plaintextCookie);

                if (migrated is null)
                    return;

                bool persisted = false;

                try
                {
                    foreach (var account in App.Accounts.RegisteredAccounts.ToList())
                    {
                        if (String.Equals(account.EncryptedCookie, storedValue, StringComparison.Ordinal))
                        {
                            account.EncryptedCookie = migrated;
                            persisted = true;
                        }
                    }

                    if (persisted)
                    {
                        App.Accounts.Save();

                        // Save() reports IO failures itself instead of
                        // throwing; do not claim the migration persisted
                        // when it did not. The migrated value stays in
                        // memory (a later successful save persists it) and
                        // the weaker value on disk is still valid.
                        persisted = App.Accounts.LastSaveSucceeded;
                    }
                    else if (App.Settings.Loaded && !App.Settings.LoadFailed)
                    {
                        // The other vault-protected values live in
                        // Settings.json (update password, GitHub /
                        // ipgeolocation / VirusTotal keys). Without this
                        // they would stay on the weaker scheme forever:
                        // every read would re-encrypt, log "in memory
                        // only" and discard the upgrade. Only touch the
                        // settings when they were actually loaded this
                        // session, so defaults are never saved over the
                        // real file.
                        var settings = App.Settings.Prop;
                        bool settingsChanged = false;

                        if (String.Equals(settings.AutoUpdatePassword, storedValue, StringComparison.Ordinal))
                        {
                            settings.AutoUpdatePassword = migrated;
                            settingsChanged = true;
                        }

                        if (String.Equals(settings.GithubApiToken, storedValue, StringComparison.Ordinal))
                        {
                            settings.GithubApiToken = migrated;
                            settingsChanged = true;
                        }

                        if (String.Equals(settings.IpGeolocationApiKey, storedValue, StringComparison.Ordinal))
                        {
                            settings.IpGeolocationApiKey = migrated;
                            settingsChanged = true;
                        }

                        if (String.Equals(settings.VirusTotalApiKey, storedValue, StringComparison.Ordinal))
                        {
                            settings.VirusTotalApiKey = migrated;
                            settingsChanged = true;
                        }

                        if (settingsChanged)
                        {
                            App.Settings.Save();
                            persisted = App.Settings.LastSaveSucceeded;
                        }
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to persist a cookie migrated to scheme {SchemeName(GetScheme(migrated))}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }

                App.Logger.WriteLine(LOG_IDENT, persisted
                    ? $"Migrated a stored cookie from scheme {SchemeName(GetScheme(storedValue))} to scheme {SchemeName(GetScheme(migrated))}"
                    : $"Migrated a stored cookie from scheme {SchemeName(GetScheme(storedValue))} to scheme {SchemeName(GetScheme(migrated))} in memory only (no matching account entry to persist it to)");
            }
            catch (Exception ex)
            {
                // migration must never break a read that already succeeded,
                // but a persistently failing migration must stay diagnosable
                App.Logger.WriteLine(LOG_IDENT, "Cookie migration on read failed");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>
        /// If the stored value uses a weaker scheme than the best one this
        /// machine supports, re-encrypt the (already decrypted) cookie with
        /// the best scheme and return the new stored value. Returns null when
        /// no migration is needed or re-encryption fails; migration must never
        /// break a launch or downgrade a value to a weaker scheme.
        ///
        /// The whole decision — including the entropy-dependent best-scheme
        /// probe — runs inside _lock, so it cannot race another thread that
        /// is creating or adopting the shared entropy.
        /// </summary>
        public static string? TryMigrate(string storedValue, string plaintextCookie)
        {
            try
            {
                lock (_lock)
                {
                    if (GetScheme(storedValue) >= GetBestScheme())
                        return null;

                    string migrated = Protect(plaintextCookie);

                    // Protect() falls back to a weaker scheme when the best
                    // one fails (e.g. the TPM provider opens but key
                    // operations keep failing). Persisting a same-or-weaker
                    // result would re-encrypt and rewrite the account store
                    // on every single read without ever upgrading.
                    if (GetScheme(migrated) <= GetScheme(storedValue))
                        return null;

                    return migrated;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("CookieVault::TryMigrate", "Cookie migration failed");
                App.Logger.WriteException("CookieVault::TryMigrate", ex);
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

            if (GetEntropyForProtect() is not null)
                return Scheme.DpapiEntropy;

            return Scheme.Legacy;
        }

        private static string ProtectBytes(byte[] plain, CookieProtectionMethod? chosenMethod = null)
        {
            const string LOG_IDENT = "CookieVault::ProtectBytes";

            if (chosenMethod == CookieProtectionMethod.Tpm)
            {
                if (!IsTpmAvailable())
                    throw new InvalidOperationException("TPM cookie protection is not available on this PC");

                for (int attempt = 1; attempt <= 2; attempt++)
                {
                    try
                    {
                        string tpmResult = TpmPrefix + Convert.ToBase64String(TpmEncrypt(plain));
                        App.Logger.WriteLine(LOG_IDENT, $"Protected a cookie with chosen scheme {SchemeName(Scheme.Tpm)}");
                        return tpmResult;
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Chosen TPM protection failed (attempt {attempt} of 2)");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }

                throw new CryptographicException("TPM cookie protection failed; the cookie was not stored with a different method");
            }

            if (chosenMethod == CookieProtectionMethod.Dpapi)
            {
                byte[]? chosenEntropy = GetEntropyForProtect();

                if (chosenEntropy is null)
                    throw new InvalidOperationException("DPAPI cookie protection is unavailable because its Credential Manager entropy could not be stored; the cookie was not stored with a different method");

                byte[] chosenEncrypted = ProtectedData.Protect(plain, chosenEntropy, DataProtectionScope.CurrentUser);
                App.Logger.WriteLine(LOG_IDENT, $"Protected a cookie with chosen scheme {SchemeName(Scheme.DpapiEntropy)}");
                return DpapiPrefix + Convert.ToBase64String(chosenEncrypted);
            }

            bool tpmAvailable = IsTpmAvailable();

            if (tpmAvailable)
            {
                // no silent downgrade: a transient TPM failure is retried
                // once before any weaker scheme is even considered
                for (int attempt = 1; attempt <= 2; attempt++)
                {
                    try
                    {
                        string tpmResult = TpmPrefix + Convert.ToBase64String(TpmEncrypt(plain));

                        App.Logger.WriteLine(LOG_IDENT, $"Protected a cookie with scheme {SchemeName(Scheme.Tpm)}");

                        return tpmResult;
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"TPM protection failed (attempt {attempt} of 2)");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }
            }

            byte[]? entropy = GetEntropyForProtect();

            if (entropy is not null)
            {
                byte[] encrypted = ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);

                if (tpmAvailable)
                {
                    _pendingDowngradeNotice = SchemeName(Scheme.DpapiEntropy);
                    App.Logger.WriteLine(LOG_IDENT, $"WARNING: TPM protection failed after a retry; falling back to scheme {SchemeName(Scheme.DpapiEntropy)} (DPAPI with Credential Manager entropy) for this value");
                }
                else
                    App.Logger.WriteLine(LOG_IDENT, $"Protected a cookie with scheme {SchemeName(Scheme.DpapiEntropy)}");

                return DpapiPrefix + Convert.ToBase64String(encrypted);
            }

            // legacy is only ever reached when something stronger
            // failed (TPM error and/or no Credential Manager entropy),
            // so it always counts as a downgrade worth surfacing
            _pendingDowngradeNotice = SchemeName(Scheme.Legacy);

            if (tpmAvailable)
                App.Logger.WriteLine(LOG_IDENT, $"WARNING: TPM protection failed after a retry and the DPAPI entropy is unavailable; falling back to scheme {SchemeName(Scheme.Legacy)} (legacy plain DPAPI) for this value");
            else
                App.Logger.WriteLine(LOG_IDENT, $"WARNING: DPAPI entropy is unavailable; falling back to scheme {SchemeName(Scheme.Legacy)} (legacy plain DPAPI) for this value");

            return Convert.ToBase64String(ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
        }

        #endregion

        #region TPM envelope encryption (CNG / NCrypt)

        // "Microsoft Platform Crypto Provider"
        private const string PlatformCryptoProvider = "Microsoft Platform Crypto Provider";
        private const string RsaAlgorithm = "RSA"; // BCRYPT_RSA_ALGORITHM
        private const string Sha256Algorithm = "SHA256"; // BCRYPT_SHA256_ALGORITHM
        private const string LengthProperty = "Length"; // NCRYPT_LENGTH_PROPERTY
        private const string ExportPolicyProperty = "Export Policy"; // NCRYPT_EXPORT_POLICY_PROPERTY
        private const string KeyUsageProperty = "Key Usage"; // NCRYPT_KEY_USAGE_PROPERTY
        // ncrypt.h: SIGNING is 0x1, DECRYPT is 0x2; using 0x1 here
        // would create a signing-only key that cannot unwrap anything
        private const uint NcryptAllowDecryptFlag = 0x00000002; // NCRYPT_ALLOW_DECRYPT_FLAG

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

        [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
        private static extern int NCryptGetProperty(IntPtr hObject, string pszProperty, byte[]? pbOutput, int cbOutput, out int pcbResult, uint dwFlags);

        [DllImport("ncrypt.dll")]
        private static extern int NCryptFreeObject(IntPtr hObject);

        /// <summary>
        /// Probe whether the TPM-backed provider can be opened. The key is
        /// only created by an actual encrypt/decrypt operation, not here, so
        /// that merely checking for migration does not create keys.
        /// </summary>
        private static bool IsTpmAvailable()
        {
            // a positive probe is stable; a negative one is retried
            // after a few minutes so enabling the TPM (or a transient
            // provider failure at startup) does not pin the whole
            // session to the weaker DPAPI schemes
            if (_tpmAvailable == true)
                return true;

            if (_tpmAvailable == false && DateTime.UtcNow < _tpmRetryAfter)
                return false;

            IntPtr provider = IntPtr.Zero;

            try
            {
                _tpmAvailable = NCryptOpenStorageProvider(out provider, PlatformCryptoProvider, 0) == 0;
            }
            catch (Exception ex)
            {
                _tpmAvailable = false;
                _tpmRetryAfter = DateTime.UtcNow.AddMinutes(5);
                App.Logger.WriteLine("CookieVault::IsTpmAvailable", "The TPM provider probe threw; TPM cookie protection is treated as unavailable this session");
                App.Logger.WriteException("CookieVault::IsTpmAvailable", ex);
            }
            finally
            {
                if (provider != IntPtr.Zero)
                    NCryptFreeObject(provider);
            }

            if (_tpmAvailable == false)
                _tpmRetryAfter = DateTime.UtcNow.AddMinutes(5);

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
                {
                    VerifyTpmKey(key);
                    return;
                }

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

                    VerifyTpmKey(key);
                    return;
                }

                if (status != 0)
                    throw new CryptographicException("The TPM account key could not be created");

                byte[] lengthBytes = BitConverter.GetBytes(2048);
                status = NCryptSetProperty(key, LengthProperty, lengthBytes, lengthBytes.Length, 0);

                if (status != 0)
                    throw new CryptographicException("The TPM account key size could not be set");

                // pin the policies explicitly instead of relying on
                // provider defaults: private key never exportable
                // (export policy 0), usable for decryption only (not
                // as a signing oracle for same-user malware). The
                // Platform Crypto Provider may reject setting a
                // policy it already enforces by design, so a failed
                // set is logged and the finalized key is then
                // verified below: a key that actually reports itself
                // weak/exportable is refused, an unsupported-but-safe
                // one is not.
                byte[] zeroBytes = BitConverter.GetBytes(0);

                if (NCryptSetProperty(key, ExportPolicyProperty, zeroBytes, zeroBytes.Length, 0) != 0)
                    App.Logger.WriteLine("CookieVault::OpenOrCreateTpmKey", "The TPM provider would not accept an explicit export policy; verifying the finalized key instead");

                byte[] usageBytes = BitConverter.GetBytes(NcryptAllowDecryptFlag);

                if (NCryptSetProperty(key, KeyUsageProperty, usageBytes, usageBytes.Length, 0) != 0)
                    App.Logger.WriteLine("CookieVault::OpenOrCreateTpmKey", "The TPM provider would not restrict the key to decryption only");

                status = NCryptFinalizeKey(key, 0);

                if (status != 0)
                    throw new CryptographicException("The TPM account key could not be finalized");

                VerifyTpmKey(key);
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

        /// <summary>
        /// Refuse a pre-existing key that does not meet the policy a
        /// freshly created one would have (RSA at least 2048 bits,
        /// non-exportable). Without this, anything running as this
        /// user could pre-plant a weak or exportable key under our
        /// name and every cookie would silently be wrapped with it.
        /// A property the provider will not report is logged and
        /// tolerated (the Platform Crypto Provider is expected to
        /// report both); a reported bad value fails closed.
        /// </summary>
        private static void VerifyTpmKey(IntPtr key)
        {
            if (TryGetKeyProperty(key, LengthProperty, out int length) && length < 2048)
                throw new CryptographicException("The TPM account key is weaker than RSA-2048 and will not be used");

            if (TryGetKeyProperty(key, ExportPolicyProperty, out int exportPolicy) && exportPolicy != 0)
                throw new CryptographicException("The TPM account key is exportable and will not be used");
        }

        private static bool TryGetKeyProperty(IntPtr key, string property, out int value)
        {
            value = 0;
            byte[] buffer = new byte[4];

            int status = NCryptGetProperty(key, property, buffer, buffer.Length, out int resultSize, 0);

            if (status != 0 || resultSize != 4)
            {
                App.Logger.WriteLine("CookieVault::VerifyTpmKey",
                    $"The TPM provider did not report the key property '{property}'; continuing without that check");
                return false;
            }

            value = BitConverter.ToInt32(buffer, 0);
            return true;
        }

        // associated data binding each AES-GCM blob to this scheme, so
        // a blob cannot be transplanted into another context that
        // happens to share the TPM key
        private static readonly byte[] TpmAssociatedData = Encoding.UTF8.GetBytes("Tide.CookieVault.TPM1");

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
                    aes.Encrypt(nonce, plain, ciphertext, tag, TpmAssociatedData);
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

            // compare without adding to wrappedLength: a corrupt length
            // near Int32.MaxValue would overflow the addition and slip
            // past the check into a huge allocation
            if (wrappedLength <= 0 || wrappedLength > blob.Length - (4 + NonceSize + TagSize))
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
                    try
                    {
                        aes.Decrypt(nonce, ciphertext, tag, plain, TpmAssociatedData);
                    }
                    catch (AuthenticationTagMismatchException)
                    {
                        // blobs written before associated data was
                        // added have none; they stay readable (and are
                        // rewritten with AAD the next time the value is
                        // re-protected) instead of orphaning every
                        // existing account. A blob that fails both
                        // checks is corrupt/tampered and throws.
                        Array.Clear(plain, 0, plain.Length);
                        aes.Decrypt(nonce, ciphertext, tag, plain);
                    }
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
            const string LOG_IDENT = "CookieVault::GetEntropy";

            if (_entropy is not null)
                return _entropy;

            if (DateTime.UtcNow < _entropyRetryAfter)
                return null;

            try
            {
                _entropy = ReadEntropy() ?? CreateEntropy();
            }
            catch (Exception ex)
            {
                _entropy = null;
                App.Logger.WriteLine(LOG_IDENT, "Failed to obtain the cookie entropy");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            if (_entropy is null)
            {
                // Do not latch the failure for the rest of the process: a
                // transient Credential Manager error would otherwise
                // downgrade every cookie written this session to legacy
                // DPAPI and leave existing entropy-protected cookies
                // unreadable until restart. Back off briefly, then retry
                // on a later call.
                _entropyRetryAfter = DateTime.UtcNow.AddMinutes(1);
            }

            return _entropy;
        }

        private static byte[]? ReadEntropy()
        {
            if (!CredRead(EntropyTargetName, CredTypeGeneric, 0, out IntPtr credentialPtr))
            {
                int error = Marshal.GetLastWin32Error();

                // ERROR_NOT_FOUND is the normal first-run case and stays
                // silent; anything else means the stored entropy may well
                // exist but could not be read, which callers must not
                // mistake for "missing".
                if (error != ErrorNotFound)
                    App.Logger.WriteLine("CookieVault::ReadEntropy", $"CredRead for the cookie entropy failed with Win32 error {error}");

                return null;
            }

            try
            {
                var credential = Marshal.PtrToStructure<CREDENTIAL>(credentialPtr);

                if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize != EntropySize)
                {
                    App.Logger.WriteLine("CookieVault::ReadEntropy", $"The stored cookie entropy credential is malformed (blob size {credential.CredentialBlobSize})");
                    return null;
                }

                byte[] entropy = new byte[EntropySize];
                Marshal.Copy(credential.CredentialBlob, entropy, 0, EntropySize);

                // do not leave a second copy of the entropy in the
                // unmanaged credential buffer CredFree is about to
                // release back to the heap
                Marshal.Copy(new byte[EntropySize], 0, credential.CredentialBlob, EntropySize);
                return entropy;
            }
            finally
            {
                CredFree(credentialPtr);
            }
        }

        /// <summary>
        /// True only when Credential Manager definitively reports that the
        /// entropy credential does not exist. Any other read failure
        /// (service busy, access denied, ...) returns false: treating those
        /// as "missing" would let CreateEntropy overwrite the stored
        /// entropy and orphan every cookie protected with it.
        /// </summary>
        private static bool IsEntropyConfirmedMissing()
        {
            if (CredRead(EntropyTargetName, CredTypeGeneric, 0, out IntPtr credentialPtr))
            {
                CredFree(credentialPtr);
                return false;
            }

            return Marshal.GetLastWin32Error() == ErrorNotFound;
        }

        /// <summary>
        /// Entropy that is safe to encrypt NEW values with: unlike the
        /// decrypt path (where the cached value must be used even if the
        /// credential has since been deleted, or existing cookies become
        /// unreadable), a new value must never be encrypted with entropy
        /// that is not actually stored, or it would be orphaned on the
        /// next restart when a fresh entropy is generated. If the stored
        /// credential was deleted while this process was running, the
        /// cached value is written back; if a different value is stored,
        /// that stored value is adopted. Returns null when persistence
        /// cannot be confirmed, so callers fall back to legacy DPAPI
        /// instead of writing an orphaned DPAPI1 value.
        /// </summary>
        private static byte[]? GetEntropyForProtect()
        {
            const string LOG_IDENT = "CookieVault::GetEntropyForProtect";

            byte[]? entropy = GetEntropy();

            if (entropy is null)
                return null;

            byte[]? stored = ReadEntropy();

            if (stored is not null)
            {
                if (stored.SequenceEqual(entropy))
                    return entropy;

                App.Logger.WriteLine(LOG_IDENT, "Adopting the cookie entropy currently stored in Credential Manager for new values");
                _entropy = stored;
                return stored;
            }

            if (!IsEntropyConfirmedMissing())
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not confirm the cookie entropy is still stored; not encrypting new values with it");
                return null;
            }

            if (WriteEntropy(entropy))
            {
                App.Logger.WriteLine(LOG_IDENT, "Restored the cookie entropy credential, which had been deleted while Tide was running");
                return entropy;
            }

            App.Logger.WriteLine(LOG_IDENT, "Could not restore the deleted cookie entropy credential; not encrypting new values with it");
            return null;
        }

        private static bool WriteEntropy(byte[] entropy)
        {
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
                {
                    App.Logger.WriteLine("CookieVault::WriteEntropy", $"CredWrite for the cookie entropy failed with Win32 error {Marshal.GetLastWin32Error()}");
                    return false;
                }

                return true;
            }
            finally
            {
                // wipe the unmanaged copy of the entropy before the
                // buffer goes back to the heap
                Marshal.Copy(new byte[EntropySize], 0, blobPtr, EntropySize);
                Marshal.FreeHGlobal(blobPtr);
            }
        }

        /// <summary>
        /// Generate and store the entropy, serialized across processes with
        /// a named mutex: without it, two Tide processes starting together
        /// on a TPM-less machine could each generate their own entropy, the
        /// later CredWrite would win, and every cookie encrypted with the
        /// losing value would become permanently undecryptable. After
        /// writing, the credential is read back and the STORED value is
        /// adopted if it differs from what this process generated (another
        /// process won the race despite the mutex, e.g. via an abandoned or
        /// timed-out wait).
        /// </summary>
        private static byte[]? CreateEntropy()
        {
            const string LOG_IDENT = "CookieVault::CreateEntropy";

            using var mutex = new Mutex(false, EntropyMutexName);

            bool acquired = false;

            try
            {
                try
                {
                    acquired = mutex.WaitOne(EntropyMutexTimeout);
                }
                catch (AbandonedMutexException)
                {
                    // the previous owner died while holding it; we own it now
                    acquired = true;
                }

                if (!acquired)
                {
                    // another process is generating right now; never generate
                    // a competing value — use whatever ends up stored
                    return ReadEntropy();
                }

                // re-check under the mutex: another process may have created
                // the entropy while we were waiting for it
                byte[]? existing = ReadEntropy();

                if (existing is not null)
                    return existing;

                // ReadEntropy also returns null when Credential Manager
                // fails transiently. Generating a fresh entropy in that
                // case would overwrite the stored one and orphan every
                // cookie protected with it, so only generate when the
                // credential is confirmed absent (ERROR_NOT_FOUND).
                if (!IsEntropyConfirmedMissing())
                {
                    App.Logger.WriteLine(LOG_IDENT, "The cookie entropy could not be read but is not confirmed missing; refusing to generate a replacement");
                    return null;
                }

                byte[] entropy = new byte[EntropySize];

                using (var rng = RandomNumberGenerator.Create())
                {
                    rng.GetBytes(entropy);
                }

                if (!WriteEntropy(entropy))
                {
                    Array.Clear(entropy, 0, entropy.Length);
                    return null;
                }

                // read back what is actually stored and adopt it if another
                // process's value won; encrypting with our generated value
                // while a different one is stored would orphan the cookie
                byte[]? stored = ReadEntropy();

                if (stored is not null)
                {
                    if (!stored.SequenceEqual(entropy))
                        App.Logger.WriteLine(LOG_IDENT, "Adopted the cookie entropy already stored by another Tide process instead of the value generated here");

                    Array.Clear(entropy, 0, entropy.Length);
                    return stored;
                }

                return entropy;
            }
            finally
            {
                if (acquired)
                {
                    try
                    {
                        mutex.ReleaseMutex();
                    }
                    catch
                    {
                        // already released or abandoned; nothing to do
                    }
                }
            }
        }

        #endregion
    }
}
