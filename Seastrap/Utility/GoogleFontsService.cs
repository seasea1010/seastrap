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

        private static GoogleFontsIndex? _index;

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

                    return _index!.Families
                        .Where(x => Directory.Exists(GetFamilyDirectory(x)))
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

        public static string GetFamilyDirectory(GoogleFontFamily family) => Path.Combine(FontsDirectory, family.Folder);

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
            const string LOG_IDENT = "GoogleFontsService::DownloadFamilyAsync";

            familyName = familyName.Trim();

            if (String.IsNullOrEmpty(familyName))
                throw new ArgumentException("The family name is empty.");

            if (!Paths.Initialized)
                throw new InvalidOperationException("Tide has not finished starting up yet.");

            string css;

            try
            {
                string url = $"https://fonts.googleapis.com/css2?family={Uri.EscapeDataString(familyName)}:wght@400;700&display=swap";

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", CssUserAgent);

                using var response = await App.HttpClient.SendAsync(request);

                response.EnsureSuccessStatusCode();

                css = await response.Content.ReadAsStringAsync();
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

            try
            {
                Directory.CreateDirectory(familyDirectory);

                foreach (var face in chosenFaces)
                {
                    string fileName = $"{folderName}-{face.Weight}.ttf";
                    string filePath = Path.Combine(familyDirectory, fileName);

                    byte[] data = await App.HttpClient.GetByteArrayAsync(face.Url);

                    // never save something that isn't actually a font file
                    // (e.g. a woff file under a .ttf name): the custom font
                    // mod would consume it silently and nothing would change
                    if (!IsFontFile(data))
                        throw new InvalidOperationException($"Google Fonts returned a file for '{familyName}' (weight {face.Weight}) that is not a TrueType/OpenType font.");

                    await File.WriteAllBytesAsync(filePath, data);

                    family.Files.Add(new GoogleFontFile
                    {
                        Weight = face.Weight,
                        FileName = fileName
                    });
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteException(LOG_IDENT, ex);

                throw new InvalidOperationException("Failed to download the font files from Google Fonts. Check your internet connection.", ex);
            }

            lock (_indexLock)
            {
                EnsureIndexLoaded();

                _index!.Families.RemoveAll(x => String.Equals(x.Name, family.Name, StringComparison.OrdinalIgnoreCase));
                _index.Families.Add(family);

                SaveIndex();
            }

            App.Logger.WriteLine(LOG_IDENT, $"Downloaded '{family.Name}' ({family.Files.Count} file(s)) to {familyDirectory}");

            return family;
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

                faces.Add(new FontFaceInfo(
                    familyMatch.Groups[1].Value,
                    Int32.Parse(weightMatch.Groups[1].Value),
                    block.Groups["subset"].Success ? block.Groups["subset"].Value : null,
                    urlMatch.Groups[1].Value
                ));
            }

            return faces;
        }

        private static string SanitizeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '-');

            return name.Trim();
        }

        private static void EnsureIndexLoaded()
        {
            if (_index is not null)
                return;

            _index = new GoogleFontsIndex();

            if (!Paths.Initialized || !File.Exists(IndexFilePath))
                return;

            try
            {
                var index = JsonSerializer.Deserialize<GoogleFontsIndex>(File.ReadAllText(IndexFilePath));

                if (index is not null)
                    _index = index;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to load the Google Fonts index");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static void SaveIndex()
        {
            try
            {
                Directory.CreateDirectory(FontsDirectory);

                string contents = JsonSerializer.Serialize(_index, new JsonSerializerOptions { WriteIndented = true });

                File.WriteAllText(IndexFilePath, contents);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to save the Google Fonts index");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }
    }
}
