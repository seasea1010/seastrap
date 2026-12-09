using System.Security.Cryptography;

namespace Seastrap.Utility
{
    /// <summary>
    /// Shows which GitHub account the stored API key belongs to, next to
    /// the key field in the Manager's classic section.
    ///
    /// The account is fetched with GET /user through GithubApi (the only
    /// route to api.github.com, and the only place the token is sent).
    /// The avatar is downloaded separately, without any credentials, and
    /// only from the avatar CDN URL the API returned
    /// (avatars.githubusercontent.com), size-capped and magic-checked.
    ///
    /// Login + avatar are cached under the Tide data folder
    /// (github-account.json + github-account-avatar.bin) so the display
    /// appears instantly. The cache is bound to the stored key by a
    /// SHA-256 fingerprint of its encrypted form -- never the key itself
    /// -- so changing or clearing the key cannot leave the previous
    /// account on screen. Every failure degrades silently: no key, an
    /// invalid key, or a network error simply hides (or keeps the
    /// cached) display; nothing here shows a dialog or logs a secret.
    /// </summary>
    internal static class GithubAccountDisplay
    {
        private const string LOG_IDENT = "GithubAccountDisplay";
        private const string UserApiUrl = "https://api.github.com/user";
        private const string AvatarHost = "avatars.githubusercontent.com";
        private const long MaxAvatarBytes = 512 * 1024;
        private const long MaxCacheBytes = 64 * 1024;

        // Avatar downloads carry no credentials and must not follow a
        // redirect off the avatar CDN, so they use their own client
        // instead of the shared one.
        private static readonly HttpClient AvatarClient = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        private static string CachePath => Path.Combine(Paths.Base, "github-account.json");

        private static string AvatarCachePath => Path.Combine(Paths.Base, "github-account-avatar.bin");

        public sealed class AccountInfo
        {
            public string Login { get; init; } = String.Empty;
            public byte[]? AvatarBytes { get; init; }
        }

        public sealed class RefreshResult
        {
            public AccountInfo? Info { get; init; }

            /// <summary>
            /// GitHub rejected the key itself (401, or a non-rate-limit
            /// 403), as opposed to a transient failure. The caller hides
            /// the display and the cache has already been cleared.
            /// </summary>
            public bool KeyRejected { get; init; }
        }

        private sealed class GithubUserResponse
        {
            [JsonPropertyName("login")]
            public string? Login { get; set; }

            [JsonPropertyName("avatar_url")]
            public string? AvatarUrl { get; set; }
        }

        private sealed class AccountCache
        {
            [JsonPropertyName("login")]
            public string Login { get; set; } = String.Empty;

            [JsonPropertyName("keyFingerprint")]
            public string KeyFingerprint { get; set; } = String.Empty;

            [JsonPropertyName("fetchedAt")]
            public DateTimeOffset FetchedAt { get; set; }
        }

        /// <summary>
        /// Fingerprint of the currently stored (encrypted) key, or null
        /// when no key is stored. Lets the cache be bound to the key
        /// without ever handling the plaintext token here.
        /// </summary>
        private static string? CurrentKeyFingerprint()
        {
            string stored = App.Settings.Prop.GithubApiToken;

            if (String.IsNullOrEmpty(stored))
                return null;

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stored)));
        }

        /// <summary>
        /// The cached account for the currently stored key, or null when
        /// there is no key or no cache for this key. Synchronous and
        /// small, so the Manager can show it immediately on open.
        /// </summary>
        public static AccountInfo? LoadCached()
        {
            try
            {
                string? fingerprint = CurrentKeyFingerprint();

                if (fingerprint is null)
                    return null;

                var cache = LoadCacheFile();

                if (cache is null
                    || !String.Equals(cache.KeyFingerprint, fingerprint, StringComparison.Ordinal)
                    || !IsPlausibleLogin(cache.Login))
                {
                    return null;
                }

                return new AccountInfo
                {
                    Login = cache.Login,
                    AvatarBytes = LoadAvatarCache()
                };
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "The cached GitHub account could not be read");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        /// <summary>
        /// Fetches the account for the stored key and updates the cache.
        /// Never throws: failures come back as a null Info (with
        /// KeyRejected distinguishing a bad key from a transient error).
        /// </summary>
        public static async Task<RefreshResult> RefreshAsync(CancellationToken ct = default)
        {
            string? fingerprint = CurrentKeyFingerprint();

            if (fingerprint is null || !GithubApi.HasToken)
                return new RefreshResult();

            try
            {
                var user = await GithubApi.GetJsonAsync<GithubUserResponse>(UserApiUrl, ct);

                if (!IsPlausibleLogin(user.Login))
                {
                    App.Logger.WriteLine(LOG_IDENT, "The GitHub account response had no usable login name");
                    return new RefreshResult();
                }

                string login = user.Login!;
                byte[]? avatarBytes = await DownloadAvatarAsync(user.AvatarUrl, ct);

                // The key may have been changed or cleared while the
                // request was in flight; do not cache (or report) an
                // account that no longer matches the stored key.
                if (!String.Equals(CurrentKeyFingerprint(), fingerprint, StringComparison.Ordinal))
                    return new RefreshResult();

                if (avatarBytes is null)
                {
                    // Keep the previously cached avatar when it belongs
                    // to the same account instead of blanking it over a
                    // transient CDN failure.
                    var previous = LoadCached();

                    if (previous is not null
                        && String.Equals(previous.Login, login, StringComparison.OrdinalIgnoreCase))
                    {
                        avatarBytes = previous.AvatarBytes;
                    }
                }

                SaveCache(login, fingerprint, avatarBytes);

                return new RefreshResult
                {
                    Info = new AccountInfo { Login = login, AvatarBytes = avatarBytes }
                };
            }
            catch (Exception ex)
            {
                // Includes timeouts (TaskCanceledException): the caller
                // fire-and-forgets this, so nothing may escape.
                bool keyRejected = ex is HttpRequestException httpEx
                    && (httpEx.StatusCode == HttpStatusCode.Unauthorized
                        || (httpEx.StatusCode == HttpStatusCode.Forbidden
                            && httpEx is not GithubApiRequestException { IsRateLimited: true }));

                // The exception message carries only the HTTP status;
                // the key is never part of it.
                App.Logger.WriteLine(LOG_IDENT, keyRejected
                    ? "GitHub rejected the stored API key; hiding the account display"
                    : "The GitHub account could not be refreshed; keeping any cached display");
                App.Logger.WriteException(LOG_IDENT, ex);

                if (keyRejected
                    && String.Equals(CurrentKeyFingerprint(), fingerprint, StringComparison.Ordinal))
                {
                    ClearCache();
                }

                return new RefreshResult { KeyRejected = keyRejected };
            }
        }

        /// <summary>
        /// Removes the cached login and avatar. Called when the key is
        /// cleared; a changed key invalidates the cache by fingerprint.
        /// </summary>
        public static void ClearCache()
        {
            foreach (string path in new[] { CachePath, AvatarCachePath })
            {
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "The cached GitHub account could not be cleared");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }
        }

        private static bool IsPlausibleLogin(string? login)
        {
            // GitHub logins are alphanumeric or single hyphens (app
            // accounts carry a "[bot]" suffix); this is display text
            // only, but reject anything that is clearly not a login.
            return !String.IsNullOrEmpty(login)
                && login.Length <= 100
                && login.All(c => Char.IsLetterOrDigit(c) || c is '-' or '_' or '[' or ']' or '.');
        }

        private static async Task<byte[]?> DownloadAvatarAsync(string? avatarUrl, CancellationToken ct)
        {
            try
            {
                if (String.IsNullOrEmpty(avatarUrl)
                    || !Uri.TryCreate(avatarUrl, UriKind.Absolute, out var uri)
                    || !String.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    || !String.Equals(uri.Host, AvatarHost, StringComparison.OrdinalIgnoreCase)
                    || !uri.IsDefaultPort
                    || !String.IsNullOrEmpty(uri.UserInfo))
                {
                    App.Logger.WriteLine(LOG_IDENT, "The GitHub avatar URL was not on the expected CDN host; skipping the avatar");
                    return null;
                }

                // Ask the CDN for a small rendition; the display is 28px.
                var builder = new UriBuilder(uri);
                builder.Query = String.IsNullOrEmpty(uri.Query.TrimStart('?'))
                    ? "s=96"
                    : uri.Query.TrimStart('?') + "&s=96";

                using var request = new HttpRequestMessage(HttpMethod.Get, builder.Uri);
                request.Headers.UserAgent.ParseAdd("Tide");

                using var response = await AvatarClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, ct);

                if (!response.IsSuccessStatusCode)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"The GitHub avatar download failed with HTTP {(int)response.StatusCode}");
                    return null;
                }

                string? mediaType = response.Content.Headers.ContentType?.MediaType;

                if (mediaType is not null
                    && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    App.Logger.WriteLine(LOG_IDENT, "The GitHub avatar download was not an image; skipping the avatar");
                    return null;
                }

                if (response.Content.Headers.ContentLength is long contentLength
                    && contentLength > MaxAvatarBytes)
                {
                    App.Logger.WriteLine(LOG_IDENT, "The GitHub avatar was larger than expected; skipping the avatar");
                    return null;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var buffer = new MemoryStream();
                var chunk = new byte[16384];
                int read;

                while ((read = await stream.ReadAsync(chunk, ct)) > 0)
                {
                    if (buffer.Length + read > MaxAvatarBytes)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "The GitHub avatar was larger than expected; skipping the avatar");
                        return null;
                    }

                    buffer.Write(chunk, 0, read);
                }

                byte[] bytes = buffer.ToArray();

                if (!HasImageMagic(bytes))
                {
                    App.Logger.WriteLine(LOG_IDENT, "The GitHub avatar download was not a recognised image; skipping the avatar");
                    return null;
                }

                return bytes;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                App.Logger.WriteLine(LOG_IDENT, "The GitHub avatar could not be downloaded");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static bool HasImageMagic(byte[] bytes)
        {
            // PNG, JPEG, GIF, BMP -- the formats GitHub serves and WPF
            // can decode.
            return bytes.Length >= 8
                && ((bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                    || (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
                    || (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46)
                    || (bytes[0] == 0x42 && bytes[1] == 0x4D));
        }

        private static AccountCache? LoadCacheFile()
        {
            if (!File.Exists(CachePath) || new FileInfo(CachePath).Length > MaxCacheBytes)
                return null;

            return JsonSerializer.Deserialize<AccountCache>(File.ReadAllText(CachePath));
        }

        private static byte[]? LoadAvatarCache()
        {
            try
            {
                if (!File.Exists(AvatarCachePath)
                    || new FileInfo(AvatarCachePath).Length > MaxAvatarBytes)
                {
                    return null;
                }

                byte[] bytes = File.ReadAllBytes(AvatarCachePath);
                return HasImageMagic(bytes) ? bytes : null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "The cached GitHub avatar could not be read");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static void SaveCache(string login, string fingerprint, byte[]? avatarBytes)
        {
            string? tempPath = null;

            try
            {
                Directory.CreateDirectory(Paths.Base);

                var cache = new AccountCache
                {
                    Login = login,
                    KeyFingerprint = fingerprint,
                    FetchedAt = DateTimeOffset.Now
                };

                tempPath = CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, CachePath, overwrite: true);
                tempPath = null;

                if (avatarBytes is not null)
                {
                    tempPath = AvatarCachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllBytes(tempPath, avatarBytes);
                    File.Move(tempPath, AvatarCachePath, overwrite: true);
                    tempPath = null;
                }
                else if (File.Exists(AvatarCachePath))
                {
                    // No avatar for this account: do not leave a previous
                    // account's avatar behind to be paired with it.
                    File.Delete(AvatarCachePath);
                }
            }
            catch (Exception ex)
            {
                // A cache write failure must not hide a successfully
                // fetched account.
                App.Logger.WriteLine(LOG_IDENT, "The GitHub account could not be cached");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            finally
            {
                if (tempPath is not null)
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
    }
}
