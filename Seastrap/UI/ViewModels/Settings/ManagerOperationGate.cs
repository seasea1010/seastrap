namespace Seastrap.UI.ViewModels.Settings
{
    /// <summary>
    /// One shared gate for every Manager-section operation that
    /// deploys, deletes or cleans up version folders. The section
    /// view models (Manager, downgrader, version extras, instance
    /// launch) each had their own IsBusy flag, so a deployment from
    /// one section could run at the same time as a cleanup from
    /// another. Whoever holds the gate owns the section; everyone
    /// else reports busy until it is released. Re-entrant for the
    /// same owner (nested busy set/clear pairs are refcounted).
    /// </summary>
    internal static class ManagerOperationGate
    {
        private static readonly object Lock = new();
        private static readonly List<WeakReference<Action>> Subscribers = new();
        private static object? _owner;
        private static int _depth;

        public static bool IsHeld
        {
            get { lock (Lock) return _owner is not null; }
        }

        public static bool IsHeldByOther(object owner)
        {
            lock (Lock)
                return _owner is not null && !ReferenceEquals(_owner, owner);
        }

        public static bool TryEnter(object owner)
        {
            lock (Lock)
            {
                if (_owner is not null && !ReferenceEquals(_owner, owner))
                    return false;

                _owner = owner;
                _depth++;
            }

            NotifyChanged();
            return true;
        }

        public static void Exit(object owner)
        {
            lock (Lock)
            {
                if (!ReferenceEquals(_owner, owner))
                    return;

                if (--_depth > 0)
                    return;

                _owner = null;
                _depth = 0;
            }

            NotifyChanged();
        }

        /// <summary>
        /// Subscribe to gate changes. The handler is held weakly;
        /// the subscriber must keep its own reference to the
        /// delegate for as long as it wants notifications.
        /// </summary>
        public static void Subscribe(Action handler)
        {
            lock (Lock)
                Subscribers.Add(new WeakReference<Action>(handler));
        }

        private static void NotifyChanged()
        {
            List<Action> handlers = new();

            lock (Lock)
            {
                for (int i = Subscribers.Count - 1; i >= 0; i--)
                {
                    if (Subscribers[i].TryGetTarget(out var handler))
                        handlers.Add(handler);
                    else
                        Subscribers.RemoveAt(i);
                }
            }

            foreach (var handler in handlers)
            {
                try
                {
                    handler();
                }
                catch
                {
                    // a stale view model must not break the gate
                }
            }
        }
    }
}
