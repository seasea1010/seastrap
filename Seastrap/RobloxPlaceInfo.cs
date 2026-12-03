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
        /// Extract a place id from user input: either a game URL
        /// (https://www.roblox.com/games/{placeId}/...) or a raw numeric
        /// place id.
        /// </summary>
        public static bool TryParsePlaceId(string? input, out long placeId)
        {
            placeId = 0;

            if (String.IsNullOrWhiteSpace(input))
                return false;

            input = input.Trim();

            var match = Regex.Match(input, @"roblox\.com/games/(\d+)");

            if (match.Success)
                return long.TryParse(match.Groups[1].Value, out placeId) && placeId > 0;

            return long.TryParse(input, out placeId) && placeId > 0;
        }

        /// <summary>
        /// Fetch the name and universe id for a place. Throws if the place
        /// cannot be resolved.
        /// </summary>
        public static async Task<PlaceInfo> ResolveAsync(long placeId)
        {
            const string LOG_IDENT = "RobloxPlaceInfo::ResolveAsync";

            // primary source: the place details endpoint gives the name and
            // universe id in a single call
            try
            {
                var details = await Http.GetJson<List<PlaceDetailsResponse>>($"https://games.roblox.com/v1/games/multiget-place-details?placeIds={placeId}");

                var match = details.FirstOrDefault(x => x.PlaceId == placeId);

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
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Place details lookup failed for place {placeId}, falling back to universe lookup");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            // fallback: place -> universe, then the games list endpoint
            // (the same one UniverseDetails uses)
            var universe = await Http.GetJson<UniverseIdResponse>($"https://apis.roblox.com/universes/v1/places/{placeId}/universe");

            if (universe is null || universe.UniverseId == 0)
                throw new InvalidHTTPResponseException($"Roblox API returned no universe for place {placeId}");

            await UniverseDetails.FetchSingle(universe.UniverseId);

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
