using Seastrap.Models.APIs;

namespace Seastrap.Utility
{
    /// <summary>
    /// Resolves a Roblox server IP address to a human-readable region
    /// through the provider picked in settings: ipinfo.io (default, no
    /// key) or ipgeolocation.io (the user's own API key, stored
    /// CookieVault-protected like the GitHub key and never logged).
    ///
    /// Failure is always soft: a missing/invalid key, a rate limit, or
    /// a network error returns null and the region simply shows as
    /// unavailable. The key travels only to api.ipgeolocation.io as the
    /// apiKey query parameter, which HttpClientLoggingHandler redacts.
    /// </summary>
    internal static class ServerLocationService
    {
        private const string LOG_IDENT = "ServerLocationService";

        // The ipgeolocation key travels in the query string (that is
        // the provider's API), so this request must not use the
        // shared redirect-following client: a redirect would carry
        // the key-bearing URL to an unvalidated target. No logging
        // handler either, so the key-bearing URL is never written
        // out at all instead of relying on query redaction.
        private static readonly HttpClient KeyedClient = new(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            UseCookies = false
        })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        public static ServerLocationProvider Provider => App.Settings.Prop.ServerLocationProvider;

        public static bool HasIpGeolocationKey => !String.IsNullOrEmpty(App.Settings.Prop.IpGeolocationApiKey);

        public static void SaveIpGeolocationKey(string key)
        {
            key = (key ?? string.Empty).Trim();

            if (String.IsNullOrEmpty(key) || key.Length > 256
                || key.Any(c => Char.IsWhiteSpace(c) || Char.IsControl(c)))
                throw new ArgumentException(Strings.Menu_Integrations_ServerLocationKey_Invalid, nameof(key));

            App.Settings.Prop.IpGeolocationApiKey = CookieVault.Protect(key);
            App.Settings.Save();
        }

        public static void ClearIpGeolocationKey()
        {
            App.Settings.Prop.IpGeolocationApiKey = String.Empty;
            App.Settings.Save();
        }

        private static string? TryGetIpGeolocationKey()
        {
            string stored = App.Settings.Prop.IpGeolocationApiKey;

            if (String.IsNullOrEmpty(stored))
                return null;

            try
            {
                string key = CookieVault.Unprotect(stored).Trim();
                return String.IsNullOrEmpty(key) ? null : key;
            }
            catch (Exception ex)
            {
                // Never log the stored value or any part of it.
                App.Logger.WriteLine(LOG_IDENT, "The stored ipgeolocation.io API key could not be read; treating it as missing");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        /// <summary>Cache key including the provider, so switching
        /// providers does not serve the other provider's answer.</summary>
        public static string CacheKey(string machineAddress) => $"{Provider}:{machineAddress}";

        /// <summary>
        /// Look up the region for one server IP. Returns null when the
        /// region is unavailable for any reason (including a missing or
        /// rejected ipgeolocation.io key); never throws.
        /// </summary>
        public static async Task<string?> QueryAsync(string machineAddress)
        {
            try
            {
                if (Provider == ServerLocationProvider.IpGeolocation)
                    return await QueryIpGeolocationAsync(machineAddress);

                var ipInfo = await Http.GetJson<IPInfoResponse>($"https://ipinfo.io/{Uri.EscapeDataString(machineAddress)}/json");

                if (String.IsNullOrEmpty(ipInfo.City))
                    throw new InvalidHTTPResponseException("Reported city was blank");

                return ipInfo.City == ipInfo.Region
                    ? $"{ipInfo.Region}, {ipInfo.Country}"
                    : $"{ipInfo.City}, {ipInfo.Region}, {ipInfo.Country}";
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to get server location via {Provider}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static async Task<string?> QueryIpGeolocationAsync(string machineAddress)
        {
            string? key = TryGetIpGeolocationKey();

            if (key is null)
            {
                App.Logger.WriteLine(LOG_IDENT, "ipgeolocation.io is selected but no API key is saved; server region is unavailable");
                return null;
            }

            string url = "https://api.ipgeolocation.io/ipgeo"
                + $"?apiKey={Uri.EscapeDataString(key)}"
                + $"&ip={Uri.EscapeDataString(machineAddress)}";

            IpGeolocationResponse response;

            try
            {
                using var keyedResponse = await KeyedClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);

                keyedResponse.EnsureSuccessStatusCode();

                response = await HttpClientEx.DeserializeCappedAsync<IpGeolocationResponse>(
                        keyedResponse.Content, HttpClientEx.DefaultMaxResponseBytes, CancellationToken.None)
                    ?? throw new InvalidHTTPResponseException("ipgeolocation.io returned invalid data");
            }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Unauthorized
                or System.Net.HttpStatusCode.Forbidden)
            {
                // status only: the response/exception must never carry
                // the key into the log
                App.Logger.WriteLine(LOG_IDENT, $"ipgeolocation.io rejected the saved API key (HTTP {(int)ex.StatusCode.Value}); server region is unavailable");
                return null;
            }

            string city = (response.City ?? string.Empty).Trim();
            string region = (response.StateProv ?? string.Empty).Trim();
            string country = (response.CountryName ?? response.CountryCode2 ?? string.Empty).Trim();

            if (String.IsNullOrEmpty(city) && String.IsNullOrEmpty(region) && String.IsNullOrEmpty(country))
            {
                App.Logger.WriteLine(LOG_IDENT, "ipgeolocation.io returned no location fields; server region is unavailable");
                return null;
            }

            var parts = new List<string>();

            if (!String.IsNullOrEmpty(city))
                parts.Add(city);

            if (!String.IsNullOrEmpty(region) && region != city)
                parts.Add(region);

            if (!String.IsNullOrEmpty(country))
                parts.Add(country);

            return String.Join(", ", parts);
        }
    }
}
