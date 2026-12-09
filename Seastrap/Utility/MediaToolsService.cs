using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Seastrap.Utility
{
    /// <summary>Auto-tag for one media file: the game being played when it
    /// was saved (matched against Tide's own activity history) and its
    /// date. Stored in a sidecar JSON under Paths.Base, never written
    /// into the original file; converted copies additionally carry the
    /// tag as embedded Title/Keywords metadata.</summary>
    public sealed class MediaTag
    {
        public string GameName { get; set; } = string.Empty;
        public long PlaceId { get; set; }
        public string Date { get; set; } = string.Empty;
    }

    internal static class MediaToolsService
    {
        private const string LOG_IDENT = "MediaToolsService";
        private const int MaxTags = 2000;
        private const int MaxNameResolutionsPerPass = 20;
        private const int MaxConvertWidth = 1920;

        // a screenshot is a few MB and a few megapixels; anything
        // far beyond that is not a Roblox capture and decoding it
        // whole would be a memory-exhaustion vector
        private const long MaxImageFileBytes = 64L * 1024 * 1024;
        private const int MaxImageDimension = 16384;
        private const long MaxImagePixels = 64L * 1024 * 1024;
        private const long MaxTagFileBytes = 2L * 1024 * 1024;

        private static string TagFilePath => Path.Combine(Paths.Base, "media-tags.json");
        private static readonly object TagLock = new();

        private static Dictionary<string, MediaTag> LoadTags()
        {
            try
            {
                if (!Paths.Initialized || !File.Exists(TagFilePath)
                    || new FileInfo(TagFilePath).Length > MaxTagFileBytes)
                    return new Dictionary<string, MediaTag>(StringComparer.OrdinalIgnoreCase);

                var tags = JsonSerializer.Deserialize<Dictionary<string, MediaTag>>(File.ReadAllText(TagFilePath));

                if (tags is null)
                    return new Dictionary<string, MediaTag>(StringComparer.OrdinalIgnoreCase);

                var clean = new Dictionary<string, MediaTag>(StringComparer.OrdinalIgnoreCase);

                foreach (var pair in tags)
                {
                    if (clean.Count >= MaxTags || pair.Value is null
                        || pair.Key.Length > 1024)
                        continue;

                    pair.Value.GameName = TruncateTagText(pair.Value.GameName, 200);
                    pair.Value.Date = TruncateTagText(pair.Value.Date, 32);
                    if (pair.Value.PlaceId < 0)
                        pair.Value.PlaceId = 0;
                    clean[pair.Key] = pair.Value;
                }

                return clean;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Media tag store could not be read; starting empty");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new Dictionary<string, MediaTag>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private static string TruncateTagText(string? value, int max)
        {
            string clean = new string((value ?? String.Empty)
                .Where(c => !Char.IsControl(c)).ToArray()).Trim();
            return clean.Length <= max ? clean : clean[..max];
        }

        private static void SaveTags(Dictionary<string, MediaTag> tags)
        {
            string? tempPath = null;
            try
            {
                if (!Paths.Initialized)
                    return;
                Directory.CreateDirectory(Paths.Base);
                tempPath = TagFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(tags));
                File.Move(tempPath, TagFilePath, overwrite: true);
                tempPath = null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Media tag store could not be saved");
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

        /// <summary>Tag every item with its date and, when a recorded play
        /// session overlaps the file's save time, that session's game.
        /// Files with no overlapping session honestly get no game tag.</summary>
        public static Dictionary<string, MediaTag> TagItems(IReadOnlyList<MediaItem> items)
        {
            lock (TagLock)
            {
                var tags = LoadTags();
                var sessions = ActivityHistoryManager.GetEntries();

                foreach (var item in items)
                {
                    tags.TryGetValue(item.FullPath, out var existing);
                    var session = sessions.FirstOrDefault(s =>
                        item.LastWriteTime >= s.TimeJoined.AddMinutes(-5)
                        && item.LastWriteTime <= s.TimeLeft.AddMinutes(5));

                    long placeId = session?.PlaceId ?? 0;
                    tags[item.FullPath] = new MediaTag
                    {
                        PlaceId = placeId,
                        // keep a previously resolved name for the same place
                        GameName = existing is not null && existing.PlaceId == placeId ? existing.GameName : string.Empty,
                        Date = item.LastWriteTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    };
                }

                if (tags.Count > MaxTags)
                {
                    var keep = new HashSet<string>(items.Select(x => x.FullPath), StringComparer.OrdinalIgnoreCase);
                    foreach (string key in tags.Keys.Where(k => !keep.Contains(k)).Take(tags.Count - MaxTags).ToList())
                        tags.Remove(key);
                }

                SaveTags(tags);
                return tags;
            }
        }

        /// <summary>Resolve missing game names for tags (bounded per pass,
        /// sequential so a big gallery does not burst the API).</summary>
        public static async Task ResolveGameNamesAsync(Dictionary<string, MediaTag> tags, CancellationToken cancellationToken = default)
        {
            var placeIds = tags.Values
                .Where(t => t.PlaceId > 0 && String.IsNullOrEmpty(t.GameName))
                .Select(t => t.PlaceId).Distinct().Take(MaxNameResolutionsPerPass).ToList();

            foreach (long placeId in placeIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    var info = await RobloxPlaceInfo.ResolveAsync(placeId, timeout.Token);
                    if (!String.IsNullOrEmpty(info.Name))
                    {
                        foreach (var tag in tags.Values.Where(t => t.PlaceId == placeId))
                            tag.GameName = TruncateTagText(info.Name, 200);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to resolve game name for place {placeId}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            if (placeIds.Count > 0)
            {
                lock (TagLock)
                {
                    var stored = LoadTags();
                    foreach (var pair in tags)
                        stored[pair.Key] = pair.Value;
                    SaveTags(stored);
                }
            }
        }

        public enum ConvertFormat { Jpeg, Png }

        /// <summary>Bulk-convert images to NEW files in
        /// <paramref name="outputDirectory"/> (originals untouched).
        /// JPEG copies are quality-80 and downscaled to at most 1920px
        /// wide, which is the compression; PNG copies keep full size.</summary>
        public static async Task<(int Converted, int Failed)> ConvertImagesAsync(
            IReadOnlyList<MediaItem> items, IReadOnlyDictionary<string, MediaTag> tags,
            ConvertFormat format, string outputDirectory)
        {
            return await Task.Run(() =>
            {
                int converted = 0, failed = 0;
                Directory.CreateDirectory(outputDirectory);
                var roots = MediaGalleryService.DiscoverRoots();

                foreach (var item in items.Where(x => x.Kind == MediaKind.Image))
                {
                    try
                    {
                        if (!MediaGalleryService.IsUnderRoots(item.FullPath, roots))
                            throw new InvalidOperationException("Source is no longer under a Roblox media folder.");

                        BitmapSource source = DecodeFull(item.FullPath);
                        if (format == ConvertFormat.Jpeg && source.PixelWidth > MaxConvertWidth)
                        {
                            double scale = (double)MaxConvertWidth / source.PixelWidth;
                            source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
                        }
                        if (format == ConvertFormat.Jpeg)
                            source = CompositeOnWhite(source);

                        string extension = format == ConvertFormat.Jpeg ? ".jpg" : ".png";
                        string outputPath = UniquePath(outputDirectory,
                            SafeBaseName(item.FileName) + "_converted", extension);

                        tags.TryGetValue(item.FullPath, out var tag);
                        WriteEncoded(source, format, outputPath, tag);
                        converted++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        App.Logger.WriteLine(LOG_IDENT, $"Failed to convert '{item.FileName}'");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }

                return (converted, failed);
            });
        }

        private static BitmapSource DecodeFull(string path)
        {
            if (new FileInfo(path).Length > MaxImageFileBytes)
                throw new InvalidOperationException("Image file is too large to convert.");

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            memory.Position = 0;

            // read the dimensions from the header before decoding
            // any pixels, so a decompression-bomb image is refused
            // instead of allocated
            var decoder = BitmapDecoder.Create(memory,
                BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);

            if (decoder.Frames.Count == 0)
                throw new InvalidOperationException("Image has no frames.");

            var frame = decoder.Frames[0];

            if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0
                || frame.PixelWidth > MaxImageDimension
                || frame.PixelHeight > MaxImageDimension
                || (long)frame.PixelWidth * frame.PixelHeight > MaxImagePixels)
                throw new InvalidOperationException("Image dimensions are too large to convert.");

            memory.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = memory;
            image.EndInit();
            image.Freeze();
            return image;
        }

        private static BitmapSource CompositeOnWhite(BitmapSource source)
        {
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle(Brushes.White, null,
                    new Rect(0, 0, source.PixelWidth, source.PixelHeight));
                context.DrawImage(source, new Rect(0, 0, source.PixelWidth, source.PixelHeight));
            }
            var rendered = new RenderTargetBitmap(source.PixelWidth, source.PixelHeight,
                96, 96, PixelFormats.Pbgra32);
            rendered.Render(visual);
            rendered.Freeze();
            return rendered;
        }

        private static void WriteEncoded(BitmapSource source, ConvertFormat format, string outputPath, MediaTag? tag)
        {
            BitmapEncoder encoder = format == ConvertFormat.Jpeg
                ? new JpegBitmapEncoder { QualityLevel = 80 }
                : new PngBitmapEncoder();

            BitmapMetadata? metadata = null;
            if (tag is not null && (!String.IsNullOrEmpty(tag.GameName) || !String.IsNullOrEmpty(tag.Date)))
            {
                try
                {
                    metadata = new BitmapMetadata(format == ConvertFormat.Jpeg ? "jpg" : "png")
                    {
                        Title = TruncateTagText(
                            String.IsNullOrEmpty(tag.GameName) ? tag.Date : $"{tag.GameName} ({tag.Date})", 200),
                        Keywords = new System.Collections.ObjectModel.ReadOnlyCollection<string>(
                            new[] { TruncateTagText(tag.GameName, 200), TruncateTagText(tag.Date, 32) }
                                .Where(x => !String.IsNullOrEmpty(x)).ToList())
                    };
                }
                catch { metadata = null; }
            }

            encoder.Frames.Add(BitmapFrame.Create(source, null, metadata, null));
            string tempPath = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    encoder.Save(stream);
                File.Move(tempPath, outputPath);
            }
            catch
            {
                try { File.Delete(tempPath); } catch { }
                // metadata can make an encoder refuse an otherwise fine
                // image; one retry without it beats failing the file
                if (metadata is null)
                    throw;
                var plain = format == ConvertFormat.Jpeg
                    ? (BitmapEncoder)new JpegBitmapEncoder { QualityLevel = 80 }
                    : new PngBitmapEncoder();
                plain.Frames.Add(BitmapFrame.Create(source));
                using var stream = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                plain.Save(stream);
            }
        }

        /// <summary>File-name-only, length-capped base for a
        /// converted copy; the source name comes from a folder
        /// listing and must never contribute path segments.</summary>
        private static string SafeBaseName(string fileName)
        {
            string name = Path.GetFileNameWithoutExtension(Path.GetFileName(fileName ?? String.Empty));
            name = String.Join(" ", name.Split(Path.GetInvalidFileNameChars(),
                StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.', ' ');

            if (name.Length > 100)
                name = name[..100].TrimEnd('.', ' ');

            return String.IsNullOrWhiteSpace(name) ? "media" : name;
        }

        private static string UniquePath(string directory, string baseName, string extension)
        {
            string candidate = Path.Combine(directory, baseName + extension);
            for (int i = 2; File.Exists(candidate); i++)
                candidate = Path.Combine(directory, $"{baseName} ({i}){extension}");
            return candidate;
        }

        #region Video trimming (external ffmpeg only; never bundled)

        public static string? FindFfmpeg()
        {
            var candidates = new List<string>();
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!String.IsNullOrEmpty(pathEnv))
            {
                // only absolute, local PATH entries: a relative or
                // empty entry would resolve ffmpeg.exe against
                // whatever folder Tide happens to run from, and a
                // UNC entry would run a binary off the network
                candidates.AddRange(pathEnv.Split(Path.PathSeparator)
                    .Select(x => x.Trim().Trim('"'))
                    .Where(x => x.Length >= 3
                        && x[1] == ':'
                        && (x[2] == Path.DirectorySeparatorChar
                            || x[2] == Path.AltDirectorySeparatorChar))
                    .Select(x => Path.Combine(x, "ffmpeg.exe")));
            }

            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!String.IsNullOrEmpty(programFiles))
                candidates.Add(Path.Combine(programFiles, "ffmpeg", "bin", "ffmpeg.exe"));
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!String.IsNullOrEmpty(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "ffmpeg.exe"));
                candidates.Add(Path.Combine(localAppData, "Programs", "ffmpeg", "bin", "ffmpeg.exe"));
            }

            return candidates.FirstOrDefault(c =>
            {
                try { return File.Exists(c); } catch { return false; }
            });
        }

        /// <summary>Accepts seconds ("90", "1.5"), "m:ss" or "h:mm:ss".</summary>
        public static bool TryParseTime(string? text, out TimeSpan result)
        {
            result = TimeSpan.Zero;
            if (String.IsNullOrWhiteSpace(text))
                return false;
            text = text.Trim();

            if (!text.Contains(':'))
            {
                if (Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
                    && seconds >= 0 && seconds <= 24 * 3600)
                {
                    result = TimeSpan.FromSeconds(seconds);
                    return true;
                }
                return false;
            }

            string[] parts = text.Split(':');
            if (parts.Length is < 2 or > 3)
                return false;
            double total = 0;
            foreach (string part in parts)
            {
                if (!Double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                    || value < 0 || value >= 60 && total > 0)
                    return false;
                total = total * 60 + value;
            }
            if (total > 24 * 3600)
                return false;
            result = TimeSpan.FromSeconds(total);
            return true;
        }

        /// <summary>Stream-copy trim with the user's own ffmpeg into a new
        /// file next to the original. Returns the output path, or null
        /// with <paramref name="error"/> set. The original is untouched;
        /// a partial output from a failed run is removed.</summary>
        public static async Task<(string? OutputPath, string? Error)> TrimVideoAsync(
            MediaItem item, TimeSpan start, TimeSpan duration)
        {
            string? ffmpeg = FindFfmpeg();
            if (ffmpeg is null)
                return (null, null); // caller shows the install guidance

            if (start < TimeSpan.Zero || duration <= TimeSpan.Zero
                || start > TimeSpan.FromHours(24) || duration > TimeSpan.FromHours(24))
                return (null, "Invalid trim range.");

            if (!MediaGalleryService.IsUnderRoots(item.FullPath, MediaGalleryService.DiscoverRoots()))
                return (null, "Source is no longer under a Roblox media folder.");

            string extension = Path.GetExtension(item.FileName).ToLowerInvariant();

            if (extension is not (".mp4" or ".mov" or ".mkv" or ".webm" or ".avi" or ".wmv" or ".m4v"))
                return (null, "Unsupported video type for trimming.");

            string directory = Path.GetDirectoryName(item.FullPath) ?? string.Empty;
            string outputPath = UniquePath(directory,
                SafeBaseName(item.FileName) + "_trim",
                extension);

            var startInfo = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            foreach (string arg in new[]
            {
                "-hide_banner", "-loglevel", "error", "-nostdin", "-n",
                // a crafted "video" must not make ffmpeg open
                // network or other protocol inputs
                "-protocol_whitelist", "file",
                "-ss", start.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", item.FullPath,
                "-t", duration.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                "-c", "copy", "-avoid_negative_ts", "make_zero",
                outputPath
            })
                startInfo.ArgumentList.Add(arg);

            try
            {
                using var process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException("ffmpeg could not be started.");
                var stderrTask = ReadCappedAsync(process.StandardError, 8192);
                var stdoutTask = ReadCappedAsync(process.StandardOutput, 8192);
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));

                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    // cancelling the wait does not stop ffmpeg;
                    // kill the tree so it cannot keep writing the
                    // output (or anything else) after we report
                    // the timeout
                    try { process.Kill(entireProcessTree: true); }
                    catch (Exception killEx)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Could not stop ffmpeg after the trim timeout");
                        App.Logger.WriteException(LOG_IDENT, killEx);
                    }

                    throw;
                }

                string stderr = await stderrTask;
                _ = await stdoutTask;

                if (process.ExitCode != 0 || !File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
                {
                    try { File.Delete(outputPath); } catch { }
                    string detail = stderr.Trim();
                    return (null, detail.Length > 300 ? detail[..300] : detail);
                }

                return (outputPath, null);
            }
            catch (OperationCanceledException)
            {
                try { File.Delete(outputPath); } catch { }
                return (null, "ffmpeg timed out after 5 minutes.");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to trim '{item.FileName}'");
                App.Logger.WriteException(LOG_IDENT, ex);
                try { File.Delete(outputPath); } catch { }
                return (null, ex.Message);
            }
        }

        /// <summary>Drain a process stream keeping only the first
        /// <paramref name="maxChars"/> characters, so a chatty or
        /// hostile ffmpeg cannot exhaust memory with its output
        /// while still never blocking on a full pipe.</summary>
        private static async Task<string> ReadCappedAsync(StreamReader reader, int maxChars)
        {
            var builder = new StringBuilder();
            char[] buffer = new char[4096];
            int read;

            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                if (builder.Length < maxChars)
                    builder.Append(buffer, 0, Math.Min(read, maxChars - builder.Length));
            }

            return builder.ToString();
        }

        #endregion
    }
}
