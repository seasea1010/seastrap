namespace Seastrap.Models.APIs.Roblox
{
    /// <summary>
    /// Roblox.Web.WebAPI.Models.ApiArrayResponse
    /// </summary>
    public class ApiArrayResponse<T>
    {
        private IEnumerable<T> _data = Enumerable.Empty<T>();

        // a response with a missing/null data field must read as empty,
        // not as a null that crashes every consumer
        [JsonPropertyName("data")]
        public IEnumerable<T> Data
        {
            get => _data;
            set => _data = value is null
                ? Enumerable.Empty<T>()
                : value.Where(x => x is not null).ToList();
        }
    }
}
