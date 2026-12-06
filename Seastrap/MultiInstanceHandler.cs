namespace Seastrap
{
    /// <summary>
    /// Support for launching multiple instances of Roblox Player at the same time.
    ///
    /// Roblox Player enforces single-instance behaviour through the named mutex
    /// "ROBLOX_singletonMutex": when a new instance starts and finds the mutex already
    /// held, it tries to hand the launch over to the existing instance and exits.
    /// If Tide acquires ownership of that mutex before the player starts, the
    /// player's hand-over has nowhere to go (there is no other player process owning
    /// the mutex), and the new instance simply continues starting up.
    ///
    /// Ownership has to live in a long-lived process: the bootstrapper-side call in
    /// LaunchHandler only bridges the gap until the watcher process starts, and the
    /// watcher then holds the mutex for its whole lifetime (see Watcher). The mutex
    /// object itself survives as long as any process keeps a handle open, so the
    /// hand-over from the bootstrapper process to the watcher process is seamless.
    /// </summary>
    public static class MultiInstanceHandler
    {
        // the name of the singleton mutex used by Roblox Player, also referenced
        // by the launch confirmation check in LaunchHandler
        public const string SingletonMutexName = "ROBLOX_singletonMutex";

        private static Mutex? _singletonMutex;
        private static bool _ownsSingletonMutex;

        /// <summary>
        /// Create (or open) the Roblox singleton mutex and try to acquire ownership
        /// of it, holding the handle for the rest of this process' lifetime unless
        /// <see cref="ReleaseSingletonMutex"/> is called. Safe to call multiple times.
        /// Returns true only if this process actually owns the mutex; if another
        /// process (e.g. an already running Roblox Player) owns it, the handle is
        /// still kept open but false is returned so callers do not mistake that
        /// for a successful acquisition.
        /// </summary>
        public static bool HoldSingletonMutex()
        {
            const string LOG_IDENT = "MultiInstanceHandler::HoldSingletonMutex";

            if (_singletonMutex is not null)
            {
                if (!_ownsSingletonMutex)
                {
                    // a previous attempt found another process owning the
                    // mutex; that owner may have exited since, so retry
                    // instead of reporting failure for the rest of this
                    // process' lifetime
                    try
                    {
                        _ownsSingletonMutex = _singletonMutex.WaitOne(0);
                    }
                    catch (AbandonedMutexException)
                    {
                        _ownsSingletonMutex = true;
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Failed to retry acquiring the Roblox singleton mutex");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }

                    if (_ownsSingletonMutex)
                        App.Logger.WriteLine(LOG_IDENT, "Acquired ownership of the Roblox singleton mutex for multi-instance launching on retry");
                }

                App.Logger.WriteLine(LOG_IDENT, $"Already holding a handle to the Roblox singleton mutex (owned={_ownsSingletonMutex})");
                return _ownsSingletonMutex;
            }

            Mutex? mutex = null;

            try
            {
                mutex = new Mutex(false, SingletonMutexName);

                bool acquired;

                try
                {
                    acquired = mutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    // the previous owner exited without releasing the mutex;
                    // ownership has been granted to us instead
                    App.Logger.WriteLine(LOG_IDENT, "Roblox singleton mutex was abandoned by its previous owner, ownership acquired");
                    acquired = true;
                }

                _singletonMutex = mutex;
                mutex = null;
                _ownsSingletonMutex = acquired;

                if (acquired)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Acquired ownership of the Roblox singleton mutex for multi-instance launching");
                }
                else
                {
                    App.Logger.WriteLine(LOG_IDENT, "Could not acquire the Roblox singleton mutex, another process already owns it; holding a handle only, multi-instance launching is not guaranteed");
                }

                return acquired;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to open the Roblox singleton mutex");
                App.Logger.WriteException(LOG_IDENT, ex);

                mutex?.Dispose();

                return false;
            }
        }

        /// <summary>
        /// Release ownership of the singleton mutex (if this process owns it) and
        /// dispose the handle. Intended for long-lived holders such as the watcher
        /// process when it exits; short-lived processes can simply exit and let the
        /// OS clean up.
        /// </summary>
        public static void ReleaseSingletonMutex()
        {
            const string LOG_IDENT = "MultiInstanceHandler::ReleaseSingletonMutex";

            var mutex = _singletonMutex;

            if (mutex is null)
                return;

            _singletonMutex = null;

            try
            {
                if (_ownsSingletonMutex)
                    mutex.ReleaseMutex();
            }
            catch (Exception ex)
            {
                // ReleaseMutex must be called from the thread that acquired the
                // mutex; if we are being disposed from another thread this throws,
                // and ownership is then only given up when this process exits
                App.Logger.WriteLine(LOG_IDENT, "Failed to release the Roblox singleton mutex, ownership will end with this process");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            finally
            {
                _ownsSingletonMutex = false;
                mutex.Dispose();

                App.Logger.WriteLine(LOG_IDENT, "Released the Roblox singleton mutex");
            }
        }
    }
}
