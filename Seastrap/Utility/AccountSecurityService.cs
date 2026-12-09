namespace Seastrap.Utility
{
    /// <summary>Tri-state for a security fact Roblox may or may not expose.</summary>
    public enum AccountFactState
    {
        Unknown,
        Yes,
        No
    }

    public sealed class AccountSecurityStatus
    {
        public AccountFactState TwoStepEnabled { get; set; } = AccountFactState.Unknown;
        /// <summary>Enabled 2-step methods as Roblox names them (e.g.
        /// "Authenticator", "Email"). Method names only, never codes.</summary>
        public List<string> TwoStepMethods { get; } = new();
        public AccountFactState EmailSet { get; set; } = AccountFactState.Unknown;
        public AccountFactState EmailVerified { get; set; } = AccountFactState.Unknown;
        public AccountFactState PhoneSet { get; set; } = AccountFactState.Unknown;
        public AccountFactState PhoneVerified { get; set; } = AccountFactState.Unknown;
        /// <summary>True when at least one endpoint answered, so the UI can
        /// tell "all unknown because offline" from real answers.</summary>
        public bool AnyAnswer { get; set; }
    }

    public sealed class RobloxSessionInfo
    {
        /// <summary>Composed from whitelisted display fields only. Session
        /// ids/tokens from the response are never kept, shown or logged.</summary>
        public string Description { get; set; } = string.Empty;
        public bool IsCurrent { get; set; }
    }

    public sealed class FriendRequestInfo
    {
        public long SenderId { get; set; }
        public string Username { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public DateTimeOffset? SentAt { get; set; }
        public string SenderDisplayName => !String.IsNullOrEmpty(DisplayName) ? DisplayName : Username;
    }

    public sealed class BlockedUserInfo
    {
        public long UserId { get; set; }
        public string Username { get; set; } = string.Empty;
    }

    /// <summary>
    /// Account-security and social endpoints for the saved accounts
    /// (security status, sessions, cookie health, friend requests, block
    /// list, avatar outfit apply).
    ///
    /// Security rules, same as AccountManager/FriendsService:
    /// - the cookie is decrypted in memory only, sent only to https
    ///   *.roblox.com endpoints in a header (never a URL), through the
    ///   no-redirect App.AuthenticatedHttpClient, and never logged;
    /// - response bodies are never logged (they can contain email/phone);
    ///   only status codes and section names reach the log;
    /// - email addresses and phone numbers are reduced to set/verified
    ///   booleans immediately and never stored or displayed;
    /// - mutating calls follow Roblox's CSRF flow (403 + x-csrf-token,
    ///   retry once), exactly like the authentication-ticket request.
    ///
    /// These are Roblox's website APIs, not a stable public contract:
    /// every section fails independently to "unknown" instead of guessing.
    /// </summary>
    internal static class AccountSecurityService
    {
        private const string LOG_IDENT = "AccountSecurityService";
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
        private const int MaxResponseBytes = 2 * 1024 * 1024;

        // ---- item 21: security status ------------------------------------

        public static async Task<AccountSecurityStatus> GetSecurityStatusAsync(StoredAccount account)
        {
            var status = new AccountSecurityStatus();
            string cookie = CookieVault.Unprotect(account.EncryptedCookie);

            var twoStepTask = TryGetJsonAsync("two-step configuration",
                $"https://twostepverification.roblox.com/v1/users/{account.UserId}/configuration", cookie);
            var emailTask = TryGetJsonAsync("email", "https://accountinformation.roblox.com/v1/email", cookie);
            var phoneTask = TryGetJsonAsync("phone", "https://accountinformation.roblox.com/v1/phone", cookie);

            JsonElement? twoStep = await twoStepTask;
            if (twoStep is JsonElement twoStepRoot && twoStepRoot.ValueKind == JsonValueKind.Object
                && (GetArray(twoStepRoot, "methods") is not null
                    || GetString(twoStepRoot, "primaryMediaType") is not null))
            {
                // only claim Yes/No when the shape actually carries
                // the fact; an unrecognized 200 is "unknown", not "off"
                status.AnyAnswer = true;
                bool anyEnabled = false;

                foreach (JsonElement method in GetArray(twoStepRoot, "methods") ?? Enumerable.Empty<JsonElement>())
                {
                    if (GetBool(method, "enabled") == true)
                    {
                        anyEnabled = true;
                        string mediaType = SanitizeDisplay(GetString(method, "mediaType"), 40);
                        if (mediaType.Length > 0 && status.TwoStepMethods.Count < 8
                            && !status.TwoStepMethods.Contains(mediaType))
                            status.TwoStepMethods.Add(mediaType);
                    }
                }

                // some shapes only carry the primary method
                string? primary = GetString(twoStepRoot, "primaryMediaType");
                if (!anyEnabled && !String.IsNullOrEmpty(primary)
                    && !String.Equals(primary, "None", StringComparison.OrdinalIgnoreCase))
                {
                    anyEnabled = true;
                    string cleanPrimary = SanitizeDisplay(primary, 40);
                    if (cleanPrimary.Length > 0)
                        status.TwoStepMethods.Add(cleanPrimary);
                }

                status.TwoStepEnabled = anyEnabled ? AccountFactState.Yes : AccountFactState.No;
            }

            JsonElement? email = await emailTask;
            if (email is JsonElement emailRoot && emailRoot.ValueKind == JsonValueKind.Object
                && (emailRoot.TryGetProperty("emailAddress", out _) || emailRoot.TryGetProperty("email", out _)))
            {
                status.AnyAnswer = true;
                // the address itself is deliberately not read into any
                // field that outlives this method
                string? address = GetString(emailRoot, "emailAddress") ?? GetString(emailRoot, "email");
                status.EmailSet = String.IsNullOrEmpty(address) ? AccountFactState.No : AccountFactState.Yes;
                bool? verified = GetBool(emailRoot, "verified") ?? GetBool(emailRoot, "isVerified");
                status.EmailVerified = verified is null
                    ? AccountFactState.Unknown
                    : verified.Value ? AccountFactState.Yes : AccountFactState.No;
            }

            JsonElement? phone = await phoneTask;
            if (phone is JsonElement phoneRoot && phoneRoot.ValueKind == JsonValueKind.Object
                && phoneRoot.TryGetProperty("phone", out _))
            {
                status.AnyAnswer = true;
                string? number = GetString(phoneRoot, "phone");
                status.PhoneSet = String.IsNullOrEmpty(number) ? AccountFactState.No : AccountFactState.Yes;
                bool? verified = GetBool(phoneRoot, "isVerified") ?? GetBool(phoneRoot, "verified");
                status.PhoneVerified = verified is null
                    ? AccountFactState.Unknown
                    : verified.Value ? AccountFactState.Yes : AccountFactState.No;
            }

            return status;
        }

        // ---- item 22: sessions --------------------------------------------

        /// <summary>
        /// Sessions Roblox reports for the account. Read-only: Roblox does
        /// not expose a documented per-session revoke call Tide can use, so
        /// revoking stays in Roblox's own security settings (the UI links
        /// there and says so) instead of guessing at a destructive endpoint.
        /// Returns null when the list could not be loaded.
        /// </summary>
        public static async Task<List<RobloxSessionInfo>?> GetSessionsAsync(StoredAccount account)
        {
            string cookie = CookieVault.Unprotect(account.EncryptedCookie);
            JsonElement? root = await TryGetJsonAsync("sessions",
                "https://apis.roblox.com/token-metadata-service/v1/sessions", cookie);

            if (root is null)
                return null;

            IEnumerable<JsonElement>? entries = root.Value.ValueKind == JsonValueKind.Array
                ? root.Value.EnumerateArray().Select(x => x.Clone()).ToList()
                : GetArray(root.Value, "sessions");

            if (entries is null)
                return null;

            var sessions = new List<RobloxSessionInfo>();

            foreach (JsonElement entry in entries)
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;

                // whitelist of display fields; anything token-like in the
                // payload is ignored by construction
                var parts = new List<string>();
                foreach (string field in new[] { "deviceType", "deviceName", "platform", "os", "browser", "location", "city", "region", "country" })
                {
                    string value = SanitizeDisplay(GetString(entry, field), 80);
                    if (value.Length > 0 && !parts.Contains(value))
                        parts.Add(value);
                }

                DateTimeOffset? lastActive = GetDate(entry, "lastActive")
                    ?? GetDate(entry, "lastAccessed")
                    ?? GetDate(entry, "lastActiveAt")
                    ?? GetDate(entry, "updatedAt")
                    ?? GetDate(entry, "createdAt")
                    ?? GetDate(entry, "created");

                if (lastActive is not null)
                    parts.Add(lastActive.Value.ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture));

                bool isCurrent = GetBool(entry, "isCurrent") ?? GetBool(entry, "current") ?? GetBool(entry, "isCurrentSession") ?? false;

                sessions.Add(new RobloxSessionInfo
                {
                    Description = parts.Count > 0 ? String.Join(" · ", parts) : string.Empty,
                    IsCurrent = isCurrent
                });

                if (sessions.Count >= 100)
                    break;
            }

            return sessions;
        }

        // ---- item 23: cookie health ----------------------------------------

        /// <summary>True when Roblox still accepts the saved cookie right
        /// now, false when it rejects it, null when the check itself could
        /// not run (offline, rate limited, decrypt failure).</summary>
        public static async Task<bool?> CheckCookieValidAsync(StoredAccount account)
        {
            try
            {
                string cookie = CookieVault.Unprotect(account.EncryptedCookie);
                var (status, _) = await SendAuthenticatedAsync(HttpMethod.Get,
                    "https://users.roblox.com/v1/users/authenticated", cookie, null);
                return status switch
                {
                    HttpStatusCode.OK => true,
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => false,
                    _ => null
                };
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Cookie health check could not run for user id {account.UserId}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        // ---- item 28: friend requests --------------------------------------

        /// <summary>Incoming friend requests for the account (first page,
        /// up to 100). Null when the load failed.</summary>
        public static async Task<List<FriendRequestInfo>?> GetFriendRequestsAsync(StoredAccount account)
        {
            string cookie = CookieVault.Unprotect(account.EncryptedCookie);
            JsonElement? root = await TryGetJsonAsync("friend requests",
                "https://friends.roblox.com/v1/my/friends/requests?limit=100", cookie);

            if (root is null)
                return null;

            var requests = new List<FriendRequestInfo>();
            var seen = new HashSet<long>();

            foreach (JsonElement entry in GetArray(root.Value, "data") ?? Enumerable.Empty<JsonElement>())
            {
                long senderId = GetLong(entry, "id") ?? 0;
                DateTimeOffset? sentAt = null;

                if (entry.ValueKind == JsonValueKind.Object
                    && entry.TryGetProperty("friendRequest", out JsonElement friendRequest)
                    && friendRequest.ValueKind == JsonValueKind.Object)
                {
                    if (senderId <= 0)
                        senderId = GetLong(friendRequest, "senderId") ?? 0;
                    sentAt = GetDate(friendRequest, "sentAt");
                }

                if (senderId <= 0 || !seen.Add(senderId))
                    continue;

                requests.Add(new FriendRequestInfo
                {
                    SenderId = senderId,
                    Username = SanitizeDisplay(GetString(entry, "name"), 50),
                    DisplayName = SanitizeDisplay(GetString(entry, "displayName"), 50),
                    SentAt = sentAt
                });

                if (requests.Count >= 100)
                    break;
            }

            return requests;
        }

        public static Task AcceptFriendRequestAsync(StoredAccount account, long senderId)
            => PostAuthenticatedOrThrowAsync(account,
                $"https://friends.roblox.com/v1/users/{senderId}/accept-friend-request");

        public static Task DeclineFriendRequestAsync(StoredAccount account, long senderId)
            => PostAuthenticatedOrThrowAsync(account,
                $"https://friends.roblox.com/v1/users/{senderId}/decline-friend-request");

        // ---- item 29: block list -------------------------------------------

        /// <summary>
        /// Blocked users as Roblox's settings payload reports them. There is
        /// no documented list endpoint; when this payload shape disappears
        /// the load fails honestly (null) instead of showing an empty list
        /// that would read as "nobody is blocked".
        /// </summary>
        public static async Task<List<BlockedUserInfo>?> GetBlockedUsersAsync(StoredAccount account)
        {
            string cookie = CookieVault.Unprotect(account.EncryptedCookie);
            JsonElement? root = await TryGetJsonAsync("blocked users",
                "https://www.roblox.com/my/settings/json", cookie);

            if (root is null || root.Value.ValueKind != JsonValueKind.Object
                || !root.Value.TryGetProperty("BlockedUsersModel", out JsonElement model)
                || model.ValueKind != JsonValueKind.Object)
                return null;

            var blocked = new List<BlockedUserInfo>();
            var seen = new HashSet<long>();

            foreach (JsonElement entry in GetArray(model, "BlockedUsers") ?? Enumerable.Empty<JsonElement>())
            {
                long id = GetLong(entry, "uid") ?? GetLong(entry, "id") ?? GetLong(entry, "userId") ?? 0;
                if (id <= 0 || !seen.Add(id))
                    continue;
                blocked.Add(new BlockedUserInfo
                {
                    UserId = id,
                    Username = SanitizeDisplay(GetString(entry, "Name") ?? GetString(entry, "name"), 50)
                });

                if (blocked.Count >= 1000)
                    break;
            }

            foreach (JsonElement entry in GetArray(model, "BlockedUserIds") ?? Enumerable.Empty<JsonElement>())
            {
                if (entry.ValueKind == JsonValueKind.Number && entry.TryGetInt64(out long id)
                    && id > 0 && seen.Add(id))
                    blocked.Add(new BlockedUserInfo { UserId = id });

                if (blocked.Count >= 1000)
                    break;
            }

            return blocked;
        }

        public static Task BlockUserAsync(StoredAccount account, long targetUserId)
            => PostAuthenticatedOrThrowAsync(account,
                $"https://apis.roblox.com/user-blocking-api/v1/users/{targetUserId}/block-user");

        public static Task UnblockUserAsync(StoredAccount account, long targetUserId)
            => PostAuthenticatedOrThrowAsync(account,
                $"https://apis.roblox.com/user-blocking-api/v1/users/{targetUserId}/unblock-user");

        /// <summary>Resolve an exact username to a user id via the public
        /// users endpoint (no cookie sent). Null when not found.</summary>
        public static async Task<(long UserId, string Username)?> ResolveUsernameAsync(string username)
        {
            username = username.Trim();
            if (String.IsNullOrEmpty(username) || username.Length > 50)
                return null;

            using var timeout = new CancellationTokenSource(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://users.roblox.com/v1/usernames/users");
            request.Headers.TryAddWithoutValidation("Referer", "https://www.roblox.com/");
            request.Content = new StringContent(
                JsonSerializer.Serialize(new { usernames = new[] { username }, excludeBannedUsers = false }),
                Encoding.UTF8, "application/json");

            using var response = await App.HttpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();

            string json = await ReadBoundedAsync(response, timeout.Token);
            using var document = JsonDocument.Parse(json);

            foreach (JsonElement entry in GetArray(document.RootElement, "data") ?? Enumerable.Empty<JsonElement>())
            {
                long id = GetLong(entry, "id") ?? 0;
                string name = GetString(entry, "name") ?? string.Empty;
                if (id > 0 && String.Equals(name, username, StringComparison.OrdinalIgnoreCase))
                    return (id, name);
            }

            return null;
        }

        // ---- item 27: outfit presets ----------------------------------------

        /// <summary>Snapshot the account's currently worn outfit. Uses the
        /// public avatar endpoint: no cookie needed for reading.</summary>
        public static async Task<OutfitPreset> CaptureCurrentOutfitAsync(StoredAccount account, string name)
        {
            using var timeout = new CancellationTokenSource(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://avatar.roblox.com/v1/users/{account.UserId}/avatar");
            request.Headers.TryAddWithoutValidation("Referer", "https://www.roblox.com/");

            using var response = await App.HttpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();

            string json = await ReadBoundedAsync(response, timeout.Token);
            if (json.Length > MaxResponseBytes)
                throw new InvalidHTTPResponseException("Roblox avatar response was larger than expected");

            using var document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;

            var preset = new OutfitPreset
            {
                Id = Guid.NewGuid().ToString("N"),
                UserId = account.UserId,
                Name = name,
                SavedAt = DateTime.Now
            };

            // playerAvatarType is "R6"/"R15" here, numeric on the write side
            string? typeName = GetString(root, "playerAvatarType");
            preset.PlayerAvatarType = typeName switch
            {
                "R6" => 1,
                "R15" => 3,
                _ => (int)(GetLong(root, "playerAvatarType") ?? 0)
            };

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("bodyColors", out JsonElement bodyColors)
                && bodyColors.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty color in bodyColors.EnumerateObject())
                {
                    if (preset.BodyColorIds.Count < 16 && color.Name.Length <= 40
                        && color.Value.ValueKind == JsonValueKind.Number && color.Value.TryGetInt64(out long colorId))
                        preset.BodyColorIds[color.Name] = colorId;
                }
            }

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("scales", out JsonElement scales)
                && scales.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty scale in scales.EnumerateObject())
                {
                    if (preset.Scales.Count < 16 && scale.Name.Length <= 40
                        && scale.Value.ValueKind == JsonValueKind.Number && scale.Value.TryGetDouble(out double value)
                        && !Double.IsNaN(value) && !Double.IsInfinity(value) && value is >= 0 and <= 10)
                        preset.Scales[scale.Name] = value;
                }
            }

            foreach (JsonElement asset in GetArray(root, "assets") ?? Enumerable.Empty<JsonElement>())
            {
                long id = GetLong(asset, "id") ?? 0;
                if (id <= 0)
                    continue;

                string metaJson = string.Empty;
                if (asset.ValueKind == JsonValueKind.Object
                    && asset.TryGetProperty("meta", out JsonElement meta)
                    && meta.ValueKind == JsonValueKind.Object)
                {
                    // meta is stored and sent back verbatim later;
                    // cap it so a crafted payload cannot bloat the
                    // preset store or the apply request
                    string rawMeta = meta.GetRawText();
                    if (rawMeta.Length <= 4096)
                        metaJson = rawMeta;
                }

                preset.Assets.Add(new OutfitPresetAsset
                {
                    Id = id,
                    Name = SanitizeDisplay(GetString(asset, "name"), 100),
                    MetaJson = metaJson
                });

                if (preset.Assets.Count >= 64)
                    break;
            }

            return preset;
        }

        /// <summary>
        /// Apply a preset to the account: avatar type, body colours and
        /// scales first, then the worn asset set (v2 endpoint, meta kept).
        /// Returns the asset ids Roblox reported as invalid (e.g. no longer
        /// owned); throws when a step is rejected outright. Steps before a
        /// failure stay applied, which the caller reports honestly.
        /// </summary>
        public static async Task<List<long>> ApplyOutfitPresetAsync(StoredAccount account, OutfitPreset preset)
        {
            // validate everything before the first mutating call: a
            // preset loaded from disk can carry null collections, and
            // discovering that halfway left the avatar half-applied
            if (preset is null)
                throw new ArgumentNullException(nameof(preset));

            preset.BodyColorIds ??= new Dictionary<string, long>();
            preset.Scales ??= new Dictionary<string, double>();
            preset.Assets ??= new List<OutfitPresetAsset>();

            if (preset.BodyColorIds.Count > 16 || preset.Scales.Count > 16
                || preset.BodyColorIds.Keys.Any(k => String.IsNullOrEmpty(k) || k.Length > 40)
                || preset.Scales.Any(x => String.IsNullOrEmpty(x.Key) || x.Key.Length > 40
                    || Double.IsNaN(x.Value) || Double.IsInfinity(x.Value) || x.Value is < 0 or > 10))
                throw new InvalidOperationException("The outfit preset contains invalid body colour or scale data.");

            if (preset.PlayerAvatarType is 1 or 3)
            {
                await PostAuthenticatedOrThrowAsync(account,
                    "https://avatar.roblox.com/v1/avatar/set-player-avatar-type",
                    JsonSerializer.Serialize(new { playerAvatarType = preset.PlayerAvatarType }));
            }

            if (preset.BodyColorIds.Count > 0)
            {
                await PostAuthenticatedOrThrowAsync(account,
                    "https://avatar.roblox.com/v1/avatar/set-body-colors",
                    JsonSerializer.Serialize(preset.BodyColorIds));
            }

            if (preset.Scales.Count > 0)
            {
                await PostAuthenticatedOrThrowAsync(account,
                    "https://avatar.roblox.com/v1/avatar/set-scales",
                    JsonSerializer.Serialize(preset.Scales));
            }

            // build the asset list by hand so each stored meta object goes
            // back verbatim instead of round-tripping through a model that
            // would drop fields Roblox adds later
            var body = new StringBuilder("{\"assets\":[");
            // a preset loaded from disk is not trusted to respect
            // the capture-side caps; re-apply them here, and only
            // send meta that is a bounded JSON object (it is
            // embedded verbatim, so anything else could break out
            // of the asset entry)
            var assets = preset.Assets.Where(a => a is not null && a.Id > 0).Take(64).ToList();
            for (int i = 0; i < assets.Count; i++)
            {
                if (i > 0)
                    body.Append(',');
                body.Append("{\"id\":").Append(assets[i].Id);
                if (!String.IsNullOrWhiteSpace(assets[i].MetaJson)
                    && assets[i].MetaJson.Length <= 4096
                    && IsJsonObject(assets[i].MetaJson))
                    body.Append(",\"meta\":").Append(assets[i].MetaJson);
                body.Append('}');
            }
            body.Append("]}");

            string cookie = CookieVault.Unprotect(account.EncryptedCookie);
            var (status, responseJson) = await SendAuthenticatedAsync(HttpMethod.Post,
                "https://avatar.roblox.com/v2/avatar/set-wearing-assets", cookie, body.ToString());

            if ((int)status < 200 || (int)status >= 300)
                throw new HttpRequestException($"Roblox set-wearing-assets failed with status {(int)status}", null, status);

            var invalid = new List<long>();
            if (!String.IsNullOrEmpty(responseJson))
            {
                try
                {
                    using var document = JsonDocument.Parse(responseJson);
                    foreach (JsonElement entry in GetArray(document.RootElement, "invalidAssetIds") ?? Enumerable.Empty<JsonElement>())
                    {
                        if (entry.ValueKind == JsonValueKind.Number && entry.TryGetInt64(out long id))
                            invalid.Add(id);
                    }
                    foreach (JsonElement entry in GetArray(document.RootElement, "invalidAssets") ?? Enumerable.Empty<JsonElement>())
                    {
                        long id = GetLong(entry, "id") ?? 0;
                        if (id > 0 && !invalid.Contains(id))
                            invalid.Add(id);
                    }
                }
                catch (JsonException)
                {
                    // applied, but the invalid-asset report was unreadable
                }
            }

            return invalid;
        }

        // ---- item 30: account age -------------------------------------------

        /// <summary>Account creation date from the public profile endpoint
        /// (no cookie). Null when it could not be loaded.</summary>
        public static async Task<DateTimeOffset?> GetAccountCreatedAsync(long userId)
        {
            try
            {
                using var timeout = new CancellationTokenSource(RequestTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    $"https://users.roblox.com/v1/users/{userId}");
                request.Headers.TryAddWithoutValidation("Referer", "https://www.roblox.com/");

                using var response = await App.HttpClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode)
                    return null;

                string json = await ReadBoundedAsync(response, timeout.Token);
                using var document = JsonDocument.Parse(json);
                return GetDate(document.RootElement, "created");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to load account creation date for user id {userId}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }


        private static bool IsJsonObject(string text)
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                return document.RootElement.ValueKind == JsonValueKind.Object;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        /// <summary>Read a response body with a hard cap on bytes
        /// actually read; buffering the whole body first would let a
        /// huge response exhaust memory before any check runs.</summary>
        private static async Task<string> ReadBoundedAsync(
            HttpResponseMessage response, CancellationToken cancellationToken)
        {
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var memory = new MemoryStream();
            byte[] buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (memory.Length + read > MaxResponseBytes)
                    throw new InvalidHTTPResponseException("Roblox response was larger than expected");
                memory.Write(buffer, 0, read);
            }
            return Encoding.UTF8.GetString(memory.ToArray());
        }

        /// <summary>Display-safe text from a Roblox payload:
        /// length-capped, control and bidi/zero-width characters
        /// removed so a crafted name cannot fake extra lines or
        /// impersonate another entry.</summary>
        private static string SanitizeDisplay(string? value, int maxLength)
        {
            if (String.IsNullOrWhiteSpace(value))
                return string.Empty;
            var chars = value.Trim()
                .Where(c => !Char.IsControl(c)
                    && c is not ('\u200B' or '\u200E' or '\u200F' or '\u2060' or '\uFEFF')
                    && !(c is >= '\u202A' and <= '\u202E')
                    && !(c is >= '\u2066' and <= '\u2069'))
                .Take(maxLength).ToArray();
            return new string(chars);
        }

        // ---- HTTP plumbing ---------------------------------------------------

        private static async Task PostAuthenticatedOrThrowAsync(StoredAccount account, string url, string? jsonBody = null)
        {
            string cookie = CookieVault.Unprotect(account.EncryptedCookie);
            var (status, _) = await SendAuthenticatedAsync(HttpMethod.Post, url, cookie, jsonBody ?? "{}");

            if ((int)status < 200 || (int)status >= 300)
                throw new HttpRequestException($"Roblox request failed with status {(int)status}", null, status);
        }

        private static async Task<JsonElement?> TryGetJsonAsync(string section, string url, string cookie)
        {
            try
            {
                var (status, json) = await SendAuthenticatedAsync(HttpMethod.Get, url, cookie, null);

                if (status != HttpStatusCode.OK || String.IsNullOrEmpty(json))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Section '{section}' returned {(int)status}");
                    return null;
                }

                using var document = JsonDocument.Parse(json);
                return document.RootElement.Clone();
            }
            catch (Exception ex)
            {
                // section name only: the URL carries a user id at most, and
                // the body (never read into the log) may carry email/phone
                App.Logger.WriteLine(LOG_IDENT, $"Section '{section}' failed to load");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        /// <summary>
        /// One authenticated request with Roblox's CSRF retry for writes.
        /// Returns the status and body; the body is for parsing only and
        /// must never be logged by callers.
        /// </summary>
        private static async Task<(HttpStatusCode Status, string? Json)> SendAuthenticatedAsync(
            HttpMethod method, string url, string cookie, string? jsonBody)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || !(uri.Host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.Equals("roblox.com", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Refusing to send the account cookie to a non-Roblox host");

            // the cookie goes into a header verbatim; a value with
            // whitespace/control characters (corrupt or crafted
            // account store) must never become header injection
            if (String.IsNullOrEmpty(cookie) || cookie.Length > 8192
                || cookie.Any(c => Char.IsControl(c) || Char.IsWhiteSpace(c) || c == ';'))
                throw new InvalidOperationException("Refusing to send a malformed account cookie");

            string? csrfToken = null;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var timeout = new CancellationTokenSource(RequestTimeout);
                using var request = new HttpRequestMessage(method, url);

                // header only, never the URL (URLs end up in logs)
                request.Headers.TryAddWithoutValidation("Cookie", $".ROBLOSECURITY={cookie}");
                request.Headers.TryAddWithoutValidation("Referer", "https://www.roblox.com/");

                if (csrfToken is not null)
                    request.Headers.TryAddWithoutValidation("X-CSRF-TOKEN", csrfToken);

                if (jsonBody is not null)
                    request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

                // no-redirect client: the cookie must never be forwarded to
                // a redirect target; a 3xx surfaces as its status code
                using var response = await App.AuthenticatedHttpClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

                if (response.StatusCode == HttpStatusCode.Forbidden
                    && csrfToken is null
                    && method != HttpMethod.Get
                    && response.Headers.TryGetValues("x-csrf-token", out var tokens)
                    && tokens.FirstOrDefault() is string token
                    && !String.IsNullOrEmpty(token) && token.Length <= 512
                    && !token.Any(c => Char.IsControl(c) || Char.IsWhiteSpace(c)))
                {
                    csrfToken = token;
                    continue;
                }

                string? json = null;
                if (response.Content.Headers.ContentLength is not long length || length <= MaxResponseBytes)
                {
                    using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                    using var memory = new MemoryStream();
                    byte[] buffer = new byte[81920];
                    int read;
                    bool tooLarge = false;

                    while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                    {
                        if (memory.Length + read > MaxResponseBytes)
                        {
                            tooLarge = true;
                            break;
                        }
                        memory.Write(buffer, 0, read);
                    }

                    if (!tooLarge && memory.Length > 0)
                        json = Encoding.UTF8.GetString(memory.ToArray());
                }

                return (response.StatusCode, json);
            }

            return (HttpStatusCode.Forbidden, null);
        }

        // ---- JSON helpers (same defensive shape as RobloxProfileService) ----

        private static IEnumerable<JsonElement>? GetArray(JsonElement root, string property)
        {
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(property, out JsonElement value)
                && value.ValueKind == JsonValueKind.Array)
                return value.EnumerateArray().Select(x => x.Clone()).ToList();

            return null;
        }

        private static string? GetString(JsonElement root, string property)
        {
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(property, out JsonElement value)
                && value.ValueKind == JsonValueKind.String)
                return value.GetString();

            return null;
        }

        private static long? GetLong(JsonElement root, string property)
        {
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(property, out JsonElement value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt64(out long result))
                return result;

            return null;
        }

        private static bool? GetBool(JsonElement root, string property)
        {
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out JsonElement value))
            {
                if (value.ValueKind == JsonValueKind.True)
                    return true;
                if (value.ValueKind == JsonValueKind.False)
                    return false;
            }

            return null;
        }

        private static DateTimeOffset? GetDate(JsonElement root, string property)
        {
            string? text = GetString(root, property);

            if (!String.IsNullOrEmpty(text)
                && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset result))
                return result;

            // some session payloads use unix milliseconds
            long? millis = GetLong(root, property);
            if (millis is > 0)
            {
                try { return DateTimeOffset.FromUnixTimeMilliseconds(millis.Value); }
                catch (ArgumentOutOfRangeException) { return null; }
            }

            return null;
        }
    }
}
