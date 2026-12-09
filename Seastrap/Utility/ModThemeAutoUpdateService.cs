namespace Seastrap.Utility
{
    /// <summary>
    /// Item 50: scheduled update checks for GitHub-installed mods and
    /// themes. When enabled in Settings, a check runs at startup once
    /// the configured interval has elapsed since the last scheduled
    /// check; results only badge the Mods/Appearance lists (through the
    /// existing GithubPackageService registry), never auto-install and
    /// never pop a dialog. Manual "check now" bypasses the interval.
    /// </summary>
    internal static class ModThemeAutoUpdateService
    {
        private const string LOG_IDENT = "ModThemeAutoUpdateService";

        private static int _running;

        public static bool IsDue
        {
            get
            {
                if (!App.Settings.Prop.ModThemeAutoUpdateEnabled)
                    return false;

                var last = App.Settings.Prop.ModThemeAutoUpdateLastCheckUtc;

                if (last is null)
                    return true;

                int hours = Math.Clamp(App.Settings.Prop.ModThemeAutoUpdateIntervalHours, 1, 168);

                // A last-check time in the future (clock moved
                // backwards, hand-edited settings) must not silence
                // scheduled checks until that date arrives.
                if (last.Value > DateTimeOffset.UtcNow)
                    return true;

                return DateTimeOffset.UtcNow - last.Value >= TimeSpan.FromHours(hours);
            }
        }

        /// <summary>
        /// Fire-and-forget startup hook: checks both kinds when due.
        /// Safe to call on every launch; does nothing when disabled,
        /// not due, or already running.
        /// </summary>
        public static void CheckOnStartupIfDue()
        {
            if (!IsDue)
                return;

            _ = RunScheduledAsync();
        }

        private static async Task RunScheduledAsync()
        {
            try
            {
                await CheckNowAsync(scheduled: true);
            }
            catch (Exception)
            {
                // CheckNowAsync already logged the failure and
                // rethrows for manual callers; the startup hook has
                // nobody to report to, so do not leave it as an
                // unobserved task exception.
            }
        }

        public static async Task<(int ModUpdates, int ThemeUpdates, bool RateLimited)> CheckNowAsync(bool scheduled = false)
        {
            if (Interlocked.Exchange(ref _running, 1) == 1)
                return (0, 0, false);

            try
            {
                var mods = await GithubPackageService.CheckForUpdatesAsync(GithubPackageKind.Mod, force: true);
                var themes = mods.RateLimited
                    ? new GithubUpdateCheckResult { RateLimited = true }
                    : await GithubPackageService.CheckForUpdatesAsync(GithubPackageKind.Theme, force: true);

                // record the attempt even when rate-limited, so a
                // scheduled check does not hammer the API every launch
                App.Settings.Prop.ModThemeAutoUpdateLastCheckUtc = DateTimeOffset.UtcNow;
                App.Settings.Save();

                App.Logger.WriteLine(LOG_IDENT,
                    $"Mod/theme update check ({(scheduled ? "scheduled" : "manual")}): " +
                    $"{mods.UpdatesAvailable} mod update(s), {themes.UpdatesAvailable} theme update(s)" +
                    (mods.RateLimited || themes.RateLimited ? ", rate limited" : String.Empty));

                return (mods.UpdatesAvailable, themes.UpdatesAvailable, mods.RateLimited || themes.RateLimited);
            }
            catch (Exception ex)
            {
                // record a failed scheduled attempt too, or every
                // launch retries a check that keeps failing
                if (scheduled)
                {
                    try
                    {
                        App.Settings.Prop.ModThemeAutoUpdateLastCheckUtc = DateTimeOffset.UtcNow;
                        App.Settings.Save();
                    }
                    catch
                    {
                        // the original failure is the one to report
                    }
                }

                App.Logger.WriteLine(LOG_IDENT, "Mod/theme update check failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                throw;
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        }
    }
}
