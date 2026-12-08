using System.Security.Cryptography;

using ICSharpCode.SharpZipLib.Zip;

namespace Seastrap.Utility
{
    /// <summary>
    /// Community-archive fallback chain for the downgrader, used
    /// ONLY when the Roblox CDN no longer serves a version's
    /// package manifest.
    ///
    /// Sources are tried in order of trust/coverage; a source that
    /// does not hold the version, fails to download, or fails
    /// integrity verification falls through to the next one, and
    /// the current install stays untouched until one source has
    /// fully verified and deployed:
    ///
    ///  1. Internet Archive "Roblox Desktop Archive" item
    ///     (archive.org/details/roblox-desktop-archive): one full
    ///     Player zip per GUID, size + MD5/SHA-1 published in its
    ///     metadata API. Coverage roughly engine 682 (July 2025)
    ///     onward.
    ///  2. Other known Internet Archive items holding old clients
    ///     (roblox-2020, roblox-2019-client-versions-alco-rs-11,
    ///     old-roblox-versions), checked the same way.
    ///  3. Wayback Machine snapshots of the CDN itself: the
    ///     archived rbxPkgManifest plus each archived package,
    ///     every package verified against the manifest's MD5
    ///     signature and packed size, extracted with the normal
    ///     package directory map.
    ///  4. The CedarCoder1 Roblox-Versions-Archive index
    ///     (github.com/CedarCoder1/Roblox-Versions-Archive), whose
    ///     rows link some builds to Google Drive. No hashes are
    ///     published, so this is last: ZipSafety, size sanity and
    ///     the completeness check are all that can be verified.
    ///
    /// Deployment is staged for every source: download to a
    /// partial file, verify, validate the zip (ZipSafety),
    /// extract into a staging folder, run the same completeness
    /// criteria the bootstrapper uses, and only then move it into
    /// Versions\&lt;guid&gt;.
    /// </summary>
    internal static class ArchiveVersionService
    {
        private const string LOG_IDENT = "ArchiveVersionService";
        private const long MaxMetadataBytes = 16 * 1024 * 1024;
        private const long MaxArchiveBytes = 1536L * 1024 * 1024;
        private const int MaxEntries = 200_000;
        private const long MaxUncompressedBytes = 4L * 1024 * 1024 * 1024;

        // archive.org / Google Drive redirect downloads, and a full
        // client zip is hundreds of MB, so this needs its own
        // client instead of the shared 30-second one
        private static readonly HttpClient Http = new()
        {
            Timeout = TimeSpan.FromMinutes(30)
        };

        public sealed class ArchiveCandidate
        {
            public string SourceName { get; set; } = String.Empty;
            public long Size { get; set; }

            internal Func<string, Action<long, long>?, CancellationToken, Task<bool>> Deploy { get; set; } = null!;
        }

        public sealed class ArchiveResult
        {
            public bool Success { get; set; }
            public string SourceName { get; set; } = String.Empty;
        }

        private interface IArchiveSource
        {
            string Name { get; }
            Task<ArchiveCandidate?> ProbeAsync(string versionGuid, CancellationToken cancellationToken);
        }

        private static readonly IArchiveSource[] Sources =
        {
            new InternetArchiveItemSource("roblox-desktop-archive", "Internet Archive (Roblox Desktop Archive)"),
            new InternetArchiveItemSource("roblox-2020", "Internet Archive (roblox-2020)"),
            new InternetArchiveItemSource("roblox-2019-client-versions-alco-rs-11", "Internet Archive (Roblox 2019 Client Versions)"),
            new InternetArchiveItemSource("old-roblox-versions", "Internet Archive (old-roblox-versions)"),
            new WaybackCdnSource(),
            new CedarCoderDriveSource()
        };

        /// <summary>
        /// Probes every source (metadata/index lookups only, no big
        /// downloads) and returns the ones holding this version, in
        /// chain order, so the UI can name them before confirming.
        /// </summary>
        public static async Task<List<ArchiveCandidate>> ProbeChainAsync(
            string versionGuid, CancellationToken cancellationToken = default)
        {
            var candidates = new List<ArchiveCandidate>();

            if (!InstanceManager.IsUsableVersionGuid(versionGuid))
                return candidates;

            foreach (var source in Sources)
            {
                try
                {
                    var candidate = await source.ProbeAsync(versionGuid, cancellationToken);

                    if (candidate is not null)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Source '{source.Name}' holds {versionGuid}");
                        candidates.Add(candidate);
                    }
                    else
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Source '{source.Name}' does not hold {versionGuid}");
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Probing source '{source.Name}' failed; continuing down the chain");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            return candidates;
        }

        /// <summary>
        /// Attempts each candidate in order until one fully
        /// verifies and deploys. Progress is
        /// (sourceName, downloadedBytes, totalBytes); extraction and
        /// verification report downloadedBytes as -1.
        /// </summary>
        public static async Task<ArchiveResult> DeployChainAsync(
            string versionGuid,
            List<ArchiveCandidate> candidates,
            Action<string, long, long>? progress = null,
            CancellationToken cancellationToken = default)
        {
            string targetDirectory = Path.Combine(Paths.Versions, versionGuid);

            foreach (var candidate in candidates)
            {
                if (IsCompletePlayerFolder(targetDirectory))
                    return new ArchiveResult { Success = true, SourceName = candidate.SourceName };

                App.Logger.WriteLine(LOG_IDENT, $"Trying source '{candidate.SourceName}' for {versionGuid}");

                try
                {
                    bool deployed = await candidate.Deploy(
                        versionGuid,
                        (downloaded, total) => progress?.Invoke(candidate.SourceName, downloaded, total),
                        cancellationToken);

                    if (deployed && IsCompletePlayerFolder(targetDirectory))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Source '{candidate.SourceName}' provided {versionGuid}");
                        return new ArchiveResult { Success = true, SourceName = candidate.SourceName };
                    }

                    App.Logger.WriteLine(LOG_IDENT, $"Source '{candidate.SourceName}' failed for {versionGuid}; trying the next source");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Source '{candidate.SourceName}' threw for {versionGuid}; trying the next source");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            App.Logger.WriteLine(LOG_IDENT, $"No archive source could provide {versionGuid}");
            return new ArchiveResult { Success = false };
        }

        /// <summary>
        /// Same launchability criteria as
        /// Bootstrapper.IsVersionComplete for the Player.
        /// </summary>
        public static bool IsCompletePlayerFolder(string directory)
        {
            try
            {
                if (String.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                    return false;

                if (!File.Exists(Path.Combine(directory, "RobloxPlayerBeta.exe")))
                    return false;

                if (!File.Exists(Path.Combine(directory, "AppSettings.xml")))
                    return false;

                string platformContent = Path.Combine(directory, "PlatformContent", "pc");

                if (!Directory.Exists(platformContent) || !Directory.EnumerateFileSystemEntries(platformContent).Any())
                    return false;

                string content = Path.Combine(directory, "content");

                if (!Directory.Exists(content) || !Directory.EnumerateFileSystemEntries(content).Any())
                    return false;

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not verify {directory}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        // ---- shared download / staging helpers ----

        /// <summary>
        /// Downloads a single full-client zip, verifying size and
        /// whichever hashes are supplied (empty = not published),
        /// then stages and deploys it.
        /// </summary>
        private static async Task<bool> DeploySingleZipAsync(
            string versionGuid,
            string url,
            long expectedSize,
            string md5Hex,
            string sha1Hex,
            Action<long, long>? progress,
            CancellationToken cancellationToken)
        {
            string stamp = Guid.NewGuid().ToString("N")[..8];
            string partialPath = Path.Combine(Paths.Downloads, $"archive-{versionGuid}-{stamp}.zip.partial");

            try
            {
                Directory.CreateDirectory(Paths.Downloads);
                Directory.CreateDirectory(Paths.Versions);

                if (!await DownloadVerifiedAsync(url, partialPath, expectedSize, md5Hex, sha1Hex, progress, cancellationToken))
                    return false;

                progress?.Invoke(-1, expectedSize);
                return await StageAndMoveAsync(versionGuid, partialPath, stamp, cancellationToken);
            }
            finally
            {
                TryDeleteFile(partialPath);
            }
        }

        private static async Task<bool> DownloadVerifiedAsync(
            string url,
            string partialPath,
            long expectedSize,
            string md5Hex,
            string sha1Hex,
            Action<long, long>? progress,
            CancellationToken cancellationToken)
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            // an HTML interstitial (e.g. a Drive confirmation page)
            // is not a zip, whatever the status code says
            string? mediaType = response.Content.Headers.ContentType?.MediaType;

            if (mediaType is not null && mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Download from {url} returned an HTML page instead of a zip");
                return false;
            }

            using var md5 = MD5.Create();
            using var sha1 = SHA1.Create();
            long downloaded = 0;
            long cap = expectedSize > 0 ? expectedSize : MaxArchiveBytes;

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var destination = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                int read;

                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    downloaded += read;

                    if (downloaded > cap || downloaded > MaxArchiveBytes)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Download from {url} exceeded its expected size");
                        return false;
                    }

                    md5.TransformBlock(buffer, 0, read, null, 0);
                    sha1.TransformBlock(buffer, 0, read, null, 0);
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    progress?.Invoke(downloaded, expectedSize);
                }
            }

            if (expectedSize > 0 && downloaded != expectedSize)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Download from {url} ended at {downloaded} of {expectedSize} bytes");
                return false;
            }

            md5.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            sha1.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

            if (!String.IsNullOrEmpty(md5Hex)
                && !String.Equals(Convert.ToHexString(md5.Hash!), md5Hex, StringComparison.OrdinalIgnoreCase))
            {
                App.Logger.WriteLine(LOG_IDENT, $"MD5 mismatch for download from {url}");
                return false;
            }

            if (!String.IsNullOrEmpty(sha1Hex)
                && !String.Equals(Convert.ToHexString(sha1.Hash!), sha1Hex, StringComparison.OrdinalIgnoreCase))
            {
                App.Logger.WriteLine(LOG_IDENT, $"SHA-1 mismatch for download from {url}");
                return false;
            }

            App.Logger.WriteLine(LOG_IDENT, $"Verified download from {url} ({downloaded} bytes)");
            return true;
        }

        /// <summary>
        /// Validates and extracts a full-client zip into staging,
        /// checks completeness, then moves it into place. The zip
        /// may hold the build at its root or inside a single
        /// version-&lt;guid&gt; folder.
        /// </summary>
        private static async Task<bool> StageAndMoveAsync(
            string versionGuid, string zipPath, string stamp, CancellationToken cancellationToken)
        {
            string stagingDirectory = Path.Combine(Paths.Versions, $"{versionGuid}.archive-staging-{stamp}");

            try
            {
                if (!ZipSafety.ValidateArchive(zipPath, MaxEntries, MaxUncompressedBytes, LOG_IDENT))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Archive zip for {versionGuid} failed safety validation");
                    return false;
                }

                Directory.CreateDirectory(stagingDirectory);

                var fastZip = new FastZip();
                await Task.Run(() => fastZip.ExtractZip(zipPath, stagingDirectory, null), cancellationToken);

                string extractedRoot = stagingDirectory;

                if (!File.Exists(Path.Combine(extractedRoot, "RobloxPlayerBeta.exe")))
                {
                    string nested = Path.Combine(stagingDirectory, versionGuid);

                    if (File.Exists(Path.Combine(nested, "RobloxPlayerBeta.exe")))
                        extractedRoot = nested;
                }

                if (!IsCompletePlayerFolder(extractedRoot))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Archived build {versionGuid} is incomplete after extraction; not deploying");
                    return false;
                }

                return MoveIntoPlace(extractedRoot, Path.Combine(Paths.Versions, versionGuid), stamp);
            }
            finally
            {
                TryDeleteDirectory(stagingDirectory);
            }
        }

        private static bool MoveIntoPlace(string extractedRoot, string targetDirectory, string stamp)
        {
            if (IsCompletePlayerFolder(targetDirectory))
                return true;

            string? displaced = null;

            try
            {
                if (Directory.Exists(targetDirectory))
                {
                    // an incomplete folder for this GUID: move it aside
                    // first so a failed move can put it back
                    displaced = targetDirectory + ".incomplete-" + stamp;
                    Directory.Move(targetDirectory, displaced);
                }

                Directory.Move(extractedRoot, targetDirectory);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to move archived build into {targetDirectory}");
                App.Logger.WriteException(LOG_IDENT, ex);

                if (displaced is not null && !Directory.Exists(targetDirectory) && Directory.Exists(displaced))
                {
                    try
                    {
                        Directory.Move(displaced, targetDirectory);
                    }
                    catch (Exception rollbackEx)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Failed to restore the displaced folder");
                        App.Logger.WriteException(LOG_IDENT, rollbackEx);
                    }
                }

                return false;
            }

            if (displaced is not null)
                TryDeleteDirectory(displaced);

            return IsCompletePlayerFolder(targetDirectory);
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not delete {path}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, true);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not delete {path}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        // ---- source 1/2: Internet Archive items ----

        private sealed class InternetArchiveItemSource : IArchiveSource
        {
            private readonly string _itemId;

            public string Name { get; }

            public InternetArchiveItemSource(string itemId, string name)
            {
                _itemId = itemId;
                Name = name;
            }

            private sealed class MetadataResponse
            {
                [JsonPropertyName("files")]
                public List<MetadataFile>? Files { get; set; }
            }

            private sealed class MetadataFile
            {
                [JsonPropertyName("name")]
                public string? Name { get; set; }

                // archive.org usually reports this as a string, but
                // be tolerant of a bare number
                [JsonPropertyName("size")]
                public JsonElement Size { get; set; }

                [JsonPropertyName("md5")]
                public string? Md5 { get; set; }

                [JsonPropertyName("sha1")]
                public string? Sha1 { get; set; }
            }

            public async Task<ArchiveCandidate?> ProbeAsync(string versionGuid, CancellationToken cancellationToken)
            {
                using var response = await Http.GetAsync(
                    $"https://archive.org/metadata/{_itemId}",
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                response.EnsureSuccessStatusCode();

                if (response.Content.Headers.ContentLength is > MaxMetadataBytes)
                    throw new InvalidDataException("Archive metadata is unexpectedly large");

                string json = await response.Content.ReadAsStringAsync(cancellationToken);
                var metadata = JsonSerializer.Deserialize<MetadataResponse>(json);
                string wanted = versionGuid + ".zip";

                foreach (var file in metadata?.Files ?? new List<MetadataFile>())
                {
                    if (!String.Equals(file.Name, wanted, StringComparison.OrdinalIgnoreCase))
                        continue;

                    long size = file.Size.ValueKind switch
                    {
                        JsonValueKind.Number when file.Size.TryGetInt64(out long number) => number,
                        JsonValueKind.String when Int64.TryParse(file.Size.GetString(), out long parsed) => parsed,
                        _ => 0
                    };

                    if (size <= 0 || size > MaxArchiveBytes)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Archive entry {wanted} in {_itemId} has an unusable size");
                        return null;
                    }

                    string url = $"https://archive.org/download/{_itemId}/{wanted}";
                    string md5 = file.Md5 ?? String.Empty;
                    string sha1 = file.Sha1 ?? String.Empty;

                    return new ArchiveCandidate
                    {
                        SourceName = Name,
                        Size = size,
                        Deploy = (guid, progress, token) =>
                            DeploySingleZipAsync(guid, url, size, md5, sha1, progress, token)
                    };
                }

                return null;
            }
        }

        // ---- source 3: Wayback Machine CDN snapshots ----

        private sealed class WaybackCdnSource : IArchiveSource
        {
            public string Name => "Wayback Machine (CDN snapshot)";

            private sealed class AvailabilityResponse
            {
                [JsonPropertyName("archived_snapshots")]
                public AvailabilitySnapshots? Snapshots { get; set; }
            }

            private sealed class AvailabilitySnapshots
            {
                [JsonPropertyName("closest")]
                public AvailabilitySnapshot? Closest { get; set; }
            }

            private sealed class AvailabilitySnapshot
            {
                [JsonPropertyName("available")]
                public bool Available { get; set; }

                [JsonPropertyName("url")]
                public string? Url { get; set; }

                [JsonPropertyName("timestamp")]
                public string? Timestamp { get; set; }
            }

            private static async Task<AvailabilitySnapshot?> FindSnapshotAsync(string originalUrl, CancellationToken cancellationToken)
            {
                string api = "https://archive.org/wayback/available?url=" + Uri.EscapeDataString(originalUrl);

                using var response = await Http.GetAsync(api, cancellationToken);
                response.EnsureSuccessStatusCode();

                string json = await response.Content.ReadAsStringAsync(cancellationToken);
                var data = JsonSerializer.Deserialize<AvailabilityResponse>(json);
                var closest = data?.Snapshots?.Closest;

                return closest is { Available: true } && !String.IsNullOrEmpty(closest.Timestamp)
                    ? closest
                    : null;
            }

            private static string SnapshotUrl(string timestamp, string originalUrl)
                => $"https://web.archive.org/web/{timestamp}id_/{originalUrl}";

            public async Task<ArchiveCandidate?> ProbeAsync(string versionGuid, CancellationToken cancellationToken)
            {
                string manifestUrl = $"https://setup.rbxcdn.com/{versionGuid}-rbxPkgManifest.txt";
                var snapshot = await FindSnapshotAsync(manifestUrl, cancellationToken);

                if (snapshot is null)
                    return null;

                string timestamp = snapshot.Timestamp!;

                return new ArchiveCandidate
                {
                    SourceName = Name,
                    Size = 0,
                    Deploy = (guid, progress, token) => DeployAsync(guid, timestamp, progress, token)
                };
            }

            private async Task<bool> DeployAsync(
                string versionGuid, string timestamp, Action<long, long>? progress, CancellationToken cancellationToken)
            {
                string manifestUrl = $"https://setup.rbxcdn.com/{versionGuid}-rbxPkgManifest.txt";
                string manifestData = await Http.GetStringAsync(SnapshotUrl(timestamp, manifestUrl), cancellationToken);
                var manifest = new PackageManifest(manifestData);

                if (manifest.Count == 0 || !manifest.Exists(x => x.Name == "RobloxApp.zip"))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Wayback manifest for {versionGuid} is not a Player manifest");
                    return false;
                }

                var packageMap = new Seastrap.AppData.RobloxPlayerData(false).PackageDirectoryMap;
                long totalPacked = manifest.Sum(x => (long)x.PackedSize);
                long downloadedTotal = 0;
                string stamp = Guid.NewGuid().ToString("N")[..8];
                string stagingDirectory = Path.Combine(Paths.Versions, $"{versionGuid}.archive-staging-{stamp}");

                try
                {
                    Directory.CreateDirectory(Paths.Downloads);
                    Directory.CreateDirectory(stagingDirectory);

                    foreach (var package in manifest)
                    {
                        // package names go into URLs and folder paths;
                        // neither may carry traversal from a malformed
                        // archived manifest
                        if (!Regex.IsMatch(package.Name, @"^[A-Za-z0-9._-]+$")
                            || !Regex.IsMatch(package.Signature, @"^[0-9a-fA-F]{32}$")
                            || package.PackedSize <= 0)
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"Wayback manifest entry '{package.Name}' is unusable");
                            return false;
                        }

                        if (!packageMap.TryGetValue(package.Name, out string? packageDir))
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"No known folder for package {package.Name}; cannot deploy from Wayback");
                            return false;
                        }

                        string packageUrl = $"https://setup.rbxcdn.com/{versionGuid}-{package.Name}";
                        string partialPath = Path.Combine(Paths.Downloads, $"archive-{versionGuid}-{package.Name}-{stamp}.partial");

                        try
                        {
                            long baseDownloaded = downloadedTotal;

                            // the signature is the package's MD5, so
                            // this verifies exactly like a CDN deploy
                            if (!await DownloadVerifiedAsync(
                                    SnapshotUrl(timestamp, packageUrl),
                                    partialPath,
                                    package.PackedSize,
                                    package.Signature,
                                    String.Empty,
                                    (downloaded, _) => progress?.Invoke(baseDownloaded + downloaded, totalPacked),
                                    cancellationToken))
                            {
                                return false;
                            }

                            downloadedTotal += package.PackedSize;
                            progress?.Invoke(-1, totalPacked);

                            if (!ZipSafety.ValidateArchive(
                                    partialPath, MaxEntries, MaxUncompressedBytes, LOG_IDENT,
                                    allowLeadingRootSeparator: true))
                            {
                                App.Logger.WriteLine(LOG_IDENT, $"Wayback package {package.Name} failed safety validation");
                                return false;
                            }

                            string destination = Path.Combine(stagingDirectory, packageDir);
                            Directory.CreateDirectory(destination);

                            var fastZip = new FastZip();
                            await Task.Run(() => fastZip.ExtractZip(partialPath, destination, null), cancellationToken);
                        }
                        finally
                        {
                            TryDeleteFile(partialPath);
                        }
                    }

                    if (!IsCompletePlayerFolder(stagingDirectory))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Wayback build {versionGuid} is incomplete after extraction; not deploying");
                        return false;
                    }

                    return MoveIntoPlace(stagingDirectory, Path.Combine(Paths.Versions, versionGuid), stamp);
                }
                finally
                {
                    TryDeleteDirectory(stagingDirectory);
                }
            }
        }

        // ---- source 4: CedarCoder index -> Google Drive ----

        private sealed class CedarCoderDriveSource : IArchiveSource
        {
            public string Name => "CedarCoder archive (Google Drive)";

            private const string IndexUrl =
                "https://raw.githubusercontent.com/CedarCoder1/Roblox-Versions-Archive/main/csv/WinPlayer.csv";

            public async Task<ArchiveCandidate?> ProbeAsync(string versionGuid, CancellationToken cancellationToken)
            {
                using var response = await Http.GetAsync(IndexUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();

                if (response.Content.Headers.ContentLength is > MaxMetadataBytes)
                    throw new InvalidDataException("Archive index is unexpectedly large");

                string csv = await response.Content.ReadAsStringAsync(cancellationToken);

                foreach (string line in csv.Split('\n'))
                {
                    // Version,Version Code,Release Date,Notes,Link
                    // (notes may contain commas, so split from both ends)
                    string[] parts = line.Trim().Split(',');

                    if (parts.Length < 5)
                        continue;

                    string rowGuid = parts[0].Trim();
                    string link = parts[^1].Trim();

                    // index GUIDs are sometimes truncated, so accept
                    // a prefix match either way
                    bool matches = String.Equals(rowGuid, versionGuid, StringComparison.OrdinalIgnoreCase)
                        || (rowGuid.Length >= 12 && versionGuid.StartsWith(rowGuid, StringComparison.OrdinalIgnoreCase));

                    if (!matches)
                        continue;

                    var driveMatch = Regex.Match(link, @"drive\.google\.com/file/d/([A-Za-z0-9_-]+)");

                    if (!driveMatch.Success)
                        continue;

                    string fileId = driveMatch.Groups[1].Value;
                    string url = $"https://drive.usercontent.google.com/download?id={fileId}&export=download&confirm=t";

                    return new ArchiveCandidate
                    {
                        SourceName = Name,
                        Size = 0,
                        // no published hashes for this source: size
                        // cap, ZipSafety and completeness only
                        Deploy = (guid, progress, token) =>
                            DeploySingleZipAsync(guid, url, 0, String.Empty, String.Empty, progress, token)
                    };
                }

                return null;
            }
        }
    }
}
