using Microsoft.Win32;

namespace Seastrap.Utility
{
    internal sealed class ChannelProbeResult
    {
        public string Channel { get; init; } = String.Empty;

        /// <summary>True when the client-version API answered with a
        /// usable GUID for this channel.</summary>
        public bool Accessible { get; init; }

        public string VersionGuid { get; init; } = String.Empty;
        public string Version { get; init; } = String.Empty;

        /// <summary>HTTP status when the API refused (401/403/404 for
        /// channels that are not public), 0 on network failure.</summary>
        public int StatusCode { get; init; }
    }

    /// <summary>
    /// Item 15: Roblox deployment channel switching (production, zbeta,
    /// zliveforbeta, zlive, zcanary - the era prefixes the CDN probe
    /// already knows). The bootstrapper resolves the channel from the
    /// -channel argument, then the launch URI, then
    /// HKCU\SOFTWARE\ROBLOX Corporation\Environments\RobloxPlayer\Channel
    /// ("www.roblox.com"), and writes the channel it used back to that
    /// registry value. Switching therefore means: probe the channel's
    /// client-version endpoint first (most non-production channels are
    /// not public and answer 401/403/404 - that is reported, not
    /// bypassed), then deploy once with -channel so the bootstrapper
    /// itself records the switch. A version pin outranks the channel in
    /// the bootstrapper, so the UI refuses to switch while pinned
    /// instead of pretending the channel took effect.
    /// </summary>
    internal static class VersionChannelService
    {
        private const string LOG_IDENT = "VersionChannelService";
        private const string ChannelKeyPath = @"SOFTWARE\ROBLOX Corporation\Environments\RobloxPlayer\Channel";
        private const string ChannelValueName = "www.roblox.com";

        public static readonly string[] KnownChannels =
        {
            "production", "zliveforbeta", "zbeta", "zlive", "zcanary"
        };

        public static bool IsKnownChannel(string? channel)
            => channel is not null
                && KnownChannels.Contains(channel.Trim().ToLowerInvariant());

        /// <summary>The channel recorded in the registry, or
        /// "production" when none is recorded (the bootstrapper's
        /// default). Read-only: only a deployment writes this.</summary>
        public static string GetRecordedChannel()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(ChannelKeyPath);

                if (key?.GetValue(ChannelValueName) is string value
                    && !String.IsNullOrWhiteSpace(value))
                    return value.Trim().ToLowerInvariant();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the recorded channel");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return "production";
        }

        /// <summary>
        /// Restores a previously recorded channel value. Used only to
        /// roll back a failed switch deployment, so a channel that
        /// never actually deployed is not left recorded for the next
        /// launch. Production is recorded as the empty string, exactly
        /// as the bootstrapper writes it.
        /// </summary>
        public static bool RestoreRecordedChannel(string channel)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(ChannelKeyPath);
                key.SetValue(ChannelValueName,
                    String.Equals(channel, "production", StringComparison.OrdinalIgnoreCase)
                        ? String.Empty
                        : channel.ToLowerInvariant());
                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to restore the recorded channel");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        /// <summary>
        /// Asks the official client-version API what this channel
        /// currently serves. No credentials are sent; a channel Roblox
        /// does not serve publicly simply refuses, and that refusal is
        /// the answer shown to the user.
        /// </summary>
        public static async Task<ChannelProbeResult> ProbeAsync(
            string channel, CancellationToken cancellationToken = default)
        {
            channel = (channel ?? String.Empty).Trim().ToLowerInvariant();

            if (!IsKnownChannel(channel))
                return new ChannelProbeResult { Channel = channel, Accessible = false };

            string path = "/v2/client-version/WindowsPlayer";

            if (channel != "production")
                path += $"/channel/{Uri.EscapeDataString(channel)}";

            foreach (string host in new[]
            {
                "https://clientsettingscdn.roblox.com",
                "https://clientsettings.roblox.com"
            })
            {
                try
                {
                    using var response = await App.HttpClient.GetAsync(
                        host + path, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

                    if (!response.IsSuccessStatusCode)
                    {
                        // a refusal is definitive for this channel;
                        // trying the mirror would only repeat it
                        return new ChannelProbeResult
                        {
                            Channel = channel,
                            Accessible = false,
                            StatusCode = (int)response.StatusCode
                        };
                    }

                    // bounded read: checking the length after
                    // ReadAsStringAsync buffered the whole body first
                    string json;
                    await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
                    using (var buffer = new MemoryStream())
                    {
                        byte[] chunk = new byte[8192];
                        int read;

                        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
                        {
                            if (buffer.Length + read > 64 * 1024)
                                return new ChannelProbeResult { Channel = channel, Accessible = false };

                            buffer.Write(chunk, 0, read);
                        }

                        json = Encoding.UTF8.GetString(buffer.ToArray());
                    }

                    var info = JsonSerializer.Deserialize<ClientVersion>(json);

                    if (info is null || !InstanceManager.IsUsableVersionGuid(info.VersionGuid))
                        return new ChannelProbeResult { Channel = channel, Accessible = false };

                    return new ChannelProbeResult
                    {
                        Channel = channel,
                        Accessible = true,
                        VersionGuid = info.VersionGuid.ToLowerInvariant(),
                        Version = new string((info.Version ?? String.Empty)
                            .Where(c => !Char.IsControl(c)).Take(64).ToArray()).Trim()
                    };
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Channel probe for {channel} failed on {host}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    // network failure on one host: try the mirror
                }
            }

            return new ChannelProbeResult { Channel = channel, Accessible = false, StatusCode = 0 };
        }
    }
}
