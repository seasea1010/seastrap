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

        public string Username { get; set; } = string.Empty;

        public string DisplayName { get; set; } = string.Empty;

        /// <summary>
        /// The account's .ROBLOSECURITY cookie, encrypted by CookieVault
        /// (TPM-bound envelope encryption where available, with DPAPI-based
        /// fallbacks; see CookieVault for the scheme prefixes) and
        /// base64-encoded. Never log or display this value, and never log or
        /// display the decrypted cookie either.
        /// </summary>
        public string EncryptedCookie { get; set; } = string.Empty;

        public DateTime DateAdded { get; set; }
    }

    public class AccountStore
    {
        public List<StoredAccount> Accounts { get; set; } = new();

        /// <summary>
        /// User id of the account marked as active, or 0 if none is.
        /// </summary>
        public long ActiveUserId { get; set; } = 0;
    }
}
