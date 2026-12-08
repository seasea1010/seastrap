using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Seastrap.Utility
{
    /// <summary>
    /// Window placement memory (item 78) and high-DPI / multi-monitor
    /// handling (item 79) for the settings window.
    ///
    /// WPF is per-monitor DPI aware, so Left/Top/Width/Height are in
    /// device-independent units and a restored rectangle keeps its
    /// logical size on a differently-scaled monitor. What WPF does
    /// not do is keep a restored window reachable: the previous
    /// logic ignored negative coordinates (a monitor left of / above
    /// the primary was forgotten) and only reset a window that
    /// started past the virtual screen's size, so unplugging a
    /// monitor could strand the window off-screen. The helpers here
    /// validate the saved rectangle against the current virtual
    /// screen, require a usable slice of it to be visible, and can
    /// fit the window into the working area of the monitor it is
    /// actually on (converted from physical pixels through the
    /// window's own transform, which is what makes mixed-DPI setups
    /// come out right).
    /// </summary>
    internal static class WindowPlacementHelper
    {
        private const string LOG_IDENT = "WindowPlacementHelper";

        // at least this much of the window (title bar included) must
        // be inside the virtual screen for a restore to be usable
        private const double MinVisibleWidth = 160;
        private const double MinVisibleHeight = 48;

        public static Rect VirtualScreen => new(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);

        /// <summary>
        /// Apply a saved placement, clamped to the monitors that
        /// exist right now. Returns false when there was no usable
        /// saved placement (the window keeps its XAML defaults and
        /// centre-screen startup).
        /// </summary>
        public static bool Restore(Window window, Models.Persistable.WindowState state)
        {
            try
            {
                double width = state.Width;
                double height = state.Height;

                if (width > 0)
                    window.Width = Math.Max(window.MinWidth, Math.Min(width, VirtualScreen.Width));

                if (height > 0)
                    window.Height = Math.Max(window.MinHeight, Math.Min(height, VirtualScreen.Height));

                if (state.Width <= 0 && state.Height <= 0
                    && state.Left == 0 && state.Top == 0)
                    return false;

                var rect = new Rect(state.Left, state.Top,
                    window.Width, window.Height);
                Rect clamped = ClampIntoVirtualScreen(rect);

                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = clamped.Left;
                window.Top = clamped.Top;

                if (state.IsMaximized)
                    window.WindowState = System.Windows.WindowState.Maximized;

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to restore the window placement");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        /// <summary>
        /// Pull a rectangle back so a usable part of it is on the
        /// current virtual screen. A rectangle already sufficiently
        /// visible (including on a monitor with negative coordinates)
        /// is returned unchanged.
        /// </summary>
        public static Rect ClampIntoVirtualScreen(Rect rect)
        {
            Rect screen = VirtualScreen;

            double visibleWidth = Math.Min(rect.Right, screen.Right) - Math.Max(rect.Left, screen.Left);
            double visibleHeight = Math.Min(rect.Bottom, screen.Bottom) - Math.Max(rect.Top, screen.Top);

            if (visibleWidth >= Math.Min(MinVisibleWidth, rect.Width)
                && visibleHeight >= Math.Min(MinVisibleHeight, rect.Height)
                && rect.Top >= screen.Top - 4)
                return rect;

            double width = Math.Min(rect.Width, screen.Width);
            double height = Math.Min(rect.Height, screen.Height);

            double left = Math.Clamp(rect.Left, screen.Left, Math.Max(screen.Left, screen.Right - MinVisibleWidth));
            double top = Math.Clamp(rect.Top, screen.Top, Math.Max(screen.Top, screen.Bottom - MinVisibleHeight));

            // a rectangle that was entirely off-screen is centred on
            // the primary work area instead of hugging an edge
            if (visibleWidth <= 0 || visibleHeight <= 0)
            {
                Rect work = SystemParameters.WorkArea;
                left = work.Left + Math.Max(0, (work.Width - width) / 2);
                top = work.Top + Math.Max(0, (work.Height - height) / 2);
            }

            return new Rect(left, top, width, height);
        }

        /// <summary>
        /// Record the current placement. A maximised window records
        /// its restore bounds (so un-maximising returns to the right
        /// place) plus the maximised flag.
        /// </summary>
        public static void Capture(Window window, Models.Persistable.WindowState state)
        {
            try
            {
                if (window.WindowState == System.Windows.WindowState.Minimized)
                    return; // bounds are meaningless (-32000) minimised

                state.IsMaximized = window.WindowState == System.Windows.WindowState.Maximized;

                Rect bounds = state.IsMaximized
                    ? window.RestoreBounds
                    : new Rect(window.Left, window.Top, window.Width, window.Height);

                if (!bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0)
                {
                    state.Left = bounds.Left;
                    state.Top = bounds.Top;
                    state.Width = bounds.Width;
                    state.Height = bounds.Height;
                }

                state.DpiScale = VisualTreeHelper.GetDpi(window).PixelsPerDip;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to capture the window placement");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>
        /// Fit the window inside the working area of the monitor it
        /// is currently on. The monitor's working area comes from
        /// WinForms in physical pixels and is converted through the
        /// window's device transform, so the result is correct on a
        /// secondary monitor running at a different scaling factor.
        /// </summary>
        public static void FitToCurrentMonitor(Window window)
        {
            try
            {
                if (window.WindowState == System.Windows.WindowState.Maximized)
                    window.WindowState = System.Windows.WindowState.Normal;

                var handle = new WindowInteropHelper(window).Handle;
                var screen = System.Windows.Forms.Screen.FromHandle(handle);
                var area = screen.WorkingArea;

                var source = PresentationSource.FromVisual(window);
                Matrix fromDevice = source?.CompositionTarget?.TransformFromDevice
                    ?? Matrix.Identity;

                Point topLeft = fromDevice.Transform(new Point(area.Left, area.Top));
                Point bottomRight = fromDevice.Transform(new Point(area.Right, area.Bottom));
                var work = new Rect(topLeft, bottomRight);

                window.Width = Math.Clamp(window.Width, window.MinWidth, Math.Max(window.MinWidth, work.Width));
                window.Height = Math.Clamp(window.Height, window.MinHeight, Math.Max(window.MinHeight, work.Height));
                window.Left = Math.Clamp(window.Left, work.Left, Math.Max(work.Left, work.Right - window.Width));
                window.Top = Math.Clamp(window.Top, work.Top, Math.Max(work.Top, work.Bottom - window.Height));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to fit the window to its monitor");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>
        /// After a DPI change (window dragged to a monitor with a
        /// different scaling factor, or the scaling factor changed),
        /// make sure the resized window is still reachable.
        /// </summary>
        public static void OnDpiChanged(Window window)
        {
            try
            {
                if (window.WindowState != System.Windows.WindowState.Normal)
                    return;

                var rect = new Rect(window.Left, window.Top, window.Width, window.Height);
                Rect clamped = ClampIntoVirtualScreen(rect);

                window.Left = clamped.Left;
                window.Top = clamped.Top;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to adjust the window after a DPI change");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public static int CurrentDpiPercent(Window window) =>
            (int)Math.Round(VisualTreeHelper.GetDpi(window).PixelsPerDip * 100);

        public static int MonitorCount => System.Windows.Forms.Screen.AllScreens.Length;

        public static string MonitorSummary =>
            String.Join(", ", System.Windows.Forms.Screen.AllScreens.Select(screen =>
                $"{screen.Bounds.Width}x{screen.Bounds.Height}{(screen.Primary ? " *" : "")}"));
    }
}
