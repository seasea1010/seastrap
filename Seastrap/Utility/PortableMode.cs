namespace Seastrap.Utility
{
    /// <summary>
    /// Portable mode (item 93): keep all Tide data next to the executable
    /// instead of the installed location recorded in the registry.
    ///
    /// Activation is explicit and local only: either the -portable flag or
    /// a marker file named "Tide.portable" beside the exe. A roblox:
    /// protocol invocation cannot add flags, and the marker must already
    /// exist on disk, so a website cannot switch a normal install into
    /// portable mode. Data lives in a "TideData" folder beside the exe
    /// (not loose beside it), so the folder stays tidy and the existing
    /// implicit-install detection in App is not confused by it.
    /// </summary>
    internal static class PortableMode
    {
        public const string MarkerFileName = "Tide.portable";
        public const string DataFolderName = "TideData";

        private static bool? _active;
        private static string? _dataDirectory;

        public static bool IsActive => _active ??= TryResolve(out _);

        public static string? DataDirectory
        {
            get
            {
                if (_dataDirectory is null)
                    TryResolve(out _dataDirectory);
                return _dataDirectory;
            }
        }

        /// <summary>
        /// Resolve the portable data directory, or return false when
        /// portable mode is not requested or the exe folder is not
        /// writable (e.g. Program Files). Failing closed to the normal
        /// installed location is deliberate: silently writing half the
        /// data somewhere else would split the user's state.
        /// </summary>
        public static bool TryResolve(out string? dataDirectory)
        {
            dataDirectory = null;

            bool requested = App.LaunchSettings?.PortableFlag.Active == true;
            string? exeDir = Path.GetDirectoryName(Paths.Process);

            if (String.IsNullOrEmpty(exeDir))
                return false;

            if (!requested && !File.Exists(Path.Combine(exeDir, MarkerFileName)))
                return false;

            string candidate = Path.Combine(exeDir, DataFolderName);

            try
            {
                Directory.CreateDirectory(candidate);

                // writability probe: a folder can exist yet be read-only
                string probe = Path.Combine(candidate, ".tide-portable-probe");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("PortableMode", $"Portable data folder '{candidate}' is not writable, falling back to the installed location");
                App.Logger.WriteException("PortableMode", ex);
                return false;
            }

            _active = true;
            _dataDirectory = candidate;
            dataDirectory = candidate;
            return true;
        }
    }
}
