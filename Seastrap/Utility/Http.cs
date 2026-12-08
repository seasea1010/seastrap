namespace Seastrap.Utility
{
    internal static class Http
    {
        /// <summary>
        /// Gets and deserializes a JSON API response to the specified object
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="url"></param>
        /// <exception cref="HttpRequestException"></exception>
        /// <exception cref="JsonException"></exception>
        public static async Task<T> GetJson<T>(string url) => await GetJson<T>(url, CancellationToken.None);

        /// <summary>
        /// Gets and deserializes a JSON API response to the specified object,
        /// honouring the given cancellation token
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="url"></param>
        /// <param name="cancellationToken"></param>
        /// <exception cref="HttpRequestException"></exception>
        /// <exception cref="JsonException"></exception>
        /// <exception cref="InvalidDataException">The response body exceeded the size cap</exception>
        /// <exception cref="OperationCanceledException"></exception>
        public static async Task<T> GetJson<T>(string url, CancellationToken cancellationToken, long maxBytes = HttpClientEx.DefaultMaxResponseBytes)
        {
            // ResponseHeadersRead + capped streaming read: the body is
            // aborted past the cap instead of being buffered whole,
            // however much the server sends
            using var response = await App.HttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            response.EnsureSuccessStatusCode();

            return await HttpClientEx.DeserializeCappedAsync<T>(response.Content, maxBytes, cancellationToken)
                ?? throw new InvalidHTTPResponseException("Roblox API returned invalid data");
        }
    }
}
