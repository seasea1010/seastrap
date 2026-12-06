using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using FontFamily = System.Windows.Media.FontFamily;

namespace Seastrap.Utility
{
    /// <summary>
    /// Resolves a font family name - either a downloaded Google Fonts family
    /// or an installed system font - to a WPF font family for Tide's own UI.
    /// Downloaded families take precedence over system fonts of the same name.
    /// </summary>
    public static class FontHelper
    {
        private const string LOG_IDENT = "FontHelper";

        /// <summary>
        /// The WPF font family for a family name, or null if the name is
        /// empty or the family cannot be found.
        /// </summary>
        public static FontFamily? ResolveFontFamily(string? familyName)
        {
            if (String.IsNullOrWhiteSpace(familyName))
                return null;

            familyName = familyName.Trim();

            var downloaded = GoogleFontsService.FindFamily(familyName);

            if (downloaded is not null)
                return GoogleFontsService.CreateFontFamily(downloaded);

            return Fonts.SystemFontFamilies.FirstOrDefault(x => String.Equals(x.Source, familyName, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Apply the configured app font (Settings.AppFontFamilyName) to a
        /// window. When no custom font is configured (or it cannot be
        /// resolved), any font previously applied here is cleared so
        /// resetting to the default also reaches already-open windows.
        /// No window sets FontFamily locally in XAML (checked every
        /// window root), so clearing the local value cannot remove a
        /// window's own font.
        /// </summary>
        public static void ApplyToWindow(Window window)
        {
            try
            {
                var fontFamily = ResolveFontFamily(App.Settings.Prop.AppFontFamilyName);

                if (fontFamily is not null)
                    window.FontFamily = fontFamily;
                else
                    window.ClearValue(Control.FontFamilyProperty);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to apply the app font to a window");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>
        /// Apply the configured app font to every currently open window.
        /// </summary>
        public static void ApplyToAllWindows()
        {
            if (Application.Current is null)
                return;

            foreach (Window window in Application.Current.Windows)
                ApplyToWindow(window);
        }
    }
}
