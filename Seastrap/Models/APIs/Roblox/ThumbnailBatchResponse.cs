namespace Seastrap.Models.APIs.Roblox
{
    internal class ThumbnailBatchResponse
    {
        private ThumbnailResponse[] _data = Array.Empty<ThumbnailResponse>();

        [JsonPropertyName("data")]
        public ThumbnailResponse[] Data
        {
            get => _data;
            set => _data = value is null
                ? Array.Empty<ThumbnailResponse>()
                : value.Where(x => x is not null).ToArray();
        }
    }
}
