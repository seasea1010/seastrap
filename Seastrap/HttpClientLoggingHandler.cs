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
            "linkCode",
            "shareCode",
            "privateServerLinkCode",
            "csrf",
            "csrfToken",
            "x-csrf-token",
            "authTicket",
            "authenticationTicket",
            // game search terms and opaque paging/session tokens are
            // user input, not diagnostics
            "searchQuery",
            "pageToken",
            "cursor",
            "sessionId",
            "access_token",
            "refresh_token",
            "id_token",
            "session",
            "sid",
            "csrf",
            "otp",
            "linkCode",
            "shareCode",
            "privateServerLinkCode"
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
            {
                // a relative URI can still carry a secret query or
                // fragment; run it through the same redaction by
                // resolving it against a dummy base and dropping the
                // base back off
                if (Uri.TryCreate(new Uri("https://redacted.invalid/"), uri, out Uri? resolved))
                {
                    string redacted = RedactUri(resolved);
                    return redacted.StartsWith("https://redacted.invalid", StringComparison.Ordinal)
                        ? redacted["https://redacted.invalid".Length..]
                        : "(relative uri)";
                }

                return "(relative uri)";
            }

            var builder = new UriBuilder(uri);

            // fragments can carry tokens too (#access_token=...) and
            // are never needed for diagnostics
            builder.Fragment = "";

            // fragments are never sent to a server but do end up in
            // logs when a URL is pasted whole; they can carry tokens
            // (OAuth-style #access_token=...), so drop them entirely
            builder.Fragment = "";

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

    /// <summary>
    /// Last line of defence for the account cookie: any request that
    /// carries a Cookie header is refused unless it is going to an
    /// https roblox.com host, no matter which call site built it.
    /// Individual services already check their URLs; this makes the
    /// guarantee hold even if a future call site forgets, and it
    /// also rejects malformed cookie values (whitespace/control/
    /// extra pairs smuggled through TryAddWithoutValidation, which
    /// bypasses header validation) before they can become header
    /// injection. In forbidAnyCookie mode (the shared unauthenticated
    /// client, which follows redirects) a Cookie header is refused
    /// outright, so a cookie can never ride a redirect to a host
    /// nobody re-validated. The cookie value itself is never logged
    /// or put in the exception.
    /// </summary>
    internal class RobloxCookieGuardHandler : DelegatingHandler
    {
        private readonly bool _forbidAnyCookie;

        public RobloxCookieGuardHandler(HttpMessageHandler innerHandler, bool forbidAnyCookie = false)
            : base(innerHandler)
        {
            _forbidAnyCookie = forbidAnyCookie;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.TryGetValues("Cookie", out var values))
            {
                if (_forbidAnyCookie)
                    throw new InvalidOperationException("Refusing to send a Cookie header on the unauthenticated HTTP client");

                Uri? uri = request.RequestUri;

                if (uri is null || !uri.IsAbsoluteUri
                    || uri.Scheme != Uri.UriSchemeHttps
                    || !String.IsNullOrEmpty(uri.UserInfo)
                    || !(uri.Host.Equals("roblox.com", StringComparison.OrdinalIgnoreCase)
                        || uri.Host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Refusing to send the account cookie to a non-Roblox host");

                foreach (string value in values)
                {
                    // exactly one name=value pair: no whitespace, no
                    // control characters (CR/LF header injection), no
                    // ';' introducing further cookies
                    if (String.IsNullOrEmpty(value)
                        || value.Any(c => Char.IsControl(c) || Char.IsWhiteSpace(c) || c == ';'))
                        throw new InvalidOperationException("Refusing to send a malformed account cookie");
                }
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
