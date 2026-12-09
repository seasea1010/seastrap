using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Seastrap.Utility
{
    /// <summary>
    /// Applies Tide's own appearance settings (accent color and window
    /// background) on top of the Wpf.Ui light/dark theme. Called from
    /// WpfUiWindow.ApplyTheme, so changes take effect immediately on
    /// every open window that reapplies its theme.
    /// </summary>
    internal static class AppThemeApplier
    {
        private const string BackgroundBrushKey = "ApplicationBackgroundBrush";

        /// <summary>Parse "#RRGGBB" / "#AARRGGBB" / "RRGGBB". Null when invalid.</summary>
        public static Color? ParseHexColor(string? text)
        {
            if (String.IsNullOrWhiteSpace(text))
                return null;

            text = text.Trim();
            if (!text.StartsWith('#'))
                text = "#" + text;

            if (text.Length is not (7 or 9))
                return null;

            try
            {
                return (Color)ColorConverter.ConvertFromString(text);
            }
            catch
            {
                return null;
            }
        }

        public static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

        /// <summary>
        /// Accent: empty setting follows the Windows accent; a hex
        /// value pins that color. Invalid values fall back to system
        /// (Normalize already clears them, this is belt and braces).
        /// </summary>
        public static void ApplyAccent(Wpf.Ui.Mvvm.Contracts.IThemeService themeService)
        {
            Color? accent = ParseHexColor(App.Settings.Prop.AppAccentColor);

            if (accent is { } color)
                themeService.SetAccent(color);
            else
                themeService.SetSystemAccent();
        }

        /// <summary>
        /// Background: an image (dimmed toward the theme base color)
        /// wins over a custom solid color; with neither, the stock
        /// theme brush is restored by removing our override.
        /// Returns an error message when a configured image cannot be
        /// loaded, so the caller can surface it instead of failing
        /// silently.
        /// </summary>
        public static string? ApplyBackground()
        {
            var resources = Application.Current.Resources;
            var settings = App.Settings.Prop;
            bool dark = settings.Theme.GetFinal() == Enums.Theme.Dark;
            Color baseColor = ParseHexColor(settings.AppBackgroundColor)
                ?? (dark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3));

            if (!String.IsNullOrWhiteSpace(settings.AppBackgroundImagePath))
            {
                try
                {
                    var bitmap = LoadBackgroundImage(settings.AppBackgroundImagePath, settings.AppBackgroundImageBlur);
                    double dim = Math.Clamp(settings.AppBackgroundImageDimPercent, 0, 90) / 100.0;

                    // base color underneath, image on top at reduced
                    // opacity: dimming without re-encoding the image
                    var drawing = new DrawingGroup();
                    drawing.Children.Add(new GeometryDrawing(
                        new SolidColorBrush(baseColor), null,
                        new RectangleGeometry(new Rect(0, 0, 1, 1))));
                    var imageDrawing = new ImageDrawing(bitmap, new Rect(0, 0, 1, 1))
                    {
                        Opacity = 1.0 - dim
                    };
                    drawing.Children.Add(imageDrawing);

                    var brush = new DrawingBrush(drawing)
                    {
                        Stretch = Stretch.UniformToFill,
                        TileMode = TileMode.None
                    };
                    brush.Freeze();
                    resources[BackgroundBrushKey] = brush;
                    return null;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteException("AppThemeApplier::ApplyBackground", ex);
                    resources.Remove(BackgroundBrushKey);
                    return ex.Message;
                }
            }

            if (ParseHexColor(settings.AppBackgroundColor) is { } solid)
            {
                var brush = new SolidColorBrush(solid);
                brush.Freeze();
                resources[BackgroundBrushKey] = brush;
            }
            else
            {
                resources.Remove(BackgroundBrushKey);
            }

            return null;
        }

        private static BitmapImage LoadBackgroundImage(string path, bool blur)
        {
            // local files only: a settings import must not turn the
            // background into a network fetch
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidOperationException("Background image must be a local file path.");

            var info = new FileInfo(path);
            if (!info.Exists)
                throw new FileNotFoundException("Background image not found.", path);
            if (info.Length > 32 * 1024 * 1024)
                throw new InvalidOperationException("Background image is too large (32 MB max).");

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            // decoding far below display size is what softens the
            // image; no per-frame effect cost afterwards
            if (blur)
                bitmap.DecodePixelWidth = 160;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
    }
}
