namespace Seastrap.Models.Persistable
{
    /// <summary>
    /// One finished game session, persisted to the activity history file so that
    /// play statistics and server rejoining work across Tide restarts. Mirrors the
    /// fields of <see cref="ActivityData"/> that matter after the session has ended.
    /// </summary>
    public class ActivityHistoryEntry
    {
        private long _placeId;
        public long PlaceId { get => _placeId; set => _placeId = Math.Max(0, value); }

        private long _universeId;
        public long UniverseId { get => _universeId; set => _universeId = Math.Max(0, value); }

        /// <summary>
        /// Roblox user id that played this session, as reported by the
        /// watcher log. 0 for sessions recorded before this field existed
        /// (or when the log did not carry it): those count as "unknown
        /// account" in per-account playtime, never guessed.
        /// </summary>
        private long _userId;
        public long UserId { get => _userId; set => _userId = Math.Max(0, value); }

        private string _jobId = string.Empty;

        public string JobId
        {
            get => _jobId;
            set => _jobId = value ?? string.Empty;
        }

        /// <summary>
        /// Only set if the server joined was a private server. A
        /// private-server access code is a join credential (anyone
        /// holding it can join that server), so it is stored
        /// CookieVault-protected like the account cookie, never in
        /// plaintext: the JSON field carries "VAULT1:" + the vault
        /// blob, and this property is the plaintext view callers use.
        /// A plaintext value read from an older history/backup file
        /// is encrypted on the way in and persisted encrypted at the
        /// next save. If protection fails the code is dropped (and
        /// logged) rather than written out in plaintext; rejoining
        /// that one session then simply has no code.
        /// </summary>
        private const string VaultPrefix = "VAULT1:";

        private string _storedAccessCode = string.Empty;
        private string? _accessCodePlaintext;
        private bool _accessCodeDecryptFailed;

        [JsonIgnore]
        public string AccessCode
        {
            get
            {
                if (_accessCodePlaintext is not null)
                    return _accessCodePlaintext;

                if (_storedAccessCode.Length == 0 || _accessCodeDecryptFailed)
                    return string.Empty;

                try
                {
                    string inner = _storedAccessCode[VaultPrefix.Length..];
                    _accessCodePlaintext = CookieVault.Unprotect(inner);

                    // opportunistically upgrade a weaker-scheme blob;
                    // Unprotect's own migration cannot persist into
                    // this entry, so do it here
                    string? migrated = CookieVault.TryMigrate(inner, _accessCodePlaintext);

                    if (migrated is not null)
                        _storedAccessCode = VaultPrefix + migrated;

                    return _accessCodePlaintext;
                }
                catch (Exception ex)
                {
                    // e.g. a backup restored on another machine, where
                    // the TPM/DPAPI-bound blob cannot be opened. Log
                    // once per entry, never the code or the blob.
                    _accessCodeDecryptFailed = true;
                    App.Logger.WriteLine("ActivityHistoryEntry::AccessCode", "A stored private-server access code could not be decrypted; that session cannot be rejoined by code");
                    App.Logger.WriteException("ActivityHistoryEntry::AccessCode", ex);
                    return string.Empty;
                }
            }
            set
            {
                string plaintext = value ?? string.Empty;
                _accessCodePlaintext = plaintext;
                _accessCodeDecryptFailed = false;

                if (plaintext.Length == 0)
                {
                    _storedAccessCode = string.Empty;
                    return;
                }

                try
                {
                    _storedAccessCode = VaultPrefix + CookieVault.Protect(plaintext);
                }
                catch (Exception ex)
                {
                    _storedAccessCode = string.Empty;
                    App.Logger.WriteLine("ActivityHistoryEntry::AccessCode", "A private-server access code could not be protected and will not be stored");
                    App.Logger.WriteException("ActivityHistoryEntry::AccessCode", ex);
                }
            }
        }

        /// <summary>The persisted form of <see cref="AccessCode"/>:
        /// "VAULT1:" + CookieVault blob, or empty. A plaintext value
        /// from an older file is routed through the plaintext setter
        /// so it is encrypted before it can be written back out.</summary>
        [JsonPropertyName("AccessCode")]
        public string StoredAccessCode
        {
            get => _storedAccessCode;
            set
            {
                string stored = value ?? string.Empty;

                if (stored.Length == 0)
                {
                    _storedAccessCode = string.Empty;
                    _accessCodePlaintext = string.Empty;
                    _accessCodeDecryptFailed = false;
                }
                else if (stored.StartsWith(VaultPrefix, StringComparison.Ordinal))
                {
                    _storedAccessCode = stored;
                    _accessCodePlaintext = null;
                    _accessCodeDecryptFailed = false;
                }
                else
                {
                    // legacy plaintext from an older history/backup
                    AccessCode = stored;
                }
            }
        }

        private ServerType _serverType = ServerType.Public;
        public ServerType ServerType
        {
            get => _serverType;
            // an undefined value from a hand-edited history file
            // must not reach the enum-name converter / rejoin logic
            set => _serverType = Enum.IsDefined(value) ? value : ServerType.Public;
        }

        public DateTime TimeJoined { get; set; }

        public DateTime TimeLeft { get; set; }

        [JsonIgnore]
        public TimeSpan Duration => TimeLeft >= TimeJoined ? TimeLeft - TimeJoined : TimeSpan.Zero;

        public static ActivityHistoryEntry FromActivityData(ActivityData activity) => new()
        {
            PlaceId = activity.PlaceId,
            UniverseId = activity.UniverseId,
            UserId = activity.UserId,
            JobId = activity.JobId,
            AccessCode = activity.AccessCode,
            ServerType = activity.ServerType,
            TimeJoined = activity.TimeJoined,
            TimeLeft = activity.TimeLeft ?? DateTime.Now
        };

        public ActivityData ToActivityData() => new()
        {
            PlaceId = PlaceId,
            UniverseId = UniverseId,
            UserId = UserId,
            JobId = JobId,
            AccessCode = AccessCode,
            ServerType = ServerType,
            TimeJoined = TimeJoined,
            TimeLeft = TimeLeft
        };
    }
}
