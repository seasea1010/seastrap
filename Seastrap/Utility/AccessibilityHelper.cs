using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;

namespace Seastrap.Utility
{
    /// <summary>
    /// Accessibility settings (item 80): UI font-size scaling and a
    /// high-contrast palette.
    ///
    /// Font size: much of the settings UI sets explicit FontSize
    /// values in XAML, which an inherited FontSize cannot override,
    /// so scaling is applied as a layout transform on each window's
    /// content. That scales text and controls together (like the
    /// Windows display scaling, but only for Tide) and scrollable
    /// pages keep working; a fixed-size dialog at 150% can clip,
    /// which is why the choices stop at 150%.
    ///
    /// Contrast: brush overrides are written into
    /// Application.Current.Resources, which DynamicResource lookups
    /// consult before the merged theme dictionaries, and removed
    /// again when high contrast turns off, restoring the theme
    /// exactly. The effective state also follows the Windows
    /// high-contrast setting, which Wpf.Ui themes do not do on
    /// their own.
    /// </summary>
    internal static class AccessibilityHelper
    {
        private const string LOG_IDENT = "AccessibilityHelper";

        public static readonly int[] FontScaleChoices = { 90, 100, 110, 125, 150 };

        public static bool EffectiveHighContrast =>
            App.Settings.Prop.UiHighContrast || SystemParameters.HighContrast;

        // last scale applied to each window, so a mid-session scale
        // change can grow/shrink the window by the same ratio (the
        // layout transform alone would clip content at >100%).
        // The first apply to a window never resizes it: its size
        // already reflects the scale it was last closed at.
        private static readonly ConditionalWeakTable<Window, StrongBox<int>> AppliedScale = new();

        public static void ApplyToWindow(Window window)
        {
            try
            {
                if (window.Content is not FrameworkElement content)
                    return;

                int percent = Math.Clamp(App.Settings.Prop.UiFontScalePercent, 80, 150);

                if (AppliedScale.TryGetValue(window, out var previous))
                {
                    if (previous.Value != percent
                        && window.WindowState == System.Windows.WindowState.Normal
                        && !Double.IsNaN(window.Width) && !Double.IsNaN(window.Height))
                    {
                        double ratio = (double)percent / previous.Value;
                        Rect screen = WindowPlacementHelper.VirtualScreen;
                        window.Width = Math.Clamp(window.Width * ratio, window.MinWidth, Math.Max(window.MinWidth, screen.Width));
                        window.Height = Math.Clamp(window.Height * ratio, window.MinHeight, Math.Max(window.MinHeight, screen.Height));
                        WindowPlacementHelper.OnDpiChanged(window);
                    }

                    previous.Value = percent;
                }
                else
                {
                    AppliedScale.Add(window, new StrongBox<int>(percent));
                }

                if (percent == 100)
                {
                    // only clear a transform we could have set; a
                    // window with its own layout transform keeps it
                    if (content.LayoutTransform is ScaleTransform)
                        content.LayoutTransform = Transform.Identity;
                }
                else
                {
                    double scale = percent / 100.0;
                    content.LayoutTransform = new ScaleTransform(scale, scale);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to apply the UI font scale to a window");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public static void ApplyToAllWindows()
        {
            ApplyContrast();

            if (Application.Current is null)
                return;

            foreach (Window window in Application.Current.Windows)
                ApplyToWindow(window);
        }

        // brush keys the Wpf.Ui themes and Tide's own XAML resolve
        // through DynamicResource; overriding them at application
        // level recolors text, cards and strokes in one place
        private static readonly string[] ContrastBrushKeys =
        {
            "TextFillColorPrimaryBrush",
            "TextFillColorSecondaryBrush",
            "TextFillColorTertiaryBrush",
            "TextFillColorDisabledBrush",
            "ApplicationBackgroundBrush",
            "CardBackgroundFillColorDefaultBrush",
            "CardBackgroundFillColorSecondaryBrush",
            "ControlStrokeColorDefaultBrush",
            "ControlStrokeColorSecondaryBrush",
            "DividerStrokeColorDefaultBrush"
        };

        public static void ApplyContrast()
        {
            try
            {
                if (Application.Current is null)
                    return;

                var resources = Application.Current.Resources;

                if (!EffectiveHighContrast)
                {
                    foreach (string key in ContrastBrushKeys)
                        resources.Remove(key);

                    return;
                }

                bool dark = App.Settings.Prop.Theme.GetFinal() == Enums.Theme.Dark;

                // maximum-contrast flat palette for the active theme:
                // pure black/white text and background, secondary text
                // still clearly readable, visible card/stroke edges
                Color foreground = dark ? Colors.White : Colors.Black;
                Color secondary = dark ? Color.FromRgb(0xE8, 0xE8, 0xE8) : Color.FromRgb(0x1A, 0x1A, 0x1A);
                Color background = dark ? Colors.Black : Colors.White;
                Color card = dark ? Color.FromRgb(0x0A, 0x0A, 0x0A) : Color.FromRgb(0xF5, 0xF5, 0xF5);
                Color stroke = dark ? Colors.White : Colors.Black;

                void Set(string key, Color color) =>
                    resources[key] = new SolidColorBrush(color);

                Set("TextFillColorPrimaryBrush", foreground);
                Set("TextFillColorSecondaryBrush", secondary);
                Set("TextFillColorTertiaryBrush", secondary);
                Set("TextFillColorDisabledBrush", secondary);
                Set("ApplicationBackgroundBrush", background);
                Set("CardBackgroundFillColorDefaultBrush", card);
                Set("CardBackgroundFillColorSecondaryBrush", card);
                Set("ControlStrokeColorDefaultBrush", stroke);
                Set("ControlStrokeColorSecondaryBrush", stroke);
                Set("DividerStrokeColorDefaultBrush", stroke);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to apply the high-contrast palette");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }
    }
}
