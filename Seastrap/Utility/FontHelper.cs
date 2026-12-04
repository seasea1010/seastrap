using System.Windows;
using System.Windows.Media;

using FontFamily = System.Windows.Media.FontFamily;

namespace Seastrap.Utility
{
    /// <summary>
    /// The on-disk font files resolved for a family: the regular file, and
    /// the bold file if the family has a distinct one.
    /// </summary>
    public class ResolvedFontFiles
    {
        public string RegularFilePath { get; set; } = String.Empty;

        public string? BoldFilePath { get; set; }
    }

    /// <summary>
    /// Resolves a font family name - either a downloaded Google Fonts family
    /// or an installed system font - to a WPF font family for Tide's own UI,
    /// or to the actual font files for the Roblox client font changer.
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
        /// window. Does nothing when no custom font is configured, so default
        /// windows are left untouched.
        /// </summary>
        public static void ApplyToWindow(Window window)
        {
            try
            {
                var fontFamily = ResolveFontFamily(App.Settings.Prop.AppFontFamilyName);

                if (fontFamily is not null)
                    window.FontFamily = fontFamily;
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

        /// <summary>
        /// Resolve a family name to its font files on disk. For downloaded
        /// Google Fonts families these are the downloaded 400/700 files. For
        /// system fonts the files are located through GlyphTypeface. Returns
        /// null when no file can be located (the caller should skip and log).
        /// </summary>
        public static ResolvedFontFiles? ResolveFontFiles(string? familyName)
        {
            if (String.IsNullOrWhiteSpace(familyName))
                return null;

            familyName = familyName.Trim();

            var downloaded = GoogleFontsService.FindFamily(familyName);

            if (downloaded is not null)
            {
                string? regular = GoogleFontsService.GetFontFilePath(downloaded, 400)
                    ?? GoogleFontsService.GetFirstFontFilePath(downloaded);

                if (regular is null)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Downloaded font '{familyName}' has no files on disk");
                    return null;
                }

                return new ResolvedFontFiles
                {
                    RegularFilePath = regular,
                    BoldFilePath = GoogleFontsService.GetFontFilePath(downloaded, 700)
                };
            }

            return ResolveSystemFontFiles(familyName);
        }

        private static ResolvedFontFiles? ResolveSystemFontFiles(string familyName)
        {
            const string LOG_IDENT = "FontHelper::ResolveSystemFontFiles";

            var family = Fonts.SystemFontFamilies.FirstOrDefault(x => String.Equals(x.Source, familyName, StringComparison.OrdinalIgnoreCase));

            if (family is null)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Font family '{familyName}' was not found");
                return null;
            }

            string? regular = null;
            string? bold = null;
            string? heavier = null;
            string? first = null;

            foreach (var typeface in family.GetTypefaces())
            {
                if (!typeface.TryGetGlyphTypeface(out var glyphTypeface))
                    continue;

                string? path = GetLocalFilePath(glyphTypeface.FontUri);

                if (path is null || !File.Exists(path))
                    continue;

                first ??= path;

                if (typeface.Weight == FontWeights.Normal)
                    regular ??= path;
                else if (typeface.Weight == FontWeights.Bold)
                    bold ??= path;
                else if (typeface.Weight > FontWeights.Normal)
                    heavier ??= path;
            }

            regular ??= first;

            if (regular is null)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not locate a font file for '{familyName}'");
                return null;
            }

            return new ResolvedFontFiles
            {
                RegularFilePath = regular,
                BoldFilePath = bold ?? heavier
            };
        }

        private static string? GetLocalFilePath(Uri uri)
        {
            try
            {
                return uri.IsFile ? uri.LocalPath : null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
