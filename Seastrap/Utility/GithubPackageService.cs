using System.Security.Cryptography;

using ICSharpCode.SharpZipLib.Zip;

namespace Seastrap.Utility
{
    /// <summary>What a GitHub-installed package is: a file mod or a custom bootstrapper theme.</summary>
    public enum GithubPackageKind
    {
        Mod,
        Theme
    }

    /// <summary>
    /// A user-facing failure of the GitHub package flow. The message is
    /// already localized (Strings) and safe to show as-is; it never
    /// contains a token or any other secret.
    /// </summary>
    internal sealed class GithubPackageException : Exception
    {
        public GithubPackageException(string message) : base(message) { }
    }

    /// <summary>
    /// One package installed from GitHub, as persisted in
    /// GithubPackages.json under Paths.Base. InstallPath is relative to
    /// Paths.Base so the registry survives the install folder being
    /// moved; Files lists what was installed (for a mod: paths relative
    /// to Paths.Modifications, which is what makes a clean update
    /// possible in that shared overlay folder; for a theme: paths
    /// relative to the theme folder).
    /// </summary>
    public sealed class GithubPackageEntry
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public GithubPackageKind Kind { get; set; }

        /// <summary>Display name: the theme folder name, or the repository name for a mod.</summary>
        public string Name { get; set; } = String.Empty;
        public string Owner { get; set; } = String.Empty;
        public string Repo { get; set; } = String.Empty;

        /// <summary>The release tag that was installed.</summary>
        public string Tag { get; set; } = String.Empty;
        public string AssetName { get; set; } = String.Empty;
        public string InstallPath { get; set; } = String.Empty;
        public List<string> Files { get; set; } = new();
        public DateTimeOffset InstalledUtc { get; set; }
        public DateTimeOffset? LastCheckedUtc { get; set; }

        /// <summary>The newest release tag seen by the last update check, if any.</summary>
        public string? LatestKnownTag { get; set; }

        [JsonIgnore]
        public string Source => $"{Owner}/{Repo}";

        [JsonIgnore]
        public bool UpdateAvailable => LatestKnownTag is not null
            && !String.Equals(LatestKnownTag, Tag, StringComparison.Ordinal);
    }

    /// <summary>A parsed user input: which repository, and optionally which release/asset.</summary>
    public sealed class GithubPackageSource
    {
        public string Owner { get; init; } = String.Empty;
        public string Repo { get; init; } = String.Empty;

        /// <summary>Null means "the latest release".</summary>
        public string? Tag { get; init; }

        /// <summary>Set only when the user pasted a direct release-asset URL.</summary>
        public string? AssetName { get; init; }
    }

    /// <summary>A release asset resolved through the GitHub API, ready to download.</summary>
    public sealed class GithubPackageCandidate
    {
        public GithubPackageKind Kind { get; init; }
        public string Owner { get; init; } = String.Empty;
        public string Repo { get; init; } = String.Empty;
        public string Tag { get; init; } = String.Empty;
        public string AssetName { get; init; } = String.Empty;
        public long AssetSize { get; init; }
        public string DownloadUrl { get; init; } = String.Empty;

        /// <summary>SHA-256 hex published by the API for this asset, when it publishes one.</summary>
        public string? DigestSha256 { get; init; }

        /// <summary>True when this came from the "latest release" endpoint.</summary>
        public bool IsLatestRelease { get; init; }
    }

    /// <summary>
    /// A downloaded archive after validation: where its files will land,
    /// so the confirmation dialog can show exactly what will happen
    /// before anything is installed.
    /// </summary>
    public sealed class GithubPackagePlan
    {
        public GithubPackageCandidate Candidate { get; init; } = null!;

        /// <summary>Archive-internal folder prefix that is stripped on install ("" or "folder/").</summary>
        public string StripPrefix { get; init; } = String.Empty;

        /// <summary>Destination-relative file paths (backslash separated), after stripping.</summary>
        public IReadOnlyList<string> Files { get; init; } = Array.Empty<string>();

        /// <summary>
        /// Mods only: destination files that already exist in the
        /// Modifications folder and were not installed by this package,
        /// i.e. files the install would overwrite.
        /// </summary>
        public IReadOnlyList<string> OverwriteFiles { get; init; } = Array.Empty<string>();

        /// <summary>Themes only: the folder name the theme will be installed as.</summary>
        public string? SuggestedInstallName { get; init; }
    }

    public sealed class GithubUpdateCheckResult
    {
        public int CheckedRepositories { get; init; }
        public int FailedRepositories { get; init; }
        public bool RateLimited { get; init; }
        public int UpdatesAvailable { get; init; }
    }

    /// <summary>
    /// Installs mods and custom themes directly from a GitHub repository
    /// or release-asset URL, and checks those installs for updates.
    ///
    /// All api.github.com traffic goes through GithubApi (the only place
    /// the optional stored API key is attached, and only to that host).
    /// Asset downloads use a separate client that never carries the key;
    /// the download URL itself is validated to be a github.com release
    /// download for the requested repository before it is followed.
    ///
    /// Nothing is installed without the caller confirming first: the flow
    /// is ParseInput -> ResolveAsync -> DownloadAsync -> InspectArchive
    /// (validates with ZipSafety and computes the install plan) ->
    /// caller confirms -> InstallAsync. Installs are staged and rolled
    /// back on failure, and every install is recorded in
    /// GithubPackages.json for update checks.
    /// </summary>
    internal static class GithubPackageService
    {
        private const string LOG_IDENT = "GithubPackageService";
        private const string RegistryFileName = "GithubPackages.json";

        // caps, per kind. Themes match the existing theme-import limits
        // in AddCustomThemeDialog; mods get more room because texture
        // packs are legitimately large, but still bounded so a hostile
        // or broken archive cannot fill the disk.
        private const long ModMaxDownloadBytes = 512L * 1024 * 1024;
        private const long ThemeMaxDownloadBytes = 256L * 1024 * 1024;
        private const int ModMaxEntries = 20000;
        private const long ModMaxUncompressedBytes = 1024L * 1024 * 1024;
        private const int ThemeMaxEntries = 500;
        private const long ThemeMaxUncompressedBytes = 256L * 1024 * 1024;

        // automatic (settings-open) checks for the same repository are
        // throttled to once per this interval; a manual refresh bypasses
        // the throttle but still stops at the first rate-limit response.
        private static readonly TimeSpan AutoCheckInterval = TimeSpan.FromMinutes(30);
        private static readonly Dictionary<string, DateTimeOffset> _lastAutoCheck = new(StringComparer.OrdinalIgnoreCase);
        private static readonly SemaphoreSlim _checkLock = new(1, 1);
        private static readonly object _registryLock = new();

        // asset downloads can be hundreds of MB, so they must not inherit
        // the shared client's 30-second timeout; the caller's
        // cancellation token still applies. No Authorization header is
        // ever set on this client.
        // redirects are followed manually in DownloadAsync so each
        // hop can be validated; the handler must not follow a
        // redirect to an arbitrary (e.g. intranet) target on its own
        private static readonly HttpClient DownloadClient = new(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            UseCookies = false
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        private static long MaxDownloadBytes(GithubPackageKind kind)
            => kind == GithubPackageKind.Theme ? ThemeMaxDownloadBytes : ModMaxDownloadBytes;

        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024)
                return $"{bytes} B";

            string[] units = { "KB", "MB", "GB" };
            double value = bytes;

            foreach (string unit in units)
            {
                value /= 1024;

                if (value < 1024 || unit == units[^1])
                    return value.ToString("0.0", CultureInfo.InvariantCulture) + " " + unit;
            }

            return bytes + " B";
        }

        #region URL parsing

        private static readonly Regex OwnerRegex = new(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?$", RegexOptions.Compiled);
        private static readonly Regex RepoRegex = new(@"^[A-Za-z0-9._-]{1,100}$", RegexOptions.Compiled);

        /// <summary>
        /// Accepts a repository URL, a releases/tag URL, a direct
        /// release-asset download URL, or a bare "owner/repo". Anything
        /// else (other hosts, plain http, credentials in the URL) is
        /// rejected before any request is made.
        /// </summary>
        public static GithubPackageSource ParseInput(string input)
        {
            input = (input ?? String.Empty).Trim();

            if (input.StartsWith("https://www.github.com/", StringComparison.OrdinalIgnoreCase))
                input = "https://github.com/" + input["https://www.github.com/".Length..];
            else if (input.StartsWith("www.github.com/", StringComparison.OrdinalIgnoreCase))
                input = "https://github.com/" + input["www.github.com/".Length..];
            else if (input.StartsWith("github.com/", StringComparison.OrdinalIgnoreCase))
                input = "https://" + input;

            // bare owner/repo shorthand
            if (!input.Contains("://") && !input.Contains(' '))
            {
                string[] shorthand = input.Split('/', StringSplitOptions.RemoveEmptyEntries);

                if (shorthand.Length == 2)
                    return MakeSource(shorthand[0], shorthand[1], null, null);
            }

            if (!Uri.TryCreate(input, UriKind.Absolute, out Uri? uri)
                || !String.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || !String.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
                || !String.IsNullOrEmpty(uri.UserInfo)
                || !uri.IsDefaultPort)
            {
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidUrl);
            }

            string[] segments = uri.AbsolutePath
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.UnescapeDataString)
                .ToArray();

            if (segments.Length < 2)
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidUrl);

            string owner = segments[0];
            string repo = segments[1];

            if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                repo = repo[..^4];

            if (segments.Length == 2)
                return MakeSource(owner, repo, null, null);

            // /owner/repo/releases[/latest|/tag/<tag>|/download/<tag>/<asset>]
            // a tag may itself contain slashes, so everything between
            // "tag" and the end (or before the final asset segment) is
            // rejoined.
            if (String.Equals(segments[2], "releases", StringComparison.OrdinalIgnoreCase))
            {
                if (segments.Length == 3
                    || (segments.Length == 4 && String.Equals(segments[3], "latest", StringComparison.OrdinalIgnoreCase)))
                    return MakeSource(owner, repo, null, null);

                if (segments.Length >= 5 && String.Equals(segments[3], "tag", StringComparison.OrdinalIgnoreCase))
                    return MakeSource(owner, repo, String.Join("/", segments[4..]), null);

                if (segments.Length >= 6 && String.Equals(segments[3], "download", StringComparison.OrdinalIgnoreCase))
                    return MakeSource(owner, repo, String.Join("/", segments[4..^1]), segments[^1]);
            }

            throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidUrl);
        }

        private static GithubPackageSource MakeSource(string owner, string repo, string? tag, string? assetName)
        {
            if (!OwnerRegex.IsMatch(owner) || !RepoRegex.IsMatch(repo) || repo is "." or ".."
                || (tag is not null && (tag.Length == 0 || tag.Length > 255 || tag.Any(Char.IsControl)))
                || (assetName is not null && (assetName.Length == 0 || assetName.Length > 255
                    || assetName.Contains('/') || assetName.Contains('\\') || assetName.Any(Char.IsControl))))
            {
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidUrl);
            }

            return new GithubPackageSource { Owner = owner, Repo = repo, Tag = tag, AssetName = assetName };
        }

        #endregion

        #region Resolve / download

        private sealed class ReleaseAssetDto
        {
            [JsonPropertyName("name")]
            public string Name { get; set; } = String.Empty;

            [JsonPropertyName("size")]
            public long Size { get; set; }

            [JsonPropertyName("state")]
            public string? State { get; set; }

            [JsonPropertyName("digest")]
            public string? Digest { get; set; }

            [JsonPropertyName("browser_download_url")]
            public string BrowserDownloadUrl { get; set; } = String.Empty;
        }

        private sealed class ReleaseDto
        {
            [JsonPropertyName("tag_name")]
            public string TagName { get; set; } = String.Empty;

            [JsonPropertyName("draft")]
            public bool Draft { get; set; }

            [JsonPropertyName("assets")]
            public List<ReleaseAssetDto> Assets { get; set; } = new();
        }

        private static string ReleaseApiUrl(string owner, string repo, string? tag)
            => tag is null
                ? $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases/latest"
                : $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/releases/tags/{Uri.EscapeDataString(tag)}";

        /// <summary>
        /// Resolves a source to one downloadable .zip release asset via
        /// the GitHub API. Throws GithubPackageException with a localized
        /// message on any expected failure.
        /// </summary>
        public static async Task<GithubPackageCandidate> ResolveAsync(GithubPackageSource source, GithubPackageKind kind, CancellationToken ct = default)
        {
            ReleaseDto release;

            try
            {
                release = await GithubApi.GetJsonAsync<ReleaseDto>(ReleaseApiUrl(source.Owner, source.Repo, source.Tag), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw MapApiException(ex);
            }

            // tag and asset names come from the API response and end
            // up in log lines, the registry and confirmation dialogs:
            // control characters (log/dialog injection) or absurd
            // lengths mean the response is not one to act on
            if (release.Draft || String.IsNullOrEmpty(release.TagName)
                || release.TagName.Length > 255
                || release.TagName.Any(Char.IsControl))
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_NotFound);

            ReleaseAssetDto asset = SelectAsset(release, source, kind);

            if (asset.Name.Length > 255 || asset.Name.Any(Char.IsControl)
                || asset.Name.Contains('/') || asset.Name.Contains('\\'))
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidArchive);
            long maxBytes = MaxDownloadBytes(kind);

            if (asset.Size <= 0)
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_EmptyArchive);

            if (asset.Size > maxBytes)
            {
                throw new GithubPackageException(String.Format(
                    Strings.Menu_GithubPackages_Error_TooLarge, FormatBytes(asset.Size), FormatBytes(maxBytes)));
            }

            ValidateDownloadUrl(asset.BrowserDownloadUrl, source);

            return new GithubPackageCandidate
            {
                Kind = kind,
                Owner = source.Owner,
                Repo = source.Repo,
                Tag = release.TagName,
                AssetName = asset.Name,
                AssetSize = asset.Size,
                DownloadUrl = asset.BrowserDownloadUrl,
                DigestSha256 = ParseDigest(asset.Digest),
                IsLatestRelease = source.Tag is null
            };
        }

        private static ReleaseAssetDto SelectAsset(ReleaseDto release, GithubPackageSource source, GithubPackageKind kind)
        {
            var uploaded = (release.Assets ?? new List<ReleaseAssetDto>())
                .Where(a => a is not null && a.Name is not null
                    && (a.State is null || String.Equals(a.State, "uploaded", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (source.AssetName is not null)
            {
                var match = uploaded.FirstOrDefault(a =>
                    String.Equals(a.Name, source.AssetName, StringComparison.OrdinalIgnoreCase));

                if (match is null)
                {
                    throw new GithubPackageException(String.Format(
                        Strings.Menu_GithubPackages_Error_AssetNotFound, source.AssetName));
                }

                if (!match.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    throw new GithubPackageException(String.Format(
                        Strings.Menu_GithubPackages_Error_UnsupportedAsset, match.Name));
                }

                return match;
            }

            var zips = uploaded
                .Where(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (zips.Count == 0)
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_NoZipAsset);

            if (zips.Count == 1)
                return zips[0];

            // several zips: prefer the one whose name carries a whole
            // "theme"/"mod" token for the kind being installed, then the
            // one named after the repository; if neither narrows it to
            // exactly one, ask for a direct asset URL instead of guessing.
            string[] keywords = kind == GithubPackageKind.Theme
                ? new[] { "theme", "themes" }
                : new[] { "mod", "mods", "modification", "modifications" };

            var keywordMatches = zips.Where(a => NameTokens(a.Name).Any(token => keywords.Contains(token))).ToList();

            if (keywordMatches.Count == 1)
                return keywordMatches[0];

            var repoMatches = zips.Where(a =>
                a.Name.Contains(source.Repo, StringComparison.OrdinalIgnoreCase)).ToList();

            if (repoMatches.Count == 1)
                return repoMatches[0];

            string names = String.Join(", ", zips.Take(8).Select(a => a.Name));

            if (zips.Count > 8)
                names += ", ...";

            throw new GithubPackageException(String.Format(
                Strings.Menu_GithubPackages_Error_AmbiguousAssets, names));
        }

        private static IEnumerable<string> NameTokens(string assetName)
            => Regex.Split(Path.GetFileNameWithoutExtension(assetName).ToLowerInvariant(), "[^a-z0-9]+")
                .Where(token => token.Length > 0);

        private static string? ParseDigest(string? digest)
        {
            if (String.IsNullOrEmpty(digest))
                return null;

            string hex = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                ? digest["sha256:".Length..]
                : digest;

            return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex.ToLowerInvariant() : null;
        }

        private static void ValidateDownloadUrl(string url, GithubPackageSource source)
        {
            // the URL comes from the API response, but it is still only
            // followed when it is a release download for exactly the
            // repository the user asked for
            string expectedPrefix = $"/{source.Owner}/{source.Repo}/releases/download/";

            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                || !String.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || !String.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
                || !uri.IsDefaultPort
                || !String.IsNullOrEmpty(uri.UserInfo)
                || !uri.AbsolutePath.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Refusing unexpected download URL for {source.Owner}/{source.Repo}");
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidUrl);
            }
        }

        private static GithubPackageException MapApiException(Exception ex)
        {
            App.Logger.WriteLine(LOG_IDENT, "GitHub API request failed");
            App.Logger.WriteException(LOG_IDENT, ex);

            if (ex is GithubApiRequestException apiEx)
            {
                if (apiEx.IsRateLimited)
                    return new GithubPackageException(Strings.Menu_GithubPackages_Error_RateLimited);

                return apiEx.StatusCode switch
                {
                    HttpStatusCode.NotFound => new GithubPackageException(Strings.Menu_GithubPackages_Error_NotFound),
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        => new GithubPackageException(Strings.Menu_GithubPackages_Error_AccessDenied),
                    _ => new GithubPackageException(String.Format(
                        Strings.Menu_GithubPackages_Error_Http, (int?)apiEx.StatusCode ?? 0))
                };
            }

            if (ex is HttpRequestException)
                return new GithubPackageException(Strings.Menu_GithubPackages_Error_Network);

            return new GithubPackageException(String.Format(
                Strings.Menu_GithubPackages_Error_Http, ex.Message));
        }

        private static bool IsAllowedDownloadRedirect(Uri uri)
            => String.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && uri.IsDefaultPort
                && String.IsNullOrEmpty(uri.UserInfo)
                && (String.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

        private static async Task<HttpResponseMessage> SendDownloadRequestAsync(string url, CancellationToken ct)
        {
            var uri = new Uri(url, UriKind.Absolute);

            for (int hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.Add("User-Agent", App.ProjectName);

                var response = await DownloadClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, ct);

                int status = (int)response.StatusCode;

                if (status is not (301 or 302 or 303 or 307 or 308))
                    return response;

                Uri? location = response.Headers.Location;
                response.Dispose();

                if (hop >= 5 || location is null)
                    throw new GithubPackageException(String.Format(
                        Strings.Menu_GithubPackages_Error_Http, status));

                Uri next = location.IsAbsoluteUri ? location : new Uri(uri, location);

                if (!IsAllowedDownloadRedirect(next))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Refusing a release-asset redirect to a non-GitHub target");
                    throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidUrl);
                }

                uri = next;
            }
        }

        /// <summary>
        /// Downloads the candidate asset to a temp file, enforcing the
        /// size cap while streaming and verifying the API-published
        /// SHA-256 when there is one. The caller owns (and deletes) the
        /// returned file. The stored API key is never sent here.
        /// </summary>
        public static async Task<string> DownloadAsync(GithubPackageCandidate candidate, CancellationToken ct = default)
        {
            long maxBytes = MaxDownloadBytes(candidate.Kind);
            string directory = Path.Combine(Paths.Temp, "GithubPackages");
            Directory.CreateDirectory(directory);

            string tempPath = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".zip");

            try
            {
                // release assets redirect from github.com to GitHub's
                // download CDN; follow those hops manually and only to
                // https github.com / *.githubusercontent.com, so a
                // redirect can never turn this into a request to an
                // intranet or otherwise arbitrary target
                using var response = await SendDownloadRequestAsync(candidate.DownloadUrl, ct);

                if (!response.IsSuccessStatusCode)
                {
                    throw new GithubPackageException(String.Format(
                        Strings.Menu_GithubPackages_Error_Http, (int)response.StatusCode));
                }

                if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
                {
                    throw new GithubPackageException(String.Format(
                        Strings.Menu_GithubPackages_Error_TooLarge, FormatBytes(contentLength), FormatBytes(maxBytes)));
                }

                await using var input = await response.Content.ReadAsStreamAsync(ct);
                await using var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                using var sha256 = SHA256.Create();

                var buffer = new byte[81920];
                long total = 0;
                int read;

                while (true)
                {
                    // idle deadline per read: the download client has
                    // no overall timeout (large assets), so a stalled
                    // connection otherwise hung the install forever
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    idle.CancelAfter(TimeSpan.FromMinutes(2));

                    try
                    {
                        read = await input.ReadAsync(buffer, idle.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new GithubPackageException(Strings.Menu_GithubPackages_Error_Network);
                    }

                    if (read <= 0)
                        break;

                    total += read;

                    if (total > maxBytes)
                    {
                        throw new GithubPackageException(String.Format(
                            Strings.Menu_GithubPackages_Error_TooLarge, FormatBytes(total), FormatBytes(maxBytes)));
                    }

                    sha256.TransformBlock(buffer, 0, read, null, 0);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }

                if (candidate.AssetSize > 0 && total != candidate.AssetSize)
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Downloaded size {total} does not match the published {candidate.AssetSize} for {candidate.Owner}/{candidate.Repo} {candidate.AssetName}");
                    throw new GithubPackageException(Strings.Menu_GithubPackages_Error_Network);
                }

                sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                string actualDigest = Convert.ToHexString(sha256.Hash!).ToLowerInvariant();

                if (candidate.DigestSha256 is not null
                    && !String.Equals(actualDigest, candidate.DigestSha256, StringComparison.OrdinalIgnoreCase))
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Digest mismatch for {candidate.Owner}/{candidate.Repo} {candidate.AssetName}");
                    throw new GithubPackageException(Strings.Menu_GithubPackages_Error_DigestMismatch);
                }

                App.Logger.WriteLine(LOG_IDENT,
                    $"Downloaded {candidate.Owner}/{candidate.Repo}@{candidate.Tag} {candidate.AssetName} ({FormatBytes(total)})");

                return tempPath;
            }
            catch (GithubPackageException)
            {
                TryDeleteFile(tempPath);
                throw;
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(tempPath);
                throw;
            }
            catch (Exception ex)
            {
                TryDeleteFile(tempPath);
                App.Logger.WriteLine(LOG_IDENT, "Asset download failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_Network);
            }
        }

        #endregion

        #region Archive inspection

        // file types a downloaded mod/theme must never contain. A mod
        // is overlaid onto the Roblox version folder, so an .exe/.dll
        // at its root (or a script/shortcut anywhere) would be code
        // execution on the next Roblox launch -- indistinguishable in
        // the install confirmation, which shows a file count, from a
        // texture pack. A theme is only ever read as XML/images/fonts,
        // so it has no use for these either. Manually placed files in
        // the Modifications folder are the user's own explicit choice
        // and are not affected; this only gates remote packages.
        internal static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".com", ".scr", ".cpl", ".ocx", ".sys", ".drv",
            ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse",
            ".wsf", ".wsh", ".hta", ".msi", ".msp", ".jar", ".lnk", ".url",
            ".reg", ".pif", ".gadget", ".application", ".xbap", ".xaml",
            ".sct", ".inf", ".scf", ".shb", ".ade", ".adp", ".chm", ".ins",
            ".isp", ".lib", ".mde", ".msc", ".nsh", ".sfx", ".vb", ".vxd",
            ".wsc", ".msh", ".msh1", ".msh2", ".ps1xml", ".psc1", ".psc2"
        };

        // top-level folders of a Roblox version directory that a file
        // mod overlays; used to recognize (and unwrap) mod archives
        private static readonly string[] KnownModRoots =
            { "content", "ExtraContent", "ClientSettings", "PlatformContent", "shaders" };

        /// <summary>
        /// Validates the downloaded archive (ZipSafety first, then the
        /// kind-specific shape) and computes the install plan. Nothing
        /// is written to the install locations here.
        /// </summary>
        public static GithubPackagePlan InspectArchive(string zipPath, GithubPackageCandidate candidate, GithubPackageEntry? existingEntry)
        {
            int maxEntries = candidate.Kind == GithubPackageKind.Theme ? ThemeMaxEntries : ModMaxEntries;
            long maxUncompressed = candidate.Kind == GithubPackageKind.Theme
                ? ThemeMaxUncompressedBytes : ModMaxUncompressedBytes;

            if (!ZipSafety.ValidateArchive(zipPath, maxEntries, maxUncompressed, LOG_IDENT))
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidArchive);

            var files = new List<string>();

            try
            {
                using var zipFile = new ZipFile(zipPath);

                foreach (ZipEntry entry in zipFile)
                {
                    string name = entry.Name.Replace('\\', '/');

                    while (name.StartsWith("./", StringComparison.Ordinal))
                        name = name[2..];

                    if (name.Length == 0 || name.EndsWith('/'))
                        continue; // directory entry

                    files.Add(name);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not enumerate the downloaded archive");
                App.Logger.WriteException(LOG_IDENT, ex);
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidArchive);
            }

            if (files.Count == 0)
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_EmptyArchive);

            // two entries landing on the same destination would make the
            // result depend on extraction order; refuse instead
            if (files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidArchive);

            string? wrapper = GetWrapperFolder(files);
            bool hasRootTheme = files.Any(f => String.Equals(f, "Theme.xml", StringComparison.OrdinalIgnoreCase));
            bool hasWrappedTheme = wrapper is not null && files.Any(f =>
                String.Equals(f, wrapper + "/Theme.xml", StringComparison.OrdinalIgnoreCase));

            string stripPrefix;

            if (candidate.Kind == GithubPackageKind.Theme)
            {
                if (hasRootTheme)
                    stripPrefix = "";
                else if (hasWrappedTheme)
                    stripPrefix = wrapper + "/";
                else
                    throw new GithubPackageException(Strings.Menu_GithubPackages_Error_NotTheme);
            }
            else
            {
                if (hasRootTheme || hasWrappedTheme)
                    throw new GithubPackageException(Strings.Menu_GithubPackages_Error_LooksLikeTheme);

                bool hasKnownRoot = files.Any(f => KnownModRoots.Contains(
                    f.Split('/')[0], StringComparer.OrdinalIgnoreCase));

                bool wrappedKnownRoot = wrapper is not null && files.Any(f =>
                {
                    string[] parts = f.Split('/');
                    return parts.Length >= 2 && KnownModRoots.Contains(parts[1], StringComparer.OrdinalIgnoreCase);
                });

                if (!hasKnownRoot && wrapper is not null
                    && (String.Equals(wrapper, "Modifications", StringComparison.OrdinalIgnoreCase) || wrappedKnownRoot))
                    stripPrefix = wrapper + "/";
                else
                    stripPrefix = "";
            }

            var destFiles = new List<string>();

            foreach (string file in files)
            {
                if (stripPrefix.Length > 0 && !file.StartsWith(stripPrefix, StringComparison.OrdinalIgnoreCase))
                    continue; // outside the package root (e.g. a readme next to the theme folder)

                string relative = file[stripPrefix.Length..].Replace('/', '\\');

                if (relative.Length == 0)
                    continue;

                // ZipSafety already rejected rooted/".."/ADS names; this
                // also rejects reserved device names and segments Windows
                // would silently rewrite (trailing dot/space)
                if (PathValidator.IsPathValid(relative) != PathValidator.ValidationResult.Ok)
                    throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidArchive);

                if (ExecutableExtensions.Contains(Path.GetExtension(relative)))
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Refusing package containing executable/script file '{Path.GetFileName(relative)}'");
                    throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidArchive);
                }

                destFiles.Add(relative);
            }

            if (destFiles.Count == 0)
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_EmptyArchive);

            if (destFiles.Distinct(StringComparer.OrdinalIgnoreCase).Count() != destFiles.Count)
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidArchive);

            var overwrites = new List<string>();
            string? suggestedName = null;

            if (candidate.Kind == GithubPackageKind.Mod)
            {
                var tracked = new HashSet<string>(
                    existingEntry?.Files ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);

                foreach (string relative in destFiles)
                {
                    if (!tracked.Contains(relative)
                        && File.Exists(Path.Combine(Paths.Modifications, relative)))
                        overwrites.Add(relative);
                }
            }
            else
            {
                // the existing name comes from the on-disk registry;
                // only reuse it when it is still a plain folder name,
                // never a path the registry could point elsewhere
                suggestedName = existingEntry is not null
                    && PathValidator.IsFileNameValid(existingEntry.Name) == PathValidator.ValidationResult.Ok
                        ? existingEntry.Name
                        : MakeUniqueThemeName(candidate.Repo);
            }

            return new GithubPackagePlan
            {
                Candidate = candidate,
                StripPrefix = stripPrefix,
                Files = destFiles,
                OverwriteFiles = overwrites,
                SuggestedInstallName = suggestedName
            };
        }

        /// <summary>
        /// The single top-level folder every file lives under, or null
        /// when files sit at the archive root or under several folders.
        /// </summary>
        private static string? GetWrapperFolder(List<string> files)
        {
            string? wrapper = null;

            foreach (string file in files)
            {
                int slash = file.IndexOf('/');

                if (slash <= 0)
                    return null;

                string top = file[..slash];

                if (wrapper is null)
                    wrapper = top;
                else if (!String.Equals(wrapper, top, StringComparison.OrdinalIgnoreCase))
                    return null;
            }

            return wrapper;
        }

        private static string MakeUniqueThemeName(string repo)
        {
            string baseName = SanitizeThemeName(repo);
            string name = baseName;

            for (int i = 1; Directory.Exists(Path.Combine(Paths.CustomThemes, name)); i++)
                name = $"{baseName}_{i}";

            return name;
        }

        private static string SanitizeThemeName(string repo)
        {
            var invalid = new HashSet<char>(Path.GetInvalidFileNameChars());
            string name = new(repo.Select(c => invalid.Contains(c) ? '-' : c).ToArray());
            name = name.Trim().TrimEnd('.', ' ');

            if (name.Length == 0 || PathValidator.IsFileNameValid(name) != PathValidator.ValidationResult.Ok)
                name = "GitHub Theme";

            return name;
        }

        #endregion

        #region Install

        /// <summary>
        /// Installs a confirmed plan: extract to staging, then swap into
        /// the existing theme/mod location with rollback on failure, and
        /// record the install in the registry. When
        /// <paramref name="existingEntry"/> is set this is an update of
        /// that entry (its old files are replaced, not left behind).
        /// </summary>
        public static async Task<GithubPackageEntry> InstallAsync(
            GithubPackagePlan plan, string zipPath, GithubPackageEntry? existingEntry, CancellationToken ct = default)
        {
            // extraction and copying can take a while for a large mod;
            // keep it off the UI thread
            return await Task.Run(() => Install(plan, zipPath, existingEntry), ct);
        }

        private static GithubPackageEntry Install(GithubPackagePlan plan, string zipPath, GithubPackageEntry? existingEntry)
        {
            var candidate = plan.Candidate;
            string stagingRoot = Path.Combine(Paths.Temp, "GithubPackages", "staging-" + Guid.NewGuid().ToString("N"));
            string stagingDir = Path.Combine(stagingRoot, "files");
            string backupDir = Path.Combine(stagingRoot, "backup");

            try
            {
                ExtractToStaging(zipPath, plan, stagingDir);

                GithubPackageEntry entry = candidate.Kind == GithubPackageKind.Theme
                    ? InstallTheme(plan, stagingDir, backupDir, existingEntry)
                    : InstallMod(plan, stagingDir, backupDir, existingEntry);

                UpsertEntry(entry);

                App.Logger.WriteLine(LOG_IDENT,
                    $"Installed {candidate.Kind} {candidate.Owner}/{candidate.Repo}@{candidate.Tag} as '{entry.Name}'");

                return entry;
            }
            catch (GithubPackageException)
            {
                throw;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Package install failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                throw new GithubPackageException(String.Format(
                    Strings.Menu_GithubPackages_Error_InstallFailed, ex.Message));
            }
            finally
            {
                TryDeleteDirectory(stagingRoot);
            }
        }

        private static void ExtractToStaging(string zipPath, GithubPackagePlan plan, string stagingDir)
        {
            long maxUncompressed = plan.Candidate.Kind == GithubPackageKind.Theme
                ? ThemeMaxUncompressedBytes : ModMaxUncompressedBytes;

            Directory.CreateDirectory(stagingDir);

            using var zipFile = new ZipFile(zipPath);
            long totalWritten = 0;

            foreach (ZipEntry entry in zipFile)
            {
                string name = entry.Name.Replace('\\', '/');

                while (name.StartsWith("./", StringComparison.Ordinal))
                    name = name[2..];

                if (name.Length == 0 || name.EndsWith('/'))
                    continue;

                if (plan.StripPrefix.Length > 0
                    && !name.StartsWith(plan.StripPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                string relative = name[plan.StripPrefix.Length..].Replace('/', '\\');

                if (relative.Length == 0)
                    continue;

                string destination = Path.Combine(stagingDir, relative);

                // defense in depth behind ZipSafety/InspectArchive: the
                // normalized destination must stay inside staging
                if (!PathValidator.IsContainedUnder(stagingDir, destination))
                    throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidArchive);

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

                using var input = zipFile.GetInputStream(entry);
                using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);

                var buffer = new byte[81920];
                int read;

                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    totalWritten += read;

                    // count actual bytes, not just the sizes the archive
                    // declared, so a lying header cannot bypass the cap
                    if (totalWritten > maxUncompressed)
                        throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidArchive);

                    output.Write(buffer, 0, read);
                }
            }
        }

        private static GithubPackageEntry InstallTheme(
            GithubPackagePlan plan, string stagingDir, string backupDir, GithubPackageEntry? existingEntry)
        {
            var candidate = plan.Candidate;
            string installName = plan.SuggestedInstallName ?? MakeUniqueThemeName(candidate.Repo);
            string destDir = Path.Combine(Paths.CustomThemes, installName);

            if (PathValidator.IsFileNameValid(installName) != PathValidator.ValidationResult.Ok
                || !PathValidator.IsContainedUnder(Paths.CustomThemes, destDir))
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidArchive);

            if (!File.Exists(Path.Combine(stagingDir, "Theme.xml")))
                throw new GithubPackageException(Strings.Menu_GithubPackages_Error_NotTheme);

            Directory.CreateDirectory(Paths.CustomThemes);

            bool hadExisting = Directory.Exists(destDir);
            bool backedUp = false;
            bool movedIn = false;

            try
            {
                if (hadExisting)
                {
                    MoveDirectory(destDir, backupDir);
                    backedUp = true;
                }

                MoveDirectory(stagingDir, destDir);
                movedIn = true;
            }
            catch
            {
                // roll back to the previous theme folder, if there was one
                try
                {
                    // only delete the destination when the original was
                    // actually moved away or the new theme was moved in;
                    // if the backup move itself failed, destDir is still
                    // the untouched original theme
                    if ((movedIn || backedUp) && Directory.Exists(destDir))
                        Directory.Delete(destDir, true);

                    if (backedUp && Directory.Exists(backupDir))
                        MoveDirectory(backupDir, destDir);
                }
                catch (Exception rollbackEx)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Theme install rollback failed");
                    App.Logger.WriteException(LOG_IDENT, rollbackEx);
                }

                throw;
            }

            return MakeEntry(plan, existingEntry, installName,
                Path.Combine("CustomThemes", installName));
        }

        private static GithubPackageEntry InstallMod(
            GithubPackagePlan plan, string stagingDir, string backupDir, GithubPackageEntry? existingEntry)
        {
            Directory.CreateDirectory(Paths.Modifications);

            // files the previous version installed that the new one no
            // longer ships: remove them, unless another registered
            // package also tracks the same path
            var newFiles = new HashSet<string>(plan.Files, StringComparer.OrdinalIgnoreCase);
            var sharedWithOthers = new HashSet<string>(
                LoadEntries()
                    .Where(e => existingEntry is null || e.Id != existingEntry.Id)
                    .SelectMany(e => e.Files),
                StringComparer.OrdinalIgnoreCase);

            var removedFiles = (existingEntry?.Files ?? Enumerable.Empty<string>())
                .Where(f => !newFiles.Contains(f) && !sharedWithOthers.Contains(f))
                .ToList();

            var addedFiles = new List<string>();
            var backedUpFiles = new List<string>();

            try
            {
                // back up everything that is about to be overwritten or
                // removed, so a failure mid-install can restore it
                foreach (string relative in plan.Files.Concat(removedFiles).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    string destination = Path.Combine(Paths.Modifications, relative);

                    if (!PathValidator.IsContainedUnder(Paths.Modifications, destination))
                        throw new GithubPackageException(Strings.Menu_GithubPackages_Error_InvalidArchive);

                    if (!File.Exists(destination))
                        continue;

                    string backupPath = Path.Combine(backupDir, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
                    File.Copy(destination, backupPath, true);
                    backedUpFiles.Add(relative);
                }

                foreach (string relative in removedFiles)
                {
                    string destination = Path.Combine(Paths.Modifications, relative);

                    if (File.Exists(destination))
                    {
                        Filesystem.AssertReadOnly(destination);
                        File.Delete(destination);
                    }

                    PruneEmptyDirectories(Path.GetDirectoryName(destination), Paths.Modifications);
                }

                foreach (string relative in plan.Files)
                {
                    string source = Path.Combine(stagingDir, relative);
                    string destination = Path.Combine(Paths.Modifications, relative);
                    bool existed = File.Exists(destination);

                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    Filesystem.AssertReadOnly(destination);
                    File.Copy(source, destination, true);

                    if (!existed)
                        addedFiles.Add(relative);
                }
            }
            catch
            {
                // roll back: drop newly added files, restore backups
                try
                {
                    foreach (string relative in addedFiles)
                    {
                        string destination = Path.Combine(Paths.Modifications, relative);

                        if (File.Exists(destination))
                        {
                            Filesystem.AssertReadOnly(destination);
                            File.Delete(destination);
                        }
                    }

                    foreach (string relative in backedUpFiles)
                    {
                        string backupPath = Path.Combine(backupDir, relative);
                        string destination = Path.Combine(Paths.Modifications, relative);

                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        Filesystem.AssertReadOnly(destination);
                        File.Copy(backupPath, destination, true);
                    }
                }
                catch (Exception rollbackEx)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Mod install rollback failed");
                    App.Logger.WriteException(LOG_IDENT, rollbackEx);
                }

                throw;
            }

            return MakeEntry(plan, existingEntry, plan.Candidate.Repo, "Modifications");
        }

        private static GithubPackageEntry MakeEntry(
            GithubPackagePlan plan, GithubPackageEntry? existingEntry, string name, string installPath)
        {
            var candidate = plan.Candidate;

            return new GithubPackageEntry
            {
                Id = existingEntry?.Id ?? Guid.NewGuid().ToString("N"),
                Kind = candidate.Kind,
                Name = name,
                Owner = candidate.Owner,
                Repo = candidate.Repo,
                Tag = candidate.Tag,
                AssetName = candidate.AssetName,
                InstallPath = installPath,
                Files = plan.Files.ToList(),
                InstalledUtc = DateTimeOffset.UtcNow,
                // installing the latest release means we already know
                // there is no newer one; installing an explicit older
                // tag leaves the latest unknown until the next check
                LastCheckedUtc = candidate.IsLatestRelease ? DateTimeOffset.UtcNow : null,
                LatestKnownTag = candidate.IsLatestRelease ? candidate.Tag : null
            };
        }

        private static void PruneEmptyDirectories(string? directory, string stopAt)
        {
            string stop = Path.GetFullPath(stopAt).TrimEnd(Path.DirectorySeparatorChar);

            while (directory is not null
                && !String.Equals(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar), stop, StringComparison.OrdinalIgnoreCase)
                && PathValidator.IsContainedUnder(stopAt, directory)
                && Directory.Exists(directory)
                && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
                directory = Path.GetDirectoryName(directory);
            }
        }

        /// <summary>Directory.Move with a copy fallback for cross-volume moves (temp may be another drive).</summary>
        private static void MoveDirectory(string source, string destination)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (IOException)
            {
                // fall through to copy + delete
            }

            CopyDirectory(source, destination);
            Directory.Delete(source, true);
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);

            foreach (string file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);

            foreach (string directory in Directory.GetDirectories(source))
                CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // best effort cleanup only
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Filesystem.AssertReadOnlyDirectory(path);
                    Directory.Delete(path, true);
                }
            }
            catch
            {
                // best effort cleanup only
            }
        }

        #endregion

        #region Registry

        private sealed class RegistryFile
        {
            public int Version { get; set; } = 1;
            public List<GithubPackageEntry> Packages { get; set; } = new();
        }

        private static string RegistryPath => Path.Combine(Paths.Base, RegistryFileName);

        private static readonly JsonSerializerOptions RegistryJsonOptions = new() { WriteIndented = true };

        /// <summary>
        /// All registered packages. A missing registry is simply empty;
        /// a corrupt one is moved aside (never silently overwritten) and
        /// treated as empty so the settings page still opens.
        /// </summary>
        public static List<GithubPackageEntry> LoadEntries()
        {
            lock (_registryLock)
            {
                return LoadEntriesLocked();
            }
        }

        private static List<GithubPackageEntry> LoadEntriesLocked()
        {
            if (String.IsNullOrEmpty(Paths.Base) || !File.Exists(RegistryPath))
                return new List<GithubPackageEntry>();

            try
            {
                // cap the read: the registry is a handful of entries,
                // and an unbounded read of a tampered file must not be
                // able to exhaust memory at settings-open time
                if (new FileInfo(RegistryPath).Length > 4 * 1024 * 1024)
                    throw new InvalidDataException("GitHub package registry is unexpectedly large");

                var registry = JsonSerializer.Deserialize<RegistryFile>(File.ReadAllText(RegistryPath));
                var packages = registry?.Packages ?? new List<GithubPackageEntry>();

                // entries drive update-check URLs, log lines and (on
                // update) file deletions under Modifications, so an
                // entry that could not have been written by an install
                // -- bad owner/repo, control characters, traversing
                // tracked files -- is dropped instead of trusted
                int before = packages.Count;
                packages = packages.Where(IsPlausibleEntry).Take(512).ToList();

                if (packages.Count != before)
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Dropped {before - packages.Count} implausible GitHub package registry entr{(before - packages.Count == 1 ? "y" : "ies")}");

                return packages;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "The GitHub package registry could not be read; moving it aside");
                App.Logger.WriteException(LOG_IDENT, ex);

                try
                {
                    File.Move(RegistryPath,
                        RegistryPath + ".bak-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture));
                }
                catch
                {
                    // if even that fails, the next save will overwrite it
                }

                return new List<GithubPackageEntry>();
            }
        }

        private static bool IsPlausibleEntry(GithubPackageEntry? entry)
        {
            if (entry is null
                || !Enum.IsDefined(entry.Kind)
                || String.IsNullOrEmpty(entry.Id) || entry.Id.Length > 128
                || entry.Id.Any(Char.IsControl)
                || !OwnerRegex.IsMatch(entry.Owner ?? String.Empty)
                || !RepoRegex.IsMatch(entry.Repo ?? String.Empty)
                || entry.Repo is "." or ".."
                || (entry.Name?.Length ?? 0) > 255
                || (entry.Name?.Any(Char.IsControl) ?? false)
                || (entry.Tag?.Length ?? 0) > 255
                || (entry.Tag?.Any(Char.IsControl) ?? false)
                || (entry.AssetName?.Length ?? 0) > 255
                || (entry.AssetName?.Any(Char.IsControl) ?? false)
                || (entry.LatestKnownTag?.Length ?? 0) > 255
                || (entry.LatestKnownTag?.Any(Char.IsControl) ?? false)
                || entry.Files is null || entry.Files.Count > ModMaxEntries)
                return false;

            return entry.Files.All(file =>
                !String.IsNullOrEmpty(file)
                && !Path.IsPathRooted(file)
                && PathValidator.IsPathValid(file) == PathValidator.ValidationResult.Ok);
        }

        private static void SaveEntriesLocked(List<GithubPackageEntry> entries)
        {
            Directory.CreateDirectory(Paths.Base);

            string tempPath = RegistryPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                var registry = new RegistryFile { Version = 1, Packages = entries };
                File.WriteAllText(tempPath, JsonSerializer.Serialize(registry, RegistryJsonOptions));
                File.Move(tempPath, RegistryPath, overwrite: true);
            }
            finally
            {
                TryDeleteFile(tempPath);
            }
        }

        public static GithubPackageEntry? FindEntry(GithubPackageKind kind, string owner, string repo)
            => LoadEntries().FirstOrDefault(e => e.Kind == kind
                && String.Equals(e.Owner, owner, StringComparison.OrdinalIgnoreCase)
                && String.Equals(e.Repo, repo, StringComparison.OrdinalIgnoreCase));

        private static void UpsertEntry(GithubPackageEntry entry)
        {
            lock (_registryLock)
            {
                var entries = LoadEntriesLocked();
                int index = entries.FindIndex(e => e.Id == entry.Id);

                if (index >= 0)
                    entries[index] = entry;
                else
                    entries.Add(entry);

                SaveEntriesLocked(entries);
            }
        }

        /// <summary>Removes a registry entry only; installed files are left alone.</summary>
        public static void ForgetEntry(string id)
        {
            lock (_registryLock)
            {
                var entries = LoadEntriesLocked();

                if (entries.RemoveAll(e => e.Id == id) > 0)
                    SaveEntriesLocked(entries);
            }
        }

        /// <summary>Keeps the registry in step when a GitHub-installed theme is deleted in the UI.</summary>
        public static void ForgetThemeByInstallName(string installName)
        {
            lock (_registryLock)
            {
                var entries = LoadEntriesLocked();

                if (entries.RemoveAll(e => e.Kind == GithubPackageKind.Theme
                        && String.Equals(e.Name, installName, StringComparison.OrdinalIgnoreCase)) > 0)
                    SaveEntriesLocked(entries);
            }
        }

        /// <summary>Keeps the registry in step when a GitHub-installed theme is renamed in the UI.</summary>
        public static void RenameThemeEntry(string oldName, string newName)
        {
            lock (_registryLock)
            {
                var entries = LoadEntriesLocked();
                bool changed = false;

                foreach (var entry in entries.Where(e => e.Kind == GithubPackageKind.Theme
                             && String.Equals(e.Name, oldName, StringComparison.OrdinalIgnoreCase)))
                {
                    entry.Name = newName;
                    entry.InstallPath = Path.Combine("CustomThemes", newName);
                    changed = true;
                }

                if (changed)
                    SaveEntriesLocked(entries);
            }
        }

        #endregion

        #region Update checks

        /// <summary>
        /// Checks the latest release of every registered package of the
        /// given kind (one API request per repository, sequentially) and
        /// records the result in the registry so the UI can badge
        /// updates. Stops at the first rate-limit response; other
        /// failures are counted and skipped. Never throws for an
        /// expected API failure.
        /// </summary>
        public static async Task<GithubUpdateCheckResult> CheckForUpdatesAsync(
            GithubPackageKind kind, bool force, CancellationToken ct = default)
        {
            await _checkLock.WaitAsync(ct);

            try
            {
                // load inside the lock: a snapshot taken while waiting
                // could miss a package installed meanwhile (or check
                // one that was just forgotten)
                var entries = LoadEntries().Where(e => e.Kind == kind).ToList();

                if (entries.Count == 0)
                    return new GithubUpdateCheckResult();
                int checkedRepositories = 0;
                int failedRepositories = 0;
                bool rateLimited = false;
                var checkedEntryIds = new List<(string Id, string LatestTag)>();

                foreach (var group in entries.GroupBy(
                             e => e.Source, StringComparer.OrdinalIgnoreCase))
                {
                    var first = group.First();
                    string repoKey = first.Source;

                    if (!force
                        && _lastAutoCheck.TryGetValue(repoKey, out DateTimeOffset lastCheck)
                        && DateTimeOffset.UtcNow - lastCheck < AutoCheckInterval)
                        continue;

                    try
                    {
                        var release = await GithubApi.GetJsonAsync<ReleaseDto>(
                            ReleaseApiUrl(first.Owner, first.Repo, null), ct);

                        _lastAutoCheck[repoKey] = DateTimeOffset.UtcNow;
                        checkedRepositories++;

                        // same tag sanity as ResolveAsync: it lands in
                        // the registry and the UI
                        if (!String.IsNullOrEmpty(release.TagName)
                            && release.TagName.Length <= 255
                            && !release.TagName.Any(Char.IsControl))
                        {
                            foreach (var entry in group)
                                checkedEntryIds.Add((entry.Id, release.TagName));
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (GithubApiRequestException ex) when (ex.IsRateLimited)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Update check stopped: GitHub API rate limit reached");
                        rateLimited = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        // a deleted repository or one without releases
                        // must not block checking the others; still
                        // stamp the attempt, or an auto-check re-asked
                        // the same failing repository on every
                        // settings-page open
                        _lastAutoCheck[repoKey] = DateTimeOffset.UtcNow;
                        App.Logger.WriteLine(LOG_IDENT, $"Update check failed for {repoKey}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                        failedRepositories++;
                    }
                }

                if (checkedEntryIds.Count > 0)
                {
                    // merge into a fresh load so a package installed
                    // while the check ran is not clobbered
                    lock (_registryLock)
                    {
                        var current = LoadEntriesLocked();
                        var now = DateTimeOffset.UtcNow;

                        foreach (var (id, latestTag) in checkedEntryIds)
                        {
                            var entry = current.FirstOrDefault(e => e.Id == id);

                            if (entry is null)
                                continue;

                            entry.LatestKnownTag = latestTag;
                            entry.LastCheckedUtc = now;
                        }

                        SaveEntriesLocked(current);
                    }
                }

                int updatesAvailable = LoadEntries()
                    .Count(e => e.Kind == kind && e.UpdateAvailable);

                return new GithubUpdateCheckResult
                {
                    CheckedRepositories = checkedRepositories,
                    FailedRepositories = failedRepositories,
                    RateLimited = rateLimited,
                    UpdatesAvailable = updatesAvailable
                };
            }
            finally
            {
                _checkLock.Release();
            }
        }

        #endregion
    }
}
