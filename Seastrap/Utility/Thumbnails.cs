namespace Seastrap.Utility
{
    internal static class Thumbnails
    {
        private static void LogResponseState(string logIdent, ThumbnailResponse item)
        {
            if (item.State == "Pending")
                App.Logger.WriteLine(logIdent, $"{item.TargetId} is still pending");
            else if (item.State == "Error")
                App.Logger.WriteLine(logIdent, $"{item.TargetId} got error code {item.ErrorCode} ({item.ErrorMessage})");
            else if (item.State != "Completed")
                App.Logger.WriteLine(logIdent, $"{item.TargetId} got \"{item.State}\"");
        }

        /// <remarks>
        /// Returned array may contain null values
        /// </remarks>
        public static async Task<string?[]> GetThumbnailUrlsAsync(List<ThumbnailRequest> requests, CancellationToken token)
        {
            const string LOG_IDENT = "Thumbnails::GetThumbnailUrlsAsync";
            const int RETRIES = 5;
            const int RETRY_TIME_INCREMENT = 500; // ms

            string?[] urls = new string?[requests.Count];

            if (requests.Count == 0)
                return urls;

            // assign unique request ids to each request
            for (int i = 0; i < requests.Count; i++)
                requests[i].RequestId = i.ToString();

            // the batch endpoint expects a JSON body; a bare
            // StringContent defaults to text/plain
            using var payload = new StringContent(JsonSerializer.Serialize(requests), Encoding.UTF8, "application/json");

            ThumbnailResponse[] response = Array.Empty<ThumbnailResponse>();

            for (int i = 1; i <= RETRIES; i++)
            {
                var json = await App.HttpClient.PostFromJsonWithRetriesAsync<ThumbnailBatchResponse>("https://thumbnails.roblox.com/v1/batch", payload, 3, token);

                if (json?.Data is null)
                    throw new InvalidHTTPResponseException("Deserialised ThumbnailBatchResponse is null");

                response = json.Data;

                bool finished = response.All(x => x.State != "Pending");
                if (finished)
                    break;

                if (i == RETRIES)
                    App.Logger.WriteLine(LOG_IDENT, "Ran out of retries");
                else
                    await Task.Delay(RETRY_TIME_INCREMENT * i, token);
            }

            var answered = new HashSet<int>();

            foreach (var item in response)
            {
                if (item is null)
                    continue;

                LogResponseState(LOG_IDENT, item);

                // RequestId comes back from the server: never trust it
                // as an array index without checking it first, and a
                // duplicated id must not overwrite the first answer
                if (Int32.TryParse(item.RequestId, out int index) && index >= 0 && index < urls.Length
                    && answered.Add(index))
                    urls[index] = item.State == "Completed" ? item.ImageUrl : null;
                else
                    App.Logger.WriteLine(LOG_IDENT, $"Ignoring thumbnail response with out-of-range or duplicate request id '{item.RequestId}'");
            }

            return urls;
        }

        public static async Task<string?> GetThumbnailUrlAsync(ThumbnailRequest request, CancellationToken token)
        {
            const string LOG_IDENT = "Thumbnails::GetThumbnailUrlAsync";
            const int RETRIES = 5;
            const int RETRY_TIME_INCREMENT = 500; // ms

            request.RequestId = "0";

            using var payload = new StringContent(JsonSerializer.Serialize(new ThumbnailRequest[] { request }), Encoding.UTF8, "application/json");

            ThumbnailResponse? response = null;

            for (int i = 1; i <= RETRIES; i++)
            {
                var json = await App.HttpClient.PostFromJsonWithRetriesAsync<ThumbnailBatchResponse>("https://thumbnails.roblox.com/v1/batch", payload, 3, token);

                if (json?.Data is null || json.Data.Length == 0)
                    throw new InvalidHTTPResponseException("Deserialised ThumbnailBatchResponse is null or empty");

                response = json.Data[0];

                if (response.State != "Pending")
                    break;

                if (i == RETRIES)
                    App.Logger.WriteLine(LOG_IDENT, "Ran out of retries");
                else
                    await Task.Delay(RETRY_TIME_INCREMENT * i, token);
            }

            if (response is null)
                return null;

            LogResponseState(LOG_IDENT, response);

            // an Error/Pending entry can still carry a placeholder
            // imageUrl; only a completed render is a real thumbnail
            return response.State == "Completed" ? response.ImageUrl : null;
        }
    }
}
