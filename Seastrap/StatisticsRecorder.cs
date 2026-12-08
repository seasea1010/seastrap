namespace Seastrap
{
    /// <summary>
    /// Persistent store for the statistics counters that the activity
    /// history cannot answer (Statistics.json in the Tide data folder):
    /// launch attempts/successes, estimated download volume and friend
    /// co-play time. Recording starts with the build that introduced this;
    /// nothing before that exists, and the statistics page says so.
    ///
    /// Every entry point is safe to call from any Tide process (watcher,
    /// settings) and never throws: a statistics failure must not take the
    /// watcher or a launch down with it.
    /// </summary>
    public class StatisticsRecorder : JsonManager<StatisticsData>
    {
        public override string ClassName => "Statistics";

        public override string LOG_IDENT_CLASS => ClassName;

        private const int MaxCoPlayEntries = 500;

        private static void Sanitize(StatisticsData data)
        {
            data.LaunchAttempts = Math.Max(0, data.LaunchAttempts);
            data.LaunchSuccesses = Math.Max(0, data.LaunchSuccesses);
            data.DownloadBytesEstimate = Math.Max(0, data.DownloadBytesEstimate);
            data.CoPlay.RemoveAll(x => x is null || x.UserId <= 0);
            foreach (var entry in data.CoPlay)
            {
                entry.TotalSeconds = Math.Max(0, entry.TotalSeconds);
                entry.Sessions = Math.Max(0, entry.Sessions);
                if (entry.Name.Length > 100)
                    entry.Name = entry.Name[..100];
            }
        }

        /// <summary>
        /// Read-modify-write under the inter-process lock. The mutation is
        /// skipped (and nothing is saved) when the file could not be loaded,
        /// so defaults can never overwrite the user's real counters.
        /// </summary>
        private static bool Update(string logIdent, Action<StatisticsData> mutate, bool markRecordingStart = true)
        {
            try
            {
                using var ipl = new InterProcessLock("Statistics", TimeSpan.FromSeconds(5));

                if (!ipl.IsAcquired)
                {
                    App.Logger.WriteLine(logIdent, "Could not acquire the statistics lock, skipping");
                    return false;
                }

                var manager = new StatisticsRecorder();
                manager.SuppressSaveFailureAlert = true;
                manager.Load(false);

                if (manager.LoadFailed)
                {
                    App.Logger.WriteLine(logIdent, "Statistics could not be loaded, skipping to avoid overwriting them");
                    return false;
                }

                Sanitize(manager.Prop);
                if (markRecordingStart)
                    manager.Prop.RecordingSince ??= DateTime.Now;

                mutate(manager.Prop);
                Sanitize(manager.Prop);

                manager.Save();

                if (!manager.LastSaveSucceeded)
                    App.Logger.WriteLine(logIdent, "Failed to save statistics");

                return manager.LastSaveSucceeded;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(logIdent, "Statistics update failed");
                App.Logger.WriteException(logIdent, ex);
                return false;
            }
        }

        /// <summary>Current counters, or defaults when none recorded yet.</summary>
        public static StatisticsData GetSnapshot()
        {
            const string LOG_IDENT = "StatisticsRecorder::GetSnapshot";

            try
            {
                using var ipl = new InterProcessLock("Statistics", TimeSpan.FromSeconds(5));

                if (!ipl.IsAcquired)
                    return new StatisticsData();

                var manager = new StatisticsRecorder();
                manager.SuppressSaveFailureAlert = true;
                manager.Load(false);

                if (manager.LoadFailed)
                    return new StatisticsData();

                Sanitize(manager.Prop);
                return manager.Prop;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read statistics");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new StatisticsData();
            }
        }

        /// <summary>
        /// A player process was launched and its watcher started. This is
        /// the earliest launch signal available outside the bootstrapper;
        /// launches that fail before the watcher starts are not counted.
        /// </summary>
        public static void RecordLaunchAttempt()
            => Update("StatisticsRecorder::RecordLaunchAttempt", data => data.LaunchAttempts++);

        /// <summary>A game join was confirmed in the player log.</summary>
        public static void RecordLaunchSuccess()
            => Update("StatisticsRecorder::RecordLaunchSuccess", data => data.LaunchSuccesses++);

        /// <summary>
        /// Report bytes a download path actually fetched. Available for
        /// downloaders outside the bootstrapper; the main package downloads
        /// happen inside it, so those are covered by the cache-growth
        /// estimate in <see cref="SampleDownloadCache"/> instead.
        /// </summary>
        public static void RecordDownload(long bytes)
        {
            if (bytes <= 0)
                return;

            Update("StatisticsRecorder::RecordDownload", data => data.DownloadBytesEstimate += bytes);
        }

        /// <summary>
        /// Credit co-play time to a friend observed in the same server.
        /// <paramref name="newSession"/> counts one more distinct session.
        /// </summary>
        public static void RecordCoPlay(long userId, string name, TimeSpan duration, bool newSession)
        {
            if (userId <= 0 || duration <= TimeSpan.Zero)
                return;

            Update("StatisticsRecorder::RecordCoPlay", data =>
            {
                var entry = data.CoPlay.FirstOrDefault(x => x.UserId == userId);

                if (entry is null)
                {
                    if (data.CoPlay.Count >= MaxCoPlayEntries)
                        return;

                    entry = new CoPlayEntry { UserId = userId };
                    data.CoPlay.Add(entry);
                }

                if (!String.IsNullOrEmpty(name))
                    entry.Name = name;

                entry.TotalSeconds += (long)duration.TotalSeconds;
                if (newSession)
                    entry.Sessions++;
                entry.LastSeen = DateTime.Now;
            });
        }

        /// <summary>
        /// Measure the package download cache and credit any growth since
        /// the last sample to the download-volume estimate. Called when the
        /// watcher starts (after the bootstrapper has finished downloading)
        /// and when the statistics page loads. Deletions between samples
        /// lower the baseline without crediting, so this under-counts
        /// rather than inventing volume. Returns the current cache size in
        /// bytes and its file count, or (-1, 0) when it cannot be read.
        /// </summary>
        public static (long Bytes, int Files) SampleDownloadCache()
        {
            const string LOG_IDENT = "StatisticsRecorder::SampleDownloadCache";

            long bytes = 0;
            int files = 0;

            try
            {
                if (String.IsNullOrEmpty(Paths.Downloads) || !Directory.Exists(Paths.Downloads))
                    return (0, 0);

                foreach (string file in Directory.EnumerateFiles(Paths.Downloads))
                {
                    try
                    {
                        bytes += new FileInfo(file).Length;
                        files++;
                    }
                    catch (Exception)
                    {
                        // a package being written/deleted right now; skip it
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to measure the download cache");
                App.Logger.WriteException(LOG_IDENT, ex);
                return (-1, 0);
            }

            // sampling alone (e.g. opening the statistics page) must not
            // claim recording has started; only credited growth does
            Update(LOG_IDENT, data =>
            {
                if (data.LastDownloadCacheBytes >= 0 && bytes > data.LastDownloadCacheBytes)
                {
                    data.DownloadBytesEstimate += bytes - data.LastDownloadCacheBytes;
                    data.RecordingSince ??= DateTime.Now;
                }

                data.LastDownloadCacheBytes = bytes;
                data.LastDownloadCacheSample = DateTime.Now;
            }, markRecordingStart: false);

            return (bytes, files);
        }

        /// <summary>Replace all counters (statistics restore).</summary>
        public static bool ReplaceAll(StatisticsData data)
            => Update("StatisticsRecorder::ReplaceAll", current =>
            {
                current.RecordingSince = data.RecordingSince;
                current.LaunchAttempts = data.LaunchAttempts;
                current.LaunchSuccesses = data.LaunchSuccesses;
                current.DownloadBytesEstimate = data.DownloadBytesEstimate;
                current.LastDownloadCacheBytes = data.LastDownloadCacheBytes;
                current.LastDownloadCacheSample = data.LastDownloadCacheSample;
                current.CoPlay = data.CoPlay;
            });
    }
}
