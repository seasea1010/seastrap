using System.Collections.Concurrent;

namespace Seastrap
{
    public static class GlobalCache
    {
        // Written and read from the activity-watcher thread, the notify
        // icon handler and the server-information view model at the same
        // time; a plain Dictionary is not safe for that.
        public static readonly ConcurrentDictionary<string, string?> ServerLocation = new();
    }
}
