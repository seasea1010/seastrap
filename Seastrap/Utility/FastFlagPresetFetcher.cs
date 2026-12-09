using System.Text.Json.Nodes;

namespace Seastrap.Utility
{
    /// <summary>Why fetching or parsing a FastFlag preset failed.</summary>
    internal enum FastFlagPresetErrorKind
    {
        InvalidUrl,
        NotFound,
        RateLimited,
        AccessDenied,
        FetchFailed,
        TooLarge,
        AmbiguousGistFile,
        NotJson,
        NoValidFlags
    }

    /// <summary>
    /// A preset fetch/parse failure the dialog can turn into a clear
    /// message. Carries no response body and never any credential.
    /// </summary>
    internal sealed class FastFlagPresetException : Exception
    {
        public FastFlagPresetErrorKind Kind { get; }

        /// <summary>HTTP status code for fetch failures, when known.</summary>
        public int? StatusCode { get; }

        /// <summary>Entries rejected by validation (NoValidFlags).</summary>
        public int SkippedCount { get; }

        /// <summary>Candidate file names (AmbiguousGistFile).</summary>
        public IReadOnlyList<string> FileNames { get; }

        public FastFlagPresetException(FastFlagPresetErrorKind kind, string message,
            int? statusCode = null, int skippedCount = 0, IReadOnlyList<string>? fileNames = null)
            : base(message)
        {
            Kind = kind;
            StatusCode = statusCode;
            SkippedCount = skippedCount;
            FileNames = fileNames ?? Array.Empty<string>();
        }
    }

    /// <summary>
    /// A fetched, validated FastFlag preset that has not been applied
    /// yet. <see cref="Flags"/> is ready for FastFlagManager.SetValue.
    /// </summary>
    internal sealed class FastFlagPresetPreview
    {
        /// <summary>Human-readable source, e.g. "owner/repo @ main: flags.json".</summary>
        public string SourceDescription { get; }

        public IReadOnlyDictionary<string, string> Flags { get; }

        /// <summary>Names rejected by validation, in document order.</summary>
        public IReadOnlyList<string> SkippedNames { get; }

        public FastFlagPresetPreview(string sourceDescription,
            Dictionary<string, string> flags, List<string> skippedNames)
        {
            SourceDescription = sourceDescription;
            Flags = flags;
            SkippedNames = skippedNames;
        }
    }

    /// <summary>
    /// Fetches a FastFlag preset JSON file from GitHub given a pasted
    /// URL: a github.com blob (or raw) URL, a raw.githubusercontent.com
    /// URL, a gist page or gist raw URL, or the equivalent
    /// api.github.com URL.
    ///
    /// Every request goes through <see cref="GithubApi"/> against
    /// api.github.com (repository contents API / gists API), so the
    /// optional stored token is only ever sent to api.github.com and
    /// no other host is contacted. In particular the raw/download URLs
    /// in API responses are never followed: files too large for the
    /// contents/gist APIs to inline (over 1 MB) are rejected instead,
    /// which is far above any sane preset (validation caps a preset
    /// at 1024 flags).
    ///
    /// The document shapes accepted are the ones Tide already imports:
    /// a flat flag object ({ "FFlag...": "True", ... }, the editor /
    /// ClientAppSettings.json shape) and the wrapper shape with a
    /// "FastFlags" object (the settings-transfer wrapper). A wrapper's
    /// "Settings" section is ignored on purpose: a preset URL must
    /// never change Tide settings. Validation is exactly
    /// <see cref="SettingsTransfer.ParseWrapperFastFlags"/>: known
    /// prefixes, name charset, value types, _PlaceFilter /
    /// _DataCenterFilter formats and the count cap.
    /// </summary>
    internal static class FastFlagPresetFetcher
    {
        private const string LOG_IDENT = "FastFlagPresetFetcher";

        // the contents and gists APIs inline at most 1 MB of content;
        // anything larger is not a preset Tide should swallow
        private const int MaxPresetBytes = 1024 * 1024;

        private const int MaxUrlLength = 2048;

        // a blob/raw URL does not say where the ref ends and the path
        // begins when the ref contains slashes; try the shortest ref
        // first (the overwhelmingly common case is a plain branch
        // name) and only fall through to longer refs on a 404
        private const int MaxRefSegments = 4;

        private static readonly Regex OwnerPattern = new(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$");
        private static readonly Regex RepoPattern = new(@"^[A-Za-z0-9._-]{1,100}$");
        private static readonly Regex GistIdPattern = new(@"^[0-9a-fA-F]{5,64}$");

        private abstract record PresetTarget;

        private sealed record RepoFileTarget(string Owner, string Repo,
            IReadOnlyList<string> RefAndPath, string? FixedRef) : PresetTarget;

        private sealed record GistTarget(string GistId, string? FileName, string? FileAnchorSlug) : PresetTarget;

        private sealed class ContentsResponse
        {
            [JsonPropertyName("type")]
            public string? Type { get; set; }

            [JsonPropertyName("size")]
            public long Size { get; set; }

            [JsonPropertyName("encoding")]
            public string? Encoding { get; set; }

            [JsonPropertyName("content")]
            public string? Content { get; set; }
        }

        private sealed class GistResponse
        {
            [JsonPropertyName("files")]
            public Dictionary<string, GistFile>? Files { get; set; }
        }

        private sealed class GistFile
        {
            [JsonPropertyName("filename")]
            public string? Filename { get; set; }

            [JsonPropertyName("content")]
            public string? Content { get; set; }

            [JsonPropertyName("truncated")]
            public bool Truncated { get; set; }

            [JsonPropertyName("size")]
            public long Size { get; set; }
        }

        /// <summary>
        /// Fetch and validate the preset at <paramref name="url"/>.
        /// Throws <see cref="FastFlagPresetException"/> for every
        /// expected failure (bad URL, fetch failure, not JSON, zero
        /// valid flags); nothing is applied here.
        /// </summary>
        public static async Task<FastFlagPresetPreview> FetchAsync(string url, CancellationToken ct = default)
        {
            PresetTarget target = ParseUrl(url);

            (string text, string sourceDescription) = target switch
            {
                RepoFileTarget repo => await FetchRepoFileAsync(repo, ct),
                GistTarget gist => await FetchGistFileAsync(gist, ct),
                _ => throw new FastFlagPresetException(FastFlagPresetErrorKind.InvalidUrl, "Unsupported URL")
            };

            return ParsePreset(text, sourceDescription);
        }

        private static FastFlagPresetException InvalidUrl() =>
            new(FastFlagPresetErrorKind.InvalidUrl, "Not a supported GitHub FastFlag preset URL");

        private static PresetTarget ParseUrl(string url)
        {
            url = (url ?? "").Trim().Trim('<', '>').Trim();

            if (url.Length == 0 || url.Length > MaxUrlLength
                || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || !uri.IsDefaultPort
                || !String.IsNullOrEmpty(uri.UserInfo))
            {
                throw InvalidUrl();
            }

            string[] segments = uri.AbsolutePath
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.UnescapeDataString)
                .ToArray();

            if (segments.Any(x => x == "." || x == ".." || x.Contains('\\')
                    || x.Any(char.IsControl)))
            {
                throw InvalidUrl();
            }

            switch (uri.Host.ToLowerInvariant())
            {
                case "github.com":
                case "www.github.com":
                {
                    // /{owner}/{repo}/blob/{ref}/{path...} (or /raw/)
                    if (segments.Length < 5 || (segments[2] != "blob" && segments[2] != "raw"))
                        throw InvalidUrl();

                    return RepoTarget(segments[0], segments[1], segments.Skip(3).ToArray(), null);
                }

                case "raw.githubusercontent.com":
                {
                    // /{owner}/{repo}/{ref}/{path...}
                    if (segments.Length < 4)
                        throw InvalidUrl();

                    return RepoTarget(segments[0], segments[1], segments.Skip(2).ToArray(), null);
                }

                case "gist.github.com":
                {
                    // /{user}/{id} or /{id}, optionally #file-{slug}
                    string? id = segments.Length switch
                    {
                        1 => segments[0],
                        2 => segments[1],
                        _ => null
                    };

                    if (id is null || !GistIdPattern.IsMatch(id))
                        throw InvalidUrl();

                    string? anchorSlug = null;
                    string fragment = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));

                    if (fragment.StartsWith("file-", StringComparison.OrdinalIgnoreCase))
                        anchorSlug = fragment.Substring(5).ToLowerInvariant();

                    return new GistTarget(id, null, anchorSlug);
                }

                case "gist.githubusercontent.com":
                {
                    // /{user}/{id}/raw[/{rev}][/{filename}]
                    if (segments.Length < 3 || segments[2] != "raw"
                        || !GistIdPattern.IsMatch(segments[1]))
                    {
                        throw InvalidUrl();
                    }

                    string? fileName = segments.Length >= 4 ? segments[^1] : null;
                    return new GistTarget(segments[1], fileName, null);
                }

                case "api.github.com":
                {
                    if (segments.Length >= 2 && segments[0] == "gists"
                        && GistIdPattern.IsMatch(segments[1]))
                    {
                        return new GistTarget(segments[1], null, null);
                    }

                    // /repos/{owner}/{repo}/contents/{path...}?ref={ref}
                    if (segments.Length >= 5 && segments[0] == "repos" && segments[3] == "contents")
                    {
                        string? fixedRef = null;

                        foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                        {
                            string[] parts = pair.Split('=', 2);

                            if (parts.Length == 2 && parts[0] == "ref")
                                fixedRef = Uri.UnescapeDataString(parts[1].Replace('+', ' '));
                        }

                        return RepoTarget(segments[1], segments[2],
                            segments.Skip(4).ToArray(), fixedRef);
                    }

                    throw InvalidUrl();
                }

                default:
                    throw InvalidUrl();
            }
        }

        private static RepoFileTarget RepoTarget(string owner, string repo,
            string[] refAndPath, string? fixedRef)
        {
            if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                repo = repo.Substring(0, repo.Length - 4);

            if (!OwnerPattern.IsMatch(owner) || !RepoPattern.IsMatch(repo)
                || repo == "." || repo == ".."
                || refAndPath.Length == 0
                || (fixedRef is null && refAndPath.Length < 2))
            {
                throw InvalidUrl();
            }

            return new RepoFileTarget(owner, repo, refAndPath, fixedRef);
        }

        private static async Task<(string Text, string SourceDescription)> FetchRepoFileAsync(
            RepoFileTarget target, CancellationToken ct)
        {
            // candidate (ref, path) splits, shortest ref first; a fixed
            // ref from an api.github.com URL leaves exactly one
            var candidates = new List<(string? Ref, string Path)>();

            if (target.FixedRef is not null)
            {
                candidates.Add((target.FixedRef, String.Join("/", target.RefAndPath)));
            }
            else
            {
                int maxRef = Math.Min(target.RefAndPath.Count - 1, MaxRefSegments);

                for (int refSegments = 1; refSegments <= maxRef; refSegments++)
                {
                    candidates.Add((
                        String.Join("/", target.RefAndPath.Take(refSegments)),
                        String.Join("/", target.RefAndPath.Skip(refSegments))));
                }
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                (string? gitRef, string path) = candidates[i];

                string apiUrl = "https://api.github.com/repos/"
                    + Uri.EscapeDataString(target.Owner) + "/"
                    + Uri.EscapeDataString(target.Repo) + "/contents/"
                    + String.Join("/", path.Split('/').Select(Uri.EscapeDataString));

                if (!String.IsNullOrEmpty(gitRef))
                    apiUrl += "?ref=" + Uri.EscapeDataString(gitRef);

                ContentsResponse response;

                try
                {
                    response = await GithubApi.GetJsonAsync<ContentsResponse>(apiUrl, ct);
                }
                catch (GithubApiRequestException ex)
                {
                    // a 404 may just mean the ref/path split was wrong
                    if (ex.StatusCode == HttpStatusCode.NotFound && i < candidates.Count - 1)
                        continue;

                    throw MapGithubError(ex);
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException)
                {
                    // a directory path makes the contents API return a
                    // JSON array, which lands here as a JsonException
                    throw MapFetchError(ex);
                }

                if (response.Type != "file")
                {
                    throw new FastFlagPresetException(FastFlagPresetErrorKind.InvalidUrl,
                        "The URL does not point at a file");
                }

                if (response.Size > MaxPresetBytes
                    || response.Encoding != "base64"
                    || String.IsNullOrEmpty(response.Content))
                {
                    // over 1 MB the API stops inlining content; do not
                    // follow download_url outside the GithubApi path
                    throw new FastFlagPresetException(FastFlagPresetErrorKind.TooLarge,
                        "The preset file is too large");
                }

                byte[] bytes;

                try
                {
                    bytes = Convert.FromBase64String(response.Content);
                }
                catch (FormatException ex)
                {
                    throw MapFetchError(ex);
                }

                if (bytes.Length > MaxPresetBytes)
                {
                    throw new FastFlagPresetException(FastFlagPresetErrorKind.TooLarge,
                        "The preset file is too large");
                }

                string source = $"{target.Owner}/{target.Repo}"
                    + (String.IsNullOrEmpty(gitRef) ? "" : $" @ {gitRef}")
                    + $": {path}";

                App.Logger.WriteLine(LOG_IDENT, $"Fetched FastFlag preset from {source} ({bytes.Length} bytes)");
                return (DecodeUtf8(bytes), source);
            }

            // unreachable: the last candidate either returns or throws
            throw new FastFlagPresetException(FastFlagPresetErrorKind.NotFound, "Preset file not found");
        }

        private static async Task<(string Text, string SourceDescription)> FetchGistFileAsync(
            GistTarget target, CancellationToken ct)
        {
            GistResponse response;

            try
            {
                response = await GithubApi.GetJsonAsync<GistResponse>(
                    "https://api.github.com/gists/" + Uri.EscapeDataString(target.GistId), ct);
            }
            catch (GithubApiRequestException ex)
            {
                throw MapGithubError(ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException)
            {
                throw MapFetchError(ex);
            }

            // file names come from the API response and end up in log
            // lines and the preview dialog: control characters or
            // absurd lengths are not a preset file name
            var files = (response.Files ?? new Dictionary<string, GistFile>())
                .Select(x => x.Value)
                .Where(x => x is not null && !String.IsNullOrEmpty(x.Filename)
                    && x.Filename.Length <= 255
                    && !x.Filename.Any(Char.IsControl))
                .ToList();

            if (files.Count == 0)
            {
                throw new FastFlagPresetException(FastFlagPresetErrorKind.NotFound,
                    "The gist contains no files");
            }

            GistFile? file = null;

            if (target.FileName is not null)
            {
                file = files.FirstOrDefault(x =>
                    String.Equals(x.Filename, target.FileName, StringComparison.OrdinalIgnoreCase));

                if (file is null)
                {
                    throw new FastFlagPresetException(FastFlagPresetErrorKind.NotFound,
                        "The gist does not contain the named file");
                }
            }
            else if (target.FileAnchorSlug is not null)
            {
                file = files.FirstOrDefault(x => GistAnchorSlug(x.Filename!) == target.FileAnchorSlug);

                if (file is null)
                {
                    throw new FastFlagPresetException(FastFlagPresetErrorKind.NotFound,
                        "The gist does not contain the named file");
                }
            }
            else
            {
                var jsonFiles = files
                    .Where(x => x.Filename!.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (jsonFiles.Count == 1)
                    file = jsonFiles[0];
                else if (jsonFiles.Count > 1)
                {
                    throw new FastFlagPresetException(FastFlagPresetErrorKind.AmbiguousGistFile,
                        "The gist contains several JSON files",
                        fileNames: jsonFiles.Select(x => x.Filename!).ToList());
                }
                else if (files.Count == 1)
                    file = files[0];
                else
                {
                    throw new FastFlagPresetException(FastFlagPresetErrorKind.AmbiguousGistFile,
                        "The gist contains several files",
                        fileNames: files.Select(x => x.Filename!).ToList());
                }
            }

            if (file.Truncated || file.Size > MaxPresetBytes)
            {
                // truncated content would need the raw URL, which is
                // outside the GithubApi path; a preset this large is
                // over the validation cap anyway
                throw new FastFlagPresetException(FastFlagPresetErrorKind.TooLarge,
                    "The preset file is too large");
            }

            if (file.Content is null)
            {
                throw new FastFlagPresetException(FastFlagPresetErrorKind.FetchFailed,
                    "The gist file content was empty");
            }

            // Size is server-reported; enforce the cap on the bytes
            // actually received as well
            if (Encoding.UTF8.GetByteCount(file.Content) > MaxPresetBytes)
            {
                throw new FastFlagPresetException(FastFlagPresetErrorKind.TooLarge,
                    "The preset file is too large");
            }

            string source = $"gist {target.GistId}: {file.Filename}";
            App.Logger.WriteLine(LOG_IDENT, $"Fetched FastFlag preset from {source} ({file.Size} bytes)");
            return (file.Content.TrimStart('\uFEFF'), source);
        }

        // gist page anchors look like #file-clientappsettings-json for
        // a file named ClientAppSettings.json
        private static string GistAnchorSlug(string fileName)
        {
            var builder = new StringBuilder(fileName.Length);

            foreach (char c in fileName.ToLowerInvariant())
                builder.Append(char.IsLetterOrDigit(c) ? c : '-');

            return builder.ToString().Trim('-');
        }

        private static string DecodeUtf8(byte[] bytes)
        {
            try
            {
                return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
            }
            catch (DecoderFallbackException)
            {
                throw new FastFlagPresetException(FastFlagPresetErrorKind.NotJson,
                    "The preset file is not UTF-8 text");
            }
        }

        private static FastFlagPresetPreview ParsePreset(string text, string sourceDescription)
        {
            JsonNode? node;

            try
            {
                // same leniency as the editor's JSON import
                node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            {
                // JsonNode also rejects some documents the raw parser
                // accepts (e.g. duplicate property names)
                throw new FastFlagPresetException(FastFlagPresetErrorKind.NotJson,
                    "The fetched file is not valid JSON");
            }

            if (node is not JsonObject root)
            {
                throw new FastFlagPresetException(FastFlagPresetErrorKind.NotJson,
                    "The fetched JSON is not an object");
            }

            JsonObject flagsObject;

            if (root.TryGetPropertyValue("FastFlags", out JsonNode? fastFlagsNode))
            {
                // wrapper shape; any "Settings" section is deliberately
                // ignored so a preset URL cannot change Tide settings
                if (fastFlagsNode is not JsonObject wrapperFlags)
                {
                    throw new FastFlagPresetException(FastFlagPresetErrorKind.NotJson,
                        "The \"FastFlags\" section is not a JSON object");
                }

                flagsObject = wrapperFlags;
            }
            else
            {
                flagsObject = root;
            }

            var accepted = new Dictionary<string, string>(StringComparer.Ordinal);
            var skipped = new List<string>();

            SettingsTransfer.ParseWrapperFastFlags(flagsObject, accepted, skipped);

            if (accepted.Count == 0)
            {
                throw new FastFlagPresetException(FastFlagPresetErrorKind.NoValidFlags,
                    "The preset contains no valid FastFlags",
                    skippedCount: skipped.Count);
            }

            App.Logger.WriteLine(LOG_IDENT,
                $"Preset from {sourceDescription}: {accepted.Count} valid, {skipped.Count} skipped");

            return new FastFlagPresetPreview(sourceDescription, accepted, skipped);
        }

        private static FastFlagPresetException MapGithubError(GithubApiRequestException ex)
        {
            int status = ex.StatusCode is HttpStatusCode code ? (int)code : 0;

            App.Logger.WriteLine(LOG_IDENT, $"GitHub API request failed with HTTP {status}");

            if (ex.IsRateLimited)
            {
                return new FastFlagPresetException(FastFlagPresetErrorKind.RateLimited,
                    "GitHub API rate limit reached", status);
            }

            return ex.StatusCode switch
            {
                HttpStatusCode.NotFound => new FastFlagPresetException(
                    FastFlagPresetErrorKind.NotFound, "Preset file not found", status),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new FastFlagPresetException(
                    FastFlagPresetErrorKind.AccessDenied, "GitHub denied access", status),
                _ => new FastFlagPresetException(
                    FastFlagPresetErrorKind.FetchFailed, "GitHub API request failed", status)
            };
        }

        private static FastFlagPresetException MapFetchError(Exception ex)
        {
            App.Logger.WriteLine(LOG_IDENT, "Failed to fetch FastFlag preset");
            App.Logger.WriteException(LOG_IDENT, ex);

            return new FastFlagPresetException(FastFlagPresetErrorKind.FetchFailed,
                "Failed to fetch the preset file");
        }
    }
}
