using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Web;
using System.Windows.Media.Imaging;

using ICSharpCode.SharpZipLib.Zip;

namespace Seastrap
{
    public class OrcClientInfo
    {
        [JsonPropertyName("code")]
        public string Code { get; set; } = String.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = String.Empty;

        [JsonPropertyName("description")]
        public string Description { get; set; } = String.Empty;

        [JsonPropertyName("hasStudio")]
        public bool HasStudio { get; set; }

        [JsonPropertyName("file")]
        public string File { get; set; } = String.Empty;

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("helperRenamed")]
        public bool HelperRenamed { get; set; }
    }

    public class OrcManifest
    {
        [JsonPropertyName("engine")]
        public string Engine { get; set; } = String.Empty;

        [JsonPropertyName("maps")]
        public string Maps { get; set; } = String.Empty;

        [JsonPropertyName("engineSize")]
        public long EngineSize { get; set; }

        [JsonPropertyName("mapsSize")]
        public long MapsSize { get; set; }

        [JsonPropertyName("clients")]
        public List<OrcClientInfo> Clients { get; set; } = new();
    }

    public class GithubReleaseAsset
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = String.Empty;

        [JsonPropertyName("digest")]
        public string? Digest { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }
    }

    public class GithubReleaseInfo
    {
        [JsonPropertyName("assets")]
        public List<GithubReleaseAsset> Assets { get; set; } = new();
    }

    public class ClassicClientConfig
    {
        public class PlayerSection
        {
            public string ExecutableName { get; set; } = String.Empty;
            public string LaunchArguments { get; set; } = String.Empty;
            public bool Sensitive { get; set; }
        }

        public class StudioSection
        {
            public string Type { get; set; } = "None";
            public string ExecutableName { get; set; } = String.Empty;
            public string MFCExecutableName { get; set; } = String.Empty;
            public string QtExecutableName { get; set; } = String.Empty;
        }

        public class ServerSection
        {
            public string ExecutableName { get; set; } = String.Empty;
            public string LaunchArguments { get; set; } = String.Empty;
            public string Directory { get; set; } = "Player";
        }

        public string Name { get; set; } = String.Empty;
        public string Description { get; set; } = String.Empty;
        public string Domain { get; set; } = String.Empty;
        public PlayerSection Player { get; set; } = new();
        public StudioSection Studio { get; set; } = new();
        public ServerSection Server { get; set; } = new();
    }

    /// <summary>
    /// Downloads, verifies and launches the classic (2007-2017) clients from
    /// the ORC revival archive. Everything lives under Paths.Classic and runs
    /// against a local revival server only; nothing here talks to the modern
    /// Roblox deployment endpoints.
    ///
    /// Every downloaded asset is checked against the SHA-256 digest that
    /// GitHub's release API publishes for it before it is extracted, and the
    /// verified hash is kept in a small ledger file so later runs can tell
    /// what was actually installed.
    /// </summary>
    public static class ClassicClients
    {
        private const string LOG_IDENT = "ClassicClients";

        public const string ReleaseApiUrl = "https://api.github.com/repos/Orc-Archive/Orc-Voidstrap/releases/tags/v1";
        public const string DownloadBaseUrl = "https://github.com/Orc-Archive/Orc-Voidstrap/releases/download/v1/";
        public const ushort DefaultPort = 53640;
        public const string WebServerExeName = "VoidstrapClient.WebServer.exe";
        public const string ConfigFileName = "VoidstrapClient_Config.json";

        private const string LedgerFileName = "classic-state.json";
        private const string EngineAssetName = "engine.zip";
        private const string MapsAssetName = "maps.zip";
        private const string ManifestAssetName = "manifest.json";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static readonly HttpClient ProbeClient = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false
        })
        {
            Timeout = TimeSpan.FromSeconds(5)
        };

        private static OrcManifest? _catalogCache;
        private static Dictionary<string, string>? _assetHashCache;

        private static Process? _webServerProcess;

        public static string WebServerPath => Path.Combine(Paths.Classic, WebServerExeName);

        public static string PrivateKeyPath => Path.Combine(Paths.Classic, "data", "PrivateKey.pem");

        public static string MapsDirectory => Path.Combine(Paths.Classic, "maps");

        public static string ClientsDirectory => Path.Combine(Paths.Classic, "data", "clients");

        public static string ClientDirectory(string code) => Path.Combine(ClientsDirectory, code);

        public static string IconCacheDirectory => Path.Combine(Paths.Classic, "icons");

        public static string ClientIconCachePath(string code) => Path.Combine(IconCacheDirectory, code + ".png");

        /// <summary>
        /// Resolves the installed client's own player executable (the file
        /// whose embedded icon is the era's genuine artwork). Returns null
        /// when the client is not installed or its configuration cannot be
        /// read; never throws.
        /// </summary>
        public static string? GetClientPlayerExePath(string code)
        {
            try
            {
                var config = LoadClientConfig(code);

                if (config is null)
                    return null;

                return ResolveExecutable(ClientDirectory(code), "Player", config.Player.ExecutableName);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to resolve the player executable of client {code}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        /// <summary>
        /// Writes an extracted icon to the on-disk poster cache so the
        /// Manager page can show the client's genuine era artwork without
        /// re-extracting it on every load. Best effort: failures are logged
        /// and never propagated.
        /// </summary>
        public static void SaveClientIconCache(string code, BitmapSource icon)
        {
            try
            {
                Directory.CreateDirectory(IconCacheDirectory);

                using var stream = new FileStream(ClientIconCachePath(code), FileMode.Create, FileAccess.Write, FileShare.None);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(icon));
                encoder.Save(stream);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to cache the icon of client {code}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>
        /// Extracts the installed client's own player icon into the poster
        /// cache. Called after a successful install; best effort, never
        /// throws.
        /// </summary>
        public static void CacheClientIcon(string code)
        {
            try
            {
                string? exePath = GetClientPlayerExePath(code);

                if (exePath is null)
                    return;

                var icon = IconExtractor.GetJumboIcon(exePath);

                if (icon is not null)
                    SaveClientIconCache(code, icon);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to extract the icon of client {code}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        #region Release catalog and integrity

        public static async Task<Dictionary<string, string>> FetchReleaseHashesAsync(CancellationToken ct = default)
        {
            if (_assetHashCache is not null)
                return _assetHashCache;

            var release = await Http.GetJson<GithubReleaseInfo>(ReleaseApiUrl, ct);
            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var asset in release.Assets)
            {
                if (String.IsNullOrEmpty(asset.Digest))
                    continue;

                string digest = asset.Digest;

                if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    digest = digest["sha256:".Length..];

                hashes[asset.Name] = digest.ToLowerInvariant();
            }

            _assetHashCache = hashes;
            return hashes;
        }

        public static async Task<OrcManifest> FetchCatalogAsync(CancellationToken ct = default)
        {
            if (_catalogCache is not null)
                return _catalogCache;

            var hashes = await FetchReleaseHashesAsync(ct);

            if (!hashes.TryGetValue(ManifestAssetName, out string? expectedHash))
                throw new InvalidDataException("The archive release does not publish a hash for its client catalog.");

            byte[] manifestBytes = await App.HttpClient.GetByteArrayAsync(DownloadBaseUrl + ManifestAssetName, ct);
            string actualHash = Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();

            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actualHash), Convert.FromHexString(expectedHash)))
            {
                App.Logger.WriteLine(LOG_IDENT, "The downloaded client catalog did not match the hash published by the archive");
                throw new InvalidDataException(String.Format(Strings.Menu_Manager_Classic_HashMismatch, ManifestAssetName));
            }

            var manifest = JsonSerializer.Deserialize<OrcManifest>(manifestBytes, JsonOptions)
                ?? throw new InvalidDataException("The classic client catalog could not be read.");

            _catalogCache = manifest;
            return manifest;
        }

        #endregion

        #region Install ledger

        public class InstalledAssetRecord
        {
            [JsonPropertyName("sha256")]
            public string Sha256 { get; set; } = String.Empty;

            [JsonPropertyName("size")]
            public long Size { get; set; }
        }

        private static string LedgerPath => Path.Combine(Paths.Classic, LedgerFileName);

        private static Dictionary<string, InstalledAssetRecord> LoadLedger()
        {
            try
            {
                if (!File.Exists(LedgerPath))
                    return new Dictionary<string, InstalledAssetRecord>(StringComparer.OrdinalIgnoreCase);

                string json = File.ReadAllText(LedgerPath);
                var ledger = JsonSerializer.Deserialize<Dictionary<string, InstalledAssetRecord>>(json, JsonOptions);

                return ledger is null
                    ? new Dictionary<string, InstalledAssetRecord>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, InstalledAssetRecord>(ledger, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "The classic install ledger could not be read, treating it as empty");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new Dictionary<string, InstalledAssetRecord>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private static void SaveLedger(Dictionary<string, InstalledAssetRecord> ledger)
        {
            Directory.CreateDirectory(Paths.Classic);
            File.WriteAllText(LedgerPath, JsonSerializer.Serialize(ledger, new JsonSerializerOptions { WriteIndented = true }));
        }

        #endregion

        #region Install state

        public static bool IsEngineInstalled =>
            File.Exists(WebServerPath)
            && File.Exists(PrivateKeyPath)
            && LoadLedger().ContainsKey(EngineAssetName);

        public static bool IsMapsInstalled =>
            Directory.Exists(MapsDirectory)
            && LoadLedger().ContainsKey(MapsAssetName);

        public static bool IsClientInstalled(string code) =>
            Directory.Exists(ClientDirectory(code))
            && FindClientConfigPath(code) is not null
            && LoadLedger().ContainsKey(code + ".zip");

        /// <summary>
        /// Returns the subset of <paramref name="codes"/> that is installed,
        /// reading the install ledger only once. Never throws: a code whose
        /// install state cannot be determined is simply reported as not
        /// installed.
        /// </summary>
        public static HashSet<string> GetInstalledClientCodes(IEnumerable<string> codes)
        {
            var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (codes is null)
                return installed;

            Dictionary<string, InstalledAssetRecord> ledger;

            try
            {
                ledger = LoadLedger();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "The classic install ledger could not be read, treating every client as not installed");
                App.Logger.WriteException(LOG_IDENT, ex);
                return installed;
            }

            foreach (string code in codes)
            {
                try
                {
                    if (String.IsNullOrEmpty(code))
                        continue;

                    if (Directory.Exists(ClientDirectory(code))
                        && FindClientConfigPath(code) is not null
                        && ledger.ContainsKey(code + ".zip"))
                    {
                        installed.Add(code);
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to determine the install state of client {code}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            return installed;
        }

        public static string? FindClientConfigPath(string code)
        {
            string dir = ClientDirectory(code);

            if (!Directory.Exists(dir))
                return null;

            string exact = Path.Combine(dir, ConfigFileName);

            if (File.Exists(exact))
                return exact;

            try
            {
                string? fallback = Directory.EnumerateFiles(dir, "*_Config.json", SearchOption.AllDirectories).FirstOrDefault();

                if (fallback is not null)
                    App.Logger.WriteLine(LOG_IDENT, $"Client {code} has no {ConfigFileName}, using {fallback} instead");

                return fallback;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to look for the config of client {code}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        public static ClassicClientConfig? LoadClientConfig(string code)
        {
            string? path = FindClientConfigPath(code);

            if (path is null)
                return null;

            try
            {
                return JsonSerializer.Deserialize<ClassicClientConfig>(File.ReadAllText(path), JsonOptions);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to read the config of client {code}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        public static List<string> AvailableMaps(string code)
        {
            var names = new List<string>();
            string folder = Path.Combine(MapsDirectory, "Base", code);

            if (!Directory.Exists(folder))
                return names;

            try
            {
                foreach (string file in Directory.EnumerateFiles(folder))
                {
                    string name = Path.GetFileName(file);

                    if (name.EndsWith(".rbxl.gz", StringComparison.OrdinalIgnoreCase))
                        names.Add(name[..^".rbxl.gz".Length]);
                    else if (name.EndsWith(".rbxl", StringComparison.OrdinalIgnoreCase))
                        names.Add(name[..^".rbxl".Length]);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to list the maps for client {code}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        #endregion

        #region Installing

        public static async Task InstallAssetAsync(string assetFileName, IProgress<string>? status = null, CancellationToken ct = default)
        {
            Directory.CreateDirectory(Paths.Classic);

            var hashes = await FetchReleaseHashesAsync(ct);

            if (!hashes.TryGetValue(assetFileName, out string? expectedHash))
                throw new FileNotFoundException($"The archive release does not publish a hash for {assetFileName}.", assetFileName);

            string tempPath = Path.Combine(Paths.Classic, ".download-" + Guid.NewGuid().ToString("N") + ".tmp");

            try
            {
                long totalBytes = 0;
                string actualHashHex = String.Empty;

                status?.Report(String.Format(Strings.Menu_Manager_Classic_Downloading, assetFileName, 0));
                App.Logger.WriteLine(LOG_IDENT, $"Downloading {assetFileName}...");

                using (var response = await App.HttpClient.GetAsync(DownloadBaseUrl + assetFileName, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    response.EnsureSuccessStatusCode();

                    await using var source = await response.Content.ReadAsStreamAsync(ct);
                    await using var destination = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                    var buffer = new byte[81920];
                    long lastReportedMb = -1;
                    int bytesRead;

                    while ((bytesRead = await source.ReadAsync(buffer, ct)) > 0)
                    {
                        await destination.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                        sha256.AppendData(buffer, 0, bytesRead);
                        totalBytes += bytesRead;

                        long megabytes = totalBytes / (1024 * 1024);

                        if (megabytes != lastReportedMb)
                        {
                            lastReportedMb = megabytes;
                            status?.Report(String.Format(Strings.Menu_Manager_Classic_Downloading, assetFileName, megabytes));
                        }
                    }

                    await destination.FlushAsync(ct);

                    status?.Report(String.Format(Strings.Menu_Manager_Classic_Verifying, assetFileName));

                    byte[] actualHash = sha256.GetHashAndReset();
                    actualHashHex = Convert.ToHexString(actualHash).ToLowerInvariant();
                    byte[] expectedHashBytes = Convert.FromHexString(expectedHash);

                    if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHashBytes))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Downloaded {assetFileName} did not match the hash published by the archive, discarding it");
                        throw new InvalidDataException(String.Format(Strings.Menu_Manager_Classic_HashMismatch, assetFileName));
                    }
                }

                status?.Report(String.Format(Strings.Menu_Manager_Classic_Extracting, assetFileName));
                App.Logger.WriteLine(LOG_IDENT, $"Extracting {assetFileName}...");

                if (!ZipSafety.ValidateArchive(tempPath, 100000, 16L * 1024 * 1024 * 1024, LOG_IDENT))
                    throw new InvalidDataException($"The archive {assetFileName} failed the safety check and was not extracted.");

                ExtractArchive(tempPath, Paths.Classic);

                var ledger = LoadLedger();
                ledger[assetFileName] = new InstalledAssetRecord
                {
                    Sha256 = actualHashHex,
                    Size = new FileInfo(tempPath).Length
                };
                SaveLedger(ledger);

                App.Logger.WriteLine(LOG_IDENT, $"Installed {assetFileName} ({totalBytes} bytes)");
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to delete the temporary download {tempPath}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }
        }

        private static void ExtractArchive(string zipPath, string destinationRoot)
        {
            string rootFullPath = Path.GetFullPath(destinationRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            using var zipFile = new ZipFile(zipPath);

            foreach (ZipEntry entry in zipFile)
            {
                string destinationPath = Path.GetFullPath(Path.Combine(destinationRoot, entry.Name.Replace('/', Path.DirectorySeparatorChar)));

                if (!destinationPath.StartsWith(rootFullPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The archive entry '{entry.Name}' points outside the classic folder.");

                if (entry.IsDirectory)
                {
                    Directory.CreateDirectory(destinationPath);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

                using var input = zipFile.GetInputStream(entry);
                using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
            }
        }

        public static async Task InstallClientAsync(string code, IProgress<string>? status = null, CancellationToken ct = default)
        {
            var catalog = await FetchCatalogAsync(ct);
            var client = catalog.Clients.FirstOrDefault(x => String.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"The classic client {code} is not in the archive catalog.");

            if (!IsEngineInstalled)
                await InstallAssetAsync(EngineAssetName, status, ct);

            if (!IsMapsInstalled)
                await InstallAssetAsync(MapsAssetName, status, ct);

            if (!IsClientInstalled(code))
            {
                string assetFileName = Path.GetFileName(client.File.Replace('/', Path.DirectorySeparatorChar));
                await InstallAssetAsync(assetFileName, status, ct);
            }

            // Era clients need the Visual C++ 2005/2008 runtimes, which the
            // archive packages do not ship and modern Windows does not have.
            EnsureClassicRuntimes(code);

            // The client's own exe icon is its genuine era artwork: cache it
            // now so the Manager posters show the real thing from the start.
            CacheClientIcon(code);
        }

        /// <summary>
        /// Deploys the Visual C++ 2005/2008 runtime assemblies (Microsoft's
        /// own binaries from the official VC++ redistributable packages,
        /// bundled as the embedded ClassicVcRuntimes.zip) as private
        /// side-by-side assemblies next to every executable of the client.
        ///
        /// Era clients were built against Microsoft.VC80.CRT/.MFC (2007) or
        /// Microsoft.VC90.CRT/.MFC (2008-2013) and fail to start with
        /// ERROR_SXS_CANT_START on a modern machine because neither the
        /// archive packages nor Windows itself provides those assemblies.
        /// As private assemblies they only bind when an executable's own
        /// manifest actually requests them, so assemblies a client does not
        /// need sit inert. Runs at install time and again before every
        /// launch (clients installed by older Tide versions get them on
        /// their next launch), and never throws: a deployment failure is
        /// logged and the launch proceeds, surfacing the original error.
        /// </summary>
        private static void EnsureClassicRuntimes(string code)
        {
            try
            {
                string clientDir = ClientDirectory(code);

                if (!Directory.Exists(clientDir))
                    return;

                // the folders that hold executables: the client root itself
                // and its first-level subfolders (Player, Studio, ...)
                var targets = new List<string>();

                if (Directory.EnumerateFiles(clientDir, "*.exe").Any())
                    targets.Add(clientDir);

                foreach (string sub in Directory.EnumerateDirectories(clientDir))
                {
                    if (Directory.EnumerateFiles(sub, "*.exe").Any())
                        targets.Add(sub);
                }

                if (targets.Count == 0)
                    return;

                using var stream = Resource.GetStream("ClassicVcRuntimes.zip");
                using var zipFile = new ZipFile(stream);

                var assemblyNames = new List<string>();

                foreach (ZipEntry entry in zipFile)
                {
                    string top = entry.Name.Split('/')[0];

                    if (!assemblyNames.Contains(top))
                        assemblyNames.Add(top);
                }

                foreach (string target in targets)
                {
                    string targetFullPath = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

                    foreach (string assembly in assemblyNames)
                    {
                        // the manifest's presence marks a completed deploy
                        if (File.Exists(Path.Combine(target, assembly, assembly + ".manifest")))
                            continue;

                        foreach (ZipEntry entry in zipFile)
                        {
                            if (entry.IsDirectory || !entry.Name.StartsWith(assembly + "/", StringComparison.Ordinal))
                                continue;

                            string destinationPath = Path.GetFullPath(Path.Combine(target, entry.Name.Replace('/', Path.DirectorySeparatorChar)));

                            if (!destinationPath.StartsWith(targetFullPath, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException($"The runtime entry '{entry.Name}' points outside the classic folder.");

                            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

                            using var input = zipFile.GetInputStream(entry);
                            using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
                            input.CopyTo(output);
                        }

                        App.Logger.WriteLine(LOG_IDENT, $"Deployed the {assembly} private assembly next to the classic executables in {target}");
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to deploy the classic Visual C++ runtimes");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public static void DeleteClient(string code)
        {
            string path = ClientDirectory(code);
            Exception? lastError = null;
            bool deleted = !Directory.Exists(path);

            for (int attempt = 0; attempt < 3 && !deleted; attempt++)
            {
                try
                {
                    try
                    {
                        Filesystem.AssertReadOnlyDirectory(path);
                    }
                    catch
                    {
                        // clearing read-only attributes is best effort
                    }

                    Directory.Delete(path, true);
                    deleted = true;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    Thread.Sleep(500);
                }
            }

            if (!deleted)
                throw lastError ?? new IOException($"Failed to delete {path}");

            var ledger = LoadLedger();

            if (ledger.Remove(code + ".zip"))
                SaveLedger(ledger);

            try
            {
                string iconCachePath = ClientIconCachePath(code);

                if (File.Exists(iconCachePath))
                    File.Delete(iconCachePath);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to delete the cached icon of client {code}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        #endregion

        #region Launching

        private static bool HasAspNetCoreRuntime()
        {
            string[] roots =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            };

            foreach (string root in roots)
            {
                if (String.IsNullOrEmpty(root))
                    continue;

                string sharedFolder = Path.Combine(root, "dotnet", "shared", "Microsoft.AspNetCore.App");

                if (!Directory.Exists(sharedFolder))
                    continue;

                foreach (string dir in Directory.GetDirectories(sharedFolder))
                {
                    if (Version.TryParse(Path.GetFileName(dir), out Version? version) && version is not null && version.Major >= 6)
                        return true;
                }
            }

            return false;
        }

        private static string ResolveHost(string? domain)
        {
            if (String.IsNullOrWhiteSpace(domain))
                return "www.roblox.com";

            string normalized = domain.Trim().TrimEnd('.');

            if (normalized.Length > 253 || Uri.CheckHostName(normalized) != UriHostNameType.Dns)
                throw new InvalidDataException("The classic client configuration names an invalid domain.");

            return normalized.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? normalized : "www." + normalized;
        }

        private static string BuildQueryString(params (string Name, object Value)[] values)
        {
            var query = HttpUtility.ParseQueryString(String.Empty);

            foreach (var (name, value) in values)
                query.Add(name, value.ToString());

            return query.ToString() ?? String.Empty;
        }

        public static string CreateHostUrl(ushort port, string? domain = "")
        {
            return "http://" + ResolveHost(domain) + "/game/host.ashx?" + BuildQueryString(("serverPort", port));
        }

        public static string CreateJoinUrl(string ip, ushort port, string? domain = "")
        {
            string userName = "Player";
            int userId = 1;

            try
            {
                string settingsPath = Path.Combine(UserSettingsFolder, "UserSettings.json");

                if (File.Exists(settingsPath)
                    && JsonNode.Parse(File.ReadAllText(settingsPath)) is JsonObject root
                    && root["Player"] is JsonObject player)
                {
                    userName = player["Name"]?.GetValue<string>() ?? userName;
                    userId = player["Id"]?.GetValue<int>() ?? userId;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not read the saved classic player identity, using the defaults");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            string query = BuildQueryString(
                ("UserName", userName),
                ("serverIP", ip),
                ("serverPort", port),
                ("UserID", userId),
                ("chatStyle", "ClassicAndBubble"),
                ("testMode", false)
            );

            return "http://" + ResolveHost(domain) + "/game/join.ashx?" + query;
        }

        private static string UserSettingsFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoidstrapClientData");

        private static string WebServerSettingsFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoidstrapClient");

        /// <summary>
        /// The revival server reads its launch state from a UserSettings.json
        /// in its app data folders: which client, which map (as a path relative
        /// to the maps folder), and who the local player is. The identity of a
        /// previous session is kept when there is one.
        /// </summary>
        private static void WriteUserSettings(string code, string? mapRelativePath)
        {
            int playerId = 0;
            string playerName = String.Empty;
            string existingPath = Path.Combine(UserSettingsFolder, "UserSettings.json");

            try
            {
                if (File.Exists(existingPath)
                    && JsonNode.Parse(File.ReadAllText(existingPath)) is JsonObject existing
                    && existing["Player"] is JsonObject existingPlayer)
                {
                    playerId = existingPlayer["Id"]?.GetValue<int>() ?? 0;
                    playerName = existingPlayer["Name"]?.GetValue<string>() ?? String.Empty;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not read the previous classic user settings");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            if (playerId <= 0)
                playerId = Random.Shared.Next(1, 10000000);

            if (String.IsNullOrWhiteSpace(playerName))
                playerName = "Player";

            var root = new JsonObject
            {
                ["Launch"] = new JsonObject
                {
                    ["SelectedMap"] = String.IsNullOrEmpty(mapRelativePath) ? null : JsonValue.Create(mapRelativePath),
                    ["SelectedClient"] = code,
                    ["PreferredStudioType"] = "MFC",
                    ["BootstrapperLaunchType"] = 2,
                    ["AutoSaveEnabled"] = true,
                    ["ExperimentalPlayerlistEnabled"] = false,
                    ["CustomGraphicsApi"] = 0,
                    ["EggHuntMode"] = false,
                    ["AutoSaveDebug"] = false,
                    ["AutoSaveChangesPerPlayer"] = 100,
                    ["AutoSaveCheckInterval"] = 1800,
                    ["AutoSaveCooldown"] = 900,
                    ["ClientLargerPlayerListNameLength"] = true,
                    ["ClientLegacyUIDarkMode"] = false,
                    ["ClientHigherQualityScreenshots"] = true,
                    ["DebugShowWebServerWindow"] = false,
                    ["CustomInGameApisEnabled"] = false,
                    ["FPSCap"] = 60,
                    ["FPSCapOlder"] = 30,
                    ["TTSEnabled"] = false,
                    ["TTSType"] = "SAPI5",
                    ["TTSVoice"] = "",
                    ["CustomMapsDirectory"] = "",
                    ["DisplayPort"] = -1,
                    ["DisplayIP"] = "",
                    ["SelectedMembershipButton"] = "None",
                    ["MembershipDebt"] = 0.0,
                    ["ServerNo3D"] = true,
                    ["OptimisedClientStartup"] = true,
                    ["RemoveUploadDialogs"] = true,
                    ["DisabledAssetPacks"] = new JsonArray()
                },
                ["Player"] = new JsonObject
                {
                    ["Id"] = playerId,
                    ["Name"] = playerName,
                    ["Membership"] = 0
                },
                ["Character"] = new JsonObject
                {
                    ["Head"] = 24,
                    ["Torso"] = 23,
                    ["RightArm"] = 24,
                    ["LeftArm"] = 24,
                    ["RightLeg"] = 119,
                    ["LeftLeg"] = 119,
                    ["Equipped"] = new JsonObject(),
                    ["FigureCharacterType"] = 1
                },
                ["Inventory"] = new JsonArray(),
                ["OutfitPreferences"] = new JsonObject()
            };

            string json = root.ToJsonString();

            foreach (string folder in new[] { UserSettingsFolder, WebServerSettingsFolder })
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder, "UserSettings.json"), json);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to write the classic user settings to {folder}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }
        }

        private static string ResolveExecutable(string clientDir, string sectionFolder, string executableName)
        {
            if (String.IsNullOrWhiteSpace(sectionFolder) || String.IsNullOrWhiteSpace(executableName))
                throw new InvalidOperationException("The classic client configuration is incomplete.");

            if (!String.Equals(Path.GetFileName(executableName), executableName, StringComparison.Ordinal))
                throw new InvalidOperationException("The classic client configuration names an executable outside its folder.");

            string clientFullPath = Path.GetFullPath(clientDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string executablePath = Path.GetFullPath(Path.Combine(clientDir, sectionFolder, executableName));

            if (!executablePath.StartsWith(clientFullPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The classic client configuration names an executable outside its folder.");

            if (!File.Exists(executablePath))
                throw new FileNotFoundException("The classic client executable is missing.", executablePath);

            return executablePath;
        }

        private static string BuildLaunchArguments(string template, string url, string? configDomain)
        {
            if (template is null || template.Length > 8192 || template.Any(c => c is '\r' or '\n' or '\0'))
                throw new InvalidDataException("The classic client configuration has invalid launch arguments.");

            string domainValue = String.IsNullOrWhiteSpace(configDomain) ? "roblox.com" : configDomain.Trim();

            return template.Replace("{domain}", domainValue).Replace("{0}", url);
        }

        private static bool IsWebServerAnswering(string? domain = "")
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1/game/host.ashx?serverPort={DefaultPort}");
                request.Headers.Host = ResolveHost(domain);

                using var response = ProbeClient.Send(request, HttpCompletionOption.ResponseContentRead);
                string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                return response.IsSuccessStatusCode && body.Contains("loadfile(", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        private static async Task EnsureWebServerRunningAsync(string code, string? domain, CancellationToken ct)
        {
            if (IsWebServerAnswering(domain))
            {
                App.Logger.WriteLine(LOG_IDENT, "The local revival server is already answering");
                return;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = WebServerPath,
                WorkingDirectory = Paths.Classic,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            startInfo.ArgumentList.Add($"--client={code}");
            startInfo.ArgumentList.Add("--httpsys");
            startInfo.ArgumentList.Add("--prefixes=http://+:80/");
            startInfo.ArgumentList.Add($"--pid={Environment.ProcessId}");
            startInfo.Environment["DOTNET_ROLL_FORWARD"] = "Major";

            App.Logger.WriteLine(LOG_IDENT, $"Starting the local revival server for client {code}");

            var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Windows did not start the local revival server.");

            _webServerProcess = process;

            for (int i = 0; i < 40; i++)
            {
                ct.ThrowIfCancellationRequested();

                if (process.HasExited)
                    throw new InvalidOperationException(String.Format(Strings.Menu_Manager_Classic_ServerStartFailed, process.ExitCode));

                if (IsWebServerAnswering(domain))
                    return;

                await Task.Delay(250, ct);
            }

            throw new TimeoutException("The local revival server did not answer within 10 seconds.");
        }

        private static bool IsUdpPortAvailable(int port)
        {
            try
            {
                return IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().All(endpoint => endpoint.Port != port);
            }
            catch
            {
                return true;
            }
        }

        private static async Task WaitForHostReadyAsync(Process host, CancellationToken ct)
        {
            // the game host is ready once it has bound its UDP listen port
            for (int i = 0; i < 120; i++)
            {
                ct.ThrowIfCancellationRequested();

                if (!IsUdpPortAvailable(DefaultPort))
                    return;

                if (host.HasExited)
                    throw new InvalidOperationException(Strings.Menu_Manager_Classic_HostExited);

                await Task.Delay(500, ct);
            }

            throw new TimeoutException("The classic server did not become ready within 60 seconds.");
        }

        private static string? ResolveSelectedMapPath(string code, string? mapName)
        {
            if (String.IsNullOrEmpty(mapName))
                return null;

            string folder = Path.Combine(MapsDirectory, "Base", code);

            foreach (string candidate in new[] { mapName + ".rbxl.gz", mapName + ".rbxl" })
            {
                string fullPath = Path.Combine(folder, candidate);

                if (File.Exists(fullPath))
                    return Path.Combine("Base", code, candidate);
            }

            throw new FileNotFoundException("The selected classic map is missing.", Path.Combine(folder, mapName));
        }

        public static async Task LaunchAsync(string code, string? mapName = null, IProgress<string>? status = null, CancellationToken ct = default)
        {
            if (!IsEngineInstalled || !IsClientInstalled(code))
                throw new InvalidOperationException(Strings.Menu_Manager_Classic_EngineRequired);

            var config = LoadClientConfig(code)
                ?? throw new InvalidOperationException($"The configuration of the classic client {code} is missing or could not be read.");

            string clientDir = ClientDirectory(code);
            string hostExecutable = ResolveExecutable(clientDir, config.Server.Directory, config.Server.ExecutableName);
            string playerExecutable = ResolveExecutable(clientDir, "Player", config.Player.ExecutableName);

            // clients installed before the runtime deployment existed get
            // their Visual C++ assemblies here, on their next launch
            EnsureClassicRuntimes(code);

            if (!HasAspNetCoreRuntime())
                throw new InvalidOperationException(Strings.Menu_Manager_Classic_RuntimeMissing);

            var redirect = ClassicHostRedirect.Set();

            if (redirect.Kind == ClassicRedirectResultKind.ElevationRequired)
                throw new ClassicAdminRequiredException("The classic host redirect needs administrator rights.");

            if (redirect.Kind == ClassicRedirectResultKind.Failed)
                throw new InvalidOperationException(redirect.Message);

            string? mapRelativePath = ResolveSelectedMapPath(code, mapName);

            WriteUserSettings(code, mapRelativePath);

            await EnsureWebServerRunningAsync(code, config.Domain, ct);

            string domainValue = String.IsNullOrWhiteSpace(config.Domain) ? "roblox.com" : config.Domain.Trim();

            string hostUrl = CreateHostUrl(DefaultPort, config.Domain);
            string hostArguments = BuildLaunchArguments(config.Server.LaunchArguments, hostUrl, domainValue);
            hostArguments = (hostArguments + " -ih").Trim();

            App.Logger.WriteLine(LOG_IDENT, $"Starting the classic server for {code}: {hostExecutable} {hostArguments}");

            var host = Process.Start(new ProcessStartInfo
            {
                FileName = hostExecutable,
                WorkingDirectory = Path.GetDirectoryName(hostExecutable)!,
                Arguments = hostArguments,
                UseShellExecute = false
            }) ?? throw new InvalidOperationException("The classic server process could not be started.");

            try
            {
                await WaitForHostReadyAsync(host, ct);

                string joinUrl = CreateJoinUrl("127.0.0.1", DefaultPort, config.Domain);
                string playerArguments = BuildLaunchArguments(config.Player.LaunchArguments, joinUrl, domainValue);

                if (!config.Player.Sensitive)
                    playerArguments = (playerArguments + " -ip").Trim();

                App.Logger.WriteLine(LOG_IDENT, $"Starting the classic player for {code}: {playerExecutable} {playerArguments}");

                var player = Process.Start(new ProcessStartInfo
                {
                    FileName = playerExecutable,
                    WorkingDirectory = Path.GetDirectoryName(playerExecutable)!,
                    Arguments = playerArguments,
                    UseShellExecute = false
                }) ?? throw new InvalidOperationException("The classic player process could not be started.");

                await Task.Delay(2000, ct);

                if (player.HasExited)
                    throw new InvalidOperationException("The classic player closed during startup.");
            }
            catch
            {
                try
                {
                    if (!host.HasExited)
                        host.Kill();
                }
                catch
                {
                    // the host is already gone
                }

                throw;
            }
        }

        #endregion
    }
}
