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

        private static string EncryptCookie(string cookie)
        {
            return CookieVault.Protect(cookie);
        }

        private string DecryptCookie(StoredAccount account)
        {
            string cookie = CookieVault.Unprotect(account.EncryptedCookie);

            // transparent migration: if the stored value predates the
            // strongest scheme this machine supports, re-encrypt it now and
            // persist the store so the weaker value does not linger on disk
            string? migrated = CookieVault.TryMigrate(account.EncryptedCookie, cookie);

            if (migrated is not null)
            {
                account.EncryptedCookie = migrated;
                Save();
            }

            return cookie;
        }

        /// <summary>
        /// Normalise user input into a bare cookie value. Accepts a raw value, a
        /// full "name=value" pair, or a full cookie header line.
        /// </summary>
        private static string SanitizeCookie(string input)
        {
            string cookie = input.Trim();

            int marker = cookie.IndexOf(".ROBLOSECURITY=", StringComparison.OrdinalIgnoreCase);

            if (marker != -1)
                cookie = cookie[(marker + ".ROBLOSECURITY=".Length)..];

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

            using var response = await App.HttpClient.SendAsync(request);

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

                using var response = await App.HttpClient.SendAsync(request);

                if (response.IsSuccessStatusCode)
                {
                    if (response.Headers.TryGetValues("rbx-authentication-ticket", out var values) && values.FirstOrDefault() is string ticket && !String.IsNullOrEmpty(ticket))
                        return ticket;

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
        public async Task<StoredAccount> AddAccountAsync(string cookieInput)
        {
            const string LOG_IDENT = "AccountManager::AddAccountAsync";

            string cookie = SanitizeCookie(cookieInput);

            if (String.IsNullOrEmpty(cookie))
                throw new ArgumentException("Cookie is empty");

            var user = await FetchAuthenticatedUserAsync(cookie);

            EnsureLoaded();

            var account = Prop.Accounts.FirstOrDefault(x => x.UserId == user.Id);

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
            account.EncryptedCookie = EncryptCookie(cookie);

            if (Prop.ActiveUserId == 0)
                Prop.ActiveUserId = user.Id;

            Save();

            App.Logger.WriteLine(LOG_IDENT, $"Registered account with user id {user.Id}");

            return account;
        }

        public void RemoveAccount(long userId)
        {
            EnsureLoaded();

            Prop.Accounts.RemoveAll(x => x.UserId == userId);

            if (Prop.ActiveUserId == userId)
                Prop.ActiveUserId = Prop.Accounts.FirstOrDefault()?.UserId ?? 0;

            Save();

            App.Logger.WriteLine("AccountManager::RemoveAccount", $"Removed account with user id {userId}");
        }

        public void SetActiveAccount(long userId)
        {
            EnsureLoaded();

            if (Prop.Accounts.All(x => x.UserId != userId))
                return;

            Prop.ActiveUserId = userId;

            Save();
        }

        /// <summary>
        /// Launch Roblox Player signed in as the given account, by fetching an
        /// authentication ticket for it and handing the launch URI to a new Tide
        /// process (the same flow a browser launch takes). Throws on failure;
        /// callers should show a generic error, as the failure may be an expired
        /// cookie.
        /// </summary>
        public async Task LaunchAccountAsync(StoredAccount account)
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

            Process.Start(startInfo);

            App.Logger.WriteLine(LOG_IDENT, $"Launched Roblox for account with user id {account.UserId}");
        }

        #endregion
    }
}
