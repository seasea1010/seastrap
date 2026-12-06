namespace Seastrap
{
    internal class HttpClientLoggingHandler : MessageProcessingHandler
    {
        // Query parameters whose values are credentials or bearer-style
        // codes (private-server share codes, auth tickets, API keys).
        // Logs get attached to bug reports and exported, so these values
        // must never be written out even though the URL itself is useful
        // diagnostics.
        private static readonly HashSet<string> SensitiveQueryParameters = new(StringComparer.OrdinalIgnoreCase)
        {
            "code",
            "accessCode",
            "access_code",
            "token",
            "ticket",
            "auth",
            "authorization",
            "key",
            "api_key",
            "apikey",
            "password",
            "secret",
            "signature",
            "sig",
            "gameinfo",
            "launchData",
            // game search terms and opaque paging/session tokens are
            // user input, not diagnostics
            "searchQuery",
            "pageToken",
            "cursor",
            "sessionId"
        };

        public HttpClientLoggingHandler(HttpMessageHandler innerHandler)
            : base(innerHandler)
        {
        }

        internal static string RedactUri(Uri? uri)
        {
            if (uri is null)
                return "(no uri)";

            if (!uri.IsAbsoluteUri)
                return uri.ToString();

            var builder = new UriBuilder(uri);

            if (!String.IsNullOrEmpty(builder.UserName) || !String.IsNullOrEmpty(builder.Password))
            {
                builder.UserName = "";
                builder.Password = "";
            }

            if (!String.IsNullOrEmpty(builder.Query))
            {
                string[] pairs = builder.Query.TrimStart('?').Split('&');

                for (int i = 0; i < pairs.Length; i++)
                {
                    int equals = pairs[i].IndexOf('=');

                    if (equals <= 0)
                        continue;

                    string name = Uri.UnescapeDataString(pairs[i][..equals]);

                    if (SensitiveQueryParameters.Contains(name))
                        pairs[i] = pairs[i][..equals] + "=(redacted)";
                }

                builder.Query = String.Join('&', pairs);
            }

            return builder.Uri.ToString();
        }

        protected override HttpRequestMessage ProcessRequest(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            App.Logger.WriteLine("HttpClientLoggingHandler::ProcessRequest", $"{request.Method} {RedactUri(request.RequestUri)}");
            return request;
        }

        protected override HttpResponseMessage ProcessResponse(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            App.Logger.WriteLine("HttpClientLoggingHandler::ProcessResponse", $"{(int)response.StatusCode} {response.ReasonPhrase} {RedactUri(response.RequestMessage?.RequestUri)}");
            return response;
        }
    }
}
