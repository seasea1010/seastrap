namespace Seastrap.Models.Persistable
{
    /// <summary>
    /// A Roblox account registered with Tide for account switching.
    /// The login cookie is only ever stored encrypted (see CookieVault),
    /// never in plaintext.
    /// </summary>
    public class StoredAccount
    {
        public long UserId { get; set; }

        private string _username = string.Empty;

        // JSON nulls (hand-edited/corrupt store) must not turn into null
        // reference crashes in the UI; coalesce them to empty
        public string Username
        {
            get => _username;
            set => _username = value ?? string.Empty;
        }

        private string _displayName = string.Empty;

        public string DisplayName
        {
            get => _displayName;
            set => _displayName = value ?? string.Empty;
        }

        /// <summary>
        /// The account's .ROBLOSECURITY cookie, encrypted by CookieVault
        /// (TPM-bound envelope encryption where available, with DPAPI-based
        /// fallbacks; see CookieVault for the scheme prefixes) and
        /// base64-encoded. Never log or display this value, and never log or
        /// display the decrypted cookie either.
        /// </summary>
        private string _encryptedCookie = string.Empty;

        public string EncryptedCookie
        {
            get => _encryptedCookie;
            set => _encryptedCookie = value ?? string.Empty;
        }

        public DateTime DateAdded { get; set; }

        /// <summary>
        /// When the stored cookie was last (re)added to Tide. Roblox does
        /// not publish a cookie expiry, so this is only the basis for the
        /// "saved N days ago" estimate on the accounts page. MinValue for
        /// accounts saved before this field existed; callers fall back to
        /// <see cref="DateAdded"/> then.
        /// </summary>
        public DateTime CookieUpdatedAt { get; set; }

        /// <summary>
        /// The cookie storage method the user explicitly chose for this
        /// account: "TPM", "DPAPI", or empty for accounts added before
        /// the choice existed (those keep the automatic strongest-
        /// available behaviour, including opportunistic upgrade on
        /// read). A chosen method is respected by CookieVault's
        /// read-path migration, so e.g. a DPAPI account on a TPM
        /// machine is not silently moved back to TPM.
        /// </summary>
        private string _cookieProtectionMethod = string.Empty;

        public string CookieProtectionMethod
        {
            get => _cookieProtectionMethod;
            set => _cookieProtectionMethod = value ?? string.Empty;
        }

        /// <summary>Parsed <see cref="CookieProtectionMethod"/>, or null for automatic.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public Seastrap.CookieProtectionMethod? ChosenProtectionMethod => _cookieProtectionMethod switch
        {
            "TPM" => Seastrap.CookieProtectionMethod.Tpm,
            "DPAPI" => Seastrap.CookieProtectionMethod.Dpapi,
            _ => null
        };
    }

    public class AccountStore
    {
        private List<StoredAccount> _accounts = new();

        public List<StoredAccount> Accounts
        {
            get => _accounts;
            set => _accounts = value is null
                ? new List<StoredAccount>()
                : value.Where(x => x is not null).ToList();
        }

        /// <summary>
        /// User id of the account marked as active, or 0 if none is.
        /// </summary>
        public long ActiveUserId { get; set; } = 0;
    }
}
