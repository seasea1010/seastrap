namespace Seastrap.Extensions
{
    internal static class HttpClientEx
    {
        /// <summary>
        /// Default hard cap for JSON response bodies. Content-Length
        /// alone is not a cap (a chunked response has none), so bodies
        /// are streamed and aborted as soon as they grow past this.
        /// </summary>
        public const long DefaultMaxResponseBytes = 5 * 1024 * 1024;

        /// <summary>
        /// Reads a response body into memory, aborting with
        /// <see cref="InvalidDataException"/> as soon as it exceeds
        /// <paramref name="maxBytes"/> instead of buffering however
        /// much a hostile or buggy server sends.
        /// </summary>
        public static async Task<MemoryStream> ReadContentCappedAsync(HttpContent content, long maxBytes, CancellationToken token)
        {
            if (maxBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxBytes), "Response size cap must be positive.");

            if (content.Headers.ContentLength is long length && length > maxBytes)
                throw new InvalidDataException("Response is unexpectedly large");

            using var stream = await content.ReadAsStreamAsync(token);
            var buffer = new MemoryStream();
            byte[] chunk = new byte[81920];
            int read;

            try
            {
                while ((read = await stream.ReadAsync(chunk, token)) > 0)
                {
                    if (buffer.Length + read > maxBytes)
                        throw new InvalidDataException("Response is unexpectedly large");

                    buffer.Write(chunk, 0, read);
                }
            }
            catch
            {
                buffer.Dispose();
                throw;
            }

            buffer.Position = 0;
            return buffer;
        }

        /// <summary>
        /// Deserializes a JSON response body read with the size cap in
        /// <see cref="ReadContentCappedAsync"/>.
        /// </summary>
        public static async Task<T?> DeserializeCappedAsync<T>(HttpContent content, long maxBytes, CancellationToken token)
        {
            using var buffer = await ReadContentCappedAsync(content, maxBytes, token);
            return await JsonSerializer.DeserializeAsync<T>(buffer, cancellationToken: token);
        }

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

        // ResponseHeadersRead: the body is not buffered by HttpClient
        // before the caller sees it, so the capped readers below (and
        // any other streaming caller) actually bound memory use
        public static Task<HttpResponseMessage> GetWithRetriesAsync(this HttpClient client, string url, int retries, CancellationToken token)
            => SendWithRetriesAsync(() => client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token), retries, token, "HttpClientEx::GetWithRetriesAsync");

        // Note: the same HttpContent instance is resent on each attempt.
        // That is only safe for buffered content (StringContent,
        // ByteArrayContent, FormUrlEncodedContent); a StreamContent
        // would already be consumed after the first attempt.
        public static Task<HttpResponseMessage> PostWithRetriesAsync(this HttpClient client, string url, HttpContent? content, int retries, CancellationToken token)
            => SendWithRetriesAsync(() => client.PostAsync(url, content, token), retries, token, "HttpClientEx::PostWithRetriesAsync");

        public static async Task<T?> GetFromJsonWithRetriesAsync<T>(this HttpClient client, string url, int retries, CancellationToken token, long maxBytes = DefaultMaxResponseBytes) where T : class
        {
            using HttpResponseMessage response = await GetWithRetriesAsync(client, url, retries, token);
            response.EnsureSuccessStatusCode();

            return await DeserializeCappedAsync<T>(response.Content, maxBytes, token);
        }

        public static async Task<T?> PostFromJsonWithRetriesAsync<T>(this HttpClient client, string url, HttpContent? content, int retries, CancellationToken token, long maxBytes = DefaultMaxResponseBytes) where T : class
        {
            // HttpClient.PostAsync has no ResponseHeadersRead overload;
            // send the request manually so the body streams under the
            // same cap as the GET path. The same buffered-content
            // caveat as PostWithRetriesAsync applies to retries.
            using HttpResponseMessage response = await SendWithRetriesAsync(async () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };

                try
                {
                    return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                }
                finally
                {
                    // detach the content before disposing the request:
                    // disposing it would dispose the caller's content,
                    // which a retry needs to resend
                    request.Content = null;
                    request.Dispose();
                }
            }, retries, token, "HttpClientEx::PostFromJsonWithRetriesAsync");
            response.EnsureSuccessStatusCode();

            return await DeserializeCappedAsync<T>(response.Content, maxBytes, token);
        }
    }
}
