namespace Seastrap.Models.APIs.Roblox
{
    /// <summary>
    /// Roblox.Web.Responses.Thumbnails.ThumbnailResponse
    /// </summary>
    public class ThumbnailResponse
    {
        [JsonPropertyName("requestId")]
        private string _requestId = string.Empty;
        public string RequestId { get => _requestId; set => _requestId = value ?? string.Empty; }

        [JsonPropertyName("errorCode")]
        public int ErrorCode { get; set; } = 0;

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; } = null;

        [JsonPropertyName("targetId")]
        public long TargetId { get; set; }

        /// <summary>
        /// Valid states:
        /// - Error
        /// - Completed
        /// - InReview
        /// - Pending
        /// - Blocked
        /// - TemporarilyUnavailable
        /// </summary>
        [JsonPropertyName("state")]
        private string _state = string.Empty;
        public string State { get => _state; set => _state = value ?? string.Empty; }

        [JsonPropertyName("imageUrl")]
        public string? ImageUrl { get; set; }
    }
}
