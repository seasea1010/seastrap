namespace Seastrap.Utility
{
    /// <summary>
    /// Lets the Tide settings page tell an already-open settings
    /// window that the navigation layout setting changed, so the
    /// grouped/flat switch applies immediately without a restart.
    /// </summary>
    internal static class SettingsNavLayout
    {
        public static event Action? Changed;

        public static void NotifyChanged() => Changed?.Invoke();
    }
}
