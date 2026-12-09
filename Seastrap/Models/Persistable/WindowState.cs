namespace Seastrap.Models.Persistable
{
    public class WindowState
    {
        // non-finite / negative sizes from a hand-edited State.json
        // read as "no saved size"; Left/Top may legitimately be
        // negative on multi-monitor setups, so only finiteness and
        // a generous bound are enforced there
        private static double Finite(double value, double fallback = 0)
            => Double.IsFinite(value) ? Math.Clamp(value, -100000, 100000) : fallback;

        private double _width;
        public double Width { get => _width; set => _width = Math.Max(0, Finite(value)); }

        private double _height;
        public double Height { get => _height; set => _height = Math.Max(0, Finite(value)); }

        private double _left;
        public double Left { get => _left; set => _left = Finite(value); }

        private double _top;
        public double Top { get => _top; set => _top = Finite(value); }

        /// <summary>Whether the window was maximised when closed;
        /// Left/Top/Width/Height then hold the restore bounds.</summary>
        public bool IsMaximized { get; set; }

        /// <summary>DPI scale (1.0 = 100%) when the placement was
        /// captured, for diagnostics across mixed-DPI monitors.</summary>
        private double _dpiScale;
        public double DpiScale { get => _dpiScale; set => _dpiScale = Math.Max(0, Finite(value)); }
    }
}
