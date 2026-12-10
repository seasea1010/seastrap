using System.Net.Sockets;

namespace Seastrap.Utility.Diagnostics
{
    public sealed class NetworkProbeResult
    {
        public string Name { get; init; } = String.Empty;
        public string Url { get; init; } = String.Empty;
        public bool Reachable { get; init; }
        public int? StatusCode { get; init; }
        public double? LatencyMs { get; init; }
        public double? DnsMs { get; init; }
        public string? Error { get; init; }
    }

    public sealed class NetworkDiagnosticsResult
    {
        public IReadOnlyList<NetworkProbeResult> Probes { get; init; } = Array.Empty<NetworkProbeResult>();
        /// <summary>Measured CDN download throughput, or null when it could not be measured.</summary>
        public double? DownloadMegabytesPerSecond { get; init; }
        public long DownloadBytesMeasured { get; init; }
        public string? SpeedNote { get; init; }
    }

    /// <summary>
    /// Item 83: reachability + latency for the same setup mirrors
    /// Deployment.InitializeConnectivity uses, plus the client
    /// settings CDN, and a capped real-download throughput probe
    /// against the setup CDN.
    ///
    /// Honest scope: latency is a full small-GET round trip
    /// (DNS+TCP+TLS+response, best of 2) because HttpClient does
    /// not expose per-phase timings; DNS resolution is timed
    /// separately. Throughput downloads at most
    /// <see cref="SpeedProbeMaxBytes"/> of the largest package of
    /// the currently installed Player build and then stops, so it
    /// is a short-burst figure, not a sustained-bandwidth test.
    /// No cookies or account data are sent: App.HttpClient is the
    /// unauthenticated client and every URL is a public CDN file.
    /// </summary>
    public static class NetworkDiagnosticsService
    {
        private const string LOG_IDENT = "NetworkDiagnosticsService";
        public const long SpeedProbeMaxBytes = 8L * 1024 * 1024;
        private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);

        private static readonly (string Name, string Url)[] Endpoints =
        {
            ("setup.rbxcdn.com", "https://setup.rbxcdn.com/versionStudio"),
            ("setup-aws.rbxcdn.com", "https://setup-aws.rbxcdn.com/versionStudio"),
            ("setup-ak.rbxcdn.com", "https://setup-ak.rbxcdn.com/versionStudio"),
            ("s3.amazonaws.com/setup.roblox.com", "https://s3.amazonaws.com/setup.roblox.com/versionStudio"),
            ("clientsettingscdn.roblox.com",
                "https://clientsettingscdn.roblox.com/v2/client-version/WindowsPlayer"),
        };

        public static async Task<NetworkDiagnosticsResult> RunAsync(CancellationToken cancellationToken = default)
        {
            // probes are independent; sequential probing meant five
            // dead endpoints took 5 x 2 x 15s before reporting.
            // Task.WhenAll keeps the endpoint order in the result.
            var probes = await Task.WhenAll(
                Endpoints.Select(endpoint => ProbeAsync(endpoint.Name, endpoint.Url, cancellationToken)));

            (double? mbps, long bytes, string? note) = await MeasureDownloadSpeedAsync(cancellationToken);

            return new NetworkDiagnosticsResult
            {
                Probes = probes,
                DownloadMegabytesPerSecond = mbps,
                DownloadBytesMeasured = bytes,
                SpeedNote = note
            };
        }

        private static async Task<NetworkProbeResult> ProbeAsync(string name, string url, CancellationToken cancellationToken)
        {
            double? dnsMs = null;
            try
            {
                string host = new Uri(url).Host;
                var dnsWatch = Stopwatch.StartNew();

                using var dnsTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                dnsTimeout.CancelAfter(ProbeTimeout);
                await Dns.GetHostAddressesAsync(host, dnsTimeout.Token);
                dnsWatch.Stop();
                dnsMs = dnsWatch.Elapsed.TotalMilliseconds;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new NetworkProbeResult
                {
                    Name = name, Url = url, Reachable = false,
                    Error = "DNS: timed out"
                };
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                return new NetworkProbeResult
                {
                    Name = name, Url = url, Reachable = false,
                    Error = $"DNS: {ex.Message}"
                };
            }

            double? best = null;
            int? status = null;
            string? error = null;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(ProbeTimeout);

                    var watch = Stopwatch.StartNew();
                    using var response = await App.HttpClient.GetAsync(
                        url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    // drain the (tiny) body so the timing covers the
                    // whole response, capped just in case
                    await DrainCappedAsync(response, 64 * 1024, timeout.Token);
                    watch.Stop();

                    status = (int)response.StatusCode;
                    if (response.IsSuccessStatusCode)
                    {
                        double ms = watch.Elapsed.TotalMilliseconds;
                        best = best is null ? ms : Math.Min(best.Value, ms);
                        error = null;
                    }
                    else
                    {
                        error = $"HTTP {(int)response.StatusCode}";
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    error = "Timed out";
                }
                catch (OperationCanceledException)
                {
                    // caller cancellation must not be reported as a
                    // probe failure (and must not start attempt two)
                    throw;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    App.Logger.WriteLine(LOG_IDENT, $"Probe of {name} failed");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            return new NetworkProbeResult
            {
                Name = name,
                Url = url,
                Reachable = best is not null,
                StatusCode = status,
                LatencyMs = best,
                DnsMs = dnsMs,
                Error = best is null ? error : null
            };
        }

        private static async Task<(double? Mbps, long Bytes, string? Note)> MeasureDownloadSpeedAsync(
            CancellationToken cancellationToken)
        {
            string guid = App.PlayerState.Prop.VersionGuid ?? "";
            if (!InstanceManager.IsUsableVersionGuid(guid))
                return (null, 0, "No installed Player version is recorded, so there is no known package to download.");

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));

                string manifestUrl =
                    $"https://setup.rbxcdn.com/channel/common/{guid}-rbxPkgManifest.txt";
                string manifestText;
                using (var manifestResponse = await App.HttpClient.GetAsync(
                           manifestUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token))
                {
                    if (!manifestResponse.IsSuccessStatusCode)
                        return (null, 0, $"Package manifest returned HTTP {(int)manifestResponse.StatusCode}.");

                    manifestText = await ReadCappedTextAsync(manifestResponse, 1024 * 1024, timeout.Token);
                }

                var manifest = new PackageManifest(manifestText);
                Package? largest = manifest
                    .Where(p => p.PackedSize > 0 && IsSafePackageName(p.Name))
                    .OrderByDescending(p => p.PackedSize)
                    .FirstOrDefault();

                if (largest is null)
                    return (null, 0, "The package manifest listed no downloadable package.");

                // packages live at {prefix}/{versionGuid}-{name};
                // the signature is only the MD5, not a URL (using it
                // returned HTTP 403)
                string packageUrl =
                    $"https://setup.rbxcdn.com/channel/common/{guid}-{largest.Name}";

                using var response = await App.HttpClient.GetAsync(
                    packageUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode)
                    return (null, 0, $"Package download returned HTTP {(int)response.StatusCode}.");

                // Time only the body transfer, not DNS/TLS/headers.
                var watch = Stopwatch.StartNew();
                long bytes = await DrainCappedAsync(response, SpeedProbeMaxBytes, timeout.Token);
                watch.Stop();

                if (bytes < 256 * 1024 || watch.Elapsed.TotalSeconds <= 0)
                    return (null, bytes, "Too little data arrived to measure throughput reliably.");

                double mbps = bytes / 1024.0 / 1024.0 / watch.Elapsed.TotalSeconds;
                return (mbps, bytes, null);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (null, 0, "The download probe timed out.");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Download speed probe failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                return (null, 0, ex.Message);
            }
        }

        /// <summary>Package names shape a URL; only plain file names are allowed.</summary>
        private static bool IsSafePackageName(string? name) =>
            !String.IsNullOrEmpty(name)
            && name.Length <= 128
            && name.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'z'
                or >= 'A' and <= 'Z' or '.' or '-' or '_');

        private static async Task<long> DrainCappedAsync(
            HttpResponseMessage response, long maxBytes, CancellationToken cancellationToken)
        {
            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            byte[] buffer = new byte[81920];
            long total = 0;

            while (total < maxBytes)
            {
                int wanted = (int)Math.Min(buffer.Length, maxBytes - total);
                int read = await stream.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken);
                if (read == 0)
                    break;
                total += read;
            }

            return total;
        }

        private static async Task<string> ReadCappedTextAsync(
            HttpResponseMessage response, long maxBytes, CancellationToken cancellationToken)
        {
            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var memory = new MemoryStream();
            byte[] buffer = new byte[81920];
            int read;

            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (memory.Length + read > maxBytes)
                    throw new InvalidDataException("Response exceeded the size cap.");
                memory.Write(buffer, 0, read);
            }

            return Encoding.UTF8.GetString(memory.ToArray());
        }
    }
}
