namespace Seastrap.Enums
{
    /// <summary>Which service resolves a Roblox server IP to a region.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ServerLocationProvider
    {
        /// <summary>ipinfo.io (default, no key needed).</summary>
        [EnumName(StaticName = "ipinfo.io")]
        IpInfo,

        /// <summary>ipgeolocation.io (requires the user's own API key).</summary>
        [EnumName(StaticName = "ipgeolocation.io")]
        IpGeolocation
    }
}
