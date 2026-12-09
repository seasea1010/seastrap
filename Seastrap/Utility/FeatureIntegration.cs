namespace Seastrap.Utility
{
    /// <summary>
    /// Coordinator wiring for the 1.5.9 feature batch: notification
    /// services, the Roblox volume watcher, and the one-time new
    /// Roblox version notice. Kept in one place so every entry point
    /// (settings window, launch menu, watcher) configures the services
    /// from the same settings snapshot.
    /// </summary>
    internal static class FeatureIntegration
    {
        private const string LOG_IDENT = "FeatureIntegration";

        private static readonly object Lock = new();
        private static IDisposable? _audioWatcher;
        private static bool _settingsFeaturesStarted;

        /// <summary>Push the current settings into both notification
        /// services. Safe to call repeatedly (toggle changes, startup).</summary>
        public static void ConfigureNotifications()
        {
            var settings = App.Settings.Prop;

            // Each service is configured independently: one throwing
            // (e.g. an out-of-range hand-edited poll interval) must
            // not leave the remaining services unconfigured. The
            // intervals are also clamped here, not only in
            // Settings.Normalize, because settings can be replaced
            // by an import after startup.
            TryConfigure("friend notifications", () =>
                FriendNotificationService.Configure(new FriendNotificationOptions
                {
                    Enabled = settings.FriendStartedPlayingNotificationsEnabled,
                    PollInterval = TimeSpan.FromMinutes(Math.Clamp(settings.FriendNotificationPollIntervalMinutes, 2, 15)),
                    NotifyOnGameChange = settings.FriendGameChangeNotificationsEnabled
                }));

            TryConfigure("social notifications", () =>
                SocialNotificationService.Configure(new SocialNotificationOptions
                {
                    FriendProfileChangesEnabled = settings.FriendProfileChangeNotificationsEnabled,
                    GroupNewsEnabled = settings.GroupNewsNotificationsEnabled
                }));

            TryConfigure("favorite game notifications", () =>
                FavoriteGameNotificationService.Configure(new FavoriteGameNotificationOptions
                {
                    Enabled = settings.FavoriteGameNotificationsEnabled,
                    PollInterval = TimeSpan.FromMinutes(Math.Clamp(settings.FavoriteGameNotificationPollIntervalMinutes, 15, 240)),
                    NotifyOnUpdate = true,
                    NotifyOnNewEvent = settings.FavoriteGameEventNotificationsEnabled,
                    NotifyOnPlayingSpike = settings.FavoriteGamePlayingSpikeNotificationsEnabled
                }));

            TryConfigure("friend request notifications", () =>
                FriendRequestNotificationService.Configure(settings.FriendRequestNotificationsEnabled));

            TryConfigure("account switch hotkey", AccountSwitchHotkeyService.Configure);
        }

        private static void TryConfigure(string name, Action configure)
        {
            try
            {
                configure();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to configure {name}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>Start the desired-volume watcher once per process.
        /// The provider reads settings live, so toggling the feature or
        /// moving the slider takes effect without a restart.</summary>
        public static void StartAudioWatcherOnce()
        {
            lock (Lock)
            {
                if (_audioWatcher is not null)
                    return;

                try
                {
                    _audioWatcher = RobloxAudioService.StartDesiredVolumeWatcher(() => new RobloxAudioDesiredState(
                        App.Settings.Prop.RobloxVolumeControlEnabled,
                        (float)(App.Settings.Prop.RobloxVolumePercent / 100.0),
                        App.Settings.Prop.RobloxVolumeMuted));
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to start the Roblox volume watcher");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }
        }

        /// <summary>
        /// Features that belong to an interactive Tide process (settings
        /// window or launch menu): notification polling, the volume
        /// watcher, and the one-time new-version balloon. Notification
        /// polling intentionally does not run in bootstrapper/watcher
        /// processes, so it stops when the settings/menu process exits.
        /// </summary>
        public static void StartInteractiveFeaturesOnce()
        {
            lock (Lock)
            {
                if (_settingsFeaturesStarted)
                    return;

                _settingsFeaturesStarted = true;
            }

            ConfigureNotifications();
            StartAudioWatcherOnce();

            _ = Task.Run(async () =>
            {
                try
                {
                    await VersionDiskManager.NotifyNewVersionsAtStartupAsync();
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "New-version notice check failed");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            });
        }
    }
}
