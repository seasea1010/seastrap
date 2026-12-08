namespace Seastrap.Models.Persistable
{
    public class WindowState
    {
        public double Width { get; set; }

        public double Height { get; set; }

        public double Left { get; set; }

        public double Top { get; set; }

        /// <summary>Whether the window was maximised when closed;
        /// Left/Top/Width/Height then hold the restore bounds.</summary>
        public bool IsMaximized { get; set; }

        /// <summary>DPI scale (1.0 = 100%) when the placement was
        /// captured, for diagnostics across mixed-DPI monitors.</summary>
        public double DpiScale { get; set; }
    }
}
