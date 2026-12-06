namespace Seastrap
{
    /// <summary>
    /// Resolves basic information (name, universe id) for a Roblox place.
    /// Used when adding favorites and when showing what game a friend is
    /// currently playing.
    /// </summary>
    public static class RobloxPlaceInfo
    {
        public class PlaceInfo
        {
            public long PlaceId { get; set; }

            public long UniverseId { get; set; }

            public string Name { get; set; } = string.Empty;
        }

        /// <summary>
        /// Why a place id could not be extracted from user input.
        /// </summary>
        public enum PlaceIdParseFailure
        {
            None,
            /// <summary>The input is neither a numeric place id nor a Roblox game URL.</summary>
            Malformed,
            /// <summary>The input looks like an http(s) share link, but following it did not lead to a Roblox game page.</summary>
            UnresolvableShareLink
        }

        /// <summary>
        /// Extract a place id from user input: either a game URL
        /// (https://www.roblox.com/games/{placeId}/...) or a raw numeric
        /// place id. The URL form is validated with Uri parsing: scheme
        /// http/https, host roblox.com or a subdomain of it, and a path
        /// starting with /games/{digits} (all case-insensitive), so
        /// lookalike hosts such as notroblox.com are rejected.
        /// </summary>
        public static bool TryParsePlaceId(string? input, out long placeId)
        {
            placeId = 0;

            if (String.IsNullOrWhiteSpace(input))
                return false;

            input = input.Trim();

            if (long.TryParse(input, out placeId) && placeId > 0)
                return true;

            placeId = 0;

            if (!Uri.TryCreate(input, UriKind.Absolute, out var uri))
                return false;

            return TryExtractPlaceIdFromUri(uri, out placeId);
        }

        private static bool TryExtractPlaceIdFromUri(Uri uri, out long placeId)
        {
            placeId = 0;

            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                return false;

            string host = uri.Host;

            if (host != "roblox.com" && !host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase))
                return false;

            // AbsolutePath looks like /games/{placeId}/...
            string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

            if (segments.Length < 2 || !String.Equals(segments[0], "games", StringComparison.OrdinalIgnoreCase))
                return false;

            if (!segments[1].All(Char.IsDigit))
                return false;

            return long.TryParse(segments[1], out placeId) && placeId > 0;
        }

        /// <summary>
        /// Async form of TryParsePlaceId that also resolves share links:
        /// an http(s) input that is not itself a game URL (e.g.
        /// roblox.com/share?code=...&amp;type=Experience or a ro.blox.com
        /// link) is followed through its redirects with App.HttpClient,
        /// and the extraction is re-applied to the final URL. The failure
        /// result distinguishes malformed input from a share link that
        /// could not be resolved to a game.
        /// </summary>
        public static async Task<(bool Success, long PlaceId, PlaceIdParseFailure Failure)> ParsePlaceIdAsync(string? input, CancellationToken cancellationToken = default)
        {
            const string LOG_IDENT = "RobloxPlaceInfo::ParsePlaceIdAsync";

            if (TryParsePlaceId(input, out long placeId))
                return (true, placeId, PlaceIdParseFailure.None);

            // only http(s)-looking input can be a share link worth
            // following; everything else is simply malformed
            if (String.IsNullOrWhiteSpace(input)
                || !Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return (false, 0, PlaceIdParseFailure.Malformed);
            }

            // only follow Roblox share-link hosts: following an arbitrary
            // pasted URL would make Tide issue a GET to whatever host the
            // text names, including LAN/localhost addresses
            string host = uri.Host;

            if (!String.Equals(host, "roblox.com", StringComparison.OrdinalIgnoreCase)
                && !host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase)
                && !String.Equals(host, "ro.blox.com", StringComparison.OrdinalIgnoreCase))
            {
                return (false, 0, PlaceIdParseFailure.UnresolvableShareLink);
            }

            try
            {
                // headers only: the redirect target is all we need, and
                // downloading the body of an arbitrary pasted URL could be
                // arbitrarily large
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                using var response = await App.HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

                var finalUri = response.RequestMessage?.RequestUri;

                if (finalUri is not null && TryExtractPlaceIdFromUri(finalUri, out placeId))
                    return (true, placeId, PlaceIdParseFailure.None);

                // log without the query string: share links carry a code
                // that does not belong in the log file
                App.Logger.WriteLine(LOG_IDENT, $"Share link {uri.GetLeftPart(UriPartial.Path)} resolved to {finalUri?.GetLeftPart(UriPartial.Path)}, which is not a game page");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to resolve share link {uri.GetLeftPart(UriPartial.Path)}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return (false, 0, PlaceIdParseFailure.UnresolvableShareLink);
        }

        /// <summary>
        /// Fetch the name and universe id for a place. Throws if the place
        /// cannot be resolved.
        /// </summary>
        public static async Task<PlaceInfo> ResolveAsync(long placeId) => await ResolveAsync(placeId, CancellationToken.None);

        /// <summary>
        /// Fetch the name and universe id for a place, honouring the given
        /// cancellation token for every request made along the way. Throws
        /// if the place cannot be resolved, or OperationCanceledException
        /// if the token is cancelled.
        /// </summary>
        public static async Task<PlaceInfo> ResolveAsync(long placeId, CancellationToken cancellationToken)
        {
            const string LOG_IDENT = "RobloxPlaceInfo::ResolveAsync";

            // primary source: the place details endpoint gives the name and
            // universe id in a single call
            try
            {
                var details = await Http.GetJson<List<PlaceDetailsResponse>>($"https://games.roblox.com/v1/games/multiget-place-details?placeIds={placeId}", cancellationToken);

                var match = details?.FirstOrDefault(x => x is not null && x.PlaceId == placeId);

                if (match is not null && !String.IsNullOrEmpty(match.Name))
                {
                    return new PlaceInfo
                    {
                        PlaceId = placeId,
                        UniverseId = match.UniverseId,
                        Name = match.Name
                    };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Place details lookup failed for place {placeId}, falling back to universe lookup");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // fallback: place -> universe, then the games list endpoint
            // (the same one UniverseDetails uses)
            var universe = await Http.GetJson<UniverseIdResponse>($"https://apis.roblox.com/universes/v1/places/{placeId}/universe", cancellationToken);

            if (universe is null || universe.UniverseId == 0)
                throw new InvalidHTTPResponseException($"Roblox API returned no universe for place {placeId}");

            await UniverseDetails.FetchSingle(universe.UniverseId).WaitAsync(cancellationToken);

            var cached = UniverseDetails.LoadFromCache(universe.UniverseId);

            if (cached?.Data?.Name is not string name || String.IsNullOrEmpty(name))
                throw new InvalidHTTPResponseException($"Roblox API returned no details for universe {universe.UniverseId}");

            return new PlaceInfo
            {
                PlaceId = placeId,
                UniverseId = universe.UniverseId,
                Name = name
            };
        }
    }
}
