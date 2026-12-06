namespace Seastrap.Extensions
{
    internal static class HttpClientEx
    {
        private static TimeSpan RetryDelay(HttpResponseMessage? response, int attempt)
        {
            // honour Retry-After on 429/503, capped so a hostile or buggy
            // server cannot park the caller for hours
            var retryAfter = response?.Headers.RetryAfter;

            if (retryAfter?.Delta is TimeSpan delta && delta > TimeSpan.Zero)
                return delta > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delta;

            if (retryAfter?.Date is DateTimeOffset date)
            {
                TimeSpan until = date - DateTimeOffset.UtcNow;

                if (until > TimeSpan.Zero)
                    return until > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : until;
            }

            return TimeSpan.FromMilliseconds(500 * attempt);
        }

        private static async Task<HttpResponseMessage> SendWithRetriesAsync(
            Func<Task<HttpResponseMessage>> send,
            int retries,
            CancellationToken token,
            string logIdent)
        {
            if (retries < 1)
                throw new ArgumentOutOfRangeException(nameof(retries), "Retry count must be at least 1.");

            for (int i = 1; ; i++)
            {
                HttpResponseMessage response;

                try
                {
                    response = await send();
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    // the caller cancelled: not a transient failure
                    throw;
                }
                catch (Exception ex)
                {
                    // an HttpClient timeout also surfaces as
                    // TaskCanceledException, but with the caller's token
                    // not cancelled; that IS transient and must be
                    // retried like any other connection failure (the old
                    // code rethrew it immediately, defeating the retries)
                    App.Logger.WriteException(logIdent, ex);

                    if (i >= retries)
                        throw;

                    await Task.Delay(RetryDelay(null, i), token);
                    continue;
                }

                if (response.IsSuccessStatusCode || i >= retries
                    || ((int)response.StatusCode != 429 && (int)response.StatusCode < 500))
                    return response;

                TimeSpan delay = RetryDelay(response, i);
                response.Dispose();

                await Task.Delay(delay, token);
            }
        }

        public static Task<HttpResponseMessage> GetWithRetriesAsync(this HttpClient client, string url, int retries, CancellationToken token)
            => SendWithRetriesAsync(() => client.GetAsync(url, token), retries, token, "HttpClientEx::GetWithRetriesAsync");

        // Note: the same HttpContent instance is resent on each attempt.
        // That is only safe for buffered content (StringContent,
        // ByteArrayContent, FormUrlEncodedContent); a StreamContent
        // would already be consumed after the first attempt.
        public static Task<HttpResponseMessage> PostWithRetriesAsync(this HttpClient client, string url, HttpContent? content, int retries, CancellationToken token)
            => SendWithRetriesAsync(() => client.PostAsync(url, content, token), retries, token, "HttpClientEx::PostWithRetriesAsync");

        public static async Task<T?> GetFromJsonWithRetriesAsync<T>(this HttpClient client, string url, int retries, CancellationToken token) where T : class
        {
            using HttpResponseMessage response = await GetWithRetriesAsync(client, url, retries, token);
            response.EnsureSuccessStatusCode();

            using var stream = await response.Content.ReadAsStreamAsync(token);
            return await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: token);
        }

        public static async Task<T?> PostFromJsonWithRetriesAsync<T>(this HttpClient client, string url, HttpContent? content, int retries, CancellationToken token) where T : class
        {
            using HttpResponseMessage response = await PostWithRetriesAsync(client, url, content, retries, token);
            response.EnsureSuccessStatusCode();

            using var stream = await response.Content.ReadAsStreamAsync(token);
            return await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: token);
        }
    }
}
