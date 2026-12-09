using Seastrap.Models.RobloxApi;

namespace Seastrap.Models.Entities
{
    public class UserDetails
    {
        private static List<UserDetails> _cache { get; set; } = new();

        // Fetch is called from the rich-presence thread and UI code;
        // the cache list must not be mutated/enumerated unsynchronised
        private static readonly object _cacheLock = new();

        private GetUserResponse _data = new();
        public GetUserResponse Data { get => _data; set => _data = value ?? new GetUserResponse(); }

        private ThumbnailResponse _thumbnail = new();
        public ThumbnailResponse Thumbnail { get => _thumbnail; set => _thumbnail = value ?? new ThumbnailResponse(); }

        public static async Task<UserDetails> Fetch(long id)
        {
            lock (_cacheLock)
            {
                var cached = _cache.FirstOrDefault(x => x.Data?.Id == id);

                if (cached is not null)
                    return cached;
            }

            var userResponse = await Http.GetJson<GetUserResponse>($"https://users.roblox.com/v1/users/{id}");

            if (userResponse is null)
                throw new InvalidHTTPResponseException("Roblox API for User Details returned invalid data");

            // we can remove '-headshot' from the url if we want a full avatar picture
            var thumbnailResponse = await Http.GetJson<ApiArrayResponse<ThumbnailResponse>>($"https://thumbnails.roblox.com/v1/users/avatar-headshot?userIds={id}&size=180x180&format=Png&isCircular=false");

            if (thumbnailResponse?.Data is null || !thumbnailResponse.Data.Any())
                throw new InvalidHTTPResponseException("Roblox API for Thumbnails returned invalid data");

            var details = new UserDetails
            {
                Data = userResponse,
                Thumbnail = thumbnailResponse.Data.First()
            };

            lock (_cacheLock)
            {
                var existing = _cache.FirstOrDefault(x => x.Data?.Id == id);

                if (existing is not null)
                    return existing;

                _cache.Add(details);
            }

            return details;
        }
    }
}
