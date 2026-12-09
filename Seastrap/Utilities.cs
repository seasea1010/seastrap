using Seastrap.AppData;
using System.ComponentModel;

namespace Seastrap
{
    static class Utilities
    {
        // extensions ShellExecute may hand to the shell: documents and
        // images only. Anything executable or scriptable (.exe, .bat,
        // .cmd, .ps1, .lnk, .msi, .hta, .url, .html, .svg, ...) is
        // refused, so a crafted link or path can never turn a click in
        // Tide into running a program
        private static readonly HashSet<string> ShellExecuteSafeExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".log", ".txt", ".md", ".json", ".xml", ".csv",
            ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico",
            ".pdf"
        };

        /// <summary>
        /// Opens a web page or a local file/folder with the shell.
        /// Only http/https URLs, existing local directories, and
        /// existing local files with a safe (non-executable) extension
        /// are opened; anything else is refused and logged instead of
        /// being handed to the shell. Callers are UI click handlers, so
        /// a refused target is a no-op rather than an exception.
        /// </summary>
        public static void ShellExecute(string? website)
        {
            if (String.IsNullOrWhiteSpace(website))
                return;

            string? target = ValidateShellExecuteTarget(website.Trim());

            if (target == null)
                return;

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = target,
                    UseShellExecute = true
                });
            }
            catch (Win32Exception ex)
            {
                // lmfao

                if (ex.NativeErrorCode != (int)ErrorCode.CO_E_APPNOTFOUND)
                    throw;

                Process.Start(new ProcessStartInfo
                {
                    // absolute System32 path: a bare "rundll32.exe" would
                    // be resolved through the search path, where a planted
                    // copy could win
                    FileName = Path.Combine(Environment.SystemDirectory, "rundll32.exe"),
                    // quoted: an unquoted URL/path with spaces would be
                    // split into extra rundll32 arguments. the validated
                    // target never contains a quote
                    Arguments = "shell32,OpenAs_RunDLL \"" + target + "\""
                });
            }
        }

        /// <summary>
        /// Opens a folder in Explorer, or reveals a file in its folder
        /// when <paramref name="select"/> is set. Uses the absolute
        /// %WINDIR%\explorer.exe path (a bare "explorer.exe" would be
        /// resolved through the current directory / PATH, where a
        /// planted copy could win) and quotes the target as a single
        /// argument, so a path containing spaces or commas cannot
        /// split into extra Explorer switches. Targets containing a
        /// quote or control characters are refused and logged.
        /// </summary>
        public static void OpenInExplorer(string? path, bool select = false)
        {
            const string LOG_IDENT = "Utilities::OpenInExplorer";

            if (String.IsNullOrWhiteSpace(path))
                return;

            string target = path.Trim();

            if (target.Any(c => c == '"' || Char.IsControl(c)))
            {
                App.Logger.WriteLine(LOG_IDENT, "Refusing to open a path containing quote/control characters in Explorer");
                return;
            }

            string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            if (String.IsNullOrEmpty(windowsDir))
                windowsDir = Environment.SystemDirectory;

            Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(windowsDir, "explorer.exe"),
                Arguments = select ? $"/select,\"{target}\"" : $"\"{target}\"",
                UseShellExecute = false
            });
        }

        /// <summary>
        /// Returns the normalized target ShellExecute may open, or null
        /// (after logging why, without logging the target itself, which
        /// may carry tokens in a query string) if it must be refused.
        /// </summary>
        private static string? ValidateShellExecuteTarget(string target)
        {
            const string LOG_IDENT = "Utilities::ShellExecute";

            if (target.IndexOfAny(new[] { '"', '\0', '\r', '\n' }) != -1)
            {
                App.Logger.WriteLine(LOG_IDENT, "Refusing to open a target containing quote/control characters");
                return null;
            }

            // anything URI-shaped must be a plain http/https URL
            if (target.Contains("://"))
            {
                if (target.Any(c => c <= ' ')
                    || !Uri.TryCreate(target, UriKind.Absolute, out Uri? uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                    || uri.Host.Length == 0
                    || uri.UserInfo.Length != 0)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Refusing to open a non-http(s) or malformed URL");
                    return null;
                }

                return uri.AbsoluteUri;
            }

            // local path: no UNC (a network share is not local), no
            // scheme/drive-relative/ADS colon other than "X:\"
            bool hasDrivePrefix = target.Length >= 3
                && Char.IsLetter(target[0]) && target[1] == ':'
                && (target[2] == '\\' || target[2] == '/');

            if (target.StartsWith("\\\\") || target.StartsWith("//")
                || (target.Contains(':') && !hasDrivePrefix))
            {
                App.Logger.WriteLine(LOG_IDENT, "Refusing to open a UNC or scheme-like path");
                return null;
            }

            string fullPath;

            try
            {
                fullPath = Path.GetFullPath(target);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                App.Logger.WriteLine(LOG_IDENT, "Refusing to open an unparsable path");
                return null;
            }

            // Windows strips trailing dots/spaces when opening, so
            // "evil.exe." or "evil.exe " must be judged as ".exe"
            // (a drive root like "C:\" is left alone)
            if (fullPath.Length > 3)
                fullPath = fullPath.TrimEnd('.', ' ');

            if (fullPath.IndexOf(':', 2) != -1)
            {
                App.Logger.WriteLine(LOG_IDENT, "Refusing to open a path with an alternate data stream");
                return null;
            }

            if (Directory.Exists(fullPath))
                return fullPath;

            if (!File.Exists(fullPath))
            {
                App.Logger.WriteLine(LOG_IDENT, "Refusing to open a path that does not exist");
                return null;
            }

            string extension = Path.GetExtension(fullPath);

            if (!ShellExecuteSafeExtensions.Contains(extension))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Refusing to open a local file with extension '{extension}'");
                return null;
            }

            return fullPath;
        }

        public static Version GetVersionFromString(string version)
        {
            if (version.StartsWith('v'))
                version = version[1..];

            // strip any suffix from the first '-' onward, e.g. the release tag
            // format "1.2.4-build124" is just version 1.2.4
            int dashIdx = version.IndexOf('-');
            if (dashIdx != -1)
                version = version[..dashIdx];

            int idx = version.IndexOf('+'); // commit info
            if (idx != -1)
                version = version[..idx];

            return new Version(version);
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="versionStr1"></param>
        /// <param name="versionStr2"></param>
        /// <returns>
        /// Result of System.Version.CompareTo <br />
        /// -1: version1 &lt; version2 <br />
        ///  0: version1 == version2 <br />
        ///  1: version1 &gt; version2
        /// </returns>
        public static VersionComparison CompareVersions(string versionStr1, string versionStr2)
        {
            // never throws: an unparsable version is treated as Equal, which
            // callers must not mistake for proof that an update exists. callers
            // that need to tell a parse failure apart from a genuine Equal
            // should use TryCompareVersions instead.
            TryCompareVersions(versionStr1, versionStr2, out VersionComparison result);

            return result;
        }

        /// <summary>
        /// Compares two version strings like <see cref="CompareVersions"/>, but
        /// returns false (with <paramref name="result"/> set to Equal) instead of
        /// throwing when either string cannot be parsed.
        /// </summary>
        public static bool TryCompareVersions(string versionStr1, string versionStr2, out VersionComparison result)
        {
            try
            {
                var version1 = GetVersionFromString(versionStr1);
                var version2 = GetVersionFromString(versionStr2);

                result = (VersionComparison)version1.CompareTo(version2);
                return true;
            }
            catch (Exception)
            {
                // temporary diagnostic log for the issue described here:
                // https://github.com/bloxstraplabs/bloxstrap/issues/3193
                // the problem is that this happens only on upgrade, so my only hope of catching this is bug reports following the next release

                App.Logger.WriteLine("Utilities::CompareVersions", "An exception occurred when comparing versions");
                App.Logger.WriteLine("Utilities::CompareVersions", $"versionStr1={versionStr1} versionStr2={versionStr2}");

                result = VersionComparison.Equal;
                return false;
            }
        }

        /// <summary>
        /// Parses the input version string and prints if fails
        /// </summary>
        public static Version? ParseVersionSafe(string versionStr)
        {
            const string LOG_IDENT = "Utilities::ParseVersionSafe";

            if (!Version.TryParse(versionStr, out Version? version))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to convert {versionStr} to a valid Version type.");
                return version;
            }

            return version;
        }

        public static string GetRobloxVersionStr(IAppData data)
        {
            string playerLocation = data.ExecutablePath;

            if (!File.Exists(playerLocation))
                return "";

            FileVersionInfo versionInfo = FileVersionInfo.GetVersionInfo(playerLocation);

            if (versionInfo.ProductVersion is null)
                return "";

            return versionInfo.ProductVersion.Replace(", ", ".");
        }

        public static string GetRobloxVersionStr(bool studio)
        {
            IAppData data = studio ? new RobloxStudioData() : new RobloxPlayerData();

            return GetRobloxVersionStr(data);
        }

        public static Version? GetRobloxVersion(IAppData data)
        {
            string str = GetRobloxVersionStr(data);
            return ParseVersionSafe(str);
        }

        public static Process[] GetProcessesSafe()
        {
            const string LOG_IDENT = "Utilities::GetProcessesSafe";

            try
            {
                return Process.GetProcesses();
            }
            catch (ArithmeticException ex) // thanks microsoft
            {
                App.Logger.WriteLine(LOG_IDENT, $"Unable to fetch processes!");
                App.Logger.WriteException(LOG_IDENT, ex);
                return Array.Empty<Process>(); // can we retry?
            }
        }

        public static bool DoesMutexExist(string name)
        {
            try
            {
                Mutex.OpenExisting(name).Close();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void KillBackgroundUpdater()
        {
            using EventWaitHandle handle = new EventWaitHandle(false, EventResetMode.AutoReset, "Seastrap-BackgroundUpdaterKillEvent");
            handle.Set();
        }
    }
}
