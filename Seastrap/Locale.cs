using System.Windows;

namespace Seastrap
{
    internal static class Locale
    {
        public static CultureInfo CurrentCulture { get; private set; } = CultureInfo.InvariantCulture;

        public static bool RightToLeft { get; private set; } = false;

        private static readonly List<string> _rtlLocales = new() { "ar", "he", "fa" };

        // the UI culture the process started with, captured before
        // Set() can change the thread culture: "system default" must
        // mean this again even after the user picked another
        // language and switched back in the same process
        private static readonly CultureInfo _systemCulture = CultureInfo.CurrentUICulture;

        private static bool _initialized = false;

        public static readonly Dictionary<string, string> SupportedLocales = new()
        {
            { "nil", Strings.Common_SystemDefault },
            { "en", "English" },
            { "en-US", "English (United States)" },
            { "ja", "日本語" }, // Japanese
        };

        public static string GetIdentifierFromName(string? language)
        {
            if (String.IsNullOrWhiteSpace(language))
                return "nil";

            language = language.Trim();

            // the system-default entry's display name follows the
            // current UI language, so match it by its current text
            // as well as by the value captured in the dictionary
            if (language == Strings.Common_SystemDefault)
                return "nil";

            return SupportedLocales.FirstOrDefault(x => x.Value == language).Key ?? "nil";
        }

        public static List<string> GetLanguages()
        {
            var languages = new List<string>();
            
            languages.AddRange(SupportedLocales.Values.Take(3));
            languages.AddRange(SupportedLocales.Values.Where(x => !languages.Contains(x)).OrderBy(x => x));
            languages[0] = Strings.Common_SystemDefault; // set again for any locale changes
            SupportedLocales["nil"] = languages[0]; // keep indexers by identifier in sync

            return languages;
        }

        public static void Set(string? identifier)
        {
            // canonicalise case ("JA", "en-us") to the supported key
            identifier = SupportedLocales.Keys.FirstOrDefault(key =>
                String.Equals(key, (identifier ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) ?? "nil";

            CurrentCulture = identifier == "nil"
                ? _systemCulture
                : new CultureInfo(identifier);

            CultureInfo.DefaultThreadCurrentUICulture = CurrentCulture;
            Thread.CurrentThread.CurrentUICulture = CurrentCulture;

            // the system-default display name is itself localised;
            // refresh it so SupportedLocales["nil"] (which the
            // language selectors index directly) matches GetLanguages
            SupportedLocales["nil"] = Strings.Common_SystemDefault;

            RightToLeft = _rtlLocales.Any(x =>
                CurrentCulture.Name.StartsWith(x, StringComparison.OrdinalIgnoreCase));
        }

        public static void Initialize()
        {
            if (_initialized)
                return;

            _initialized = true;

            Set("nil");

            // https://supportcenter.devexpress.com/ticket/details/t905790/is-there-a-way-to-set-right-to-left-mode-in-wpf-for-the-whole-application
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
            {
                var window = (Window)sender;

                if (RightToLeft)
                {
                    window.FlowDirection = FlowDirection.RightToLeft;

                    if (window.ContextMenu is not null)
                        window.ContextMenu.FlowDirection = FlowDirection.RightToLeft;
                }

                // apply the user's chosen app font (Tide setting), if any;
                // does nothing when no custom font is configured
                FontHelper.ApplyToWindow(window);

                // accessibility (item 80): font scale + high contrast
                // follow the same every-window path as the app font
                AccessibilityHelper.ApplyContrast();
                AccessibilityHelper.ApplyToWindow(window);
#if QA_BUILD
                window.BorderBrush = System.Windows.Media.Brushes.Red;
                window.BorderThickness = new Thickness(4);
#endif
            }));
        }
    }
}
