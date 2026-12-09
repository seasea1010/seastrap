namespace Seastrap
{
    /// <summary>
    /// Manages the Roblox accounts registered with Tide for account switching.
    ///
    /// Unlike normal launches (where the launch arguments, including the
    /// authentication ticket, are handed to Tide by the browser), launches made
    /// from Tide itself need a ticket of their own. Those are obtained from
    /// Roblox's authentication ticket endpoint using the account's stored
    /// .ROBLOSECURITY cookie, and the resulting launch URI is passed to a new
    /// Tide process, going through the exact same bootstrapper flow as a
    /// browser launch.
    ///
    /// Security rules for this class:
    /// - Cookies are only ever stored encrypted via CookieVault (TPM-bound
    ///   envelope encryption where available; see CookieVault for the schemes).
    /// - Cookies and authentication tickets must never be written to the log,
    ///   included in exception messages, or shown in the UI.
    /// </summary>
    public class AccountManager : JsonManager<AccountStore>
    {
        public override string ClassName => "Accounts";

        public override string LOG_IDENT_CLASS => ClassName;

        private void EnsureLoaded()
        {
            if (!Loaded)
                Load();
            else if (LoadFailed)
                // retry quietly: the first failure may have been a
                // transient read while another process was replacing the
                // file, and latching it would leave the user with an empty
                // account list (and mutations would risk overwriting the
                // real store with defaults)
                Load(false);

            SanitizeStore();
        }

        /// <summary>
        /// Drop entries that cannot be real accounts (nulls, non-positive
        /// ids, duplicates from a hand-edited file) and repair an active id
        /// that points at no registered account, which would otherwise
        /// make friends/launch report "no account" while accounts exist.
        /// In-memory only; the next successful Save() persists the cleanup.
        /// </summary>
        private void SanitizeStore()
        {
            var seen = new HashSet<long>();
            int removed = Prop.Accounts.RemoveAll(x => x is null || x.UserId <= 0 || !seen.Add(x.UserId));

            if (removed > 0)
                App.Logger.WriteLine("AccountManager::SanitizeStore", $"Dropped {removed} invalid or duplicate account entries");

            if (Prop.Accounts.All(x => x.UserId != Prop.ActiveUserId))
                Prop.ActiveUserId = Prop.Accounts.FirstOrDefault()?.UserId ?? 0;
        }

        /// <summary>
        /// Refuse to mutate a store that could not be read: the in-memory
        /// values are defaults, and saving them would overwrite the
        /// unreadable (but backed-up, possibly recoverable) accounts file.
        /// </summary>
        private void ThrowIfStoreUnreadable()
        {
            if (LoadFailed)
                throw new InvalidOperationException("The saved accounts could not be loaded, so the account store was not modified");
        }

        public IReadOnlyList<StoredAccount> RegisteredAccounts
        {
            get
            {
                EnsureLoaded();
                return Prop.Accounts;
            }
        }

        public StoredAccount? ActiveAccount
        {
            get
            {
                EnsureLoaded();
                return Prop.Accounts.FirstOrDefault(x => x.UserId == Prop.ActiveUserId);
            }
        }

        #region Cookie encryption

        private static string EncryptCookie(string cookie, CookieProtectionMethod method)
        {
            // strict: the stored value must match the method the user
            // chose in the add dialog, never a silent fallback
            return CookieVault.Protect(cookie, method);
        }

        private string DecryptCookie(StoredAccount account)
        {
            // CookieVault.Unprotect already performs the transparent
            // migration itself: it re-encrypts weaker values with the
            // strongest scheme this machine supports and persists the
            // upgraded value for registered accounts (TryMigrateOnRead).
            // Migrating again here would only write the store twice.
            return CookieVault.Unprotect(account.EncryptedCookie);
        }

        /// <summary>
        /// Normalise user input into a bare cookie value. Accepts a raw value, a
        /// full "name=value" pair, or a full cookie header line.
        /// </summary>
        private static string SanitizeCookie(string input)
        {
            string cookie = input.Trim().Trim('"', '\'');

            int marker = cookie.IndexOf(".ROBLOSECURITY", StringComparison.OrdinalIgnoreCase);

            if (marker != -1)
            {
                cookie = cookie[(marker + ".ROBLOSECURITY".Length)..].TrimStart();

                // accept "name=value", "name: value" and a bare value that
                // merely mentions the name in surrounding copied text
                if (cookie.StartsWith("=") || cookie.StartsWith(":"))
                    cookie = cookie[1..].TrimStart();
            }

            // cut off anything after the value (e.g. "; other-cookie=..." or a newline)
            int end = cookie.IndexOfAny(new[] { ';', '\r', '\n', ' ', '\t', '"' });

            if (end != -1)
                cookie = cookie[..end];

            return cookie.Trim();
        }

        #endregion

        #region Roblox API

        private static HttpRequestMessage CreateAuthenticatedRequest(HttpMethod method, string url, string cookie)
        {
            // TryAddWithoutValidation below bypasses header parsing, so
            // a malformed (corrupt/crafted store) cookie must be
            // refused here instead of becoming header injection
            if (!CookieVault.IsSendableCookie(cookie))
                throw new InvalidOperationException("Refusing to send a malformed account cookie");

            var request = new HttpRequestMessage(method, url);

            // the cookie must only ever go to Roblox's own endpoints, in a header
            // (never in a URL, where it would end up in logs)
            request.Headers.TryAddWithoutValidation("Cookie", $".ROBLOSECURITY={cookie}");
            request.Headers.TryAddWithoutValidation("Referer", "https://www.roblox.com/");

            return request;
        }

        /// <summary>
        /// Fetch the identity of the account that a cookie belongs to.
        /// Throws if the cookie is invalid or Roblox cannot be reached.
        /// </summary>
        public async Task<AuthenticatedUserResponse> FetchAuthenticatedUserAsync(string cookie)
        {
            using var request = CreateAuthenticatedRequest(HttpMethod.Get, "https://users.roblox.com/v1/users/authenticated", cookie);

            // no-redirect client: the cookie must never be forwarded to
            // a redirect target; a 3xx is treated as failure below
            using var response = await App.AuthenticatedHttpClient.SendAsync(request);

            if (!response.IsSuccessStatusCode)
            {
                // the error body is Roblox's own JSON error payload; it never
                // contains the cookie, so it is safe to log and surface
                string errorBody = await response.Content.ReadAsStringAsync();

                if (errorBody.Length > 300)
                    errorBody = errorBody[..300];

                App.Logger.WriteLine("AccountManager::FetchAuthenticatedUserAsync", $"Roblox returned {(int)response.StatusCode} ({response.StatusCode}): {errorBody}");

                throw new HttpRequestException($"Roblox authenticated-user request failed with status {(int)response.StatusCode}", null, response.StatusCode);
            }

            string json = await response.Content.ReadAsStringAsync();

            var user = JsonSerializer.Deserialize<AuthenticatedUserResponse>(json);

            if (user is null || user.Id == 0)
                throw new InvalidHTTPResponseException("Roblox API for authenticated user returned invalid data");

            return user;
        }

        /// <summary>
        /// Request a one-time authentication ticket for an account, used to build
        /// a launch URI. Follows Roblox's CSRF token flow. The returned ticket is
        /// a credential: never log it.
        /// </summary>
        private async Task<string> FetchAuthenticationTicketAsync(string cookie)
        {
            const string url = "https://auth.roblox.com/v1/authentication-ticket";

            string? csrfToken = null;

            // the first request is expected to fail with a 403 that hands us a
            // CSRF token, which we then retry with
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var request = CreateAuthenticatedRequest(HttpMethod.Post, url, cookie);
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

                if (csrfToken is not null)
                    request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrfToken);

                // no-redirect client (see FetchAuthenticatedUserAsync);
                // a 3xx falls through to EnsureSuccessStatusCode below
                using var response = await App.AuthenticatedHttpClient.SendAsync(request);

                if (response.IsSuccessStatusCode)
                {
                    if (response.Headers.TryGetValues("rbx-authentication-ticket", out var values) && values.FirstOrDefault() is string ticket && !String.IsNullOrEmpty(ticket))
                    {
                        // the ticket is embedded in a launch URI whose
                        // fields are '+'-separated; anything outside a
                        // plain token charset could smuggle extra launch
                        // parameters into the new process
                        if (ticket.Length > 4096
                            || ticket.Any(c => !(Char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_' || c == '.')))
                            throw new InvalidHTTPResponseException("Roblox authentication ticket had an unexpected format");

                        return ticket;
                    }

                    throw new InvalidHTTPResponseException("Roblox authentication ticket response did not contain a ticket");
                }

                if (response.StatusCode == HttpStatusCode.Forbidden
                    && csrfToken is null
                    && response.Headers.TryGetValues("x-csrf-token", out var tokens)
                    && tokens.FirstOrDefault() is string token
                    && !String.IsNullOrEmpty(token))
                {
                    csrfToken = token;
                    continue;
                }

                response.EnsureSuccessStatusCode();
            }

            throw new InvalidHTTPResponseException("Failed to obtain a Roblox authentication ticket");
        }

        #endregion

        #region Account management

        /// <summary>
        /// Validate a cookie against Roblox and register its account. If the
        /// account is already registered, its stored cookie and names are updated.
        /// Throws if the cookie is invalid. The plaintext cookie is only held in
        /// memory for the duration of this call.
        /// </summary>
        public async Task<StoredAccount> AddAccountAsync(string cookieInput, CookieProtectionMethod method)
        {
            const string LOG_IDENT = "AccountManager::AddAccountAsync";

            string cookie = SanitizeCookie(cookieInput);

            if (String.IsNullOrEmpty(cookie))
                throw new ArgumentException("Cookie is empty");

            var user = await FetchAuthenticatedUserAsync(cookie);

            EnsureLoaded();
            ThrowIfStoreUnreadable();

            // encrypt (with CookieVault's round-trip verification) before
            // touching the store, so a protection failure leaves any
            // previously stored cookie for this account intact
            string encryptedCookie = EncryptCookie(cookie, method);

            var account = Prop.Accounts.FirstOrDefault(x => x.UserId == user.Id);
            bool isNew = account is null;
            long previousActiveUserId = Prop.ActiveUserId;
            string previousUsername = account?.Username ?? string.Empty;
            string previousDisplayName = account?.DisplayName ?? string.Empty;
            string previousEncryptedCookie = account?.EncryptedCookie ?? string.Empty;
            DateTime previousCookieUpdatedAt = account?.CookieUpdatedAt ?? default;
            string previousProtectionMethod = account?.CookieProtectionMethod ?? string.Empty;

            if (account is null)
            {
                account = new StoredAccount
                {
                    UserId = user.Id,
                    DateAdded = DateTime.Now
                };

                Prop.Accounts.Add(account);
            }

            account.Username = user.Name;
            account.DisplayName = user.DisplayName;
            account.EncryptedCookie = encryptedCookie;
            account.CookieProtectionMethod = method == CookieProtectionMethod.Tpm ? "TPM" : "DPAPI";
            account.CookieUpdatedAt = DateTime.Now;

            if (Prop.Accounts.All(x => x.UserId != Prop.ActiveUserId))
                Prop.ActiveUserId = user.Id;

            Save();

            if (!LastSaveSucceeded)
            {
                // Save() already told the user; roll the in-memory store
                // back so the UI does not show an account (or a refreshed
                // cookie) that will vanish on restart
                if (isNew)
                    Prop.Accounts.Remove(account);
                else
                {
                    account.Username = previousUsername;
                    account.DisplayName = previousDisplayName;
                    account.EncryptedCookie = previousEncryptedCookie;
                    account.CookieProtectionMethod = previousProtectionMethod;
                    account.CookieUpdatedAt = previousCookieUpdatedAt;
                }

                Prop.ActiveUserId = previousActiveUserId;

                throw new IOException("The account could not be saved");
            }

            App.Logger.WriteLine(LOG_IDENT, $"Registered account with user id {user.Id}");

            return account;
        }

        /// <summary>
        /// Change how an existing account's cookie is stored: decrypt
        /// and re-encrypt with the chosen method (strictly, no silent
        /// fallback) and remember the choice so read-path migration
        /// respects it. Throws on failure, leaving the previously
        /// stored value and method untouched.
        /// </summary>
        public void ChangeCookieProtectionMethod(long userId, CookieProtectionMethod method)
        {
            EnsureLoaded();
            ThrowIfStoreUnreadable();

            var account = Prop.Accounts.FirstOrDefault(x => x.UserId == userId)
                ?? throw new InvalidOperationException("No registered account with that user id");

            string previousEncryptedCookie = account.EncryptedCookie;
            string previousProtectionMethod = account.CookieProtectionMethod;

            // re-encrypt first; a failure here changes nothing
            string reprotected = CookieVault.Reprotect(previousEncryptedCookie, method);

            account.EncryptedCookie = reprotected;
            account.CookieProtectionMethod = method == CookieProtectionMethod.Tpm ? "TPM" : "DPAPI";

            Save();

            if (!LastSaveSucceeded)
            {
                account.EncryptedCookie = previousEncryptedCookie;
                account.CookieProtectionMethod = previousProtectionMethod;
                throw new IOException("The cookie storage method change could not be saved");
            }

            App.Logger.WriteLine("AccountManager::ChangeCookieProtectionMethod",
                $"Changed cookie storage method for account with user id {userId} to {(method == CookieProtectionMethod.Tpm ? "TPM" : "DPAPI")}");
        }

        public void RemoveAccount(long userId)
        {
            EnsureLoaded();
            ThrowIfStoreUnreadable();

            var snapshot = Prop.Accounts.ToList();
            long previousActiveUserId = Prop.ActiveUserId;

            if (Prop.Accounts.RemoveAll(x => x.UserId == userId) == 0)
                return;

            if (Prop.ActiveUserId == userId)
                Prop.ActiveUserId = Prop.Accounts.FirstOrDefault()?.UserId ?? 0;

            Save();

            if (!LastSaveSucceeded)
            {
                Prop.Accounts = snapshot;
                Prop.ActiveUserId = previousActiveUserId;
                throw new IOException("The account removal could not be saved");
            }

            App.Logger.WriteLine("AccountManager::RemoveAccount", $"Removed account with user id {userId}");
        }

        public void SetActiveAccount(long userId)
        {
            EnsureLoaded();
            ThrowIfStoreUnreadable();

            if (Prop.Accounts.All(x => x.UserId != userId))
            {
                App.Logger.WriteLine("AccountManager::SetActiveAccount", $"No registered account with user id {userId}; active account unchanged");
                return;
            }

            if (Prop.ActiveUserId == userId)
                return;

            long previousActiveUserId = Prop.ActiveUserId;
            Prop.ActiveUserId = userId;

            Save();

            if (!LastSaveSucceeded)
            {
                Prop.ActiveUserId = previousActiveUserId;
                throw new IOException("The active account change could not be saved");
            }
        }

        /// <summary>
        /// Launch Roblox Player signed in as the given account, by fetching an
        /// authentication ticket for it and handing the launch URI to a new Tide
        /// process (the same flow a browser launch takes). Throws on failure;
        /// callers should show a generic error, as the failure may be an expired
        /// cookie.
        /// </summary>
        public async Task LaunchAccountAsync(StoredAccount account, string? instanceId = null)
        {
            const string LOG_IDENT = "AccountManager::LaunchAccountAsync";

            string cookie = DecryptCookie(account);

            string ticket = await FetchAuthenticationTicketAsync(cookie);

            string launchUri = $"roblox-player:1+launchmode:play+gameinfo:{ticket}+launchtime:{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";

            var startInfo = new ProcessStartInfo
            {
                FileName = Paths.Process,
                UseShellExecute = false
            };

            startInfo.ArgumentList.Add(launchUri);

            // scope the launch to one instance when asked; the id
            // is validated as a plain instance id so it can never
            // smuggle extra flags into the new process
            if (!String.IsNullOrEmpty(instanceId) && InstanceManager.IsUsableInstanceId(instanceId))
            {
                startInfo.ArgumentList.Add("-instance");
                startInfo.ArgumentList.Add(instanceId);
            }

            using var launchedProcess = Process.Start(startInfo);

            if (launchedProcess is null)
                throw new InvalidOperationException("Failed to start a new Tide process for the account launch");

            App.Logger.WriteLine(LOG_IDENT, $"Launched Roblox for account with user id {account.UserId}");
        }

        #endregion
    }
}
