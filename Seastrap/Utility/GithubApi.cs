using System.Net.Http.Headers;

namespace Seastrap.Utility
{
    /// <summary>
    /// The only route Tide uses for api.github.com. An optional personal
    /// access token can be stored (CookieVault-protected, never plaintext)
    /// to raise GitHub's API rate limit; it is attached only to requests
    /// whose host is exactly api.github.com, never to release-asset
    /// downloads or any other host, and it is never logged.
    /// </summary>
    /// <summary>
    /// A non-success GitHub API response, carrying whether GitHub said the
    /// request was rate limited. A bare 403 is ambiguous (bad token and
    /// rate limit both use it), so the distinction has to come from the
    /// rate-limit headers while they are still available.
    /// </summary>
    internal sealed class GithubApiRequestException : HttpRequestException
    {
        public bool IsRateLimited { get; }

        public GithubApiRequestException(System.Net.HttpStatusCode statusCode, bool isRateLimited)
            : base($"GitHub API request failed with HTTP {(int)statusCode}.", null, statusCode)
        {
            IsRateLimited = isRateLimited;
        }
    }

    internal static class GithubApi
    {
        private const string LOG_IDENT = "GithubApi";

        // Dedicated client, not the shared App.HttpClient: that one
        // follows redirects automatically, and a redirect response is
        // exactly where an Authorization header must never be carried
        // to an unvalidated target (or downgraded to plain http).
        // Redirects are followed manually below, only to
        // https://api.github.com itself (renamed repositories answer
        // 301 to their new api.github.com URL). UseCookies is off so
        // no container cookie is stored or resent either. The logging
        // handler only ever writes method + redacted URI.
        private static readonly HttpClient Client = new(
            new HttpClientLoggingHandler(
                new HttpClientHandler
                {
                    AutomaticDecompression = DecompressionMethods.All,
                    AllowAutoRedirect = false,
                    UseCookies = false
                }))
        {
            // the default 100s left dialogs spinning long after a
            // request was hopeless; every response here is small JSON
            Timeout = TimeSpan.FromSeconds(30)
        };

        private static bool IsApiUri(Uri uri)
            => String.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && String.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase)
                && uri.IsDefaultPort
                && String.IsNullOrEmpty(uri.UserInfo);

        public static bool HasToken => !String.IsNullOrEmpty(App.Settings.Prop.GithubApiToken);

        public static void SaveToken(string token)
        {
            token = token.Trim();

            if (String.IsNullOrEmpty(token) || token.Length > 512
                || token.Any(c => Char.IsWhiteSpace(c) || Char.IsControl(c)))
                throw new ArgumentException(Strings.Menu_Manager_GithubApiKey_Invalid, nameof(token));

            App.Settings.Prop.GithubApiToken = CookieVault.Protect(token);
            App.Settings.Save();
        }

        public static void ClearToken()
        {
            App.Settings.Prop.GithubApiToken = String.Empty;
            App.Settings.Save();
        }

        private static string? TryGetToken()
        {
            string stored = App.Settings.Prop.GithubApiToken;

            if (String.IsNullOrEmpty(stored))
                return null;

            try
            {
                string token = CookieVault.Unprotect(stored).Trim();
                return String.IsNullOrEmpty(token) ? null : token;
            }
            catch (Exception ex)
            {
                // Never log the stored value or any part of it.
                App.Logger.WriteLine(LOG_IDENT, "The stored GitHub API key could not be read; continuing without it");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        public static Task<T> GetJsonAsync<T>(string url, CancellationToken ct = default)
            => SendJsonAsync<T>(HttpMethod.Get, url, null, ct);

        /// <summary>
        /// Send a JSON payload (POST/PATCH, e.g. gist creation) under the
        /// same constraints as <see cref="GetJsonAsync{T}"/>: https
        /// api.github.com only, the stored token attached only to that
        /// host, rate-limit-aware exceptions, capped response body. The
        /// payload is never logged.
        /// </summary>
        public static async Task<T> SendJsonAsync<T>(HttpMethod method, string url, object? payload, CancellationToken ct = default)
        {
            var uri = new Uri(url, UriKind.Absolute);

            if (!IsApiUri(uri))
                throw new InvalidOperationException("GitHub API requests must use https://api.github.com.");

            string? payloadJson = payload is null
                ? null
                : payload is System.Text.Json.Nodes.JsonNode node
                    ? node.ToJsonString()
                    : JsonSerializer.Serialize(payload);

            string? token = TryGetToken();

            // follow at most a few redirects, manually, and only to
            // https://api.github.com: the token is re-attached per hop
            // after the target has been validated, never forwarded by
            // the handler. Only GET (and 307/308, which preserve the
            // method and body) may redirect; a 301/302/303 answer to a
            // POST/PATCH would silently change what was sent.
            for (int hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(method, uri);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
                // GitHub rejects API requests without a User-Agent;
                // the shared client's UA does not apply to this client
                request.Headers.Add("User-Agent", $"{App.ProjectName}/{App.Version}");

                if (payloadJson is not null)
                    request.Content = new StringContent(payloadJson, System.Text.Encoding.UTF8, "application/json");

                if (token is not null)
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

                int status = (int)response.StatusCode;

                if (status is 301 or 302 or 303 or 307 or 308)
                {
                    Uri? location = response.Headers.Location;
                    bool methodPreserved = method == HttpMethod.Get || status is 307 or 308;

                    if (hop >= 3 || !methodPreserved || location is null)
                        throw new GithubApiRequestException(response.StatusCode, false);

                    Uri next = location.IsAbsoluteUri ? location : new Uri(uri, location);

                    if (!IsApiUri(next))
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Refusing a GitHub API redirect to a non-api.github.com target");
                        throw new GithubApiRequestException(response.StatusCode, false);
                    }

                    uri = next;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    // rate-limit headers also ride along on ordinary
                    // 401/404 answers once the quota is spent; only a
                    // 403/429 refusal is actually caused by the limit,
                    // and misreading a 404 as rate-limited would hide
                    // the real error (and, in GistSync, block the
                    // recreate-a-deleted-gist fallback)
                    bool rateLimited = response.StatusCode == System.Net.HttpStatusCode.TooManyRequests
                        || (response.StatusCode == System.Net.HttpStatusCode.Forbidden
                            && ((response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
                                    && remaining.Any(value => value.Trim() == "0"))
                                || response.Headers.RetryAfter is not null));

                    throw new GithubApiRequestException(response.StatusCode, rateLimited);
                }

                // the release response is small; cap the body so a broken or
                // hostile response cannot exhaust memory
                const long maxBodyBytes = 32L * 1024 * 1024;

                if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxBodyBytes)
                    throw new InvalidDataException("The GitHub API returned an unexpectedly large response.");

                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;

                while ((read = await stream.ReadAsync(chunk, ct)) > 0)
                {
                    if (buffer.Length + read > maxBodyBytes)
                        throw new InvalidDataException("The GitHub API returned an unexpectedly large response.");

                    buffer.Write(chunk, 0, read);
                }

                return JsonSerializer.Deserialize<T>(buffer.ToArray())
                    ?? throw new InvalidDataException("The GitHub API returned an empty response.");
            }
        }
    }
}
