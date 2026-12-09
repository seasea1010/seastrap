namespace Seastrap.Models.Entities
{
    /// <summary>
    /// Explicit loading. Load from cache before and after a fetch.
    /// </summary>
    public class UniverseDetails
    {
        private static List<UniverseDetails> _cache { get; set; } = new();

        // FetchBulk is called concurrently from statistics, server history,
        // rich presence and place resolution; the cache list must not be
        // mutated or enumerated unsynchronised
        private static readonly object _cacheLock = new();

        private GameDetailResponse _data = new();
        public GameDetailResponse Data { get => _data; set => _data = value ?? new GameDetailResponse(); }

        /// <summary>
        /// Returns data for a 128x128 icon
        /// </summary>
        private ThumbnailResponse _thumbnail = new();
        public ThumbnailResponse Thumbnail { get => _thumbnail; set => _thumbnail = value ?? new ThumbnailResponse(); }

        public static UniverseDetails? LoadFromCache(long id)
        {
            lock (_cacheLock)
            {
                return _cache.FirstOrDefault(x => x.Data?.Id == id);
            }
        }

        public static Task FetchSingle(long id) => FetchBulk(id.ToString());

        public static async Task FetchBulk(string ids)
        {
            if (String.IsNullOrWhiteSpace(ids))
                return;

            var gameDetailResponse = await Http.GetJson<ApiArrayResponse<GameDetailResponse>>($"https://games.roblox.com/v1/games?universeIds={ids}");

            if (!gameDetailResponse.Data.Any())
                return;

            var universeThumbnailResponse = await Http.GetJson<ApiArrayResponse<ThumbnailResponse>>($"https://thumbnails.roblox.com/v1/games/icons?universeIds={ids}&returnPolicy=PlaceHolder&size=128x128&format=Png&isCircular=false");

            // thumbnails are decorative: a missing/empty thumbnail
            // response must not discard the game details already fetched

            foreach (string strId in ids.Split(','))
            {
                if (!long.TryParse(strId, out long id) || id <= 0)
                    continue;

                var data = gameDetailResponse.Data.FirstOrDefault(x => x is not null && x.Id == id);
                var thumbnail = universeThumbnailResponse.Data.FirstOrDefault(x => x is not null && x.TargetId == id);

                // one universe missing from the details response must not
                // abort the whole batch (and with it every name/icon); a
                // missing thumbnail only loses the icon
                if (data is null)
                    continue;

                lock (_cacheLock)
                {
                    var existing = _cache.FirstOrDefault(x => x.Data?.Id == id);

                    if (existing is null)
                    {
                        _cache.Add(new UniverseDetails
                        {
                            Data = data,
                            Thumbnail = thumbnail!,
                        });
                    }
                    else
                    {
                        // refresh in place instead of piling up duplicates
                        // or serving the first fetch's name/icon forever
                        existing.Data = data;

                        if (thumbnail is not null)
                            existing.Thumbnail = thumbnail;
                    }
                }
            }
        }
    }
}
