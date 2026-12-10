using System.Runtime.InteropServices;
using System.Text;

namespace Seastrap.Utility
{
    public enum GameShortcutCreateStatus
    {
        Created,
        AlreadyExists
    }

    public class GameShortcutCreateResult
    {
        public GameShortcutCreateStatus Status { get; internal set; }

        /// <summary>Full path of the .lnk file (created, or already present).</summary>
        public string ShortcutPath { get; internal set; } = string.Empty;

        public string FileName => Path.GetFileName(ShortcutPath);

        public bool Created => Status == GameShortcutCreateStatus.Created;
    }

    /// <summary>
    /// Creates true Windows shell-link (.lnk) desktop shortcuts for
    /// individual Roblox games — not .url internet shortcuts.
    ///
    /// The shortcut targets the Tide executable with a single argument,
    /// the roblox:// deeplink for the place
    /// (roblox://experiences/start?placeId=...), which LaunchSettings
    /// already accepts as a player launch. The working directory is the
    /// Tide install folder and the icon is the Tide executable's own
    /// icon. No authentication ticket or code of any kind is baked into
    /// the file (tickets are short-lived); the join relies on the Roblox
    /// Player's own session, exactly like favorites launching.
    ///
    /// Overwriting is explicit: when the target file already exists and
    /// <c>overwrite</c> is false, nothing is modified and the result
    /// reports <see cref="GameShortcutCreateStatus.AlreadyExists"/> so the
    /// caller can ask the user and retry with <c>overwrite: true</c>.
    /// Use <see cref="GetDesktopShortcutPath"/>/<see cref="DesktopShortcutExists"/>
    /// to check (and to name the file in a confirmation prompt) before
    /// creating. I/O and COM failures throw.
    /// </summary>
    public static class GameShortcutService
    {
        // keep the file name comfortably inside filesystem limits even
        // with a long desktop path; game names longer than this are
        // truncated for the file name only
        private const int MaxFileNameLength = 100;

        private static readonly HashSet<string> ReservedFileNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
            "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³"
        };

        /// <summary>The deeplink argument a game shortcut passes to Tide.</summary>
        public static string BuildLaunchArgument(long placeId)
        {
            if (placeId <= 0)
                throw new ArgumentOutOfRangeException(nameof(placeId));

            // placeId is a long, so it can only ever render as digits;
            // there is nothing here a game name could smuggle into
            return $"roblox://experiences/start?placeId={placeId}";
        }

        /// <summary>
        /// The sanitized .lnk file name for a game, e.g. for display in an
        /// overwrite-confirmation prompt.
        /// </summary>
        public static string GetShortcutFileName(long placeId, string? gameName)
        {
            if (placeId <= 0)
                throw new ArgumentOutOfRangeException(nameof(placeId));

            return SanitizeFileName(gameName, placeId) + ".lnk";
        }

        /// <summary>Full path the desktop shortcut for this game would occupy.</summary>
        public static string GetDesktopShortcutPath(long placeId, string? gameName)
        {
            return Path.Combine(Paths.Desktop, GetShortcutFileName(placeId, gameName));
        }

        public static bool DesktopShortcutExists(long placeId, string? gameName)
        {
            return File.Exists(GetDesktopShortcutPath(placeId, gameName));
        }

        /// <summary>Create a desktop shortcut for a game (favorite/history row).</summary>
        public static GameShortcutCreateResult CreateDesktopShortcut(long placeId, string? gameName, bool overwrite = false)
        {
            return CreateShortcut(placeId, gameName, Paths.Desktop, overwrite);
        }

        /// <summary>Create a desktop shortcut for a favorite game.</summary>
        public static GameShortcutCreateResult CreateDesktopShortcut(FavoriteGame favorite, bool overwrite = false)
        {
            if (favorite is null)
                throw new ArgumentNullException(nameof(favorite));

            return CreateDesktopShortcut(favorite.PlaceId, favorite.Name, overwrite);
        }

        /// <summary>
        /// Create a desktop shortcut for a play-history entry. History
        /// entries do not store the game name, so pass the resolved name
        /// when the caller has one; otherwise a place-id fallback name is
        /// used. A stored session access code is never put in the
        /// shortcut.
        /// </summary>
        public static GameShortcutCreateResult CreateDesktopShortcut(ActivityHistoryEntry entry, string? gameName = null, bool overwrite = false)
        {
            if (entry is null)
                throw new ArgumentNullException(nameof(entry));

            return CreateDesktopShortcut(entry.PlaceId, gameName, overwrite);
        }

        /// <summary>
        /// Create a game shortcut in a specific folder. The folder is
        /// created if it does not exist yet.
        /// </summary>
        public static GameShortcutCreateResult CreateShortcut(long placeId, string? gameName, string destinationDirectory, bool overwrite = false)
        {
            const string LOG_IDENT = "GameShortcutService::CreateShortcut";

            if (placeId <= 0)
                throw new ArgumentOutOfRangeException(nameof(placeId));

            if (String.IsNullOrWhiteSpace(destinationDirectory))
                throw new ArgumentException("Destination directory is empty", nameof(destinationDirectory));

            string directory = Path.GetFullPath(destinationDirectory);
            string shortcutPath = Path.GetFullPath(Path.Combine(directory, GetShortcutFileName(placeId, gameName)));

            // the file name is sanitized, so this can only fail if the
            // destination itself was crafted; never write outside it
            if (!shortcutPath.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Refusing to create a shortcut outside the destination directory");

            if (File.Exists(shortcutPath) && !overwrite)
            {
                return new GameShortcutCreateResult
                {
                    Status = GameShortcutCreateStatus.AlreadyExists,
                    ShortcutPath = shortcutPath
                };
            }

            Directory.CreateDirectory(directory);

            string targetPath = GetTideExecutablePath();
            string workingDirectory = Path.GetDirectoryName(targetPath) ?? directory;
            string arguments = $"\"{BuildLaunchArgument(placeId)}\"";

            // bake in the instance selected at creation time: a game
            // shortcut created for one instance must not silently
            // switch to another just because the selection changed
            // later. If that instance is deleted afterwards, the
            // bootstrapper falls back to the saved selection
            string selectedInstanceId = App.Settings.Prop.SelectedInstanceId ?? String.Empty;

            if (!String.IsNullOrEmpty(selectedInstanceId)
                && InstanceManager.LoadAll().Any(x => String.Equals(x.Id, selectedInstanceId, StringComparison.OrdinalIgnoreCase)))
            {
                arguments += $" -instance {selectedInstanceId}";
            }
            string description = BuildDescription(placeId, gameName);

            // write beside the destination first, then move into place, so
            // a failure halfway can never leave a truncated .lnk behind
            // (or destroy the existing shortcut when overwriting)
            string tempPath = Path.Combine(directory, $".tide-shortcut-{Guid.NewGuid():N}.lnk");

            try
            {
                WriteShellLink(tempPath, targetPath, arguments, workingDirectory, description);

                if (!File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
                    throw new IOException("The shortcut file was not created");

                try
                {
                    File.Move(tempPath, shortcutPath, overwrite);
                }
                catch (IOException) when (!overwrite && File.Exists(shortcutPath))
                {
                    // another process created it between the check above
                    // and the move; report it like the pre-check does
                    return new GameShortcutCreateResult
                    {
                        Status = GameShortcutCreateStatus.AlreadyExists,
                        ShortcutPath = shortcutPath
                    };
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // a leftover temp file is cosmetic; never mask the
                    // real result or failure with a cleanup error
                }
            }

            App.Logger.WriteLine(LOG_IDENT, $"Created desktop shortcut for place {placeId}");

            return new GameShortcutCreateResult
            {
                Status = GameShortcutCreateStatus.Created,
                ShortcutPath = shortcutPath
            };
        }

        /// <summary>
        /// The installed Tide executable when known, so the shortcut keeps
        /// working even if it was created from a differently-located
        /// running copy; otherwise the running executable itself.
        /// </summary>
        private static string GetTideExecutablePath()
        {
            if (Paths.Initialized && !String.IsNullOrEmpty(Paths.Application) && File.Exists(Paths.Application))
                return Paths.Application;

            return Paths.DistributablePath;
        }

        private static string BuildDescription(long placeId, string? gameName)
        {
            string name = CleanDisplayText(gameName);

            if (String.IsNullOrEmpty(name))
                name = String.Format(Strings.Menu_Games_DesktopShortcut_FallbackName, placeId);

            string description = String.Format(Strings.Menu_Games_DesktopShortcut_Description, name);

            // shell-link descriptions are length-limited; truncate
            // without splitting a surrogate pair
            if (description.Length > 260)
            {
                description = description[..260];

                if (Char.IsHighSurrogate(description[^1]))
                    description = description[..^1];
            }

            return description;
        }

        private static string CleanDisplayText(string? text)
        {
            if (String.IsNullOrWhiteSpace(text))
                return string.Empty;

            var builder = new StringBuilder(text.Length);

            foreach (char c in text)
                builder.Append(Char.IsControl(c) ? ' ' : c);

            return builder.ToString().Trim();
        }

        /// <summary>
        /// Turn a game name into a safe Windows file name (without the
        /// .lnk extension): invalid and control characters become spaces,
        /// whitespace is collapsed, trailing dots/spaces and a trailing
        /// .lnk are stripped, reserved device names and empty results
        /// fall back to a place-id name, and the result is length-capped
        /// without splitting a surrogate pair.
        /// </summary>
        internal static string SanitizeFileName(string? gameName, long placeId)
        {
            string fallback = String.Format(Strings.Menu_Games_DesktopShortcut_FallbackName, placeId);

            if (String.IsNullOrWhiteSpace(gameName))
                return fallback;

            var invalid = new HashSet<char>(Path.GetInvalidFileNameChars());
            var builder = new StringBuilder(gameName.Length);
            bool lastWasSpace = false;

            foreach (char c in gameName)
            {
                if (invalid.Contains(c) || Char.IsControl(c) || Char.IsWhiteSpace(c))
                {
                    if (!lastWasSpace && builder.Length > 0)
                        builder.Append(' ');

                    lastWasSpace = true;
                    continue;
                }

                builder.Append(c);
                lastWasSpace = false;
            }

            string name = builder.ToString().Trim().TrimEnd('.', ' ');

            // a game literally named "Foo.lnk" must not become "Foo.lnk.lnk"
            while (name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                name = name[..^4].TrimEnd('.', ' ');

            // leading dots make hidden-ish, confusing names on the desktop
            name = name.TrimStart('.', ' ');

            if (name.Length > MaxFileNameLength)
            {
                name = name[..MaxFileNameLength].TrimEnd('.', ' ');

                if (name.Length > 0 && Char.IsHighSurrogate(name[^1]))
                    name = name[..^1].TrimEnd('.', ' ');
            }

            if (String.IsNullOrWhiteSpace(name))
                return fallback;

            // reserved device names are reserved with any extension, so
            // check the stem before the first dot as well as the whole name
            string stem = name.Split('.')[0].TrimEnd('.', ' ');

            if (ReservedFileNames.Contains(name) || ReservedFileNames.Contains(stem))
                return fallback;

            return name;
        }

        #region Shell link writing (COM)

        /// <summary>
        /// Write a real .lnk via IShellLinkW/IPersistFile — the same
        /// mechanism Explorer uses — so target, arguments, working
        /// directory, description, and icon are all first-class fields.
        /// Runs on an STA thread when the caller is not already on one.
        /// </summary>
        private static void WriteShellLink(string shortcutPath, string targetPath, string arguments, string workingDirectory, string description)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                WriteShellLinkCore(shortcutPath, targetPath, arguments, workingDirectory, description);
                return;
            }

            Exception? failure = null;

            var thread = new Thread(() =>
            {
                try
                {
                    WriteShellLinkCore(shortcutPath, targetPath, arguments, workingDirectory, description);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (failure is not null)
                throw failure;
        }

        private static void WriteShellLinkCore(string shortcutPath, string targetPath, string arguments, string workingDirectory, string description)
        {
            object? shellLinkObject = null;

            try
            {
                shellLinkObject = new ShellLinkObject();
                var shellLink = (IShellLinkW)shellLinkObject;

                Marshal.ThrowExceptionForHR(shellLink.SetPath(targetPath));
                Marshal.ThrowExceptionForHR(shellLink.SetArguments(arguments));
                Marshal.ThrowExceptionForHR(shellLink.SetWorkingDirectory(workingDirectory));
                Marshal.ThrowExceptionForHR(shellLink.SetDescription(description));

                // icon = the Tide executable itself (first icon resource)
                Marshal.ThrowExceptionForHR(shellLink.SetIconLocation(targetPath, 0));
                Marshal.ThrowExceptionForHR(shellLink.SetShowCmd(SW_SHOWNORMAL));

                var persistFile = (IPersistFile)shellLinkObject;

                Marshal.ThrowExceptionForHR(persistFile.Save(shortcutPath, true));
            }
            finally
            {
                if (shellLinkObject is not null && Marshal.IsComObject(shellLinkObject))
                {
                    try
                    {
                        Marshal.FinalReleaseComObject(shellLinkObject);
                    }
                    catch
                    {
                        // releasing is best-effort; the file is already
                        // written (or the real failure is already flying)
                    }
                }
            }
        }

        private const int SW_SHOWNORMAL = 1;

        [ComImport]
        [Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLinkObject
        {
        }

        [ComImport]
        [Guid("000214F9-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            [PreserveSig]
            int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);

            [PreserveSig]
            int GetIDList(out IntPtr ppidl);

            [PreserveSig]
            int SetIDList(IntPtr pidl);

            [PreserveSig]
            int GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);

            [PreserveSig]
            int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);

            [PreserveSig]
            int GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);

            [PreserveSig]
            int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);

            [PreserveSig]
            int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);

            [PreserveSig]
            int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);

            [PreserveSig]
            int GetHotkey(out ushort pwHotkey);

            [PreserveSig]
            int SetHotkey(ushort wHotkey);

            [PreserveSig]
            int GetShowCmd(out int piShowCmd);

            [PreserveSig]
            int SetShowCmd(int iShowCmd);

            [PreserveSig]
            int GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);

            [PreserveSig]
            int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);

            [PreserveSig]
            int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);

            [PreserveSig]
            int Resolve(IntPtr hwnd, uint fFlags);

            [PreserveSig]
            int SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        [ComImport]
        [Guid("0000010B-0000-0000-C000-000000000046")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPersistFile
        {
            [PreserveSig]
            int GetClassID(out Guid pClassID);

            [PreserveSig]
            int IsDirty();

            [PreserveSig]
            int Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);

            [PreserveSig]
            int Save([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);

            [PreserveSig]
            int SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName);

            [PreserveSig]
            int GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
        }

        #endregion
    }
}
