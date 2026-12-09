using System.Windows.Media;

using FontFamily = System.Windows.Media.FontFamily;

namespace Seastrap.Utility
{
    /// <summary>
    /// A single downloaded font file belonging to a Google Fonts family.
    /// </summary>
    public class GoogleFontFile
    {
        public int Weight { get; set; }

        public string FileName { get; set; } = String.Empty;
    }

    /// <summary>
    /// A Google Fonts family that has been downloaded to disk. Its files live
    /// in a per-family folder under the app's Fonts folder, and the family is
    /// recorded in the index there so it survives restarts.
    /// </summary>
    public class GoogleFontFamily
    {
        public string Name { get; set; } = String.Empty;

        /// <summary>
        /// Name of the folder (relative to the Fonts folder) holding the files.
        /// </summary>
        public string Folder { get; set; } = String.Empty;

        public List<GoogleFontFile> Files { get; set; } = new();
    }

    public class GoogleFontsIndex
    {
        public List<GoogleFontFamily> Families { get; set; } = new();
    }

    /// <summary>
    /// Downloads font families from Google Fonts (the regular 400 and bold 700
    /// weights as plain TTF files) into the app's Fonts folder, and keeps a
    /// small JSON index of what has been downloaded.
    /// </summary>
    public static class GoogleFontsService
    {
        private const string LOG_IDENT = "GoogleFontsService";

        // a user agent old enough that the css2 API answers with plain
        // truetype font files (one file per weight, no subsets). this has
        // to be a really old safari: safari 7 already gets woff files,
        // which the parser below (and the roblox client) cannot use, and
        // every download then fails with "no downloadable fonts"
        private const string CssUserAgent = "Mozilla/5.0 (Macintosh; U; Intel Mac OS X 10_6_4; en-us) AppleWebKit/533.18.1 (KHTML, like Gecko) Version/5.0.2 Safari/533.18.5";

        private static readonly object _indexLock = new();

        // dedicated client: font URLs are validated to Google's hosts
        // before fetching, and that validation must not be bypassable
        // by a redirect to an arbitrary target, so redirects are off
        // (fonts.googleapis.com / fonts.gstatic.com answer directly)
        // and no cookies are stored or sent
        private static readonly HttpClient Client = new(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            UseCookies = false
        })
        {
            // per-request CTS deadlines are set at the call sites;
            // this is only a backstop against a stalled connection
            Timeout = TimeSpan.FromSeconds(90)
        };

        // one download at a time: two overlapping downloads of the
        // same family staged into the same folder and raced the
        // index update, and different families gain nothing from
        // running in parallel here
        private static readonly SemaphoreSlim DownloadGate = new(1, 1);

        private static GoogleFontsIndex? _index;

        // true only once the index has been loaded successfully from disk
        // or confirmed to not exist yet. a failed load must never be
        // cached as an authoritative empty index: the next save would
        // silently drop every previously downloaded family.
        private static bool _indexLoaded;

        // per-file download cap for font files (32 MiB); anything larger
        // is not a plausible single font face and aborts the download
        private const long MaxFontFileBytes = 32L * 1024 * 1024;

        private sealed class FontFileTooLargeException : InvalidOperationException
        {
            public FontFileTooLargeException(string message) : base(message) { }
        }

        public static string FontsDirectory => Paths.Fonts;

        private static string IndexFilePath => Path.Combine(FontsDirectory, "index.json");

        /// <summary>
        /// All families recorded in the index whose files are still on disk.
        /// </summary>
        public static IReadOnlyList<GoogleFontFamily> DownloadedFamilies
        {
            get
            {
                lock (_indexLock)
                {
                    EnsureIndexLoaded();

                    // a folder alone is not a downloaded family: an
                    // interrupted download can leave an empty folder
                    // behind, so require at least one font file on disk
                    return (_index ?? new GoogleFontsIndex()).Families
                        .Where(x => GetFirstFontFilePath(x) is not null)
                        .ToList();
                }
            }
        }

        public static GoogleFontFamily? FindFamily(string familyName)
        {
            if (String.IsNullOrWhiteSpace(familyName))
                return null;

            return DownloadedFamilies.FirstOrDefault(x => String.Equals(x.Name, familyName.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// A name taken from the index or from a family name is only safe
        /// to combine into a path when it is a single plain file or folder
        /// name: no directory separators, no "..", not rooted, and not a
        /// bare "." or "..".
        /// </summary>
        private static bool IsSafePathName(string? name)
        {
            if (String.IsNullOrWhiteSpace(name))
                return false;

            if (name == "." || name.Contains(".."))
                return false;

            if (name.IndexOfAny(new[] { '/', '\\', Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }) >= 0)
                return false;

            return !Path.IsPathRooted(name);
        }

        /// <summary>
        /// Whether a full path stays under the Fonts root. The trailing
        /// separator matters: without it a sibling folder whose name
        /// merely starts with the same characters would pass the check.
        /// </summary>
        private static bool IsContainedUnderFontsRoot(string fullPath)
        {
            string root = Path.GetFullPath(FontsDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            return Path.GetFullPath(fullPath).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsFamilySafe(GoogleFontFamily? family)
            => family is not null
            && IsSafePathName(family.Folder)
            && IsSafePathName(family.Name)
            && family.Files is not null
            && family.Files.All(x => x is not null && IsSafePathName(x.FileName));

        public static string GetFamilyDirectory(GoogleFontFamily family)
        {
            string path = Path.Combine(FontsDirectory, family.Folder);

            if (!IsContainedUnderFontsRoot(path))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Family folder '{family.Folder}' escapes the Fonts folder and was rejected");

                // a path under the root that never exists, so callers
                // checking existence simply see no such family
                return Path.Combine(FontsDirectory, ".invalid");
            }

            return path;
        }

        /// <summary>
        /// Full path of the downloaded file for a weight, or null if the
        /// family does not have that weight on disk.
        /// </summary>
        public static string? GetFontFilePath(GoogleFontFamily family, int weight)
        {
            var file = family.Files.FirstOrDefault(x => x.Weight == weight);

            if (file is null)
                return null;

            string path = Path.Combine(GetFamilyDirectory(family), file.FileName);

            if (!IsContainedUnderFontsRoot(path))
                return null;

            return File.Exists(path) ? path : null;
        }

        /// <summary>
        /// Full path of the first downloaded file of the family, if any.
        /// </summary>
        public static string? GetFirstFontFilePath(GoogleFontFamily family)
        {
            foreach (var file in family.Files)
            {
                string path = Path.Combine(GetFamilyDirectory(family), file.FileName);

                if (!IsContainedUnderFontsRoot(path))
                    continue;

                if (File.Exists(path))
                    return path;
            }

            return null;
        }

        /// <summary>
        /// A WPF font family that loads the downloaded files from disk.
        /// </summary>
        public static FontFamily CreateFontFamily(GoogleFontFamily family)
        {
            var baseUri = new Uri(GetFamilyDirectory(family) + Path.DirectorySeparatorChar);

            return new FontFamily(baseUri, $"./#{family.Name}");
        }

        /// <summary>
        /// Download a family (weights 400 and 700) from Google Fonts and
        /// record it in the index. Throws an exception with a user-safe
        /// message on any failure; the underlying error is logged.
        /// </summary>
        public static async Task<GoogleFontFamily> DownloadFamilyAsync(string familyName)
        {
            await DownloadGate.WaitAsync();

            try
            {
                return await DownloadFamilyCoreAsync(familyName);
            }
            finally
            {
                DownloadGate.Release();
            }
        }

        private static async Task<GoogleFontFamily> DownloadFamilyCoreAsync(string familyName)
        {
            const string LOG_IDENT = "GoogleFontsService::DownloadFamilyAsync";

            familyName = familyName.Trim();

            if (String.IsNullOrEmpty(familyName))
                throw new ArgumentException("The family name is empty.");

            if (!Paths.Initialized)
                throw new InvalidOperationException("Tide has not finished starting up yet.");

            string css;

            try
            {
                css = await FetchCssAsync(familyName, "400;700");
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
            {
                // families without a 700 weight make the css2 API fail
                // the whole request with a 400; retry with the regular
                // weight only. Other failures (429/5xx/network) would
                // just repeat, so they go straight to the error below.
                App.Logger.WriteLine(LOG_IDENT, $"Requesting '{familyName}' with weights 400;700 failed, retrying with 400 only");
                App.Logger.WriteException(LOG_IDENT, ex);

                try
                {
                    css = await FetchCssAsync(familyName, "400");
                }
                catch (Exception retryEx)
                {
                    App.Logger.WriteException(LOG_IDENT, retryEx);

                    throw new InvalidOperationException("Could not get the font information from Google Fonts. Check your internet connection and the family name.", retryEx);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteException(LOG_IDENT, ex);

                throw new InvalidOperationException("Could not get the font information from Google Fonts. Check your internet connection and the family name.", ex);
            }

            var faces = ParseCss(css);

            if (faces.Count == 0)
                throw new InvalidOperationException($"Google Fonts returned no downloadable fonts for '{familyName}'. Check the family name.");

            string canonicalName = faces[0].Family;

            // one file per weight; if the css splits a weight into subsets,
            // prefer the latin one (it covers basic latin and digits)
            var chosenFaces = faces
                .Where(x => String.Equals(x.Family, canonicalName, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.Weight)
                .Select(g => g.FirstOrDefault(x => x.Subset == "latin") ?? g.First())
                .ToList();

            string folderName = SanitizeFileName(canonicalName);
            string familyDirectory = Path.Combine(FontsDirectory, folderName);

            var family = new GoogleFontFamily
            {
                Name = canonicalName,
                Folder = folderName
            };

            var writtenFilePaths = new List<string>();

            try
            {
                // download and validate every file before writing any of
                // them: the files land in the family's existing folder, so
                // writing as we go would leave a re-download that failed
                // halfway (network error, one bad file) with the working
                // family that was there before destroyed behind it
                var downloadedData = new List<byte[]>();

                foreach (var face in chosenFaces)
                {
                    byte[] data = await DownloadFontFileAsync(face.Url, familyName, face.Weight);

                    // never save something that isn't actually a font file
                    // (e.g. a woff file under a .ttf name): the custom font
                    // mod would consume it silently and nothing would change
                    if (!IsFontFile(data))
                        throw new InvalidOperationException($"Google Fonts returned a file for '{familyName}' (weight {face.Weight}) that is not a TrueType/OpenType font.");

                    downloadedData.Add(data);
                }

                Directory.CreateDirectory(familyDirectory);

                // stage under temp names first, then rename into place:
                // writing straight over the existing files meant a
                // failure partway through a re-download (disk full on
                // the second weight) left the previously working family
                // truncated or deleted by the cleanup below
                var stagedPaths = new List<(string TempPath, string FilePath)>();

                try
                {
                    for (int i = 0; i < chosenFaces.Count; i++)
                    {
                        var face = chosenFaces[i];
                        string fileName = $"{folderName}-{face.Weight}.ttf";
                        string filePath = Path.Combine(familyDirectory, fileName);
                        string tempPath = filePath + $".{Guid.NewGuid():N}.tmp";

                        await File.WriteAllBytesAsync(tempPath, downloadedData[i]);

                        stagedPaths.Add((tempPath, filePath));
                        writtenFilePaths.Add(tempPath);

                        family.Files.Add(new GoogleFontFile
                        {
                            Weight = face.Weight,
                            FileName = fileName
                        });
                    }

                    foreach (var (tempPath, filePath) in stagedPaths)
                        File.Move(tempPath, filePath, true);
                }
                catch
                {
                    foreach (var (tempPath, _) in stagedPaths)
                    {
                        try { File.Delete(tempPath); } catch { }
                    }

                    throw;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteException(LOG_IDENT, ex);

                // leave no staged temp output of this failed download
                // behind (files already renamed into place are complete
                // and stay; the index is only updated on full success)
                foreach (string writtenFilePath in writtenFilePaths)
                {
                    try
                    {
                        File.Delete(writtenFilePath);
                    }
                    catch
                    {
                        // best effort only; the failure itself is reported below
                    }
                }

                if (ex is FontFileTooLargeException)
                    throw new InvalidOperationException(ex.Message, ex);

                throw new InvalidOperationException("Failed to download the font files from Google Fonts. Check your internet connection.", ex);
            }

            lock (_indexLock)
            {
                EnsureIndexLoaded();

                var index = _index ??= new GoogleFontsIndex();

                index.Families.RemoveAll(x => String.Equals(x.Name, family.Name, StringComparison.OrdinalIgnoreCase));
                index.Families.Add(family);

                if (!SaveIndex())
                {
                    // the files are on disk but unrecorded: reporting
                    // success would leave a family that vanishes on the
                    // next restart with no explanation
                    throw new InvalidOperationException($"The font '{family.Name}' was downloaded but could not be recorded in the index, so it will not be available after restarting Tide.");
                }
            }

            App.Logger.WriteLine(LOG_IDENT, $"Downloaded '{family.Name}' ({family.Files.Count} file(s)) to {familyDirectory}");

            return family;
        }

        private static async Task<string> FetchCssAsync(string familyName, string weights)
        {
            string url = $"https://fonts.googleapis.com/css2?family={Uri.EscapeDataString(familyName)}:wght@{weights}&display=swap";

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", CssUserAgent);

            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

            response.EnsureSuccessStatusCode();

            // capped read: the css for two weights is a few KB, and an
            // unbounded ReadAsStringAsync would trust the response
            // size completely
            const long maxCssBytes = 1024 * 1024;

            if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxCssBytes)
                throw new InvalidDataException("Google Fonts returned an unexpectedly large response.");

            await using var stream = await response.Content.ReadAsStreamAsync();
            using var buffer = new MemoryStream();
            var chunk = new byte[16384];
            int read;

            while ((read = await stream.ReadAsync(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > maxCssBytes)
                    throw new InvalidDataException("Google Fonts returned an unexpectedly large response.");

                buffer.Write(chunk, 0, read);
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }

        /// <summary>
        /// Download one font file with a streamed read that enforces the
        /// per-file size cap, instead of an unbounded read into memory.
        /// Exceeding the cap aborts the whole family's download.
        /// </summary>
        private static async Task<byte[]> DownloadFontFileAsync(string url, string familyName, int weight)
        {
            using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);

            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength is long contentLength && contentLength > MaxFontFileBytes)
                throw new FontFileTooLargeException($"The font file for '{familyName}' (weight {weight}) is larger than the {MaxFontFileBytes / (1024 * 1024)} MB limit and was not downloaded.");

            using var source = await response.Content.ReadAsStreamAsync();
            using var buffer = new MemoryStream();

            byte[] chunk = new byte[81920];
            int read;

            while ((read = await source.ReadAsync(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > MaxFontFileBytes)
                    throw new FontFileTooLargeException($"The font file for '{familyName}' (weight {weight}) is larger than the {MaxFontFileBytes / (1024 * 1024)} MB limit and was not downloaded.");

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }

        /// <summary>
        /// Check the magic bytes of a downloaded file against the font
        /// formats the custom font mod can consume (TTF, OTF, and the
        /// older TrueType variants). Same idea as the header check the
        /// file-dialog custom font picker does.
        /// </summary>
        private static bool IsFontFile(byte[] data)
        {
            if (data.Length < 4)
                return false;

            // 0x00010000 (ttf), 'OTTO' (otf), 'true' / 'typ1' (older truetype)
            return (data[0] == 0x00 && data[1] == 0x01 && data[2] == 0x00 && data[3] == 0x00)
                || (data[0] == (byte)'O' && data[1] == (byte)'T' && data[2] == (byte)'T' && data[3] == (byte)'O')
                || (data[0] == (byte)'t' && data[1] == (byte)'r' && data[2] == (byte)'u' && data[3] == (byte)'e')
                || (data[0] == (byte)'t' && data[1] == (byte)'y' && data[2] == (byte)'p' && data[3] == (byte)'1');
        }

        private record FontFaceInfo(string Family, int Weight, string? Subset, string Url);

        private static List<FontFaceInfo> ParseCss(string css)
        {
            var faces = new List<FontFaceInfo>();

            var blockRegex = new Regex(@"(?:/\*\s*(?<subset>[a-z0-9-]+)\s*\*/\s*)?@font-face\s*\{(?<body>[^}]*)\}", RegexOptions.IgnoreCase);

            foreach (Match block in blockRegex.Matches(css))
            {
                string body = block.Groups["body"].Value;

                var familyMatch = Regex.Match(body, @"font-family:\s*'([^']+)'");
                var weightMatch = Regex.Match(body, @"font-weight:\s*(\d+)");
                var urlMatch = Regex.Match(body, @"url\((https://[^)]+)\)\s*format\('truetype'\)");

                if (!familyMatch.Success || !weightMatch.Success || !urlMatch.Success)
                    continue;

                // the css is remote input: an absurd weight must not
                // throw out of the parser, and font files must only ever
                // be downloaded from Google's own font hosts, never from
                // whatever host a tampered/compromised css response names
                if (!Int32.TryParse(weightMatch.Groups[1].Value, out int weight) || weight <= 0 || weight > 1000)
                    continue;

                string url = urlMatch.Groups[1].Value;

                if (!Uri.TryCreate(url, UriKind.Absolute, out var fontUri)
                    || fontUri.Scheme != Uri.UriSchemeHttps
                    || !(fontUri.Host.Equals("fonts.gstatic.com", StringComparison.OrdinalIgnoreCase)
                        || fontUri.Host.Equals("fonts.googleapis.com", StringComparison.OrdinalIgnoreCase)))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Ignoring font face with unexpected download host '{fontUri?.Host}'");
                    continue;
                }

                faces.Add(new FontFaceInfo(
                    familyMatch.Groups[1].Value,
                    weight,
                    block.Groups["subset"].Success ? block.Groups["subset"].Value : null,
                    url
                ));
            }

            return faces;
        }

        private static string SanitizeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '-');

            // separators are invalid file name characters on Windows, but
            // neutralize them explicitly so this stays safe anywhere
            name = name.Replace('/', '-').Replace('\\', '-');

            name = name.Trim();

            // neutralize leading dots so the result can never be "." or
            // ".." (or a hidden traversal segment) 
            name = name.TrimStart('.').Trim();

            if (String.IsNullOrEmpty(name) || name == "." || name.Contains(".."))
                name = "font-family";

            return name;
        }

        /// <summary>
        /// Drop index entries whose folder or file names are not plain
        /// single names, so a tampered index cannot point font reads or
        /// writes outside the Fonts folder. Returns how many were dropped.
        /// </summary>
        private static int RejectUnsafeEntries(GoogleFontsIndex index)
        {
            int rejected = index.Families.RemoveAll(x => !IsFamilySafe(x));

            if (rejected > 0)
                App.Logger.WriteLine(LOG_IDENT, $"Rejected {rejected} Google Fonts index entr{(rejected == 1 ? "y" : "ies")} with unsafe path names");

            return rejected;
        }

        /// <summary>
        /// Fold families that only exist in memory (added by a download
        /// whose index save has not happened yet) into a freshly loaded
        /// index, so a reload triggered from SaveIndex cannot clobber
        /// the just-added family. In-memory entries win by name.
        /// </summary>
        private static GoogleFontsIndex MergeInMemoryFamilies(GoogleFontsIndex loaded)
        {
            if (_index is null)
                return loaded;

            foreach (var family in _index.Families)
            {
                loaded.Families.RemoveAll(x => String.Equals(x.Name, family.Name, StringComparison.OrdinalIgnoreCase));
                loaded.Families.Add(family);
            }

            return loaded;
        }

        private static bool EnsureIndexLoaded()
        {
            if (_indexLoaded)
                return true;

            if (!Paths.Initialized)
            {
                // Paths.Fonts is not known yet, so nothing can be said
                // about the index on disk. Caching an empty index as
                // authoritative here (as this used to) meant the first
                // save after startup overwrote the real index and
                // dropped every previously downloaded family.
                _index ??= new GoogleFontsIndex();
                return false;
            }

            if (!File.Exists(IndexFilePath))
            {
                // confirmed: there is no index on disk yet, so an empty
                // index is authoritative (plus any in-memory additions)
                _index = MergeInMemoryFamilies(new GoogleFontsIndex());
                _indexLoaded = true;

                return true;
            }

            string contents;

            try
            {
                contents = File.ReadAllText(IndexFilePath);
            }
            catch (Exception ex)
            {
                // an IO failure (locked file etc.) says nothing about the
                // index's contents: keep a temporary empty index for this
                // call, but do not cache it as authoritative, and never
                // let a later save overwrite the real file from it
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the Google Fonts index");
                App.Logger.WriteException(LOG_IDENT, ex);

                _index ??= new GoogleFontsIndex();

                return false;
            }

            try
            {
                var index = JsonSerializer.Deserialize<GoogleFontsIndex>(contents);

                if (index is null)
                    throw new JsonException("The Google Fonts index deserialized to null.");

                // a hand-edited index can carry explicit nulls where
                // the model promises lists; normalize instead of
                // letting every later access throw
                index.Families ??= new List<GoogleFontFamily>();
                index.Families.RemoveAll(x => x is null);

                foreach (var family in index.Families)
                {
                    family.Files ??= new List<GoogleFontFile>();
                    family.Files.RemoveAll(x => x is null);
                }

                RejectUnsafeEntries(index);

                _index = MergeInMemoryFamilies(index);
                _indexLoaded = true;

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to parse the Google Fonts index; preserving it as a backup and starting from an empty index");
                App.Logger.WriteException(LOG_IDENT, ex);

                // preserve the corrupt file instead of overwriting it, so
                // nothing is silently lost; with it moved aside, the
                // empty index is the confirmed on-disk state
                try
                {
                    File.Move(IndexFilePath, IndexFilePath + ".bak", true);
                }
                catch (Exception backupEx)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to back up the corrupt Google Fonts index; saves are suspended until it can be read");
                    App.Logger.WriteException(LOG_IDENT, backupEx);

                    _index ??= new GoogleFontsIndex();

                    return false;
                }

                _index = MergeInMemoryFamilies(RecoverIndexFromDisk());
                _indexLoaded = true;

                return true;
            }
        }

        /// <summary>
        /// Rebuild an index from the family folders still present on
        /// disk (used after a corrupt index had to be backed up, so
        /// previously downloaded families do not silently disappear).
        /// Downloaded files follow the "{folder}-{weight}.ttf" naming
        /// the downloader itself writes, so the reconstruction only
        /// trusts names in exactly that shape.
        /// </summary>
        private static GoogleFontsIndex RecoverIndexFromDisk()
        {
            var recovered = new GoogleFontsIndex();

            try
            {
                if (!Directory.Exists(FontsDirectory))
                    return recovered;

                foreach (string directory in Directory.GetDirectories(FontsDirectory))
                {
                    string folderName = Path.GetFileName(directory);

                    if (!IsSafePathName(folderName))
                        continue;

                    var family = new GoogleFontFamily
                    {
                        Name = folderName,
                        Folder = folderName
                    };

                    foreach (string filePath in Directory.GetFiles(directory, "*.ttf"))
                    {
                        string fileName = Path.GetFileName(filePath);
                        string prefix = folderName + "-";

                        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                            || !Int32.TryParse(fileName.Substring(prefix.Length, fileName.Length - prefix.Length - ".ttf".Length), out int weight)
                            || weight <= 0 || weight > 1000)
                            continue;

                        family.Files.Add(new GoogleFontFile
                        {
                            Weight = weight,
                            FileName = fileName
                        });
                    }

                    if (family.Files.Count > 0)
                        recovered.Families.Add(family);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to rebuild the Google Fonts index from disk");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            if (recovered.Families.Count > 0)
                App.Logger.WriteLine(LOG_IDENT, $"Recovered {recovered.Families.Count} downloaded Google Fonts famil{(recovered.Families.Count == 1 ? "y" : "ies")} from disk");

            return recovered;
        }

        private static bool SaveIndex()
        {
            // if the on-disk index was never loaded successfully, retry
            // the load first; saving from a placeholder empty index would
            // silently drop every previously downloaded family
            if (!_indexLoaded && !EnsureIndexLoaded())
            {
                App.Logger.WriteLine(LOG_IDENT, "Not saving the Google Fonts index because the existing index could not be loaded");

                return false;
            }

            if (_index is null)
                return false;

            RejectUnsafeEntries(_index);

            try
            {
                Directory.CreateDirectory(FontsDirectory);

                string contents = JsonSerializer.Serialize(_index, new JsonSerializerOptions { WriteIndented = true });

                // write via a temp file + replace, like JsonManager, so a
                // crash mid-save cannot corrupt the index
                string tempIndexPath = IndexFilePath + ".tmp";

                File.WriteAllText(tempIndexPath, contents);

                if (File.Exists(IndexFilePath))
                    File.Replace(tempIndexPath, IndexFilePath, null);
                else
                    File.Move(tempIndexPath, IndexFilePath);

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to save the Google Fonts index");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }
    }
}
