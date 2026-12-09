using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Seastrap.Utility
{
    /// <summary>
    /// Downloads and caches Roblox thumbnail images (avatars, group and
    /// badge icons, asset and game icons).
    ///
    /// Images are kept in a small in-memory cache for the session and on
    /// disk under the Tide data folder for a few hours, so reopening a
    /// settings page does not refetch every picture. Only HTTPS URLs on
    /// Roblox's image CDN are downloaded, responses are size-capped and
    /// magic-checked, and every failure simply yields null so the UI can
    /// keep showing its placeholder.
    /// </summary>
    internal static class RobloxRemoteImageCache
    {
        private const string LOG_IDENT = "RobloxRemoteImageCache";

        private static readonly TimeSpan DiskCacheLifetime = TimeSpan.FromHours(6);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
        private const int MaxImageBytes = 5 * 1024 * 1024;

        private static readonly ConcurrentDictionary<string, Lazy<Task<ImageSource?>>> MemoryCache = new();
        private static readonly SemaphoreSlim DownloadGate = new(6, 6);

        // a profile page can pull hundreds of icons; without a cap
        // every decoded bitmap stayed in memory for the whole session
        private const int MaxMemoryCacheEntries = 400;

        // thumbnail URL lookups are coalesced into batch requests: a
        // profile page can ask for hundreds of badge/group icons at
        // once, and one API call per picture would be slow and rude
        private sealed class PendingThumbnail
        {
            public long TargetId { get; set; }
            public TaskCompletionSource<string?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static readonly object ThumbnailQueueLock = new();
        private static readonly Dictionary<string, List<PendingThumbnail>> ThumbnailQueues = new();
        private static readonly HashSet<string> ThumbnailFlushScheduled = new();

        private static string CacheDirectory => Path.Combine(Paths.Base, "ImageCache");

        /// <summary>
        /// A user's full-body 3D avatar render, falling back to the
        /// headshot when the full render is unavailable.
        /// </summary>
        public static Task<ImageSource?> GetAvatarImageAsync(long userId, int size = 150, bool forceRefresh = false)
            => GetThumbnailImageAsync("Avatar", userId, size, forceRefresh, fallbackType: "AvatarHeadShot");

        public static Task<ImageSource?> GetHeadshotImageAsync(long userId, int size = 180, bool forceRefresh = false)
            => GetThumbnailImageAsync("AvatarHeadShot", userId, size, forceRefresh);

        /// <summary>
        /// One Roblox thumbnail by type ("Avatar", "AvatarHeadShot",
        /// "GroupIcon", "BadgeIcon", "Asset", "GameIcon", "Outfit", ...).
        /// </summary>
        public static Task<ImageSource?> GetThumbnailImageAsync(
            string type,
            long targetId,
            int size = 150,
            bool forceRefresh = false,
            string? fallbackType = null)
        {
            if (targetId <= 0 || String.IsNullOrWhiteSpace(type))
                return Task.FromResult<ImageSource?>(null);

            // an absurd decode size from a caller must not turn into
            // an absurd bitmap allocation
            size = Math.Clamp(size, 16, 1024);

            string key = $"{type}:{targetId}:{size}";

            if (forceRefresh)
                MemoryCache.TryRemove(key, out _);

            var lazy = MemoryCache.GetOrAdd(key, _ => new Lazy<Task<ImageSource?>>(
                () => LoadThumbnailImageAsync(type, targetId, size, forceRefresh, fallbackType)));

            return AwaitAndEvictOnFailureAsync(key, lazy);
        }

        /// <summary>
        /// An image from a URL handed out by a Roblox API (for example the
        /// official-badge imageUrl). Cached the same way as thumbnails.
        /// </summary>
        public static Task<ImageSource?> GetImageFromUrlAsync(string? url, int decodeWidth = 150, bool forceRefresh = false)
        {
            if (String.IsNullOrWhiteSpace(url))
                return Task.FromResult<ImageSource?>(null);

            decodeWidth = Math.Clamp(decodeWidth, 16, 1024);

            string key = $"url:{HashText(url)}:{decodeWidth}";

            if (forceRefresh)
                MemoryCache.TryRemove(key, out _);

            var lazy = MemoryCache.GetOrAdd(key, _ => new Lazy<Task<ImageSource?>>(
                () => LoadImageFromUrlAsync(key, url, decodeWidth, forceRefresh)));

            return AwaitAndEvictOnFailureAsync(key, lazy);
        }

        private static async Task<ImageSource?> AwaitAndEvictOnFailureAsync(string key, Lazy<Task<ImageSource?>> lazy)
        {
            try
            {
                ImageSource? image = await lazy.Value;

                // do not pin a failure for the whole session: the next
                // page open or refresh should be able to retry
                if (image is null)
                    MemoryCache.TryRemove(new KeyValuePair<string, Lazy<Task<ImageSource?>>>(key, lazy));
                else if (MemoryCache.Count > MaxMemoryCacheEntries)
                {
                    // evict arbitrary completed entries (the disk cache
                    // still has them); in-flight loads are left alone
                    foreach (var pair in MemoryCache)
                    {
                        if (MemoryCache.Count <= MaxMemoryCacheEntries)
                            break;

                        if (pair.Key != key && pair.Value.IsValueCreated && pair.Value.Value.IsCompleted)
                            MemoryCache.TryRemove(pair);
                    }
                }

                return image;
            }
            catch (Exception ex)
            {
                MemoryCache.TryRemove(new KeyValuePair<string, Lazy<Task<ImageSource?>>>(key, lazy));
                App.Logger.WriteLine(LOG_IDENT, "Failed to load a cached Roblox image");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static async Task<ImageSource?> LoadThumbnailImageAsync(
            string type,
            long targetId,
            int size,
            bool forceRefresh,
            string? fallbackType)
        {
            string key = $"{type}:{targetId}:{size}";

            if (!forceRefresh)
            {
                // disk read + decode off the caller's (UI) thread
                ImageSource? cached = await Task.Run(() => TryLoadFromDisk(key, size));

                if (cached is not null)
                    return cached;
            }

            string? url = await ResolveThumbnailUrlAsync(type, targetId, size);

            if (url is null && fallbackType is not null)
                url = await ResolveThumbnailUrlAsync(fallbackType, targetId, size);

            if (url is null)
                return null;

            byte[]? bytes = await DownloadImageBytesAsync(url);

            if (bytes is null)
                return null;

            ImageSource? image = DecodeImage(bytes, size);

            if (image is not null)
                SaveToDisk(key, bytes);

            return image;
        }

        private static async Task<ImageSource?> LoadImageFromUrlAsync(string key, string url, int decodeWidth, bool forceRefresh)
        {
            if (!forceRefresh)
            {
                ImageSource? cached = await Task.Run(() => TryLoadFromDisk(key, decodeWidth));

                if (cached is not null)
                    return cached;
            }

            byte[]? bytes = await DownloadImageBytesAsync(url);

            if (bytes is null)
                return null;

            ImageSource? image = DecodeImage(bytes, decodeWidth);

            if (image is not null)
                SaveToDisk(key, bytes);

            return image;
        }

        /// <summary>
        /// Resolve one thumbnail URL through the batch endpoint. Calls
        /// made at roughly the same time for the same type/size are
        /// coalesced into shared batch requests. A render that is still
        /// "Pending" is polled a few times before giving up (the caller
        /// then falls back or shows a placeholder).
        /// </summary>
        private static Task<string?> ResolveThumbnailUrlAsync(string type, long targetId, int size)
        {
            string queueKey = $"{type}:{size}";
            PendingThumbnail pending;
            bool shouldSchedule;

            lock (ThumbnailQueueLock)
            {
                if (!ThumbnailQueues.TryGetValue(queueKey, out var queue))
                {
                    queue = new List<PendingThumbnail>();
                    ThumbnailQueues[queueKey] = queue;
                }

                var existing = queue.FirstOrDefault(x => x.TargetId == targetId);

                if (existing is not null)
                    return existing.Completion.Task;

                pending = new PendingThumbnail { TargetId = targetId };
                queue.Add(pending);
                shouldSchedule = ThumbnailFlushScheduled.Add(queueKey);
            }

            if (shouldSchedule)
                _ = FlushThumbnailQueueAfterDelayAsync(queueKey, type, size);

            return pending.Completion.Task;
        }

        private static async Task FlushThumbnailQueueAfterDelayAsync(string queueKey, string type, int size)
        {
            List<PendingThumbnail>? currentBatch = null;

            try
            {
                // give a page full of picture cards a moment to enqueue
                await Task.Delay(75);

                while (true)
                {
                    List<PendingThumbnail> batch;

                    lock (ThumbnailQueueLock)
                    {
                        if (!ThumbnailQueues.TryGetValue(queueKey, out var queue) || queue.Count == 0)
                        {
                            ThumbnailQueues.Remove(queueKey);
                            ThumbnailFlushScheduled.Remove(queueKey);
                            return;
                        }

                        batch = queue.Take(100).ToList();
                        queue.RemoveRange(0, batch.Count);
                    }

                    currentBatch = batch;
                    await ResolveThumbnailBatchAsync(type, size, batch);
                    currentBatch = null;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Thumbnail queue flush failed for {type}");
                App.Logger.WriteException(LOG_IDENT, ex);

                // the batch already taken out of the queue must be
                // completed too, or its callers wait forever
                if (currentBatch is not null)
                {
                    foreach (var pending in currentBatch)
                        pending.Completion.TrySetResult(null);
                }

                lock (ThumbnailQueueLock)
                {
                    if (ThumbnailQueues.TryGetValue(queueKey, out var queue))
                    {
                        foreach (var pending in queue)
                            pending.Completion.TrySetResult(null);

                        ThumbnailQueues.Remove(queueKey);
                    }

                    ThumbnailFlushScheduled.Remove(queueKey);
                }
            }
        }

        private static async Task ResolveThumbnailBatchAsync(string type, int size, List<PendingThumbnail> batch)
        {
            var remaining = new List<PendingThumbnail>(batch);

            for (int attempt = 0; attempt < 3 && remaining.Count > 0; attempt++)
            {
                var requests = remaining.Select((pending, index) => new ThumbnailRequest
                {
                    RequestId = index.ToString(CultureInfo.InvariantCulture),
                    TargetId = (ulong)pending.TargetId,
                    Type = type,
                    Size = $"{size}x{size}",
                    Format = "Png",
                    IsCircular = false
                }).ToList();

                ThumbnailResponse[] items;

                try
                {
                    using var timeout = new CancellationTokenSource(RequestTimeout);
                    using var content = new StringContent(JsonSerializer.Serialize(requests), Encoding.UTF8, "application/json");

                    var response = await App.HttpClient.PostFromJsonWithRetriesAsync<ThumbnailBatchResponse>(
                        "https://thumbnails.roblox.com/v1/batch",
                        content,
                        2,
                        timeout.Token);

                    items = response?.Data ?? Array.Empty<ThumbnailResponse>();
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to resolve {remaining.Count} {type} thumbnails");
                    App.Logger.WriteException(LOG_IDENT, ex);

                    foreach (var pending in remaining)
                        pending.Completion.TrySetResult(null);

                    return;
                }

                var stillPending = new List<PendingThumbnail>();
                var answered = new HashSet<PendingThumbnail>();

                foreach (var item in items)
                {
                    if (item is null
                        || !Int32.TryParse(item.RequestId, out int index) || index < 0 || index >= remaining.Count)
                        continue;

                    var pending = remaining[index];

                    // a duplicated id would otherwise queue the same
                    // pending twice for the next attempt
                    if (!answered.Add(pending))
                        continue;

                    if (item.State == "Completed" && !String.IsNullOrEmpty(item.ImageUrl))
                        pending.Completion.TrySetResult(item.ImageUrl);
                    else if (item.State == "Pending")
                        stillPending.Add(pending);
                    else
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Thumbnail {type} for {pending.TargetId} returned state {item.State}");
                        pending.Completion.TrySetResult(null);
                    }
                }

                // anything the response did not mention is treated like
                // a pending render and retried with the rest
                foreach (var pending in remaining)
                {
                    if (!answered.Contains(pending))
                        stillPending.Add(pending);
                }

                remaining = stillPending;

                if (remaining.Count > 0 && attempt < 2)
                    await Task.Delay(500 * (attempt + 1));
            }

            foreach (var pending in remaining)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Thumbnail {type} for {pending.TargetId} stayed pending");
                pending.Completion.TrySetResult(null);
            }
        }

        private static async Task<byte[]?> DownloadImageBytesAsync(string url)
        {
            if (!IsAllowedImageUrl(url))
            {
                App.Logger.WriteLine(LOG_IDENT, "Refusing to download a Roblox image from an unexpected host");
                return null;
            }

            // bounded wait: with hundreds of icons queued, an
            // unbounded gate wait outlived the page that asked
            if (!await DownloadGate.WaitAsync(TimeSpan.FromSeconds(30)))
            {
                App.Logger.WriteLine(LOG_IDENT, "Roblox image download queue was full; skipping");
                return null;
            }

            try
            {
                using var timeout = new CancellationTokenSource(RequestTimeout);
                using var response = await App.HttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

                if (!response.IsSuccessStatusCode)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Roblox image download failed with HTTP {(int)response.StatusCode}");
                    return null;
                }

                // redirects must not smuggle the download off the CDN
                string? finalUrl = response.RequestMessage?.RequestUri?.ToString();

                if (finalUrl is not null && !IsAllowedImageUrl(finalUrl))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Roblox image download redirected to an unexpected host");
                    return null;
                }

                if (response.Content.Headers.ContentLength is long length && length > MaxImageBytes)
                    return null;

                using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var memory = new MemoryStream();
                byte[] buffer = new byte[81920];
                int read;

                while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    if (memory.Length + read > MaxImageBytes)
                        return null;

                    memory.Write(buffer, 0, read);
                }

                byte[] bytes = memory.ToArray();

                return LooksLikeImage(bytes) ? bytes : null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to download a Roblox image");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
            finally
            {
                DownloadGate.Release();
            }
        }

        private static bool IsAllowedImageUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
                return false;

            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort
                || !String.IsNullOrEmpty(uri.UserInfo))
                return false;

            string host = uri.Host;

            return host.EndsWith(".rbxcdn.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("rbxcdn.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("roblox.com", StringComparison.OrdinalIgnoreCase);
        }

        private static bool LooksLikeImage(byte[] bytes)
        {
            // PNG
            if (bytes.Length >= 8
                && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                return true;

            // JPEG
            if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
                return true;

            // GIF
            if (bytes.Length >= 4 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F')
                return true;

            // WebP (RIFF....WEBP)
            if (bytes.Length >= 12
                && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
                && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
                return true;

            return false;
        }

        private static ImageSource? DecodeImage(byte[] bytes, int decodeWidth)
        {
            try
            {
                var image = new BitmapImage();

                using var stream = new MemoryStream(bytes);

                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;

                if (decodeWidth > 0)
                    image.DecodePixelWidth = decodeWidth;

                image.EndInit();
                image.Freeze();

                return image;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "A downloaded Roblox image could not be decoded");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static string DiskCachePath(string key)
            => Path.Combine(CacheDirectory, HashText(key) + ".img");

        private static ImageSource? TryLoadFromDisk(string key, int decodeWidth)
        {
            try
            {
                if (!Paths.Initialized)
                    return null;

                string path = DiskCachePath(key);

                if (!File.Exists(path))
                    return null;

                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > DiskCacheLifetime)
                {
                    // expired entries were never removed, so the cache
                    // folder grew without bound across sessions
                    try { File.Delete(path); } catch { }
                    return null;
                }

                byte[] bytes = File.ReadAllBytes(path);

                if (bytes.Length == 0 || bytes.Length > MaxImageBytes || !LooksLikeImage(bytes))
                {
                    try { File.Delete(path); } catch { }
                    return null;
                }

                ImageSource? decoded = DecodeImage(bytes, decodeWidth);

                if (decoded is null)
                {
                    try { File.Delete(path); } catch { }
                }

                return decoded;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "A cached Roblox image could not be read");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static void SaveToDisk(string key, byte[] bytes)
        {
            try
            {
                if (!Paths.Initialized)
                    return;

                Directory.CreateDirectory(CacheDirectory);

                string path = DiskCachePath(key);
                string tempPath = path + ".tmp-" + Guid.NewGuid().ToString("N");

                File.WriteAllBytes(tempPath, bytes);
                File.Move(tempPath, path, overwrite: true);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "A Roblox image could not be cached to disk");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static string HashText(string text)
            => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }
}
