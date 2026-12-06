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
        /// <exception cref="OperationCanceledException"></exception>
        public static async Task<T> GetJson<T>(string url, CancellationToken cancellationToken)
        {
            using var response = await App.HttpClient.GetAsync(url, cancellationToken);

            response.EnsureSuccessStatusCode();

            string json = await response.Content.ReadAsStringAsync(cancellationToken);

            return JsonSerializer.Deserialize<T>(json)
                ?? throw new InvalidHTTPResponseException("Roblox API returned invalid data");
        }
    }
}
