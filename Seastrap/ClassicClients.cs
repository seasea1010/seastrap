using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Web;
using System.Xml.Linq;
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
        private const string CatalogCacheFileName = "catalog-cache.json";
        private const string EngineAssetName = "engine.zip";
        private const string MapsAssetName = "maps.zip";
        private const string ManifestAssetName = "manifest.json";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        // Large classic/runtime downloads must not inherit the shared
        // client's 30-second timeout; cancellation still applies.
        private static readonly HttpClient DownloadClient = new(new HttpClientHandler
        {
            // no cookie container: downloads carry no credentials and
            // must not store/resend cookies a CDN response sets
            UseCookies = false
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        private static readonly HttpClient ProbeClient = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        })
        {
            Timeout = TimeSpan.FromSeconds(5)
        };

        private static OrcManifest? _catalogCache;
        private static Dictionary<string, string>? _assetHashCache;
        private static Dictionary<string, long>? _assetSizeCache;
        private static DateTimeOffset? _catalogFetchedAt;
        private static bool _catalogIsFromDiskCache;

        public sealed class ClassicCatalogResult
        {
            public OrcManifest Manifest { get; init; } = new();
            public DateTimeOffset? FetchedAt { get; init; }
            public bool IsFromCache { get; init; }
            public Exception? RefreshError { get; init; }
        }

        private sealed class ClassicCatalogCache
        {
            [JsonPropertyName("fetchedAt")]
            public DateTimeOffset FetchedAt { get; set; }

            [JsonPropertyName("manifest")]
            public OrcManifest Manifest { get; set; } = new();

            [JsonPropertyName("assetHashes")]
            public Dictionary<string, string> AssetHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private static Process? _webServerProcess;

        public static string WebServerPath => Path.Combine(Paths.Classic, WebServerExeName);

        public static bool IsWebServerRunning()
        {
            try
            {
                var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(WebServerExeName));

                try
                {
                    return processes.Length > 0;
                }
                finally
                {
                    foreach (var process in processes)
                        process.Dispose();
                }
            }
            catch
            {
                return false;
            }
        }

        public static string PrivateKeyPath => Path.Combine(Paths.Classic, "data", "PrivateKey.pem");

        public static string MapsDirectory => Path.Combine(Paths.Classic, "maps");

        public static string ClientsDirectory => Path.Combine(Paths.Classic, "data", "clients");

        private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        public static bool IsSafeClientCode(string? code)
        {
            if (String.IsNullOrEmpty(code) || code.Length > 64
                || code is "." or ".."
                // Windows strips trailing dots from a path component, so
                // "..." would resolve to the clients folder itself (and a
                // delete would take every client with it)
                || code.EndsWith('.')
                || !code.All(c => Char.IsLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                return false;
            }

            string baseName = code.Split('.')[0];
            return !ReservedDeviceNames.Contains(baseName);
        }

        public static string ClientDirectory(string code)
        {
            if (!IsSafeClientCode(code))
                throw new InvalidDataException($"Unsafe classic client code: {code}");

            return Path.Combine(ClientsDirectory, code);
        }

        public static string IconCacheDirectory => Path.Combine(Paths.Classic, "icons");

        public static string ClientIconCachePath(string code)
        {
            if (!IsSafeClientCode(code))
                throw new InvalidDataException($"Unsafe classic client code: {code}");

            return Path.Combine(IconCacheDirectory, code + ".png");
        }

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

                // write to a temp file first: truncating the existing
                // cache before encoding left a corrupt PNG behind when
                // encoding or the write failed midway
                string cachePath = ClientIconCachePath(code);
                string tempPath = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";

                try
                {
                    using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(icon));
                        encoder.Save(stream);
                    }

                    File.Move(tempPath, cachePath, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                }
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
        ///
        /// Only icons the exe genuinely stores at poster quality (at
        /// least 128px) are cached: the shell's 256px jumbo canvas would
        /// otherwise cache an upscale of a small icon (March 2007 stores
        /// 48px) and the Manager would show that blur instead of the
        /// bundled high-resolution era emblem. A stale cache from an
        /// older Tide version is removed for the same reason.
        /// </summary>
        public static void CacheClientIcon(string code)
        {
            try
            {
                string? exePath = GetClientPlayerExePath(code);

                if (exePath is null)
                    return;

                if (IconExtractor.GetGenuineIconResolution(exePath) < 128)
                {
                    string cachePath = ClientIconCachePath(code);

                    if (File.Exists(cachePath))
                        File.Delete(cachePath);

                    return;
                }

                var icon = IconExtractor.GetLargestStoredIcon(exePath)
                    ?? IconExtractor.GetJumboIcon(exePath);

                if (icon is not null && icon.PixelWidth >= 128)
                    SaveClientIconCache(code, icon);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to extract the icon of client {code}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        #region Release catalog and integrity

        private static string CatalogCachePath => Path.Combine(Paths.Classic, CatalogCacheFileName);

        private static ClassicCatalogCache? LoadCatalogCache()
        {
            try
            {
                if (!File.Exists(CatalogCachePath))
                    return null;

                var cache = JsonSerializer.Deserialize<ClassicCatalogCache>(File.ReadAllText(CatalogCachePath), JsonOptions);

                if (cache?.Manifest?.Clients is null || cache.Manifest.Clients.Count == 0
                    || cache.AssetHashes is null
                    || !cache.AssetHashes.ContainsKey(ManifestAssetName)
                    || cache.FetchedAt > DateTimeOffset.Now.AddMinutes(5)
                    || cache.Manifest.Clients.Any(c => !IsSafeClientCode(c.Code))
                    || cache.AssetHashes.Values.Any(h => h is null || h.Length != 64 || h.Any(c => !Uri.IsHexDigit(c))))
                {
                    App.Logger.WriteLine(LOG_IDENT, "The cached classic catalog is incomplete and will be ignored");
                    return null;
                }

                cache.AssetHashes = new Dictionary<string, string>(cache.AssetHashes, StringComparer.OrdinalIgnoreCase);
                return cache;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "The cached classic catalog could not be read");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static void SaveCatalogCache(OrcManifest manifest, Dictionary<string, string> hashes, DateTimeOffset fetchedAt)
        {
            string? tempPath = null;

            try
            {
                Directory.CreateDirectory(Paths.Classic);
                tempPath = CatalogCachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";

                var cache = new ClassicCatalogCache
                {
                    FetchedAt = fetchedAt,
                    Manifest = manifest,
                    AssetHashes = hashes
                };

                File.WriteAllText(tempPath, JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, CatalogCachePath, overwrite: true);
                tempPath = null;
            }
            catch (Exception ex)
            {
                // A cache write failure must not turn a successful catalog
                // fetch into a failed page load.
                App.Logger.WriteLine(LOG_IDENT, "The classic catalog could not be cached for offline use");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            finally
            {
                if (tempPath is not null)
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        private static ClassicCatalogResult? UseDiskCatalogCache(Exception refreshError)
        {
            var cache = LoadCatalogCache();

            if (cache is null)
                return null;

            _catalogCache = cache.Manifest;
            _catalogFetchedAt = cache.FetchedAt;
            _catalogIsFromDiskCache = true;

            App.Logger.WriteLine(LOG_IDENT, $"Using the cached classic catalog from {cache.FetchedAt:O} because refreshing it failed");
            App.Logger.WriteException(LOG_IDENT, refreshError);

            return new ClassicCatalogResult
            {
                Manifest = cache.Manifest,
                FetchedAt = cache.FetchedAt,
                IsFromCache = true,
                RefreshError = refreshError
            };
        }

        public static async Task<Dictionary<string, string>> FetchReleaseHashesAsync(CancellationToken ct = default)
        {
            if (_assetHashCache is not null)
                return _assetHashCache;

            try
            {
                var release = await GithubApi.GetJsonAsync<GithubReleaseInfo>(ReleaseApiUrl, ct);
                var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

                foreach (var asset in release.Assets)
                {
                    if (String.IsNullOrEmpty(asset.Digest))
                        continue;

                    string digest = asset.Digest;

                    if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        digest = digest["sha256:".Length..];

                    if (digest.Length != 64 || digest.Any(c => !Uri.IsHexDigit(c)))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Ignoring the malformed published hash for {asset.Name}");
                        continue;
                    }

                    hashes[asset.Name] = digest.ToLowerInvariant();

                    if (asset.Size > 0)
                        sizes[asset.Name] = asset.Size;
                }

                // An empty/incomplete hash set (e.g. the release briefly
                // publishing no digests) must not be pinned in memory for
                // the whole session: every later install then failed with
                // "no hash published" without ever asking GitHub again.
                if (hashes.Count == 0 || !hashes.ContainsKey(ManifestAssetName))
                    throw new InvalidDataException("The archive release does not publish usable asset hashes.");

                _assetHashCache = hashes;
                _assetSizeCache = sizes;
                return hashes;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var cache = LoadCatalogCache();

                if (cache is null)
                    throw;

                App.Logger.WriteLine(LOG_IDENT, "Using cached classic asset hashes because GitHub could not be reached");
                App.Logger.WriteException(LOG_IDENT, ex);
                // Do not pin cached hashes in memory: a later attempt in
                // the same session should retry GitHub (e.g. after the
                // user adds an API key) instead of staying stale.
                return cache.AssetHashes;
            }
        }

        public static async Task<ClassicCatalogResult> FetchCatalogWithFallbackAsync(bool forceRefresh = false, CancellationToken ct = default)
        {
            if (_catalogCache is not null && !forceRefresh)
            {
                return new ClassicCatalogResult
                {
                    Manifest = _catalogCache,
                    FetchedAt = _catalogFetchedAt,
                    IsFromCache = _catalogIsFromDiskCache
                };
            }

            if (!forceRefresh)
            {
                var diskCache = LoadCatalogCache();

                if (diskCache is not null && DateTimeOffset.Now - diskCache.FetchedAt < TimeSpan.FromHours(6))
                {
                    _catalogCache = diskCache.Manifest;
                    _catalogFetchedAt = diskCache.FetchedAt;
                    _catalogIsFromDiskCache = true;

                    return new ClassicCatalogResult
                    {
                        Manifest = diskCache.Manifest,
                        FetchedAt = diskCache.FetchedAt,
                        IsFromCache = true
                    };
                }
            }

            try
            {
                // A forced refresh must not be short-circuited by the
                // in-memory hashes from an earlier (possibly cached) load.
                if (forceRefresh)
                {
                    _assetHashCache = null;
                    _assetSizeCache = null;
                }

                var hashes = await FetchReleaseHashesAsync(ct);

                if (!hashes.TryGetValue(ManifestAssetName, out string? expectedHash))
                    throw new InvalidDataException("The archive release does not publish a hash for its client catalog.");

                using var manifestTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                manifestTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                byte[] manifestBytes = await DownloadBytesCappedAsync(
                    DownloadBaseUrl + ManifestAssetName, 16L * 1024 * 1024, manifestTimeout.Token);
                string actualHash = Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();

                if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actualHash), Convert.FromHexString(expectedHash)))
                {
                    App.Logger.WriteLine(LOG_IDENT, "The downloaded client catalog did not match the hash published by the archive");
                    throw new InvalidDataException(String.Format(Strings.Menu_Manager_Classic_HashMismatch, ManifestAssetName));
                }

                var manifest = JsonSerializer.Deserialize<OrcManifest>(manifestBytes, JsonOptions)
                    ?? throw new InvalidDataException("The classic client catalog could not be read.");

                if (manifest.Clients is null || manifest.Clients.Count == 0)
                    throw new InvalidDataException("The classic client catalog could not be read.");

                // A fresh catalog gets the same code check the disk cache
                // already had: an unsafe code must never reach the UI,
                // where install/delete would turn it into a path.
                var safeClients = manifest.Clients.Where(c => IsSafeClientCode(c.Code)).ToList();

                if (safeClients.Count != manifest.Clients.Count)
                    App.Logger.WriteLine(LOG_IDENT, $"Dropped {manifest.Clients.Count - safeClients.Count} catalog entries with unsafe client codes");

                if (safeClients.Count == 0)
                    throw new InvalidDataException("The classic client catalog could not be read.");

                manifest.Clients = safeClients;

                var fetchedAt = DateTimeOffset.Now;
                _catalogCache = manifest;
                _catalogFetchedAt = fetchedAt;
                _catalogIsFromDiskCache = false;
                SaveCatalogCache(manifest, hashes, fetchedAt);

                return new ClassicCatalogResult
                {
                    Manifest = manifest,
                    FetchedAt = fetchedAt,
                    IsFromCache = false
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var cached = UseDiskCatalogCache(ex);
                if (cached is not null)
                    return cached;

                // A catalog already in memory is still better than an
                // error page, but it must be reported as cached with the
                // refresh error, not silently presented as fresh on the
                // next load.
                if (_catalogCache is not null)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Keeping the in-memory classic catalog because refreshing it failed");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    _catalogIsFromDiskCache = true;

                    return new ClassicCatalogResult
                    {
                        Manifest = _catalogCache,
                        FetchedAt = _catalogFetchedAt,
                        IsFromCache = true,
                        RefreshError = ex
                    };
                }

                throw;
            }
        }

        private static async Task<byte[]> DownloadBytesCappedAsync(string url, long maxBytes, CancellationToken ct)
        {
            using var response = await DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            if (response.RequestMessage?.RequestUri is Uri finalUri
                && finalUri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("The download was redirected away from HTTPS and was discarded.");

            if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
                throw new InvalidDataException("The downloaded file is larger than expected and was discarded.");

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;

            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                    throw new InvalidDataException("The downloaded file is larger than expected and was discarded.");

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }

        public static async Task<OrcManifest> FetchCatalogAsync(CancellationToken ct = default)
            => (await FetchCatalogWithFallbackAsync(forceRefresh: false, ct)).Manifest;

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
            string tempPath = LedgerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                File.WriteAllText(tempPath, JsonSerializer.Serialize(ledger, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, LedgerPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        #endregion

        #region Install state

        // The engine is only usable when the whole revival server set is
        // present. Checking just the web server executable and the
        // private key let a partial extraction (for example one cut
        // short by a full disk or an antivirus quarantine) count as
        // installed, after which every launch failed inside the engine
        // with no repair prompt. The list below is the critical payload
        // of engine.zip: both server processes, their managed entry
        // points and runtime configuration, the shared library, and the
        // asset catalogue the server serves from.
        private static readonly string[] EngineRequiredFiles =
        {
            "VoidstrapClient.WebServer.exe",
            "VoidstrapClient.WebServer.dll",
            "VoidstrapClient.WebServer.deps.json",
            "VoidstrapClient.WebServer.runtimeconfig.json",
            "VoidstrapClient.ServerAuthInterface.exe",
            "VoidstrapClient.ServerAuthInterface.dll",
            "VoidstrapClient.ServerAuthInterface.deps.json",
            "VoidstrapClient.ServerAuthInterface.runtimeconfig.json",
            "VoidstrapClient.Common.dll",
            "appsettings.json",
            Path.Combine("data", "assets.json"),
            Path.Combine("data", "PrivateKey.pem")
        };

        public static bool IsEngineInstalled =>
            EngineRequiredFiles.All(relativePath =>
                File.Exists(Path.Combine(Paths.Classic, relativePath)));

        public static bool IsMapsInstalled
        {
            get
            {
                try
                {
                    return Directory.Exists(MapsDirectory)
                        && Directory.EnumerateFiles(MapsDirectory, "*", SearchOption.AllDirectories).Any();
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to determine whether the classic maps are installed");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return false;
                }
            }
        }

        private static bool HasPlayableClientFiles(string code)
        {
            try
            {
                var config = LoadClientConfig(code);

                if (config is null)
                    return false;

                string clientDir = ClientDirectory(code);
                ResolveExecutable(clientDir, "Player", config.Player.ExecutableName);
                ResolveExecutable(clientDir, config.Server.Directory, config.Server.ExecutableName);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool HasPlayerFile(string code)
        {
            try
            {
                var config = LoadClientConfig(code);

                if (config is null)
                    return false;

                ResolveExecutable(ClientDirectory(code), "Player", config.Player.ExecutableName);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsInstalledWithLedger(string code, Dictionary<string, InstalledAssetRecord> ledger)
        {
            if (!Directory.Exists(ClientDirectory(code)) || FindClientConfigPath(code) is null)
                return false;

            if (HasPlayableClientFiles(code))
                return true;

            // The ledger alone used to be enough, so a client whose player
            // executable was deleted (or whose extraction was interrupted
            // after the config landed) still showed as installed and then
            // failed every launch. The ledger now only covers clients
            // whose server executable layout HasPlayableClientFiles does
            // not recognise, and only while the player itself exists.
            return ledger.ContainsKey(code + ".zip") && HasPlayerFile(code);
        }

        public static bool IsClientInstalled(string code) =>
            IsInstalledWithLedger(code, LoadLedger());

        /// <summary>
        /// Returns the subset of <paramref name="codes"/> that is installed,
        /// reading the install ledger only once. A complete client folder is
        /// enough even if the ledger was lost, so downloaded clients stay
        /// playable without GitHub or any other network access.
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
                App.Logger.WriteLine(LOG_IDENT, "The classic install ledger could not be read");
                App.Logger.WriteException(LOG_IDENT, ex);
                ledger = new Dictionary<string, InstalledAssetRecord>(StringComparer.OrdinalIgnoreCase);
            }

            foreach (string code in codes)
            {
                try
                {
                    if (String.IsNullOrEmpty(code))
                        continue;

                    if (IsInstalledWithLedger(code, ledger))
                        installed.Add(code);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to determine the install state of client {code}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            return installed;
        }

        /// <summary>
        /// Discovers complete classic clients already on disk. This is the
        /// offline source of truth for the Manager list: it needs neither
        /// the catalog nor GitHub, including on a machine where the catalog
        /// has never been fetched successfully.
        /// </summary>
        public static List<OrcClientInfo> GetLocallyInstalledClients()
        {
            var clients = new List<OrcClientInfo>();

            try
            {
                if (!Directory.Exists(ClientsDirectory))
                    return clients;

                var ledger = LoadLedger();

                foreach (string directory in Directory.EnumerateDirectories(ClientsDirectory))
                {
                    string code = Path.GetFileName(directory);

                    try
                    {
                        if (String.IsNullOrEmpty(code) || !IsSafeClientCode(code))
                            continue;

                        if (!IsInstalledWithLedger(code, ledger))
                            continue;

                        var config = LoadClientConfig(code);
                        long size = ledger.TryGetValue(code + ".zip", out var record) ? record.Size : 0;

                        clients.Add(new OrcClientInfo
                        {
                            Code = code,
                            Name = String.IsNullOrWhiteSpace(config?.Name) ? code : config.Name,
                            Description = config?.Description ?? String.Empty,
                            File = code + ".zip",
                            Size = size
                        });
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Failed to inspect the locally installed classic client {code}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to discover locally installed classic clients");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return clients.OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase).ToList();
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

            if (!IsSafeClientCode(code))
                return names;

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
            // the asset name comes from the catalog: it must be a plain
            // file name, never a path or URL fragment
            if (String.IsNullOrWhiteSpace(assetFileName)
                || !String.Equals(Path.GetFileName(assetFileName), assetFileName, StringComparison.Ordinal)
                || assetFileName.IndexOfAny(new[] { '/', '\\', '#', '?', ':' }) >= 0)
            {
                throw new InvalidDataException(String.Format(Strings.Menu_Manager_Classic_AssetHashMissing, assetFileName));
            }

            Directory.CreateDirectory(Paths.Classic);

            var hashes = await FetchReleaseHashesAsync(ct);

            if (!hashes.TryGetValue(assetFileName, out string? expectedHash))
                throw new FileNotFoundException(String.Format(Strings.Menu_Manager_Classic_AssetHashMissing, assetFileName), assetFileName);

            string tempPath = Path.Combine(Paths.Classic, ".download-" + Guid.NewGuid().ToString("N") + ".tmp");

            try
            {
                long totalBytes = 0;
                string actualHashHex = String.Empty;

                status?.Report(String.Format(Strings.Menu_Manager_Classic_Downloading, assetFileName, 0));
                App.Logger.WriteLine(LOG_IDENT, $"Downloading {assetFileName}...");

                // a stalled connection must not hang the install forever:
                // the shared download client has no timeout of its own, so
                // cancel when no data arrives for a minute
                using var stallTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stallTimeout.CancelAfter(TimeSpan.FromMinutes(1));

                using (var response = await DownloadClient.GetAsync(
                    DownloadBaseUrl + Uri.EscapeDataString(assetFileName),
                    HttpCompletionOption.ResponseHeadersRead, stallTimeout.Token))
                {
                    response.EnsureSuccessStatusCode();

                    if (response.RequestMessage?.RequestUri is Uri finalUri
                        && finalUri.Scheme != Uri.UriSchemeHttps)
                        throw new InvalidDataException(String.Format(Strings.Menu_Manager_Classic_HashMismatch, assetFileName));

                    // refuse a body larger than the asset size GitHub
                    // publishes, instead of filling the disk and only then
                    // failing the hash check (the catalog's own size fields
                    // are not used: their unit is not documented)
                    long sizeCap = _assetSizeCache is not null
                        && _assetSizeCache.TryGetValue(assetFileName, out long assetSize) && assetSize > 0
                        ? assetSize + 1024 * 1024
                        : 4L * 1024 * 1024 * 1024;

                    if (response.Content.Headers.ContentLength is long contentLength && contentLength > sizeCap)
                        throw new InvalidDataException(String.Format(Strings.Menu_Manager_Classic_HashMismatch, assetFileName));

                    await using var source = await response.Content.ReadAsStreamAsync(stallTimeout.Token);
                    await using var destination = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                    var buffer = new byte[81920];
                    long lastReportedMb = -1;
                    int bytesRead;

                    while ((bytesRead = await source.ReadAsync(buffer, stallTimeout.Token)) > 0)
                    {
                        stallTimeout.CancelAfter(TimeSpan.FromMinutes(1));
                        totalBytes += bytesRead;

                        if (totalBytes > sizeCap)
                            throw new InvalidDataException(String.Format(Strings.Menu_Manager_Classic_HashMismatch, assetFileName));

                        await destination.WriteAsync(buffer.AsMemory(0, bytesRead), stallTimeout.Token);
                        sha256.AppendData(buffer, 0, bytesRead);

                        long megabytes = totalBytes / (1024 * 1024);

                        if (megabytes != lastReportedMb)
                        {
                            lastReportedMb = megabytes;
                            status?.Report(String.Format(Strings.Menu_Manager_Classic_Downloading, assetFileName, megabytes));
                        }
                    }

                    await destination.FlushAsync(stallTimeout.Token);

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

                // allowLeadingRootSeparator: Windows-made archives (like
                // Roblox's own packages) carry entries such as "\folder\";
                // ExtractArchive normalises those to relative paths and
                // still refuses anything that would land outside the root
                if (!ZipSafety.ValidateArchive(tempPath, 100000, 16L * 1024 * 1024 * 1024, LOG_IDENT, allowLeadingRootSeparator: true))
                    throw new InvalidDataException(String.Format(Strings.Menu_Manager_Classic_ArchiveUnsafe, assetFileName));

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

        // same ceiling ZipSafety validates the classic archives
        // against, enforced again on the bytes actually written
        private const long MaxExtractedBytes = 16L * 1024 * 1024 * 1024;

        private static void ExtractArchive(string zipPath, string destinationRoot)
        {
            string rootFullPath = Path.GetFullPath(destinationRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            long totalWritten = 0;

            using var zipFile = new ZipFile(zipPath);

            foreach (ZipEntry entry in zipFile)
            {
                // Normalise the entry name segment by segment. Windows-made
                // archives use backslashes and may carry a leading
                // separator ("\folder\file") or "." segments; those are
                // legitimate relative entries, not zip-slip. Only ".."
                // segments and drive/UNC roots are refused, and the final
                // path must still land inside the destination root.
                string[] segments = entry.Name.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(segment => segment != ".")
                    .ToArray();

                if (segments.Length == 0)
                    continue;

                if (segments.Any(segment => segment == ".." || segment.Contains(':')))
                {
                    throw new InvalidDataException($"The archive entry '{entry.Name}' points outside the classic folder.");
                }

                string destinationPath = Path.GetFullPath(Path.Combine(
                    new[] { destinationRoot }.Concat(segments).ToArray()));

                if (!destinationPath.StartsWith(rootFullPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The archive entry '{entry.Name}' points outside the classic folder.");

                if (entry.IsDirectory)
                {
                    Directory.CreateDirectory(destinationPath);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

                // cap the bytes actually written, per entry and in
                // total: ZipSafety summed the header sizes, and a
                // header that understates the inflated size must
                // not become a disk-filling extraction
                using var input = zipFile.GetInputStream(entry);
                using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
                byte[] buffer = new byte[81920];
                long entryWritten = 0;
                int read;

                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    entryWritten += read;
                    totalWritten += read;

                    if ((entry.Size >= 0 && entryWritten > entry.Size)
                        || totalWritten > MaxExtractedBytes)
                        throw new InvalidDataException(
                            $"The archive entry '{entry.Name}' expands beyond its declared size.");

                    output.Write(buffer, 0, read);
                }
            }
        }

        // Serialises classic install/delete so two operations can never
        // extract over, or delete, the same files at once (the Manager
        // already guards its own buttons; this covers every caller).
        private static readonly SemaphoreSlim _classicOperationGate = new(1, 1);

        public static async Task InstallClientAsync(string code, IProgress<string>? status = null, CancellationToken ct = default, bool forceReinstall = false)
        {
            await _classicOperationGate.WaitAsync(ct);

            try
            {
                await InstallClientCoreAsync(code, status, ct, forceReinstall);
            }
            finally
            {
                _classicOperationGate.Release();
            }
        }

        private static async Task InstallClientCoreAsync(string code, IProgress<string>? status, CancellationToken ct, bool forceReinstall)
        {
            bool needsDownload = forceReinstall || !IsEngineInstalled || !IsMapsInstalled || !IsClientInstalled(code);

            if (needsDownload)
            {
                var catalog = await FetchCatalogAsync(ct);
                var client = catalog.Clients.FirstOrDefault(x => String.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException(String.Format(Strings.Menu_Manager_Classic_NotInCatalog, code));

                // A repair redoes the shared engine/maps too: their
                // "installed" checks are presence-based, so a partial
                // extraction would otherwise survive every repair.
                if (forceReinstall || !IsEngineInstalled)
                    await InstallAssetAsync(EngineAssetName, status, ct);

                if (forceReinstall || !IsMapsInstalled)
                    await InstallAssetAsync(MapsAssetName, status, ct);

                if (forceReinstall || !IsClientInstalled(code))
                {
                    string assetFileName = Path.GetFileName((client.File ?? String.Empty).Replace('/', Path.DirectorySeparatorChar));
                    await InstallAssetAsync(assetFileName, status, ct);
                }
            }

            // Era clients need the Visual C++ 2005/2008 runtimes, which the
            // archive packages do not ship and modern Windows does not have.
            // They are downloaded from Microsoft once and cached; a failure
            // here fails the install with a clear message instead of
            // leaving a client that cannot start.
            await EnsureClassicRuntimesAsync(code, status, ct);

            // The client's own exe icon is its genuine era artwork: cache it
            // now so the Manager posters show the real thing from the start.
            CacheClientIcon(code);
        }

        // The assembly versions era executables ask for by default: the
        // Visual Studio redistributable folders ship manifests with these
        // base identities even though the DLLs inside are newer servicing
        // builds, and publisher policy in WinSxS redirects the request
        // when the redistributable is installed system-wide. A private
        // deployment has no publisher policy, so the deployed manifest
        // must carry the exact identity the executable requests.
        private static readonly Dictionary<string, string> ClassicRuntimeBaseVersions = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Microsoft.VC80.ATL"] = "8.0.50608.0",
            ["Microsoft.VC80.CRT"] = "8.0.50608.0",
            ["Microsoft.VC80.MFC"] = "8.0.50608.0",
            ["Microsoft.VC80.MFCLOC"] = "8.0.50608.0",
            ["Microsoft.VC90.ATL"] = "9.0.21022.8",
            ["Microsoft.VC90.CRT"] = "9.0.21022.8",
            ["Microsoft.VC90.MFC"] = "9.0.21022.8",
            ["Microsoft.VC90.MFCLOC"] = "9.0.21022.8"
        };

        private const string ClassicRuntimePublicKeyToken = "1fc8b3b9a1e18e3b";

        private sealed class ClassicRuntimeFile
        {
            public string Name { get; init; } = String.Empty;
            public long Size { get; init; }
            public uint Crc32 { get; init; }
        }

        private sealed class ClassicRuntimeAssembly
        {
            public string Generation { get; init; } = String.Empty;
            public ClassicRuntimeFile[] Files { get; init; } = Array.Empty<ClassicRuntimeFile>();
        }

        private sealed class ClassicRuntimePackage
        {
            public string Generation { get; init; } = String.Empty;
            public string Url { get; init; } = String.Empty;
            public string Sha256 { get; init; } = String.Empty;
            public long Size { get; init; }
            public string PayloadVersion { get; init; } = String.Empty;
        }

        // The official Microsoft redistributable packages the runtime
        // assemblies are taken from. The download is pinned by size and
        // SHA-256 and verified before anything is extracted, so a changed
        // or substituted package is rejected instead of deployed.
        private static readonly ClassicRuntimePackage[] ClassicRuntimePackages =
        {
            new()
            {
                Generation = "2005",
                Url = "https://download.microsoft.com/download/8/B/4/8B42259F-5D70-43F4-AC2E-4B208FD8D66A/vcredist_x86.EXE",
                Sha256 = "8648c5fc29c44b9112fe52f9a33f80e7fc42d10f3b5b42b2121542a13e44adfd",
                Size = 2710520,
                PayloadVersion = "8.0.50727.6195"
            },
            new()
            {
                Generation = "2008",
                Url = "https://download.microsoft.com/download/5/D/8/5D8C65CB-C849-4025-8E95-C3966CAFD8AE/vcredist_x86.exe",
                Sha256 = "8742bcbf24ef328a72d2a27b693cc7071e38d3bb4b9b44dec42aa3d2c8d61d92",
                Size = 4483040,
                PayloadVersion = "9.0.30729.6161"
            }
        };

        // The assemblies of each generation and the exact files (size and
        // CRC-32) the pinned packages contain, so the cache and every
        // deployment can be verified byte for byte.
        private static readonly Dictionary<string, ClassicRuntimeAssembly> ClassicRuntimeAssemblies = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Microsoft.VC80.ATL"] = new()
            {
                Generation = "2005",
                Files = new[]
                {
                    new ClassicRuntimeFile { Name = "ATL80.dll", Size = 97280, Crc32 = 0x997d7e1e }
                }
            },
            ["Microsoft.VC80.CRT"] = new()
            {
                Generation = "2005",
                Files = new[]
                {
                    new ClassicRuntimeFile { Name = "msvcr80.dll", Size = 632656, Crc32 = 0x83346ab8 },
                    new ClassicRuntimeFile { Name = "msvcp80.dll", Size = 554832, Crc32 = 0xf4257bb1 },
                    new ClassicRuntimeFile { Name = "msvcm80.dll", Size = 479232, Crc32 = 0x356177b1 }
                }
            },
            ["Microsoft.VC80.MFC"] = new()
            {
                Generation = "2005",
                Files = new[]
                {
                    new ClassicRuntimeFile { Name = "mfc80.dll", Size = 1101824, Crc32 = 0x3deea009 },
                    new ClassicRuntimeFile { Name = "mfc80u.dll", Size = 1093120, Crc32 = 0x9b4b06c6 },
                    new ClassicRuntimeFile { Name = "mfcm80.dll", Size = 69632, Crc32 = 0xf1ddfb40 },
                    new ClassicRuntimeFile { Name = "mfcm80u.dll", Size = 57856, Crc32 = 0x1370ec78 }
                }
            },
            ["Microsoft.VC80.MFCLOC"] = new()
            {
                Generation = "2005",
                Files = new[]
                {
                    new ClassicRuntimeFile { Name = "mfc80CHS.dll", Size = 40960, Crc32 = 0xf8798117 },
                    new ClassicRuntimeFile { Name = "mfc80CHT.dll", Size = 45056, Crc32 = 0xcfb8dd2d },
                    new ClassicRuntimeFile { Name = "mfc80DEU.dll", Size = 65536, Crc32 = 0x40376b03 },
                    new ClassicRuntimeFile { Name = "mfc80ENU.dll", Size = 57344, Crc32 = 0xfff94112 },
                    new ClassicRuntimeFile { Name = "mfc80ESP.dll", Size = 61440, Crc32 = 0x616a5adc },
                    new ClassicRuntimeFile { Name = "mfc80FRA.dll", Size = 61440, Crc32 = 0x548ed3b },
                    new ClassicRuntimeFile { Name = "mfc80ITA.dll", Size = 61440, Crc32 = 0xe4a07faa },
                    new ClassicRuntimeFile { Name = "mfc80JPN.dll", Size = 49152, Crc32 = 0x4a04d635 },
                    new ClassicRuntimeFile { Name = "mfc80KOR.dll", Size = 49152, Crc32 = 0x39209475 }
                }
            },
            ["Microsoft.VC90.ATL"] = new()
            {
                Generation = "2008",
                Files = new[]
                {
                    new ClassicRuntimeFile { Name = "atl90.dll", Size = 159048, Crc32 = 0xe95d37f9 }
                }
            },
            ["Microsoft.VC90.CRT"] = new()
            {
                Generation = "2008",
                Files = new[]
                {
                    new ClassicRuntimeFile { Name = "msvcr90.dll", Size = 653136, Crc32 = 0x15571c55 },
                    new ClassicRuntimeFile { Name = "msvcp90.dll", Size = 569680, Crc32 = 0xb340e0b4 },
                    new ClassicRuntimeFile { Name = "msvcm90.dll", Size = 225280, Crc32 = 0x61699264 }
                }
            },
            ["Microsoft.VC90.MFC"] = new()
            {
                Generation = "2008",
                Files = new[]
                {
                    new ClassicRuntimeFile { Name = "mfc90.dll", Size = 3766600, Crc32 = 0xa226965d },
                    new ClassicRuntimeFile { Name = "mfc90u.dll", Size = 3781960, Crc32 = 0x39a27e89 },
                    new ClassicRuntimeFile { Name = "mfcm90.dll", Size = 59904, Crc32 = 0x665a457f },
                    new ClassicRuntimeFile { Name = "mfcm90u.dll", Size = 59904, Crc32 = 0x64389f84 }
                }
            },
            ["Microsoft.VC90.MFCLOC"] = new()
            {
                Generation = "2008",
                Files = new[]
                {
                    new ClassicRuntimeFile { Name = "mfc90chs.dll", Size = 35664, Crc32 = 0x3406dba0 },
                    new ClassicRuntimeFile { Name = "mfc90cht.dll", Size = 36688, Crc32 = 0xd2c99ffb },
                    new ClassicRuntimeFile { Name = "mfc90deu.dll", Size = 63312, Crc32 = 0xb2e6614e },
                    new ClassicRuntimeFile { Name = "mfc90enu.dll", Size = 53584, Crc32 = 0xd37c0a2a },
                    new ClassicRuntimeFile { Name = "mfc90esn.dll", Size = 61776, Crc32 = 0x4cff76d5 },
                    new ClassicRuntimeFile { Name = "mfc90esp.dll", Size = 61776, Crc32 = 0xb619774f },
                    new ClassicRuntimeFile { Name = "mfc90fra.dll", Size = 62800, Crc32 = 0xdac9cc99 },
                    new ClassicRuntimeFile { Name = "mfc90ita.dll", Size = 61264, Crc32 = 0x6973141c },
                    new ClassicRuntimeFile { Name = "mfc90jpn.dll", Size = 43344, Crc32 = 0x5383b4d3 },
                    new ClassicRuntimeFile { Name = "mfc90kor.dll", Size = 42832, Crc32 = 0x6dc38323 },
                    new ClassicRuntimeFile { Name = "mfc90rus.dll", Size = 59728, Crc32 = 0xa996e9df }
                }
            }
        };

        private static readonly SemaphoreSlim _runtimeGate = new(1, 1);

        public static string RuntimesDirectory => Path.Combine(Paths.Classic, "runtimes");

        /// <summary>
        /// Makes sure the Visual C++ 2005/2008 runtime assemblies the
        /// client's executables request are deployed as private
        /// side-by-side assemblies next to every executable of the client.
        ///
        /// Era clients were built against Microsoft.VC80.CRT/.MFC (2007) or
        /// Microsoft.VC90.CRT/.MFC (2008-2013) and fail to start with
        /// ERROR_SXS_CANT_START on a modern machine because neither the
        /// archive packages nor Windows itself provides those assemblies.
        /// The assemblies are Microsoft's own binaries, downloaded once
        /// from the official redistributable packages above (pinned by
        /// SHA-256, extracted without running the installer) and cached
        /// under the Classic folder, so Tide.exe itself stays light and
        /// later clients reuse the cache. Runs at install time and again
        /// before every launch, so clients installed by older Tide
        /// versions are repaired on their next launch. When the runtimes
        /// cannot be obtained or deployed this throws a Japanese error
        /// instead of letting the launch fail with the raw SxS error, and
        /// the next install or launch attempt retries from scratch.
        ///
        /// The identity version written into each deployed manifest is the
        /// exact version the folder's executables request (read from their
        /// own manifests), falling back to the era base version above.
        /// This matters: March 2007 requests 8.0.50608.0, while the
        /// MFC Security Update payload's own manifest says 8.0.50727.6195,
        /// and side-by-side private-assembly probing requires an exact
        /// identity match, so deploying the payload manifest unchanged
        /// left the client unable to start (14001) even though every DLL
        /// was present. An application configuration file cannot fix this
        /// either: per-application redirection is ignored unless the
        /// application compatibility database enables it. Existing
        /// deployments are verified byte for byte and repaired (missing
        /// or corrupt DLLs are restored, a wrong-version manifest is
        /// rewritten), so a client installed by an older Tide starts
        /// without reinstalling.
        /// </summary>
        private static async Task EnsureClassicRuntimesAsync(string code, IProgress<string>? status, CancellationToken ct)
        {
            await _runtimeGate.WaitAsync(ct);

            try
            {
                string clientDir = ClientDirectory(code);

                if (!Directory.Exists(clientDir))
                    return;

                // the folders that hold executables: the client root itself
                // and its first-level subfolders (Player, Studio, ...)
                var targets = new List<(string Directory, List<string> Executables)>();

                var rootExecutables = Directory.EnumerateFiles(clientDir, "*.exe").ToList();

                if (rootExecutables.Count > 0)
                    targets.Add((clientDir, rootExecutables));

                foreach (string sub in Directory.EnumerateDirectories(clientDir))
                {
                    var executables = Directory.EnumerateFiles(sub, "*.exe").ToList();

                    if (executables.Count > 0)
                        targets.Add((sub, executables));
                }

                // what each folder needs: every assembly of each requested
                // generation, under the exact identity its executables ask
                // for (or the era base identity when they do not ask)
                var plan = new List<(string Target, string Assembly, string DesiredVersion)>();

                foreach (var (target, executables) in targets)
                {
                    var requestedVersions = CollectRequestedRuntimeVersions(executables);

                    var generations = new HashSet<string>(
                        requestedVersions.Keys
                            .Select(assembly => ClassicRuntimeAssemblies.TryGetValue(assembly, out var info) ? info.Generation : null)
                            .Where(generation => generation is not null)
                            .Select(generation => generation!),
                        StringComparer.OrdinalIgnoreCase);

                    foreach (var (assembly, info) in ClassicRuntimeAssemblies)
                    {
                        if (!generations.Contains(info.Generation))
                            continue;

                        string desiredVersion = requestedVersions.TryGetValue(assembly, out string? requested)
                            ? requested
                            : ClassicRuntimeBaseVersions[assembly];

                        plan.Add((target, assembly, desiredVersion));
                    }
                }

                if (plan.Count == 0)
                    return;

                var missing = plan
                    .Where(step => !IsRuntimeDeploymentCurrent(step.Target, step.Assembly, step.DesiredVersion))
                    .ToList();

                if (missing.Count == 0)
                    return;

                var neededGenerations = missing
                    .Select(step => ClassicRuntimeAssemblies[step.Assembly].Generation)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                await EnsureRuntimeCacheAsync(neededGenerations, status, ct);

                foreach (var step in missing)
                    DeployClassicRuntimeAssembly(step.Assembly, step.Target, step.DesiredVersion);

                var stillMissing = plan
                    .Where(step => !IsRuntimeDeploymentCurrent(step.Target, step.Assembly, step.DesiredVersion))
                    .ToList();

                if (stillMissing.Count > 0)
                {
                    throw new InvalidDataException(
                        "The Visual C++ runtime deployment is still incomplete: "
                        + String.Join(", ", stillMissing.Select(step => $"{step.Assembly} {step.DesiredVersion} in {step.Target}")));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to prepare the classic Visual C++ runtimes");
                App.Logger.WriteException(LOG_IDENT, ex);
                throw new InvalidOperationException(
                    String.Format(Strings.Menu_Manager_Classic_RuntimeDownloadFailed, ex.Message), ex);
            }
            finally
            {
                _runtimeGate.Release();
            }
        }

        /// <summary>
        /// The VC80/VC90 assembly versions the executables in one folder
        /// request, by assembly name. When executables in the same folder
        /// disagree (only one private manifest can exist per assembly),
        /// the player executable's request wins, as that is the one Tide
        /// launches; the conflict is logged.
        /// </summary>
        private static Dictionary<string, string> CollectRequestedRuntimeVersions(List<string> executables)
        {
            var requests = new Dictionary<string, List<(string Executable, string Version)>>(StringComparer.OrdinalIgnoreCase);

            foreach (string executable in executables)
            {
                foreach (var (assembly, version) in ReadRequestedRuntimeVersions(executable))
                {
                    if (!requests.TryGetValue(assembly, out var list))
                    {
                        list = new List<(string, string)>();
                        requests[assembly] = list;
                    }

                    list.Add((executable, version));
                }
            }

            var chosen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (assembly, list) in requests)
            {
                var distinctVersions = list.Select(x => x.Version).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                if (distinctVersions.Count == 1)
                {
                    chosen[assembly] = distinctVersions[0];
                    continue;
                }

                var preferred = list.FirstOrDefault(x =>
                {
                    string name = Path.GetFileName(x.Executable);
                    return name.Equals("Roblox.exe", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Player", StringComparison.OrdinalIgnoreCase);
                });

                chosen[assembly] = preferred.Version ?? list[0].Version;

                App.Logger.WriteLine(LOG_IDENT,
                    $"Executables request conflicting {assembly} versions ({String.Join(", ", distinctVersions)}); deploying {chosen[assembly]} for the player executable");
            }

            return chosen;
        }

        /// <summary>
        /// Reads the Microsoft.VC80.*/VC90.* dependent-assembly identities
        /// from an executable's embedded manifest (plain XML in the file)
        /// and any external .manifest beside it. Only x86 identities with
        /// the Visual C++ public key token are returned.
        /// </summary>
        private static List<(string Assembly, string Version)> ReadRequestedRuntimeVersions(string executablePath)
        {
            var found = new List<(string, string)>();

            try
            {
                string embeddedText = Encoding.UTF8.GetString(File.ReadAllBytes(executablePath));

                // an embedded manifest makes the loader ignore any
                // external .manifest beside the executable, so the
                // external file is only consulted when the executable
                // carries no manifest of its own
                if (Regex.IsMatch(embeddedText, @"<assembly\b", RegexOptions.IgnoreCase))
                {
                    ParseRequestedRuntimeVersions(embeddedText, found);
                }
                else
                {
                    string externalManifest = executablePath + ".manifest";

                    if (File.Exists(externalManifest))
                        ParseRequestedRuntimeVersions(File.ReadAllText(externalManifest), found);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to read the runtime requests of {executablePath}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return found;
        }

        private static void ParseRequestedRuntimeVersions(string text, List<(string Assembly, string Version)> found)
        {
            foreach (Match tag in Regex.Matches(text, @"<assemblyIdentity\b[^>]*>", RegexOptions.IgnoreCase))
            {
                var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (Match attribute in Regex.Matches(tag.Value, @"(\w+)\s*=\s*(?:""([^""]*)""|'([^']*)')"))
                    attributes[attribute.Groups[1].Value] = attribute.Groups[2].Success
                        ? attribute.Groups[2].Value
                        : attribute.Groups[3].Value;

                if (!attributes.TryGetValue("name", out string? name) || name is null)
                    continue;

                if (!name.StartsWith("Microsoft.VC80.", StringComparison.OrdinalIgnoreCase)
                    && !name.StartsWith("Microsoft.VC90.", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!attributes.TryGetValue("version", out string? version) || version is null
                    || !Regex.IsMatch(version, @"^\d+\.\d+\.\d+\.\d+$")
                    // side-by-side identity components are 16-bit; a larger
                    // value can never bind, so fall back to the era base
                    // identity instead of deploying an invalid manifest
                    || version.Split('.').Any(part => !UInt16.TryParse(part, out _)))
                    continue;

                if (attributes.TryGetValue("processorArchitecture", out string? architecture)
                    && !String.Equals(architecture, "x86", StringComparison.OrdinalIgnoreCase)
                    && architecture != "*")
                    continue;

                if (attributes.TryGetValue("publicKeyToken", out string? token)
                    && !String.Equals(token, ClassicRuntimePublicKeyToken, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (attributes.TryGetValue("type", out string? type)
                    && !String.Equals(type, "win32", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!found.Contains((name, version)))
                    found.Add((name, version));
            }
        }

        /// <summary>
        /// Whether one private assembly is already deployed exactly as
        /// required: the manifest carries the requested identity and lists
        /// every file without stale hash data, and every DLL matches the
        /// pinned size and CRC-32.
        /// </summary>
        private static bool IsRuntimeDeploymentCurrent(string target, string assembly, string desiredVersion)
        {
            try
            {
                string assemblyDirectory = Path.Combine(target, assembly);
                string manifestPath = Path.Combine(assemblyDirectory, assembly + ".manifest");

                if (!File.Exists(manifestPath)
                    || !IsRuntimeManifestCurrent(File.ReadAllText(manifestPath), assembly, desiredVersion))
                    return false;

                foreach (var file in ClassicRuntimeAssemblies[assembly].Files)
                {
                    string path = Path.Combine(assemblyDirectory, file.Name);

                    if (!File.Exists(path)
                        || new FileInfo(path).Length != file.Size
                        || ComputeFileCrc32(path) != file.Crc32)
                        return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to verify the {assembly} deployment in {target}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        /// <summary>
        /// Deploys or repairs one private assembly in one folder from the
        /// runtime cache: every DLL is verified against the pinned size
        /// and CRC-32 and restored when missing or different, and the
        /// manifest is written with the exact identity version the
        /// folder's executables request.
        /// </summary>
        private static void DeployClassicRuntimeAssembly(string assembly, string target, string desiredVersion)
        {
            var info = ClassicRuntimeAssemblies[assembly];
            string cacheDirectory = Path.Combine(RuntimesDirectory, assembly);
            string cacheManifestPath = Path.Combine(cacheDirectory, assembly + ".manifest");

            if (!File.Exists(cacheManifestPath))
                throw new InvalidDataException($"The cached runtime payload has no manifest for {assembly}.");

            string payloadManifestXml = File.ReadAllText(cacheManifestPath);
            string payloadVersion = ReadManifestIdentity(payloadManifestXml)?.Version ?? "";

            if (Version.TryParse(desiredVersion, out Version? desired)
                && Version.TryParse(payloadVersion, out Version? payload)
                && desired is not null && payload is not null && desired > payload)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    $"{assembly} version {desiredVersion} was requested but the downloaded payload is {payloadVersion}; deploying the payload under the requested identity");
            }

            string assemblyDirectory = Path.Combine(target, assembly);
            Directory.CreateDirectory(assemblyDirectory);

            bool repaired = false;

            foreach (var file in info.Files)
            {
                string destinationPath = Path.Combine(assemblyDirectory, file.Name);

                if (File.Exists(destinationPath)
                    && new FileInfo(destinationPath).Length == file.Size
                    && ComputeFileCrc32(destinationPath) == file.Crc32)
                    continue;

                string cachePath = Path.Combine(cacheDirectory, file.Name);
                File.Copy(cachePath, destinationPath, true);
                repaired = true;
            }

            string manifestPath = Path.Combine(assemblyDirectory, assembly + ".manifest");
            bool manifestCurrent = false;

            if (File.Exists(manifestPath))
            {
                try
                {
                    manifestCurrent = IsRuntimeManifestCurrent(
                        File.ReadAllText(manifestPath), assembly, desiredVersion);
                }
                catch
                {
                    manifestCurrent = false;
                }
            }

            if (!manifestCurrent)
            {
                string desiredManifestXml = BuildRuntimeManifestXml(payloadManifestXml, assembly, desiredVersion);
                File.WriteAllText(manifestPath, desiredManifestXml, new UTF8Encoding(false));
                repaired = true;
            }

            if (repaired)
                App.Logger.WriteLine(LOG_IDENT, $"Deployed the {assembly} {desiredVersion} private assembly next to the classic executables in {target}");
        }

        private static (string Name, string Version)? ReadManifestIdentity(string manifestXml)
        {
            try
            {
                var document = XDocument.Parse(manifestXml);
                var identity = document.Descendants().FirstOrDefault(x => x.Name.LocalName == "assemblyIdentity");
                string? name = identity?.Attribute("name")?.Value;
                string? version = identity?.Attribute("version")?.Value;

                if (name is null || version is null)
                    return null;

                return (name, version);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// The payload manifest with its identity rewritten to the
        /// requested version. The file list is completed from the pinned
        /// file table and all hash data is dropped, so the newer
        /// servicing DLLs bind under the older requested identity exactly
        /// as publisher policy would redirect them in WinSxS.
        /// </summary>
        private static string BuildRuntimeManifestXml(string payloadManifestXml, string assembly, string desiredVersion)
        {
            var document = XDocument.Parse(payloadManifestXml);
            var root = document.Root ?? throw new InvalidDataException($"The downloaded {assembly} manifest has no root element.");
            XNamespace ns = root.Name.Namespace;

            var identity = root.Elements().FirstOrDefault(x => x.Name.LocalName == "assemblyIdentity");

            if (identity is null)
            {
                identity = new XElement(ns + "assemblyIdentity");
                root.AddFirst(identity);
            }

            identity.SetAttributeValue("type", "win32");
            identity.SetAttributeValue("name", assembly);
            identity.SetAttributeValue("version", desiredVersion);
            identity.SetAttributeValue("processorArchitecture", "x86");
            identity.SetAttributeValue("publicKeyToken", ClassicRuntimePublicKeyToken);

            var listedFiles = new HashSet<string>(
                root.Elements().Where(x => x.Name.LocalName == "file")
                    .Select(x => x.Attribute("name")?.Value ?? ""),
                StringComparer.OrdinalIgnoreCase);

            foreach (var file in root.Elements().Where(x => x.Name.LocalName == "file"))
            {
                file.Attribute("hash")?.Remove();
                file.Attribute("hashalg")?.Remove();
                file.Elements().Remove();
            }

            foreach (var file in ClassicRuntimeAssemblies[assembly].Files)
            {
                if (!listedFiles.Contains(file.Name))
                    root.Add(new XElement(ns + "file", new XAttribute("name", file.Name)));
            }

            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\r\n" + root.ToString();
        }

        private static bool IsRuntimeManifestCurrent(string manifestXml, string assembly, string desiredVersion)
        {
            var document = XDocument.Parse(manifestXml);
            var root = document.Root;

            if (root is null)
                return false;

            var identity = root.Elements().FirstOrDefault(x => x.Name.LocalName == "assemblyIdentity");

            if (identity is null
                || !String.Equals(identity.Attribute("type")?.Value, "win32", StringComparison.OrdinalIgnoreCase)
                || !String.Equals(identity.Attribute("name")?.Value, assembly, StringComparison.OrdinalIgnoreCase)
                || !String.Equals(identity.Attribute("version")?.Value, desiredVersion, StringComparison.OrdinalIgnoreCase)
                || !String.Equals(identity.Attribute("processorArchitecture")?.Value, "x86", StringComparison.OrdinalIgnoreCase)
                || !String.Equals(identity.Attribute("publicKeyToken")?.Value, ClassicRuntimePublicKeyToken, StringComparison.OrdinalIgnoreCase))
                return false;

            var fileElements = root.Elements().Where(x => x.Name.LocalName == "file").ToList();

            // stale hash data from the payload manifest must not survive:
            // it describes the payload identity, not the requested one
            if (fileElements.Any(x => x.Attribute("hash") is not null
                    || x.Attribute("hashalg") is not null
                    || x.Elements().Any()))
                return false;

            var listedFiles = new HashSet<string>(
                fileElements.Select(x => x.Attribute("name")?.Value ?? ""),
                StringComparer.OrdinalIgnoreCase);

            foreach (var file in ClassicRuntimeAssemblies[assembly].Files)
            {
                if (!listedFiles.Contains(file.Name))
                    return false;
            }

            return true;
        }

        private static uint ComputeFileCrc32(string path)
        {
            // Standard IEEE CRC-32, implemented locally so this does not
            // depend on a SharpZipLib namespace that differs by version.
            uint crc = 0xFFFFFFFF;
            byte[] buffer = new byte[81920];

            using var stream = File.OpenRead(path);
            int read;

            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    crc ^= buffer[i];

                    for (int bit = 0; bit < 8; bit++)
                        crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
                }
            }

            return crc ^ 0xFFFFFFFF;
        }

        /// <summary>
        /// Whether the extracted runtime set of one generation is fully
        /// cached: every assembly manifest carries the payload identity
        /// and every DLL matches the pinned size and CRC-32.
        /// </summary>
        private static bool IsRuntimeCacheComplete(string generation, string? rootDirectory = null)
        {
            try
            {
                var package = ClassicRuntimePackages.First(x => x.Generation == generation);

                foreach (var (assembly, info) in ClassicRuntimeAssemblies)
                {
                    if (info.Generation != generation)
                        continue;

                    string cacheDirectory = Path.Combine(rootDirectory ?? RuntimesDirectory, assembly);
                    string manifestPath = Path.Combine(cacheDirectory, assembly + ".manifest");

                    if (!File.Exists(manifestPath))
                        return false;

                    var identity = ReadManifestIdentity(File.ReadAllText(manifestPath));

                    if (identity is null
                        || !String.Equals(identity.Value.Name, assembly, StringComparison.OrdinalIgnoreCase)
                        || identity.Value.Version != package.PayloadVersion)
                        return false;

                    foreach (var file in info.Files)
                    {
                        string path = Path.Combine(cacheDirectory, file.Name);

                        if (!File.Exists(path)
                            || new FileInfo(path).Length != file.Size
                            || ComputeFileCrc32(path) != file.Crc32)
                            return false;
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to verify the cached Visual C++ {generation} runtimes");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        /// <summary>
        /// Downloads and caches the runtime set of each missing
        /// generation. The cache is only promoted once the whole set has
        /// been extracted and verified, so an interrupted download is
        /// retried cleanly on the next attempt.
        /// </summary>
        private static async Task EnsureRuntimeCacheAsync(
            List<string> generations, IProgress<string>? status, CancellationToken ct)
        {
            Directory.CreateDirectory(RuntimesDirectory);

            foreach (string generation in generations)
            {
                if (IsRuntimeCacheComplete(generation))
                    continue;

                var package = ClassicRuntimePackages.First(x => x.Generation == generation);
                string packagePath = await DownloadRuntimePackageAsync(package, status, ct);
                string stagingDirectory = Path.Combine(
                    RuntimesDirectory, ".staging-" + Guid.NewGuid().ToString("N"));

                try
                {
                    ExtractRuntimePackage(packagePath, package, stagingDirectory, ct);

                    // verify the staged set before touching the existing
                    // cache, so a bad extraction cannot destroy a working
                    // cache and then fail
                    string harvestDirectory = Path.Combine(stagingDirectory, "harvest");

                    if (!IsRuntimeCacheComplete(generation, harvestDirectory))
                        throw new InvalidDataException($"The extracted Visual C++ {generation} runtime set did not verify.");

                    foreach (var (assembly, info) in ClassicRuntimeAssemblies)
                    {
                        if (info.Generation != generation)
                            continue;

                        string staged = Path.Combine(stagingDirectory, "harvest", assembly);
                        string destination = Path.Combine(RuntimesDirectory, assembly);

                        if (Directory.Exists(destination))
                            SafeDirectoryDelete.DeleteRecursive(destination);

                        Directory.Move(staged, destination);
                    }

                    if (!IsRuntimeCacheComplete(generation))
                        throw new InvalidDataException($"The extracted Visual C++ {generation} runtime set did not verify.");

                    App.Logger.WriteLine(LOG_IDENT, $"Cached the Visual C++ {generation} runtimes from Microsoft's redistributable package");
                }
                finally
                {
                    TryDeleteFile(packagePath);
                    TryDeleteDirectory(stagingDirectory);
                }
            }
        }

        /// <summary>
        /// Downloads one pinned Microsoft redistributable package,
        /// verifying its exact size and SHA-256 while streaming. Returns
        /// the temporary file path; the caller deletes it.
        /// </summary>
        private static async Task<string> DownloadRuntimePackageAsync(
            ClassicRuntimePackage package, IProgress<string>? status, CancellationToken ct)
        {
            string tempPath = Path.Combine(
                RuntimesDirectory, ".download-" + Guid.NewGuid().ToString("N") + ".tmp");

            try
            {
                status?.Report(String.Format(
                    Strings.Menu_Manager_Classic_RuntimeDownloading, package.Generation, 0));
                App.Logger.WriteLine(LOG_IDENT,
                    $"Downloading the Visual C++ {package.Generation} redistributable from Microsoft...");

                using var stallTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stallTimeout.CancelAfter(TimeSpan.FromMinutes(1));

                using var response = await DownloadClient.GetAsync(
                    package.Url, HttpCompletionOption.ResponseHeadersRead, stallTimeout.Token);
                response.EnsureSuccessStatusCode();

                if (response.RequestMessage?.RequestUri is Uri finalUri
                    && finalUri.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidDataException("The runtime download was redirected away from HTTPS.");

                await using var source = await response.Content.ReadAsStreamAsync(stallTimeout.Token);
                await using var destination = new FileStream(
                    tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                var buffer = new byte[81920];
                long totalBytes = 0;
                long lastReportedMb = -1;
                int bytesRead;

                while ((bytesRead = await source.ReadAsync(buffer, stallTimeout.Token)) > 0)
                {
                    stallTimeout.CancelAfter(TimeSpan.FromMinutes(1));
                    totalBytes += bytesRead;

                    if (totalBytes > package.Size)
                        throw new InvalidDataException(
                            $"The Visual C++ {package.Generation} package is larger than the pinned size and was discarded.");

                    await destination.WriteAsync(buffer.AsMemory(0, bytesRead), stallTimeout.Token);
                    sha256.AppendData(buffer, 0, bytesRead);

                    long megabytes = totalBytes / (1024 * 1024);

                    if (megabytes != lastReportedMb)
                    {
                        lastReportedMb = megabytes;
                        status?.Report(String.Format(
                            Strings.Menu_Manager_Classic_RuntimeDownloading, package.Generation, megabytes));
                    }
                }

                await destination.FlushAsync(stallTimeout.Token);

                byte[] actualHash = sha256.GetHashAndReset();
                byte[] expectedHash = Convert.FromHexString(package.Sha256);

                if (totalBytes != package.Size
                    || !CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                {
                    throw new InvalidDataException(
                        $"The downloaded Visual C++ {package.Generation} package did not match the pinned SHA-256 and was discarded.");
                }

                App.Logger.WriteLine(LOG_IDENT,
                    $"Downloaded and verified the Visual C++ {package.Generation} redistributable ({totalBytes} bytes)");

                return tempPath;
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }
        }

        /// <summary>
        /// Extracts the needed assemblies from a verified redistributable
        /// package without running its installer: the package is a
        /// cabinet archive wrapping an MSI and/or a second cabinet, and
        /// the assemblies live in cabinets inside those. Every embedded
        /// cabinet is carved out and unpacked with Windows' own
        /// expand.exe, then the pinned files are harvested by name, size
        /// and CRC-32 into the staging harvest folder.
        /// </summary>
        private static void ExtractRuntimePackage(
            string packagePath, ClassicRuntimePackage package, string stagingDirectory, CancellationToken ct)
        {
            string extractDirectory = Path.Combine(stagingDirectory, "extract");
            string cabinetDirectory = Path.Combine(stagingDirectory, "cabinets");
            string harvestDirectory = Path.Combine(stagingDirectory, "harvest");
            Directory.CreateDirectory(extractDirectory);
            Directory.CreateDirectory(cabinetDirectory);
            Directory.CreateDirectory(harvestDirectory);

            var pending = new Queue<string>();
            pending.Enqueue(packagePath);
            var scanned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int cabinetCount = 0;
            int round = 0;

            while (pending.Count > 0 && round < 4)
            {
                round++;
                int inRound = pending.Count;

                for (int i = 0; i < inRound; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    string candidate = pending.Dequeue();

                    if (!scanned.Add(Path.GetFullPath(candidate)) || !File.Exists(candidate))
                        continue;

                    foreach (var (offset, length) in FindEmbeddedCabinets(candidate))
                    {
                        string cabinetPath = Path.Combine(cabinetDirectory, $"cabinet{cabinetCount}.cab");
                        string cabinetExtract = Path.Combine(extractDirectory, cabinetCount.ToString());
                        cabinetCount++;
                        Directory.CreateDirectory(cabinetExtract);

                        using (var source = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read))
                        using (var destination = new FileStream(cabinetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            source.Seek(offset, SeekOrigin.Begin);
                            var buffer = new byte[81920];
                            long remaining = length;

                            while (remaining > 0)
                            {
                                int read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));

                                if (read == 0)
                                    break;

                                destination.Write(buffer, 0, read);
                                remaining -= read;
                            }
                        }

                        if (!RunExpand(cabinetPath, cabinetExtract, ct))
                            continue;

                        foreach (string extracted in Directory.EnumerateFiles(
                            cabinetExtract, "*", SearchOption.AllDirectories))
                        {
                            string extension = Path.GetExtension(extracted);

                            if (extension.Equals(".cab", StringComparison.OrdinalIgnoreCase)
                                || extension.Equals(".msi", StringComparison.OrdinalIgnoreCase))
                                pending.Enqueue(extracted);
                        }
                    }
                }
            }

            var extractedFiles = Directory.Exists(extractDirectory)
                ? Directory.EnumerateFiles(extractDirectory, "*", SearchOption.AllDirectories).ToList()
                : new List<string>();

            foreach (var (assembly, info) in ClassicRuntimeAssemblies)
            {
                if (info.Generation != package.Generation)
                    continue;

                string assemblyHarvest = Path.Combine(harvestDirectory, assembly);
                Directory.CreateDirectory(assemblyHarvest);

                string? manifestSource = extractedFiles.FirstOrDefault(path =>
                {
                    string name = Path.GetFileName(path);

                    if (!name.StartsWith("manifest.", StringComparison.OrdinalIgnoreCase))
                        return false;

                    try
                    {
                        var identity = ReadManifestIdentity(File.ReadAllText(path));
                        return identity is not null
                            && String.Equals(identity.Value.Name, assembly, StringComparison.OrdinalIgnoreCase)
                            && identity.Value.Version == package.PayloadVersion;
                    }
                    catch
                    {
                        return false;
                    }
                });

                if (manifestSource is null)
                    throw new InvalidDataException($"The Visual C++ {package.Generation} package contains no {assembly} manifest.");

                File.Copy(manifestSource, Path.Combine(assemblyHarvest, assembly + ".manifest"), true);

                foreach (var file in info.Files)
                {
                    string? source = extractedFiles.FirstOrDefault(path =>
                        Path.GetFileName(path).StartsWith(file.Name + ".", StringComparison.OrdinalIgnoreCase)
                        && new FileInfo(path).Length == file.Size
                        && ComputeFileCrc32(path) == file.Crc32);

                    if (source is null)
                        throw new InvalidDataException($"The Visual C++ {package.Generation} package contains no verified {file.Name}.");

                    File.Copy(source, Path.Combine(assemblyHarvest, file.Name), true);
                }
            }
        }

        /// <summary>
        /// Locates cabinet archives embedded in a file (the
        /// redistributable executable and its MSI both carry them) by
        /// their MSCF signature and a sane cabinet header.
        /// </summary>
        private static List<(long Offset, long Length)> FindEmbeddedCabinets(string path)
        {
            var cabinets = new List<(long, long)>();
            byte[] data = File.ReadAllBytes(path);

            for (int i = 0; i + 36 <= data.Length; i++)
            {
                if (data[i] != (byte)'M' || data[i + 1] != (byte)'S'
                    || data[i + 2] != (byte)'C' || data[i + 3] != (byte)'F')
                    continue;

                uint cabinetSize = BitConverter.ToUInt32(data, i + 8);
                uint filesOffset = BitConverter.ToUInt32(data, i + 16);
                byte versionMinor = data[i + 24];
                byte versionMajor = data[i + 25];
                ushort folderCount = BitConverter.ToUInt16(data, i + 26);
                ushort fileCount = BitConverter.ToUInt16(data, i + 28);

                if (versionMajor != 1 || versionMinor != 3
                    || cabinetSize < 36 || i + (long)cabinetSize > data.Length
                    || filesOffset < 36 || filesOffset >= cabinetSize
                    || folderCount < 1 || folderCount > 64
                    || fileCount < 1 || fileCount > 2048)
                    continue;

                cabinets.Add((i, cabinetSize));
                i += (int)cabinetSize - 1;
            }

            return cabinets;
        }

        /// <summary>
        /// Unpacks one cabinet with Windows' built-in expand.exe, which
        /// handles the LZX compression these packages use. Returns false
        /// when the cabinet could not be unpacked; the harvest step
        /// decides whether anything essential is missing.
        /// </summary>
        private static bool RunExpand(string cabinetPath, string destinationDirectory, CancellationToken ct)
        {
            string expandPath = Path.Combine(Environment.SystemDirectory, "expand.exe");

            var startInfo = new ProcessStartInfo
            {
                FileName = expandPath,
                Arguments = $"\"{cabinetPath}\" -F:* \"{destinationDirectory}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = Process.Start(startInfo);

            if (process is null)
                return false;

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();

            try
            {
                // poll instead of one 120-second wait so
                // cancellation stops expand.exe promptly instead
                // of leaving it writing into a staging folder the
                // caller is about to delete
                var deadline = DateTimeOffset.UtcNow.AddSeconds(120);

                while (!process.WaitForExit(500))
                {
                    if (ct.IsCancellationRequested)
                    {
                        try { process.Kill(true); } catch { }
                        ct.ThrowIfCancellationRequested();
                    }

                    if (DateTimeOffset.UtcNow >= deadline)
                    {
                        try { process.Kill(true); } catch { }
                        App.Logger.WriteLine(LOG_IDENT, $"expand.exe timed out on {cabinetPath}");
                        return false;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                try { process.Kill(true); } catch { }
                throw;
            }

            ct.ThrowIfCancellationRequested();

            string output = outputTask.GetAwaiter().GetResult();
            string error = errorTask.GetAwaiter().GetResult();

            if (process.ExitCode != 0)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    $"expand.exe failed on {cabinetPath} with exit code {process.ExitCode}: {error.Trim()} {output.Trim()}");
                return false;
            }

            return true;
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
                App.Logger.WriteLine(LOG_IDENT, $"Failed to delete the temporary file {path}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    SafeDirectoryDelete.DeleteRecursive(path);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to delete the temporary folder {path}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public static void DeleteClient(string code)
        {
            _classicOperationGate.Wait();

            try
            {
                DeleteClientCore(code);
            }
            finally
            {
                _classicOperationGate.Release();
            }
        }

        private static void DeleteClientCore(string code)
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

                    SafeDirectoryDelete.DeleteRecursive(path);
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
            // the standard install roots, plus a per-user / DOTNET_ROOT
            // install, which the web server would happily use but the old
            // check reported as "runtime missing"
            var sharedFolders = new List<string>();

            foreach (string root in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            })
            {
                if (!String.IsNullOrEmpty(root))
                    sharedFolders.Add(Path.Combine(root, "dotnet", "shared", "Microsoft.AspNetCore.App"));
            }

            foreach (string? root in new[]
            {
                Environment.GetEnvironmentVariable("DOTNET_ROOT"),
                Environment.GetEnvironmentVariable("DOTNET_ROOT_X64"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet")
            })
            {
                if (!String.IsNullOrEmpty(root))
                    sharedFolders.Add(Path.Combine(root, "shared", "Microsoft.AspNetCore.App"));
            }

            foreach (string sharedFolder in sharedFolders)
            {

                try
                {
                    if (!Directory.Exists(sharedFolder))
                        continue;

                    foreach (string dir in Directory.GetDirectories(sharedFolder))
                    {
                        if (Version.TryParse(Path.GetFileName(dir), out Version? version) && version is not null && version.Major >= 6)
                            return true;
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not inspect the ASP.NET Core runtime folder {sharedFolder}");
                    App.Logger.WriteException(LOG_IDENT, ex);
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
        /// The classic engine reads its launch state from a
        /// UserSettings.json in its app data folders: which client, which
        /// map (as a path relative to the maps folder), and who the local
        /// player is. Two copies are written: the web server's shared
        /// library and the helper DLL inside the old client executable
        /// both read VoidstrapClientData (the helper only does so
        /// after PatchHelperLibrary repairs its folder-name string;
        /// see there), and the VoidstrapClient copy is kept identical
        /// for any component that still looks there. The helper parses
        /// its copy with a strict JSON parser and exits the whole client
        /// process (after a "Failed to parse JSON file" dialog) when the
        /// file is unreadable or malformed, so both copies must end up
        /// holding the same valid document before anything is started.
        /// The identity and options of a previous session are kept when
        /// they are usable; anything malformed or of the wrong type is
        /// replaced with the default instead of being carried forward.
        /// </summary>
        private static void WriteUserSettings(string code, string? mapRelativePath)
        {
            int playerId = 0;
            string playerName = String.Empty;
            JsonObject? existingRoot = null;

            // Take the previous settings from whichever copy still
            // parses; a corrupt copy must not wipe the identity kept in
            // the other one, and neither corrupt copy may survive the
            // write below.
            foreach (string folder in new[] { UserSettingsFolder, WebServerSettingsFolder })
            {
                string existingPath = Path.Combine(folder, "UserSettings.json");

                try
                {
                    if (File.Exists(existingPath)
                        && JsonNode.Parse(File.ReadAllText(existingPath)) is JsonObject existing)
                    {
                        existingRoot = existing;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not read the previous classic user settings from {existingPath}; they will be regenerated");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            if (existingRoot?["Player"] is JsonObject existingPlayer)
            {
                if (existingPlayer["Id"] is JsonValue idValue
                    && idValue.TryGetValue<int>(out int existingId))
                {
                    playerId = existingId;
                }

                if (existingPlayer["Name"] is JsonValue nameValue
                    && nameValue.TryGetValue<string>(out string? existingName)
                    && existingName is not null)
                {
                    playerName = existingName;
                }
            }

            if (playerId <= 0)
                playerId = Random.Shared.Next(1, 10000000);

            if (String.IsNullOrWhiteSpace(playerName))
                playerName = "Player";

            // Merge into the previous settings instead of replacing the
            // whole file: the old code reset Character/Inventory/
            // OutfitPreferences (and every Launch option the user or the
            // server had changed) on every single launch.
            var root = existingRoot ?? new JsonObject();

            if (root["Launch"] is not JsonObject launch)
            {
                launch = new JsonObject();
                root["Launch"] = launch;
            }

            launch["SelectedMap"] = String.IsNullOrEmpty(mapRelativePath) ? null : JsonValue.Create(mapRelativePath);
            launch["SelectedClient"] = code;

            // Every known option is type-checked, not just defaulted
            // when absent: a value of the wrong type left over from an
            // older or foreign settings file makes the web server's
            // deserialiser reject the whole document, and the helper
            // DLL treats several of these as fatal parse errors.
            EnsureString(launch, "PreferredStudioType", "MFC");
            EnsureInt(launch, "BootstrapperLaunchType", 2);
            EnsureBool(launch, "AutoSaveEnabled", true);
            EnsureBool(launch, "ExperimentalPlayerlistEnabled", false);
            EnsureInt(launch, "CustomGraphicsApi", 0);
            EnsureBool(launch, "EggHuntMode", false);
            EnsureBool(launch, "AutoSaveDebug", false);

            // the web server declares these three as uint, so a negative
            // leftover makes its deserialiser reject the whole document
            // even though the helper DLL would parse it fine
            EnsureUInt(launch, "AutoSaveChangesPerPlayer", 100);
            EnsureUInt(launch, "AutoSaveCheckInterval", 1800);
            EnsureUInt(launch, "AutoSaveCooldown", 900);
            EnsureBool(launch, "ClientLargerPlayerListNameLength", true);
            EnsureBool(launch, "ClientLegacyUIDarkMode", false);
            EnsureBool(launch, "ClientHigherQualityScreenshots", true);
            EnsureBool(launch, "DebugShowWebServerWindow", false);
            EnsureBool(launch, "CustomInGameApisEnabled", false);
            EnsureInt(launch, "FPSCap", 60);
            EnsureInt(launch, "FPSCapOlder", 30);
            EnsureBool(launch, "TTSEnabled", false);
            EnsureString(launch, "TTSType", "SAPI5");

            if (launch["TTSType"]?.GetValue<string>() is not ("SAPI4" or "SAPI5"))
                launch["TTSType"] = "SAPI5";

            EnsureString(launch, "TTSVoice", "");
            EnsureString(launch, "CustomMapsDirectory", "");
            EnsureInt(launch, "DisplayPort", -1);
            EnsureString(launch, "DisplayIP", "");
            EnsureString(launch, "SelectedMembershipButton", "None");
            EnsureNumber(launch, "MembershipDebt", 0.0);
            EnsureBool(launch, "ServerNo3D", true);
            EnsureBool(launch, "OptimisedClientStartup", true);
            EnsureBool(launch, "RemoveUploadDialogs", true);
            EnsureStringArray(launch, "DisabledAssetPacks");

            if (root["Player"] is not JsonObject player)
            {
                player = new JsonObject();
                root["Player"] = player;
            }

            player["Id"] = playerId;
            player["Name"] = playerName;
            EnsureInt(player, "Membership", 0);

            if (root["Character"] is not JsonObject character)
            {
                character = new JsonObject();
                root["Character"] = character;
            }

            EnsureInt(character, "Head", 24);
            EnsureInt(character, "Torso", 23);
            EnsureInt(character, "RightArm", 24);
            EnsureInt(character, "LeftArm", 24);
            EnsureInt(character, "RightLeg", 119);
            EnsureInt(character, "LeftLeg", 119);

            // Equipped is Dictionary<AvatarSlot, ulong> and
            // OutfitPreferences is Dictionary<string, string> in the web
            // server; one entry of the wrong shape (a negative or
            // fractional asset id, an unknown slot name, a non-string
            // outfit name) makes its deserialiser reject the whole
            // document, so unusable entries are dropped here instead of
            // being carried forward
            character["Equipped"] = SanitizeEquipped(character["Equipped"] as JsonObject);

            EnsureInt(character, "FigureCharacterType", 1);

            if (root["Inventory"] is not JsonArray)
                root["Inventory"] = new JsonArray();

            root["OutfitPreferences"] = SanitizeOutfitPreferences(root["OutfitPreferences"] as JsonObject);

            // Rebuild the document so that everything carried over from
            // a previous settings file is also acceptable to the helper
            // DLL's parser (nlohmann/json), which is stricter than
            // System.Text.Json in two ways that matter here: it rejects
            // lone surrogates in strings, and it throws on number
            // literals outside the double range (1e999, a 400-digit
            // integer) that System.Text.Json happily preserves verbatim
            // in unknown fields. Either one makes the helper show
            // "Failed to parse JSON file" and kill the client process
            // (the rethrown exception surfaces as exit code
            // 0xC0000142) even though Tide's own read-back and the web
            // server's typed deserialiser both accept the file, because
            // neither range-checks numbers in fields they do not read.
            root = (JsonObject)SanitizeJsonNode(root)!;
            string json = root.ToJsonString();

            // Both copies must be written. The old code proceeded when
            // either one succeeded, so a locked, read-only or otherwise
            // unwritable VoidstrapClient copy stayed stale or corrupt
            // and the helper DLL killed the client at startup with
            // "Failed to parse JSON file" while Tide reported a generic
            // server exit. Failing here, before anything is started,
            // names the real problem instead.
            foreach (string folder in new[] { UserSettingsFolder, WebServerSettingsFolder })
            {
                try
                {
                    WriteUserSettingsFile(folder, json, code, mapRelativePath);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to write the classic user settings to {folder}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    throw new InvalidOperationException(
                        String.Format(Strings.Menu_Manager_Classic_SettingsWriteFailed, $"{folder}: {ex.Message}"),
                        ex);
                }
            }
        }

        /// <summary>
        /// Writes one UserSettings.json copy atomically (temporary file
        /// in the same folder, then a replacing move, so a reader can
        /// never observe a truncated document) and reads it back to
        /// prove the bytes on disk parse and carry the launch state
        /// that was intended.
        /// </summary>
        private static void WriteUserSettingsFile(string folder, string json, string code, string? mapRelativePath)
        {
            Directory.CreateDirectory(folder);
            string destinationPath = Path.Combine(folder, "UserSettings.json");
            string tempPath = Path.Combine(folder, "UserSettings.json." + Guid.NewGuid().ToString("N") + ".tmp");

            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(json);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                // a read-only leftover from another launcher must not
                // block the repair of its own settings file
                if (File.Exists(destinationPath))
                    File.SetAttributes(destinationPath, FileAttributes.Normal);

                File.Move(tempPath, destinationPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }

            string writtenJson = File.ReadAllText(destinationPath);

            if (JsonNode.Parse(writtenJson) is not JsonObject writtenRoot
                || writtenRoot["Launch"] is not JsonObject writtenLaunch
                || writtenLaunch["SelectedClient"]?.GetValue<string>() != code
                || (String.IsNullOrEmpty(mapRelativePath)
                    ? writtenLaunch["SelectedMap"] is not null
                    : writtenLaunch["SelectedMap"]?.GetValue<string>() != mapRelativePath)
                || !IsHelperParseable(writtenRoot))
            {
                throw new InvalidDataException("The classic user settings did not read back as written.");
            }
        }

        /// <summary>
        /// Proves the written document is also acceptable to the helper
        /// DLL's stricter parser, not just to System.Text.Json: every
        /// number must be an integer or a finite double (an out-of-range
        /// literal such as 1e999 makes nlohmann/json throw), and no
        /// string or key may carry an unpaired surrogate.
        /// </summary>
        private static bool IsHelperParseable(JsonNode? node)
        {
            switch (node)
            {
                case null:
                    return true;

                case JsonObject obj:
                    return obj.All(pair =>
                        CleanJsonString(pair.Key) == pair.Key && IsHelperParseable(pair.Value));

                case JsonArray array:
                    return array.All(IsHelperParseable);

                case JsonValue value:
                    if (value.TryGetValue<string>(out string? text))
                        return text is null || CleanJsonString(text) == text;

                    if (value.TryGetValue<JsonElement>(out JsonElement element)
                        && element.ValueKind == JsonValueKind.Number)
                    {
                        return element.TryGetInt64(out _)
                            || element.TryGetUInt64(out _)
                            || (element.TryGetDouble(out double number) && Double.IsFinite(number));
                    }

                    return true;

                default:
                    return true;
            }
        }

        private static void EnsureBool(JsonObject obj, string key, bool fallback)
        {
            if (obj[key] is not JsonValue value || !value.TryGetValue<bool>(out _))
                obj[key] = JsonValue.Create(fallback);
        }

        private static void EnsureInt(JsonObject obj, string key, int fallback)
        {
            if (obj[key] is not JsonValue value || !value.TryGetValue<int>(out _))
                obj[key] = JsonValue.Create(fallback);
        }

        private static void EnsureUInt(JsonObject obj, string key, uint fallback)
        {
            if (obj[key] is not JsonValue value || !value.TryGetValue<uint>(out _))
                obj[key] = JsonValue.Create(fallback);
        }

        private static readonly HashSet<string> AvatarSlotNames = new(StringComparer.Ordinal)
        {
            "TShirt", "Shirt", "Pants", "Hat1", "Hat2", "Hat3", "Face",
            "Head", "Torso", "LeftArm", "RightArm", "LeftLeg", "RightLeg", "Gear"
        };

        private static JsonObject SanitizeEquipped(JsonObject? equipped)
        {
            var result = new JsonObject();

            if (equipped is null)
                return result;

            foreach (var pair in equipped)
            {
                bool knownSlot = AvatarSlotNames.Contains(pair.Key)
                    || (Int32.TryParse(pair.Key, NumberStyles.None, CultureInfo.InvariantCulture, out int slotIndex)
                        && slotIndex >= 0 && slotIndex < AvatarSlotNames.Count);

                if (knownSlot
                    && pair.Value is JsonValue value
                    && value.TryGetValue<ulong>(out ulong assetId))
                {
                    result[pair.Key] = JsonValue.Create(assetId);
                }
            }

            return result;
        }

        private static JsonObject SanitizeOutfitPreferences(JsonObject? preferences)
        {
            var result = new JsonObject();

            if (preferences is null)
                return result;

            foreach (var pair in preferences)
            {
                if (pair.Value is JsonValue value
                    && value.TryGetValue<string>(out string? outfitName)
                    && outfitName is not null)
                {
                    result[pair.Key] = JsonValue.Create(outfitName);
                }
            }

            return result;
        }

        private static void EnsureNumber(JsonObject obj, string key, double fallback)
        {
            if (obj[key] is not JsonValue value || !value.TryGetValue<double>(out _))
                obj[key] = JsonValue.Create(fallback);
        }

        private static void EnsureString(JsonObject obj, string key, string fallback)
        {
            if (obj[key] is not JsonValue value
                || !value.TryGetValue<string>(out string? text)
                || text is null)
            {
                obj[key] = JsonValue.Create(fallback);
            }
        }

        private static void EnsureStringArray(JsonObject obj, string key)
        {
            if (obj[key] is not JsonArray array)
            {
                obj[key] = new JsonArray();
                return;
            }

            var strings = new JsonArray();

            foreach (JsonNode? item in array)
            {
                if (item is JsonValue value
                    && value.TryGetValue<string>(out string? text)
                    && text is not null)
                {
                    strings.Add(JsonValue.Create(text));
                }
            }

            obj[key] = strings;
        }

        private static JsonNode? SanitizeJsonNode(JsonNode? node)
        {
            switch (node)
            {
                case null:
                    return null;

                case JsonObject obj:
                    var copy = new JsonObject();

                    foreach (var pair in obj)
                        copy[CleanJsonString(pair.Key)] = SanitizeJsonNode(pair.Value);

                    return copy;

                case JsonArray array:
                    var items = new JsonArray();

                    foreach (JsonNode? item in array)
                        items.Add(SanitizeJsonNode(item));

                    return items;

                case JsonValue value:
                    if (value.TryGetValue<string>(out string? text) && text is not null)
                        return JsonValue.Create(CleanJsonString(text));

                    if (value.TryGetValue<bool>(out bool flag))
                        return JsonValue.Create(flag);

                    // Numbers are rebuilt from their value instead of
                    // being copied as raw text: a carried-over literal
                    // outside the double range (1e999 and friends) is
                    // preserved verbatim by System.Text.Json but makes
                    // the helper DLL's parser throw, so anything that
                    // is not a finite number becomes 0 here. Integers
                    // keep their exact value and type.
                    if (value.TryGetValue<JsonElement>(out JsonElement element)
                        && element.ValueKind == JsonValueKind.Number)
                    {
                        if (element.TryGetInt64(out long elementInteger))
                            return JsonValue.Create(elementInteger);

                        if (element.TryGetUInt64(out ulong elementUnsigned))
                            return JsonValue.Create(elementUnsigned);

                        return JsonValue.Create(
                            element.TryGetDouble(out double elementNumber) && Double.IsFinite(elementNumber)
                                ? elementNumber
                                : 0.0);
                    }

                    if (value.TryGetValue<int>(out int smallInteger))
                        return JsonValue.Create(smallInteger);

                    if (value.TryGetValue<uint>(out uint smallUnsigned))
                        return JsonValue.Create(smallUnsigned);

                    if (value.TryGetValue<long>(out long integer))
                        return JsonValue.Create(integer);

                    if (value.TryGetValue<ulong>(out ulong unsigned))
                        return JsonValue.Create(unsigned);

                    if (value.TryGetValue<double>(out double number))
                        return JsonValue.Create(Double.IsFinite(number) ? number : 0.0);

                    // DeepClone is .NET 8+; this project targets .NET 6
                    return JsonNode.Parse(value.ToJsonString());

                default:
                    return JsonNode.Parse(node.ToJsonString());
            }
        }

        private static string CleanJsonString(string text)
        {
            var builder = new StringBuilder(text.Length);

            for (int i = 0; i < text.Length; i++)
            {
                char current = text[i];

                if (Char.IsHighSurrogate(current))
                {
                    if (i + 1 < text.Length && Char.IsLowSurrogate(text[i + 1]))
                    {
                        builder.Append(current);
                        builder.Append(text[i + 1]);
                        i++;
                    }
                    else
                    {
                        builder.Append('\uFFFD');
                    }
                }
                else if (Char.IsLowSurrogate(current))
                {
                    builder.Append('\uFFFD');
                }
                else
                {
                    builder.Append(current);
                }
            }

            return builder.ToString();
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

            // the domain is substituted into a command line: only
            // a plain DNS host name may pass, so a config value
            // with spaces/quotes cannot smuggle extra arguments
            if (Uri.CheckHostName(domainValue) != UriHostNameType.Dns)
                throw new InvalidDataException("The classic client configuration has an invalid domain.");

            return template.Replace("{domain}", domainValue).Replace("{0}", url);
        }

        private static async Task<bool> IsWebServerAnsweringAsync(string? domain, CancellationToken ct)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1/game/host.ashx?serverPort={DefaultPort}");
                request.Headers.Host = ResolveHost(domain);

                // fully async: the old synchronous Send + GetResult blocked
                // the UI thread for up to the probe timeout on every poll
                using var response = await ProbeClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
                string body = await response.Content.ReadAsStringAsync(ct);

                return response.IsSuccessStatusCode && body.Contains("loadfile(", StringComparison.Ordinal);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        private static async Task EnsureWebServerRunningAsync(string code, string? domain, CancellationToken ct)
        {
            // Retire the legacy strong-wildcard reservation on the
            // next classic launch, through the existing elevated
            // setup run, instead of leaving the grant standing
            // indefinitely now that nothing binds that prefix.
            if (ClassicSetupMode.HasDeletableLegacyUrlAcl())
                throw new ClassicAdminRequiredException(
                    "The classic web server's legacy port 80 reservation needs administrator rights to remove.");

            if (await IsWebServerAnsweringAsync(domain, ct))
            {
                bool ours = _webServerProcess is not null && !_webServerProcess.HasExited;

                if (ours || IsProcessRunning("Roblox"))
                {
                    App.Logger.WriteLine(LOG_IDENT, "The local revival server is already answering");
                    return;
                }

                // A server this Tide process did not start, with no
                // classic session running, may be a leftover from an
                // older build bound to the strong-wildcard prefix
                // (every interface, every Host header). Replace it
                // with a narrowly bound one instead of reusing that
                // exposure for the whole session.
                App.Logger.WriteLine(LOG_IDENT, "Replacing the leftover local revival server with a narrowly bound one");
                KillLeftoverWebServers();

                var stopDeadline = DateTimeOffset.UtcNow.AddSeconds(5);

                while (DateTimeOffset.UtcNow < stopDeadline
                    && await IsWebServerAnsweringAsync(domain, ct))
                {
                    await Task.Delay(250, ct);
                }

                if (await IsWebServerAnsweringAsync(domain, ct))
                {
                    App.Logger.WriteLine(LOG_IDENT, "The leftover local revival server could not be stopped; reusing it for this launch");
                    return;
                }
            }

            // Primary mode: loopback only. The hosts redirect points
            // the classic domains at 127.0.0.1, so a server bound to
            // loopback serves the classic clients and is unreachable
            // from the LAN, and binding loopback needs no URL
            // reservation. (An HTTP.sys IP-literal prefix is not
            // used for this: HTTP.sys routes by Host header, so
            // http://127.0.0.1:80/ does not reliably receive
            // requests addressed to www.roblox.com.)
            var (loopbackOk, loopbackFailure) = await TryStartWebServerAsync(
                code, domain, ct, httpsys: false, prefixes: "http://127.0.0.1:80/", timeoutSeconds: 15);

            if (loopbackOk)
                return;

            App.Logger.WriteLine(LOG_IDENT,
                $"Loopback revival server did not start ({loopbackFailure}); falling back to explicit-host-name HTTP.sys prefixes");

            // Fallback mode: HTTP.sys with exactly the two redirected
            // host names. Still reachable from the LAN by a client
            // that sends a matching Host header, but no longer
            // answers every host name on every interface like the
            // old strong-wildcard prefix did.
            var (fallbackOk, fallbackFailure) = await TryStartWebServerAsync(
                code, domain, ct, httpsys: true,
                prefixes: String.Join(";", ClassicHostRedirect.UrlAclPrefixes),
                timeoutSeconds: 20);

            if (fallbackOk)
                return;

            // Last resort: a single explicit host name, in case the
            // server build does not accept a prefix list. The
            // classic clients address www.roblox.com (see
            // ResolveHost), so this still serves the launch; only
            // bare-domain requests would go unanswered.
            var (singleOk, singleFailure) = await TryStartWebServerAsync(
                code, domain, ct, httpsys: true,
                prefixes: ClassicHostRedirect.UrlAclPrefixes[0],
                timeoutSeconds: 20);

            if (singleOk)
                return;

            fallbackFailure = singleFailure;

            // The fallback needs the URL reservations the elevated
            // setup grants. When they are missing (first launch, or
            // after a clear removed them), ask for that setup run
            // instead of failing with a bare bind error; the caller
            // retries the launch after it.
            if (!ClassicSetupMode.HasHostnameUrlAcls())
                throw new ClassicAdminRequiredException(
                    "The classic web server needs administrator rights to reserve its port 80 URLs.");

            throw new InvalidOperationException(fallbackFailure);
        }

        private static bool IsProcessRunning(string name)
        {
            var processes = Process.GetProcessesByName(name);

            try
            {
                return processes.Length > 0;
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
        }

        private static void KillLeftoverWebServers()
        {
            var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(WebServerExeName));

            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(true);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Could not stop a leftover local revival server");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        /// <summary>
        /// One web-server start attempt. Returns whether the server
        /// answered the probe, plus a failure description when it
        /// did not. A failed attempt never leaves its process
        /// holding port 80. Cancellation kills the process and
        /// propagates.
        /// </summary>
        private static async Task<(bool Ok, string Failure)> TryStartWebServerAsync(
            string code, string? domain, CancellationToken ct,
            bool httpsys, string prefixes, int timeoutSeconds)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = WebServerPath,
                WorkingDirectory = Paths.Classic,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            startInfo.ArgumentList.Add($"--client={code}");

            if (httpsys)
                startInfo.ArgumentList.Add("--httpsys");

            startInfo.ArgumentList.Add($"--prefixes={prefixes}");
            startInfo.ArgumentList.Add($"--pid={Environment.ProcessId}");
            startInfo.Environment["DOTNET_ROLL_FORWARD"] = "Major";

            App.Logger.WriteLine(LOG_IDENT,
                $"Starting the local revival server for client {code} ({(httpsys ? "HTTP.sys" : "loopback")}, prefixes {prefixes})");

            Process? process;

            try
            {
                process = Process.Start(startInfo);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not start the local revival server");
                App.Logger.WriteException(LOG_IDENT, ex);
                return (false, String.Format(Strings.Menu_Manager_Classic_ServerStartFailed, -1));
            }

            if (process is null)
                return (false, String.Format(Strings.Menu_Manager_Classic_ServerStartFailed, -1));

            _webServerProcess?.Dispose();
            _webServerProcess = process;

            try
            {
                // overall deadline, not just a poll count: a probe can take
                // up to its own 5-second timeout, so a poll count alone
                // could stretch the wait to minutes
                var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);

                while (DateTimeOffset.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();

                    if (process.HasExited)
                    {
                        string failure = String.Format(
                            Strings.Menu_Manager_Classic_ServerStartFailed, process.ExitCode);
                        StopWebServerProcess(process);
                        return (false, failure);
                    }

                    if (await IsWebServerAnsweringAsync(domain, ct))
                        return (true, String.Empty);

                    await Task.Delay(250, ct);
                }

                StopWebServerProcess(process);
                return (false, Strings.Menu_Manager_Classic_ServerTimeout);
            }
            catch
            {
                // cancellation or an unexpected failure: do not leave
                // a half-started server holding port 80
                StopWebServerProcess(process);
                throw;
            }
        }

        private static void StopWebServerProcess(Process process)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(true);
            }
            catch
            {
                // already gone
            }

            if (ReferenceEquals(_webServerProcess, process))
                _webServerProcess = null;

            process.Dispose();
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

                // check the host first: if it exited while some other
                // process holds the port, the old order reported "ready"
                // and the player joined whatever that process was
                if (host.HasExited)
                {
                    int exitCode;

                    try { exitCode = host.ExitCode; }
                    catch { exitCode = -1; }

                    throw new InvalidOperationException(
                        String.Format(Strings.Menu_Manager_Classic_HostExited, exitCode));
                }

                if (!IsUdpPortAvailable(DefaultPort))
                    return;

                await Task.Delay(500, ct);
            }

            throw new TimeoutException(Strings.Menu_Manager_Classic_ServerTimeout);
        }

        /// <summary>
        /// Era client executables import VoidstrapClientHelper.dll from
        /// their own folder; without it Windows kills the process at
        /// load time with a bare DLL-not-found dialog. Detect that
        /// incomplete deployment up front and point at repair instead.
        /// Executables that do not reference the helper are left alone.
        /// </summary>
        private static void EnsureHelperLibraryPresent(string executablePath, string code)
        {
            string folder = Path.GetDirectoryName(executablePath)!;
            string helperPath = Path.Combine(folder, "VoidstrapClientHelper.dll");

            // repair the helper's settings-folder name and rename its
            // dialog title in place (see below)
            PatchHelperLibrary(folder);

            if (File.Exists(helperPath))
                return;

            bool referencesHelper;

            try
            {
                referencesHelper = Encoding.ASCII
                    .GetString(File.ReadAllBytes(executablePath))
                    .Contains("VoidstrapClientHelper.dll");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not inspect {executablePath} for the classic helper library");
                App.Logger.WriteException(LOG_IDENT, ex);
                return;
            }

            if (referencesHelper)
            {
                throw new InvalidOperationException(
                    String.Format(Strings.Menu_Manager_Classic_HelperMissing, code));
            }
        }

        /// <summary>
        /// Patches the installed classic helper DLL in place, in one
        /// read/write pass:
        ///
        /// 1. Settings folder repair (the March 2007 launch blocker).
        ///    The helper builds its settings path as
        ///    LocalAppData / &lt;folder&gt; / UserSettings.json, where the
        ///    folder component is converted from a 19-character narrow
        ///    range in .rdata. In the distributed DLL those 19 bytes
        ///    are "VoidstrapClient" followed by four NUL bytes: the
        ///    original name is VoidstrapClientData (19 characters, the
        ///    same folder the web server reads), but its last four
        ///    letters were zeroed out, presumably to rename the folder
        ///    to VoidstrapClient. The length in the code was not
        ///    adjusted, so the wide path string carries embedded NULs:
        ///    LocalAppData\VoidstrapClient\0\0\0\0\UserSettings.json.
        ///    Every Win32 call on that path (the existence check and
        ///    the ifstream open) truncates at the first embedded NUL,
        ///    so the helper checks and opens the VoidstrapClient
        ///    *directory* itself. The directory exists (Tide creates
        ///    it), opening it as a file fails, the JSON parser sees an
        ///    empty stream, and the helper shows "Failed to parse JSON
        ///    file" and kills the client — no matter how valid the
        ///    UserSettings.json in either folder is. Restoring the
        ///    four letters ("Data") makes the component exactly the
        ///    19 characters the code expects, and the helper reads
        ///    VoidstrapClientData\UserSettings.json, which Tide
        ///    writes on every launch. The string has exactly one
        ///    reference in the DLL (the folder component), so nothing
        ///    else changes meaning.
        ///
        /// 2. Dialog title rebrand. Every MessageBox the helper shows
        ///    uses one shared title string, a standalone
        ///    NUL-terminated ASCII literal "Voidstrap" in .rdata (the
        ///    other "Voidstrap" bytes belong to the settings folder
        ///    and VoidstrapClient.WebServer.exe /
        ///    VoidstrapClient.ServerAuthInterface.exe, the engine
        ///    program names, which must not change). Replacing the 9
        ///    characters with "Tide" plus NUL padding keeps the file
        ///    the same size and every offset valid. A UTF-16LE form is
        ///    handled the same way for helper builds that use wide
        ///    strings.
        ///
        /// The DLL carries no Authenticode signature and a zero PE
        /// checksum, so nothing else needs fixing up. This runs at
        /// launch so existing installs are covered and a reinstall
        /// (which restores the original DLL) is patched again on next
        /// launch; it is idempotent and never blocks the launch.
        /// </summary>
        private static void PatchHelperLibrary(string folder)
        {
            foreach (string helperName in new[]
            {
                "VoidstrapClientHelper.dll",
                "OnlyRetroRobloxHereClientHelper.dll"
            })
            {
                string helperPath = Path.Combine(folder, helperName);

                try
                {
                    if (!File.Exists(helperPath))
                        continue;

                    byte[] bytes = File.ReadAllBytes(helperPath);

                    if (bytes.Length > 64 * 1024 * 1024)
                        continue;

                    int folderPatched = PatchHelperSettingsFolderName(bytes);
                    int titlePatched = PatchHelperTitleString(bytes);

                    if (folderPatched == 0 && titlePatched == 0)
                        continue;

                    string tempPath = helperPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

                    try
                    {
                        File.WriteAllBytes(tempPath, bytes);
                        File.SetAttributes(helperPath, FileAttributes.Normal);
                        File.Move(tempPath, helperPath, overwrite: true);
                    }
                    finally
                    {
                        try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    }

                    App.Logger.WriteLine(LOG_IDENT,
                        $"Patched the classic helper {helperName}: settings folder name repaired x{folderPatched}, dialog title renamed to Tide x{titlePatched}");
                }
                catch (Exception ex)
                {
                    // patching must never block a launch outright; a
                    // locked DLL (a classic session already running)
                    // keeps its old bytes until the next launch
                    App.Logger.WriteLine(LOG_IDENT, $"Could not patch the classic helper library {helperPath}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }
        }

        /// <summary>
        /// Restores "VoidstrapClientData" where the distributed helper
        /// carries "VoidstrapClient" plus four NUL bytes inside a
        /// 19-character string range (see PatchHelperLibrary). Only
        /// the exact five-NUL sequence is touched: four NULs become
        /// "Data" and the fifth stays as the terminator, so the file
        /// size and every offset are unchanged, and an already
        /// repaired DLL no longer matches. Even for a hypothetical
        /// helper build whose folder really is VoidstrapClient, this
        /// is safe: Tide writes identical settings to both folders.
        /// </summary>
        private static int PatchHelperSettingsFolderName(byte[] bytes)
        {
            int patched = 0;
            byte[] broken = Encoding.ASCII.GetBytes("VoidstrapClient\0\0\0\0\0");
            byte[] repaired = Encoding.ASCII.GetBytes("VoidstrapClientData\0");

            for (int i = 0; i + broken.Length <= bytes.Length; i++)
            {
                if (!MatchesAt(bytes, i, broken))
                    continue;

                // standalone only: not the tail of a longer identifier
                if (i > 0 && IsIdentifierByte(bytes[i - 1]))
                    continue;

                Array.Copy(repaired, 0, bytes, i, broken.Length);
                patched++;
                i += broken.Length - 1;
            }

            return patched;
        }

        private static int PatchHelperTitleString(byte[] bytes)
        {
            int patched = 0;
            byte[] asciiTitle = Encoding.ASCII.GetBytes("Voidstrap\0");
            byte[] asciiReplacement = Encoding.ASCII.GetBytes("Tide\0\0\0\0\0\0");
            byte[] wideTitle = Encoding.Unicode.GetBytes("Voidstrap\0");
            byte[] wideReplacement = Encoding.Unicode.GetBytes("Tide\0\0\0\0\0\0");

            for (int i = 0; i + asciiTitle.Length <= bytes.Length; i++)
            {
                if (!MatchesAt(bytes, i, asciiTitle))
                    continue;

                // standalone only: not the tail of a longer identifier
                // and, because the pattern ends in NUL, never the head
                // of VoidstrapClient or VoidstrapClient.WebServer.exe
                if (i > 0 && IsIdentifierByte(bytes[i - 1]))
                    continue;

                Array.Copy(asciiReplacement, 0, bytes, i, asciiTitle.Length);
                patched++;
                i += asciiTitle.Length - 1;
            }

            for (int i = 0; i + wideTitle.Length <= bytes.Length; i++)
            {
                if (!MatchesAt(bytes, i, wideTitle))
                    continue;

                if (i >= 2 && bytes[i - 1] == 0 && IsIdentifierByte(bytes[i - 2]))
                    continue;

                Array.Copy(wideReplacement, 0, bytes, i, wideTitle.Length);
                patched++;
                i += wideTitle.Length - 1;
            }

            return patched;
        }

        private static bool MatchesAt(byte[] bytes, int offset, byte[] pattern)
        {
            for (int i = 0; i < pattern.Length; i++)
            {
                if (bytes[offset + i] != pattern[i])
                    return false;
            }

            return true;
        }

        private static bool IsIdentifierByte(byte value) =>
            value is >= (byte)'A' and <= (byte)'Z'
                or >= (byte)'a' and <= (byte)'z'
                or >= (byte)'0' and <= (byte)'9'
                or (byte)'_';

        private static string? ResolveSelectedMapPath(string code, string? mapName)
        {
            if (String.IsNullOrEmpty(mapName))
                return null;

            // the map name must be a plain file name from the maps folder,
            // never a path that escapes it
            if (!String.Equals(Path.GetFileName(mapName), mapName, StringComparison.Ordinal)
                || mapName is "." or "..")
            {
                throw new FileNotFoundException(String.Format(Strings.Menu_Manager_Classic_MapMissing, mapName), mapName);
            }

            string folder = Path.Combine(MapsDirectory, "Base", code);

            foreach (string candidate in new[] { mapName + ".rbxl.gz", mapName + ".rbxl" })
            {
                string fullPath = Path.Combine(folder, candidate);

                if (File.Exists(fullPath))
                    return Path.Combine("Base", code, candidate);
            }

            throw new FileNotFoundException(String.Format(Strings.Menu_Manager_Classic_MapMissing, mapName), Path.Combine(folder, mapName));
        }

        public static async Task LaunchAsync(string code, string? mapName = null, IProgress<string>? status = null, CancellationToken ct = default)
        {
            // same gate as install/delete: a launch racing an
            // install/delete (or a second launch) would fight over
            // the client files, the hosts redirect, the web server
            // process handle and the host UDP port. The gate is
            // only held until the player is up, not for the
            // session, so a later launch is not blocked by a
            // running one.
            await _classicOperationGate.WaitAsync(ct);

            try
            {
                await LaunchCoreAsync(code, mapName, status, ct);
            }
            finally
            {
                _classicOperationGate.Release();
            }
        }

        private static async Task LaunchCoreAsync(string code, string? mapName, IProgress<string>? status, CancellationToken ct)
        {
            if (!IsEngineInstalled || !IsClientInstalled(code))
                throw new InvalidOperationException(Strings.Menu_Manager_Classic_EngineRequired);

            var config = LoadClientConfig(code)
                ?? throw new InvalidOperationException(String.Format(Strings.Menu_Manager_Classic_ConfigMissing, code));

            string clientDir = ClientDirectory(code);
            string hostExecutable = ResolveExecutable(clientDir, config.Server.Directory, config.Server.ExecutableName);
            string playerExecutable = ResolveExecutable(clientDir, "Player", config.Player.ExecutableName);

            // clients installed before the runtime deployment existed get
            // their Visual C++ assemblies here, on their next launch; if
            // they cannot be obtained the launch stops with a clear
            // message instead of the raw side-by-side error
            await EnsureClassicRuntimesAsync(code, status, ct);

            if (!HasAspNetCoreRuntime())
                throw new InvalidOperationException(Strings.Menu_Manager_Classic_RuntimeMissing);

            // Validate everything that can fail cheaply BEFORE switching
            // the hosts redirect: the old order set the redirect first and
            // left roblox.com pointing at this PC when a later step (map,
            // settings, server) failed.
            string? mapRelativePath = ResolveSelectedMapPath(code, mapName);
            string domainValue = String.IsNullOrWhiteSpace(config.Domain) ? "roblox.com" : config.Domain.Trim();
            string hostUrl = CreateHostUrl(DefaultPort, config.Domain);
            string hostArguments = BuildLaunchArguments(config.Server.LaunchArguments, hostUrl, domainValue);
            hostArguments = (hostArguments + " -ih").Trim();

            if (!IsUdpPortAvailable(DefaultPort))
                throw new InvalidOperationException(String.Format(Strings.Menu_Manager_Classic_PortInUse, DefaultPort));

            EnsureHelperLibraryPresent(hostExecutable, code);

            if (!String.Equals(playerExecutable, hostExecutable, StringComparison.OrdinalIgnoreCase))
                EnsureHelperLibraryPresent(playerExecutable, code);

            // Write (and verify) the settings before touching the hosts
            // redirect: if either copy cannot be written the launch
            // stops here with the real reason, instead of starting a
            // client that dies inside its helper DLL on stale settings.
            WriteUserSettings(code, mapRelativePath);

            bool redirectWasSet = ClassicHostRedirect.IsSet();
            var redirect = ClassicHostRedirect.Set();

            if (redirect.Kind == ClassicRedirectResultKind.ElevationRequired)
                throw new ClassicAdminRequiredException("The classic host redirect needs administrator rights.");

            if (redirect.Kind == ClassicRedirectResultKind.Failed)
                throw new InvalidOperationException(redirect.Message);

            try
            {
                await EnsureWebServerRunningAsync(code, config.Domain, ct);

                App.Logger.WriteLine(LOG_IDENT, $"Starting the classic server for {code}: {hostExecutable} {hostArguments}");

                var host = Process.Start(new ProcessStartInfo
                {
                    FileName = hostExecutable,
                    WorkingDirectory = Path.GetDirectoryName(hostExecutable)!,
                    Arguments = hostArguments,
                    UseShellExecute = false
                }) ?? throw new InvalidOperationException(
                    String.Format(Strings.Menu_Manager_Classic_HostExited, -1));

                try
                {
                    await WaitForHostReadyAsync(host, ct);

                    string joinUrl = CreateJoinUrl("127.0.0.1", DefaultPort, config.Domain);
                    string playerArguments = BuildLaunchArguments(config.Player.LaunchArguments, joinUrl, domainValue);

                    if (!config.Player.Sensitive)
                        playerArguments = (playerArguments + " -ip").Trim();

                    App.Logger.WriteLine(LOG_IDENT, $"Starting the classic player for {code}: {playerExecutable} {playerArguments}");

                    using var player = Process.Start(new ProcessStartInfo
                    {
                        FileName = playerExecutable,
                        WorkingDirectory = Path.GetDirectoryName(playerExecutable)!,
                        Arguments = playerArguments,
                        UseShellExecute = false
                    }) ?? throw new InvalidOperationException(String.Format(Strings.Menu_Manager_Classic_PlayerClosed, -1));

                    await Task.Delay(2000, ct);

                    if (player.HasExited)
                        throw new InvalidOperationException(String.Format(Strings.Menu_Manager_Classic_PlayerClosed, player.ExitCode));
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

                    host.Dispose();
                    throw;
                }

                // the host keeps running for the session; disposing
                // the Process object only releases our handle to it
                // and does not terminate it, so do not leak the
                // handle for every launch
                host.Dispose();
            }
            catch
            {
                // Roll the redirect back when this launch set it and then
                // failed, so a failed launch cannot break the real
                // roblox.com until the next cleanup. A redirect that was
                // already set before (a session in progress) is left alone.
                if (!redirectWasSet)
                {
                    var cleared = ClassicHostRedirect.Clear();

                    if (cleared.Kind != ClassicRedirectResultKind.Success)
                        App.Logger.WriteLine(LOG_IDENT, $"Could not roll back the classic host redirect after a failed launch: {cleared.Kind} {cleared.Message}");
                }

                throw;
            }
        }

        #endregion
    }
}
