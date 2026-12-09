namespace Seastrap
{
    /// <summary>
    /// Support for launching multiple instances of Roblox Player at the same time.
    ///
    /// Roblox Player enforces single-instance behaviour through named kernel
    /// objects: "ROBLOX_singletonMutex" and "ROBLOX_singletonEvent" (the
    /// latter is a mutex despite its name). The first player process to
    /// acquire ownership becomes the singleton; a later process that finds
    /// the objects already owned hands its launch over to the existing
    /// instance instead of starting. Current clients go further: the
    /// hand-over closes the already running window and the new launch
    /// proceeds, which looks exactly like "the old window crashed and a
    /// new one opened".
    ///
    /// If Tide acquires ownership of both objects before any player starts,
    /// no player process ever becomes the singleton, so every launch simply
    /// continues starting up. Holding only one of the two names is not
    /// enough: the first player then owns the other object itself, and the
    /// next launch is handed over to it (closing it, per above).
    ///
    /// Ownership has to live in a long-lived process: the bootstrapper-side call in
    /// LaunchHandler only bridges the gap until the watcher process starts, and the
    /// watcher then holds the objects for its whole lifetime (see Watcher). The
    /// objects themselves survive as long as any process keeps a handle open, so the
    /// hand-over from the bootstrapper process to the watcher process is seamless.
    ///
    /// Note this only works if multi-instance was already enabled before the
    /// first player started. If a player is already running and owns the
    /// objects itself, Tide cannot take ownership away from it; that player
    /// has to be closed once so the next launch can claim them first.
    /// </summary>
    public static class MultiInstanceHandler
    {
        // the names of the singleton objects used by Roblox Player; the
        // mutex name is also referenced by the launch confirmation check
        // in LaunchHandler
        public const string SingletonMutexName = "ROBLOX_singletonMutex";
        public const string SingletonEventName = "ROBLOX_singletonEvent";

        private static readonly string[] SingletonObjectNames =
        {
            SingletonMutexName,
            SingletonEventName
        };

        private sealed class HeldObject
        {
            public string Name = "";
            public Mutex Mutex = null!;
            public bool Owned;
        }

        private static readonly List<HeldObject> _heldObjects = new();
        private static readonly object _heldLock = new();

        /// <summary>
        /// Create (or open) the Roblox singleton objects and try to acquire
        /// ownership of each, holding the handles for the rest of this
        /// process' lifetime unless <see cref="ReleaseSingletonMutex"/> is
        /// called. Safe to call multiple times.
        /// Returns true only if this process actually owns every object; if
        /// another process (e.g. an already running Roblox Player) owns one
        /// of them, the handle is still kept open but false is returned so
        /// callers do not mistake that for a successful acquisition.
        /// </summary>
        public static bool HoldSingletonMutex()
        {
            // callers run on different threads (launch handler,
            // watcher constructor/dispose); the held-object list
            // must not be mutated concurrently
            lock (_heldLock)
                return HoldSingletonMutexCore();
        }

        private static bool HoldSingletonMutexCore()
        {
            const string LOG_IDENT = "MultiInstanceHandler::HoldSingletonMutex";

            bool allOwned = true;

            foreach (string name in SingletonObjectNames)
            {
                HeldObject? held = _heldObjects.FirstOrDefault(x => x.Name == name);

                if (held is not null)
                {
                    if (!held.Owned)
                    {
                        // a previous attempt found another process owning
                        // the object; that owner may have exited since, so
                        // retry instead of reporting failure for the rest
                        // of this process' lifetime
                        try
                        {
                            held.Owned = held.Mutex.WaitOne(0);
                        }
                        catch (AbandonedMutexException)
                        {
                            held.Owned = true;
                        }
                        catch (Exception ex)
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"Failed to retry acquiring {name}");
                            App.Logger.WriteException(LOG_IDENT, ex);
                        }

                        if (held.Owned)
                            App.Logger.WriteLine(LOG_IDENT, $"Acquired ownership of {name} for multi-instance launching on retry");
                    }

                    App.Logger.WriteLine(LOG_IDENT, $"Already holding a handle to {name} (owned={held.Owned})");
                    allOwned &= held.Owned;
                    continue;
                }

                Mutex? mutex = null;

                try
                {
                    mutex = new Mutex(false, name);

                    bool acquired;

                    try
                    {
                        acquired = mutex.WaitOne(0);
                    }
                    catch (AbandonedMutexException)
                    {
                        // the previous owner exited without releasing the
                        // object; ownership has been granted to us instead
                        App.Logger.WriteLine(LOG_IDENT, $"{name} was abandoned by its previous owner, ownership acquired");
                        acquired = true;
                    }

                    _heldObjects.Add(new HeldObject { Name = name, Mutex = mutex, Owned = acquired });
                    mutex = null;

                    if (acquired)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Acquired ownership of {name} for multi-instance launching");
                    }
                    else
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Could not acquire {name}, another process already owns it; holding a handle only, multi-instance launching is not guaranteed");
                    }

                    allOwned &= acquired;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to open {name}");
                    App.Logger.WriteException(LOG_IDENT, ex);

                    mutex?.Dispose();
                    allOwned = false;
                }
            }

            return allOwned;
        }

        /// <summary>
        /// Release ownership of the singleton objects (where this process
        /// owns them) and dispose the handles. Intended for long-lived
        /// holders such as the watcher process when it exits; short-lived
        /// processes can simply exit and let the OS clean up.
        /// </summary>
        public static void ReleaseSingletonMutex()
        {
            lock (_heldLock)
                ReleaseSingletonMutexCore();
        }

        private static void ReleaseSingletonMutexCore()
        {
            const string LOG_IDENT = "MultiInstanceHandler::ReleaseSingletonMutex";

            foreach (HeldObject held in _heldObjects)
            {
                try
                {
                    if (held.Owned)
                        held.Mutex.ReleaseMutex();
                }
                catch (Exception ex)
                {
                    // ReleaseMutex must be called from the thread that
                    // acquired the object; if we are being disposed from
                    // another thread this throws, and ownership is then
                    // only given up when this process exits
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to release {held.Name}, ownership will end with this process");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
                finally
                {
                    held.Owned = false;
                    held.Mutex.Dispose();

                    App.Logger.WriteLine(LOG_IDENT, $"Released {held.Name}");
                }
            }

            _heldObjects.Clear();
        }
    }
}
