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
    internal static class GithubApi
    {
        private const string LOG_IDENT = "GithubApi";

        public static bool HasToken => !String.IsNullOrEmpty(App.Settings.Prop.GithubApiToken);

        public static void SaveToken(string token)
        {
            token = token.Trim();

            if (String.IsNullOrEmpty(token) || token.Any(Char.IsWhiteSpace))
                throw new ArgumentException("The GitHub API key is empty or contains whitespace.", nameof(token));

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

        public static async Task<T> GetJsonAsync<T>(string url, CancellationToken ct = default)
        {
            var uri = new Uri(url, UriKind.Absolute);

            if (!String.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || !String.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("GitHub API requests must use https://api.github.com.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            string? token = TryGetToken();

            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await App.HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            string json = await response.Content.ReadAsStringAsync(ct);
            return JsonSerializer.Deserialize<T>(json)
                ?? throw new InvalidDataException("The GitHub API returned an empty response.");
        }
    }
}
