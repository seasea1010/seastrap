namespace Seastrap.Enums
{
    /// <summary>Which service resolves a Roblox server IP to a region.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ServerLocationProvider
    {
        /// <summary>ipinfo.io (default, no key needed).</summary>
        IpInfo,

        /// <summary>ipgeolocation.io (requires the user's own API key).</summary>
        IpGeolocation
    }
}
