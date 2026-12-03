namespace Seastrap
{
    /// <summary>
    /// Support for launching multiple instances of Roblox Player at the same time.
    ///
    /// Roblox Player enforces single-instance behaviour through the named mutex
    /// "ROBLOX_singletonMutex": when a new instance starts and finds the mutex already
    /// held, it tries to hand the launch over to the existing instance and exits.
    /// If Tide creates/opens a handle to that mutex before the player starts, the
    /// player's hand-over has nowhere to go (there is no other player process owning
    /// the mutex), and the new instance simply continues starting up. Holding the
    /// handle for the lifetime of this launcher process is enough, as the check only
    /// happens when the player starts.
    /// </summary>
    public static class MultiInstanceHandler
    {
        // the name of the singleton mutex used by Roblox Player, also referenced
        // by the launch confirmation check in LaunchHandler
        public const string SingletonMutexName = "ROBLOX_singletonMutex";

        private static Mutex? _singletonMutex;

        /// <summary>
        /// Create (or open) the Roblox singleton mutex and hold onto the handle
        /// for the rest of this process' lifetime. Safe to call multiple times.
        /// </summary>
        public static void HoldSingletonMutex()
        {
            const string LOG_IDENT = "MultiInstanceHandler::HoldSingletonMutex";

            if (_singletonMutex is not null)
                return;

            try
            {
                // note: we intentionally never acquire/wait on this mutex, we only
                // need the handle to exist. it must also never be disposed or left
                // to the GC while this process is alive.
                _singletonMutex = new Mutex(false, SingletonMutexName);

                App.Logger.WriteLine(LOG_IDENT, "Now holding a handle to the Roblox singleton mutex for multi-instance launching");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to open the Roblox singleton mutex");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }
    }
}
