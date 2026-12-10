namespace Seastrap.Utility
{
    /// <summary>
    /// Portable mode (item 93): keep all Tide data next to the executable
    /// instead of the installed location recorded in the registry.
    ///
    /// Activation is explicit and local only: either the -portable flag or
    /// a marker file named "Tide.portable" beside the exe. A roblox:
    /// protocol invocation goes through the -protocol-* flags, which
    /// make LaunchSettings ignore every other flag (a quote inside the
    /// URI could otherwise append -portable), and the marker must
    /// already exist on disk, so a website cannot switch a normal
    /// install into portable mode. Data lives in a "TideData" folder beside the exe
    /// (not loose beside it), so the folder stays tidy and the existing
    /// implicit-install detection in App is not confused by it.
    ///
    /// Secrets do not become portable or plaintext here: account
    /// cookies, API keys and the update password are only ever stored
    /// as CookieVault blobs (TPM-bound, or DPAPI + Credential Manager
    /// entropy), so a copied TideData folder cannot be decrypted on
    /// another machine or by another user. The folder does inherit
    /// the exe folder's ACLs, though: do not put a portable copy in a
    /// folder other local users can write to, because write access to
    /// TideData (settings, plugins, mods) is effectively control of
    /// the next Tide launch.
    /// </summary>
    internal static class PortableMode
    {
        public const string MarkerFileName = "Tide.portable";
        public const string DataFolderName = "TideData";

        private static readonly object ResolveLock = new();
        private static bool _resolved;
        private static bool _active;
        private static string? _dataDirectory;

        public static bool IsActive
        {
            get
            {
                TryResolve(out _);
                return _active;
            }
        }

        public static string? DataDirectory
        {
            get
            {
                TryResolve(out string? directory);
                return directory;
            }
        }

        /// <summary>
        /// Resolve the portable data directory, or return false when
        /// portable mode is not requested or the exe folder is not
        /// writable (e.g. Program Files). Failing closed to the normal
        /// installed location is deliberate: silently writing half the
        /// data somewhere else would split the user's state.
        ///
        /// The outcome is resolved once per process: re-resolving on
        /// every access would let a marker file appearing mid-run
        /// flip child processes into portable mode while this process
        /// keeps using the installed data folder.
        /// </summary>
        public static bool TryResolve(out string? dataDirectory)
        {
            lock (ResolveLock)
            {
                if (_resolved)
                {
                    dataDirectory = _dataDirectory;
                    return _active;
                }

                // LaunchSettings is assigned before anything may ask,
                // but never cache a negative answer from before that:
                // a -portable flag not yet parsed must not be lost
                bool launchSettingsReady = App.LaunchSettings is not null;
                bool requested = App.LaunchSettings?.PortableFlag.Active == true;
                string? exeDir = Path.GetDirectoryName(Paths.DistributablePath);

                if (String.IsNullOrEmpty(exeDir))
                {
                    dataDirectory = null;
                    return false;
                }

                string markerPath = Path.Combine(exeDir, MarkerFileName);

                if (!requested && !File.Exists(markerPath))
                {
                    if (launchSettingsReady)
                    {
                        _resolved = true;
                        _active = false;
                        _dataDirectory = null;
                    }

                    dataDirectory = null;
                    return false;
                }

                // a linked marker or data folder could redirect all
                // of Tide's state (settings with vault blobs, logs,
                // versions, plugins) into an arbitrary folder,
                // including the installed copy's data folder
                if (!requested && IsReparsePoint(markerPath))
                {
                    App.Logger.WriteLine("PortableMode", "Portable marker is a link, refusing portable mode and using the installed location");
                    _resolved = true;
                    _active = false;
                    _dataDirectory = null;
                    dataDirectory = null;
                    return false;
                }

                string candidate = Path.Combine(exeDir, DataFolderName);

                try
                {
                    if (IsReparsePoint(candidate))
                    {
                        App.Logger.WriteLine("PortableMode", $"Portable data folder '{candidate}' is a link, refusing portable mode and using the installed location");
                        _resolved = true;
                        _active = false;
                        _dataDirectory = null;
                        dataDirectory = null;
                        return false;
                    }

                    Directory.CreateDirectory(candidate);

                    if (IsReparsePoint(candidate))
                        throw new IOException("Portable data folder became a link during creation");

                    // writability probe: a folder can exist yet be
                    // read-only. Unique name + CreateNew so a
                    // pre-planted link at a predictable probe name
                    // cannot redirect the write onto another file.
                    string probe = Path.Combine(candidate, $".tide-portable-probe-{Guid.NewGuid():N}");
                    try
                    {
                        using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write))
                            stream.WriteByte((byte)'k');
                    }
                    finally
                    {
                        try { if (File.Exists(probe)) File.Delete(probe); }
                        catch (Exception deleteEx) { App.Logger.WriteLine("PortableMode", $"Could not delete the portable writability probe: {deleteEx.Message}"); }
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine("PortableMode", $"Portable data folder '{candidate}' is not writable, falling back to the installed location");
                    App.Logger.WriteException("PortableMode", ex);
                    _resolved = true;
                    _active = false;
                    _dataDirectory = null;
                    dataDirectory = null;
                    return false;
                }

                _resolved = true;
                _active = true;
                _dataDirectory = candidate;
                dataDirectory = candidate;
                return true;
            }
        }

        private static bool IsReparsePoint(string path)
        {
            try
            {
                return (File.Exists(path) || Directory.Exists(path))
                    && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception)
            {
                // if the attributes cannot even be read, treat the
                // path as unsafe rather than following it blindly;
                // the caller's writability probe will fail closed
                return File.Exists(path) || Directory.Exists(path);
            }
        }
    }
}
