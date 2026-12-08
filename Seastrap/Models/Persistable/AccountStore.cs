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
    }

    public class AccountStore
    {
        private List<StoredAccount> _accounts = new();

        public List<StoredAccount> Accounts
        {
            get => _accounts;
            set => _accounts = value ?? new List<StoredAccount>();
        }

        /// <summary>
        /// User id of the account marked as active, or 0 if none is.
        /// </summary>
        public long ActiveUserId { get; set; } = 0;
    }
}
