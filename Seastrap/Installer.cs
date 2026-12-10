using Microsoft.Win32;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;

using Seastrap.UI.Elements.Dialogs;

namespace Seastrap
{
    internal class Installer
    {
        /// <summary>
        /// Should the release notes open when updating to this version?
        /// </summary>
        private const bool OpenReleaseNotes = false;
        /// <summary>
        /// Which version's release notes to open
        /// Leave blank to use the current version
        /// </summary>
        private const string ForcedReleaseNotesVersion = "2.11.2";

        private static string DesktopShortcut => Path.Combine(Paths.Desktop, $"{App.ProjectName}.lnk");

        private static string StartMenuShortcut => Path.Combine(Paths.WindowsStartMenu, $"{App.ProjectName}.lnk");

        public string InstallLocation = Path.Combine(Paths.LocalAppData, App.ProjectName);

        public bool ExistingDataPresent => File.Exists(Path.Combine(InstallLocation, "Settings.json"));

        public bool CreateDesktopShortcuts = true;

        public bool CreateStartMenuShortcuts = true;

        public bool EnableAnalytics = true;

        public bool IsImplicitInstall = false;

        public string InstallLocationError { get; set; } = "";

        private static bool _pendingDeleteFolder;
        private static string? _pendingDeleteBase;
        private static string? _pendingDeleteApplication;

        /// <summary>
        /// Starts the delayed self-delete recorded by DoUninstall.
        /// Called by the caller once its success dialog is done,
        /// right before terminating, so the countdown covers this
        /// process exiting instead of the user reading a dialog.
        /// </summary>
        public static void ScheduleDelayedUninstallDelete()
        {
            const string LOG_IDENT = "Installer::ScheduleDelayedUninstallDelete";

            if (_pendingDeleteBase is null || _pendingDeleteApplication is null)
                return;

            string basePath = _pendingDeleteBase;
            string applicationPath = _pendingDeleteApplication;
            bool deleteFolder = _pendingDeleteFolder;
            _pendingDeleteBase = null;
            _pendingDeleteApplication = null;

            try
            {
                // the paths travel in environment variables, never
                // interpolated into the command line: an install
                // folder whose name contains %VAR% would otherwise
                // be expanded by cmd and the delete would land on
                // whatever that variable points at
                string deleteCommand = deleteFolder
                    ? "del /Q \"%TIDE_UNINSTALL_BASE%\\*\" && rmdir \"%TIDE_UNINSTALL_BASE%\""
                    : "del /Q \"%TIDE_UNINSTALL_APP%\"";

                var deleteStartInfo = new ProcessStartInfo()
                {
                    // absolute path: a bare "cmd.exe" would be resolved
                    // through the current directory / PATH, where a
                    // planted cmd.exe could be picked up instead
                    FileName = Path.Combine(
                        String.IsNullOrEmpty(Paths.System) ? Environment.SystemDirectory : Paths.System,
                        "cmd.exe"),
                    Arguments = $"/c timeout 5 && {deleteCommand}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                deleteStartInfo.Environment["TIDE_UNINSTALL_BASE"] = basePath;
                deleteStartInfo.Environment["TIDE_UNINSTALL_APP"] = applicationPath;

                using var deleteProcess = Process.Start(deleteStartInfo);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not schedule the delayed uninstall delete; the executable remains and can be deleted manually");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public void DoInstall()
        {
            const string LOG_IDENT = "Installer::DoInstall";

            App.Logger.WriteLine(LOG_IDENT, "Beginning installation");

            // should've been created earlier from the write test anyway
            Directory.CreateDirectory(InstallLocation);

            Paths.Initialize(InstallLocation);

            if (!IsImplicitInstall && !String.Equals(Paths.DistributablePath, Paths.Application, StringComparison.OrdinalIgnoreCase))
            {
                Filesystem.AssertReadOnly(Paths.Application);

                try
                {
                    File.Copy(Paths.DistributablePath, Paths.Application, true);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Could not overwrite executable");
                    App.Logger.WriteException(LOG_IDENT, ex);

                    Frontend.ShowMessageBox(Strings.Installer_Install_CannotOverwrite, MessageBoxImage.Error);
                    App.Terminate(ErrorCode.ERROR_INSTALL_FAILURE);
                }
            }

            using (var uninstallKey = Registry.CurrentUser.CreateSubKey(App.UninstallKey))
            {
                uninstallKey.SetValueSafe("DisplayIcon", $"{Paths.Application},0");
                uninstallKey.SetValueSafe("DisplayName", App.ProjectName);

                uninstallKey.SetValueSafe("DisplayVersion", App.Version);

                if (uninstallKey.GetValue("InstallDate") is null)
                    uninstallKey.SetValueSafe("InstallDate", DateTime.Now.ToString("yyyyMMdd"));

                uninstallKey.SetValueSafe("InstallLocation", Paths.Base);
                uninstallKey.SetValueSafe("NoRepair", 1);
                uninstallKey.SetValueSafe("Publisher", App.ProjectOwner);
                uninstallKey.SetValueSafe("ModifyPath", $"\"{Paths.Application}\" -settings");
                uninstallKey.SetValueSafe("QuietUninstallString", $"\"{Paths.Application}\" -uninstall -quiet");
                uninstallKey.SetValueSafe("UninstallString", $"\"{Paths.Application}\" -uninstall");
            }

            // only register player, for the scenario where the user installs bloxstrap, closes it,
            // and then launches from the website expecting it to work
            // studio can be implicitly registered when it's first launched manually or if its configuration files are present
            WindowsRegistry.RegisterPlayer();

            if (App.IsStudioInstalled)
                WindowsRegistry.RegisterStudio();

            if (CreateDesktopShortcuts)
                Shortcut.Create(Paths.Application, "", DesktopShortcut);

            if (CreateStartMenuShortcuts)
                Shortcut.Create(Paths.Application, "", StartMenuShortcut);

            // existing configuration persisting from an earlier install
            bool hadExistingSettings = File.Exists(Path.Combine(InstallLocation, "Settings.json"));

            App.Settings.Load(false);
            App.State.Load(false);
            App.FastFlags.Load(false);

            // the installer's analytics checkbox defaults to on;
            // applying it over an existing install (an implicit
            // reinstall/migration, or reinstalling by hand) would
            // silently re-enable analytics the user turned off
            if (!hadExistingSettings)
                App.Settings.Prop.EnableAnalytics = EnableAnalytics;

            App.Settings.Save();

            App.Logger.WriteLine(LOG_IDENT, "Installation finished");

            if (!IsImplicitInstall)
                App.SendStat("installAction", "install");
        }

        private bool ValidateLocation()
        {
            // Only an absolute, canonical path may be installed to:
            // a relative path would resolve against whatever the
            // current directory happens to be at launch time.
            if (String.IsNullOrWhiteSpace(InstallLocation)
                || !Path.IsPathFullyQualified(InstallLocation))
                return false;

            string location;

            try
            {
                location = Path.GetFullPath(InstallLocation);
            }
            catch (Exception)
            {
                return false;
            }

            // unc path, just to be safe (GetFullPath keeps the \\ prefix)
            if (location.StartsWith("\\\\", StringComparison.Ordinal))
                return false;

            // prevent from installing to the root of a drive
            string? root = Path.GetPathRoot(location);

            if (String.IsNullOrEmpty(root)
                || String.Equals(location.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                                 root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                                 StringComparison.OrdinalIgnoreCase)
                || location.Length <= 3)
                return false;

            string[] segments = location.Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);

            // prevent from installing into the program files folder
            // (case-insensitive, whole segment: "program files" as a
            // substring both missed case variants and caught folders
            // that merely contain the words)
            if (segments.Any(x => String.Equals(x, "Program Files", StringComparison.OrdinalIgnoreCase)
                               || String.Equals(x, "Program Files (x86)", StringComparison.OrdinalIgnoreCase)))
                return false;

            // prevent from installing somewhere every local user can
            // write to (e.g. C:\\Users\\Public): another account could
            // then replace the executable that protocol handlers and
            // shortcuts point at
            string? publicFolder = Environment.GetEnvironmentVariable("PUBLIC");

            if (!String.IsNullOrEmpty(publicFolder))
            {
                string publicFull = Path.GetFullPath(publicFolder)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                if (String.Equals(location.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), publicFull, StringComparison.OrdinalIgnoreCase)
                    || location.StartsWith(publicFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            for (int i = 0; i + 1 < segments.Length; i++)
            {
                if (String.Equals(segments[i], "Users", StringComparison.OrdinalIgnoreCase)
                    && String.Equals(segments[i + 1], "Public", StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            if (location.StartsWith(Path.GetTempPath(), StringComparison.InvariantCultureIgnoreCase)
                || location.Contains("\\Temp\\", StringComparison.InvariantCultureIgnoreCase))
                return false;

            // prevent from installing to a onedrive folder
            if (location.Contains("OneDrive", StringComparison.InvariantCultureIgnoreCase))
                return false;

            // prevent from installing to an essential user profile folder (e.g. Documents, Downloads, Contacts idk)
            if (String.Compare(Directory.GetParent(location)?.FullName, Paths.UserProfile, StringComparison.InvariantCultureIgnoreCase) == 0)
                return false;

            // a reparse point (junction/symlink) at the install path
            // would silently redirect the install - and later the
            // uninstaller's recursive deletes - somewhere else entirely
            try
            {
                if ((Directory.Exists(location) || File.Exists(location))
                    && (File.GetAttributes(location) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            catch (Exception)
            {
                return false;
            }

            // downstream code (registry values, shortcuts, containment
            // checks) should only ever see the canonical form
            InstallLocation = location.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            return true;
        }

        public bool CheckInstallLocation()
        {
            // the same installer instance is reused across retries in the
            // install page; a stale error from a previous attempt must not
            // fail every later, corrected attempt
            InstallLocationError = "";

            if (string.IsNullOrEmpty(InstallLocation))
            {
                InstallLocationError = Strings.Menu_InstallLocation_NotSet;
            }
            else if (!ValidateLocation())
            {
                InstallLocationError = Strings.Menu_InstallLocation_CantInstall;
            }
            else
            {
                bool locationHasEntries = false;

                try
                {
                    locationHasEntries = Directory.Exists(InstallLocation)
                        && Directory.EnumerateFileSystemEntries(InstallLocation).Any();
                }
                catch (Exception ex)
                {
                    // an unreadable folder is an install-location
                    // error to show, not a crash of the installer
                    InstallLocationError = ex.Message;
                    return false;
                }

                if (!IsImplicitInstall
                    && !InstallLocation.EndsWith(App.ProjectName, StringComparison.InvariantCultureIgnoreCase)
                    && locationHasEntries)
                {
                    string suggestedChange = Path.Combine(InstallLocation, App.ProjectName);

                    MessageBoxResult result = Frontend.ShowMessageBox(
                        String.Format(Strings.Menu_InstallLocation_NotEmpty, suggestedChange),
                        MessageBoxImage.Warning,
                        MessageBoxButton.YesNoCancel,
                        MessageBoxResult.Yes
                    );

                    if (result == MessageBoxResult.Yes)
                        InstallLocation = suggestedChange;
                    else if (result == MessageBoxResult.Cancel || result == MessageBoxResult.None)
                        return false;
                }

                try
                {
                    // check if we can write to the directory (a bit hacky but eh)
                    // unique name: a fixed one would delete a pre-existing
                    // user file of that name in the chosen folder
                    string testFile = Path.Combine(InstallLocation, $"{App.ProjectName}WriteTest-{Guid.NewGuid():N}.txt");

                    Directory.CreateDirectory(InstallLocation);
                    File.WriteAllText(testFile, "");
                    File.Delete(testFile);
                }
                catch (UnauthorizedAccessException)
                {
                    InstallLocationError = Strings.Menu_InstallLocation_NoWritePerms;
                }
                catch (Exception ex)
                {
                    InstallLocationError = ex.Message;
                }
            }

            return String.IsNullOrEmpty(InstallLocationError);
        }

        public static void DoUninstall(bool keepData)
        {
            const string LOG_IDENT = "Installer::DoUninstall";

            var processes = new List<Process>();
            
            if (!String.IsNullOrEmpty(App.PlayerState.Prop.VersionGuid))
                processes.AddRange(Process.GetProcessesByName(App.RobloxPlayerAppName));

            if (App.IsStudioInstalled)
                processes.AddRange(Process.GetProcessesByName(App.RobloxStudioAppName));

            // prompt to shutdown roblox if its currently running
            if (processes.Any())
            {
                var result = Frontend.ShowMessageBox(
                    Strings.Bootstrapper_Uninstall_RobloxRunning,
                    MessageBoxImage.Information,
                    MessageBoxButton.OKCancel,
                    MessageBoxResult.OK
                );

                if (result != MessageBoxResult.OK)
                {
                    App.Terminate(ErrorCode.ERROR_CANCELLED);
                    return;
                }

                foreach (var process in processes)
                {
                    try
                    {
                        process.Kill();
                        process.WaitForExit(5000);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Failed to close process! {ex}");
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }
            }

            string robloxFolder = Path.Combine(Paths.LocalAppData, "Roblox");
            bool playerStillInstalled = true;
            bool studioStillInstalled = true;

            // check if stock bootstrapper is still installed
            using var playerKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\roblox-player");
            var playerFolder = playerKey?.GetValue("InstallLocation");

            if (playerKey is null || playerFolder is not string)
            {
                playerStillInstalled = false;

                WindowsRegistry.Unregister("roblox");
                WindowsRegistry.Unregister("roblox-player");
            }
            else
            {
                string playerPath = Path.Combine((string)playerFolder, "RobloxPlayerBeta.exe");

                WindowsRegistry.RegisterPlayer(playerPath, "%1");
            }

            using var studioKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\roblox-studio");
            var studioFolder = studioKey?.GetValue("InstallLocation");

            if (studioKey is null || studioFolder is not string)
            {
                studioStillInstalled = false;

                WindowsRegistry.Unregister("roblox-studio");
                WindowsRegistry.Unregister("roblox-studio-auth");

                WindowsRegistry.Unregister("Roblox.Place");
                WindowsRegistry.Unregister(".rbxl");
                WindowsRegistry.Unregister(".rbxlx");
            }
            else
            {
                string studioPath = Path.Combine((string)studioFolder, "RobloxStudioBeta.exe");
                string studioLauncherPath = Path.Combine((string)studioFolder, "RobloxStudioLauncherBeta.exe");

                WindowsRegistry.RegisterStudioProtocol(studioPath, "%1");
                WindowsRegistry.RegisterStudioFileClass(studioPath, "-ide \"%1\"");
            }

            var cleanupSequence = new List<Action>
            {
                () =>
                {
                    foreach (var file in Directory.GetFiles(Paths.Desktop).Where(x => x.EndsWith("lnk")))
                    {
                        try
                        {
                            var shortcut = ShellLink.Shortcut.ReadFromFile(file);

                            if (shortcut.ExtraData.EnvironmentVariableDataBlock?.TargetUnicode == Paths.Application)
                                File.Delete(file);
                        }
                        catch (Exception ex)
                        {
                            // one unreadable shortcut must not stop the
                            // remaining ones from being cleaned up
                            App.Logger.WriteLine(LOG_IDENT, $"Failed to inspect shortcut {file}");
                            App.Logger.WriteException(LOG_IDENT, ex);
                        }
                    }
                },

                () => File.Delete(StartMenuShortcut),

                // contained + link-safe deletes, like every other
                // folder below: a junction planted inside Versions
                // must not turn uninstall into deleting its target
                () => DeleteContainedDirectory(Paths.Versions),
                () => DeleteContainedDirectory(Paths.VersionsVng),
                () => DeleteContainedDirectory(Paths.Downloads),

                () => File.Delete(App.State.FileLocation)
            };

            if (!keepData)
            {
                cleanupSequence.AddRange(new List<Action>
                {
                    () => DeleteContainedDirectory(Paths.Modifications),
                    () => DeleteContainedDirectory(Paths.Logs),

                    // instance data (per-instance mods/FastFlags) and the
                    // other data directories under the install folder
                    () => DeleteContainedDirectory(Paths.Instances),
                    () => DeleteContainedDirectory(Paths.CustomThemes),
                    () => DeleteContainedDirectory(Paths.Fonts),
                    () => DeleteContainedDirectory(Paths.Classic),
                    () => DeleteContainedDirectory(Paths.Integrations),
                    () => DeleteContainedDirectory(Paths.Quarantine),

                    () => File.Delete(App.Settings.FileLocation),

                    // every other known data file (accounts with their
                    // encrypted cookies, gist backup state, reputation
                    // keys, activity history, ...), including the .bak
                    // rotations and .tmp leftovers JsonManager leaves
                    // next to them: "do not keep my data" must not leave
                    // the sensitive stores behind
                    () => DeleteKnownDataFiles()
                });
            }

            if (!playerStillInstalled && !studioStillInstalled && Directory.Exists(robloxFolder))
                cleanupSequence.Add(() => SafeDirectoryDelete.DeleteRecursive(robloxFolder));

            cleanupSequence.Add(() => Registry.CurrentUser.DeleteSubKey(App.UninstallKey));

            for (int i = 0; i < cleanupSequence.Count; i++)
            {
                try
                {
                    cleanupSequence[i]();
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Encountered exception when running cleanup sequence (#{i})");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            // decide only after cleanup has run, and only when the
            // executable (and its .bak) are literally all that
            // remains: a file-count heuristic still wiped kept data
            // when e.g. only Settings.json + the exe were left and
            // the user had chosen to keep their data
            string[] remainingFiles = Directory.Exists(Paths.Base)
                ? Directory.GetFiles(Paths.Base)
                : Array.Empty<string>();

            bool deleteFolder = Directory.Exists(Paths.Base)
                && Directory.GetDirectories(Paths.Base).Length == 0
                && remainingFiles.All(file =>
                    String.Equals(file, Paths.Application, StringComparison.OrdinalIgnoreCase)
                    || String.Equals(file, Paths.Application + ".bak", StringComparison.OrdinalIgnoreCase));

            if (Directory.Exists(Paths.Base))
            {
                // this is definitely one of the workaround hacks of all time.
                // Only record the delayed delete here: the caller
                // still shows a success dialog, and starting the
                // 5-second countdown before it meant the delete
                // fired (and failed, exe still locked) while the
                // user was still reading the dialog.
                // ScheduleDelayedUninstallDelete starts it once the
                // dialog is done and this process is about to exit.
                _pendingDeleteFolder = deleteFolder;
                _pendingDeleteBase = Paths.Base;
                _pendingDeleteApplication = Paths.Application;
            }

            App.SendStat("installAction", "uninstall");
        }

        /// <summary>
        /// True only when <paramref name="path"/> canonicalizes to a
        /// location strictly inside the install folder. Every recursive
        /// or bulk delete in the uninstaller goes through this, so a
        /// corrupted Paths value can never turn into deleting elsewhere.
        /// </summary>
        private static bool IsContainedInBase(string path)
        {
            try
            {
                if (String.IsNullOrEmpty(Paths.Base) || String.IsNullOrEmpty(path))
                    return false;

                string baseFull = Path.GetFullPath(Paths.Base)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;

                return Path.GetFullPath(path).StartsWith(baseFull, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void DeleteContainedFile(string path)
        {
            if (IsContainedInBase(path) && File.Exists(path))
                File.Delete(path);
        }

        private static void DeleteContainedDirectory(string path)
        {
            if (!IsContainedInBase(path) || !Directory.Exists(path))
                return;

            SafeDirectoryDelete.DeleteRecursive(path);
        }

        /// <summary>
        /// Deletes every known Tide data file directly under the install
        /// folder, plus each one's .bak rotation and .tmp leftovers.
        /// Names are enumerated from the stores that create them
        /// (JsonManager ClassName/FileName and the Paths file entries);
        /// anything not listed here is deliberately left alone.
        /// </summary>
        private static void DeleteKnownDataFiles()
        {
            string[] dataFileNames =
            {
                "Settings.json",
                "State.json",
                "Accounts.json",
                "GistBackup.json",
                "ExtraReputationKeys.json",
                "ExtraReputationCache.json",
                "ActivityHistory.json",
                "Favorites.json",
                "InstanceStore.json",
                "VersionHistoryStore.json",
                "PlayerState.json",
                "StudioState.json",
                "VngState.json",
                "RobloxState.json",
                "PerGameFastFlags.json",
                "PerGameFastFlags.recovery.json",
                "GithubPackages.json",
                "github-account.json",
                "favorite-game-notifications.json",
                "version-update-notice.json",
                "classic-new-clients.json",
                "RobloxCertPins.json",
                "SelfIntegrityPin.json",
                "ReputationCache.json",
                "IntegrityCheckCache.json",
                "IntegrityAuditLog.jsonl",
                "FuzzyHashPins.json",
                Path.GetFileName(Paths.VerifiedBuildPinsFile),
                Path.GetFileName(Paths.VirusTotalCacheFile)
            };

            foreach (string name in dataFileNames.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string file = Path.Combine(Paths.Base, name);

                DeleteContainedFile(file);
                DeleteContainedFile(file + ".bak");
                DeleteContainedFile(file + ".tmp");

                // JsonManager's atomic-save temporaries: .<name>.<guid>.tmp
                if (Directory.Exists(Paths.Base))
                {
                    foreach (string temp in Directory.GetFiles(Paths.Base, $".{name}.*.tmp"))
                        DeleteContainedFile(temp);

                    foreach (string temp in Directory.GetFiles(Paths.Base, $"{name}.*.tmp"))
                        DeleteContainedFile(temp);
                }
            }

            // the previous executable kept as an upgrade safety backup
            DeleteContainedFile(Paths.Application + ".bak");
        }

        /// <summary>
        /// Hands over to the installed copy at the end of an upgrade flow.
        /// A failure to start it (e.g. the file was quarantined in the
        /// meantime) must not crash the upgrade itself: the update is
        /// already complete at this point, so log it and let the caller
        /// terminate as planned; the user can start Tide manually.
        /// </summary>
        private static void StartInstalledCopy(ProcessStartInfo startInfo)
        {
            const string LOG_IDENT = "Installer::StartInstalledCopy";

            try
            {
                using var installedCopy = Process.Start(startInfo);

                if (installedCopy is null)
                    App.Logger.WriteLine(LOG_IDENT, "The installed copy did not start automatically; it can be started manually");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "The installed copy could not be started automatically; it can be started manually");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public static void HandleUpgrade()
        {
            const string LOG_IDENT = "Installer::HandleUpgrade";

            if (!File.Exists(Paths.Application)
                || String.Equals(Paths.DistributablePath, Paths.Application, StringComparison.OrdinalIgnoreCase))
                return;

            // 2.0.0 downloads updates to <BaseFolder>/Updates so lol
            // directory-boundary prefix checks: a sibling folder
            // named e.g. "TempEvil" or "UpdatesEvil" must not count
            // as the temp/updates folder for the silent swap
            static bool IsUnderDirectory(string path, string directory)
                => Path.GetFullPath(path).StartsWith(
                    Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase);

            bool isAutoUpgrade = App.LaunchSettings.UpgradeFlag.Active
                || IsUnderDirectory(Paths.DistributablePath, Path.Combine(Paths.Base, "Updates"))
                || IsUnderDirectory(Paths.DistributablePath, Path.Combine(Paths.LocalAppData, "Temp"))
                || IsUnderDirectory(Paths.DistributablePath, Paths.TempUpdates);

            var existingVer = FileVersionInfo.GetVersionInfo(Paths.Application).ProductVersion;
            var currentVer = FileVersionInfo.GetVersionInfo(Paths.DistributablePath).ProductVersion;

            bool md5Equal = MD5Hash.FromFile(Paths.DistributablePath) == MD5Hash.FromFile(Paths.Application);

            if (!isAutoUpgrade)
            {
                // a copy the user ran by hand gets the fine-grained manual
                // flow (confirmation dialog, staged replace, restore on
                // failure) instead of the old yes/no overwrite prompt
                HandleManualUpgrade(existingVer, currentVer, md5Equal);
                return;
            }

            if (md5Equal)
                return;

            // version floor for the silent swap: the candidate must be
            // strictly newer than the installed copy. A signed but older
            // build (e.g. replayed from the update feed) must never
            // silently replace a newer install, and an unparseable
            // version on either side fails closed. The manual flow is
            // exempt: there the user sees the versions and confirms,
            // including an intentional downgrade.
            if (!Utilities.TryCompareVersions(existingVer ?? "", currentVer ?? "", out var autoVersionComparison)
                || autoVersionComparison != VersionComparison.LessThan)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Auto-upgrade aborted: candidate version '{currentVer}' is not newer than installed version '{existingVer}'");
                return;
            }

            // being launched from the temp/updates folder is not proof of legitimacy:
            // a silent overwrite is only allowed when the running executable is signed
            // by the same signer as the installed executable, with an intact signature.
            // The downloaded process continues the same phase checklist the
            // downloading process showed: download and SHA-256 are already
            // done, so it opens on the signature phase and then reports the
            // replacement and restart phases.
            var progress = ManualUpdateProgressDialog.CreateAutomatic(existingVer ?? "", currentVer ?? "");
            progress.SetPhase(2);
            progress.Show();

            var swapTask = Task.Run(() => RunAutoUpgradeSwap(progress, existingVer, currentVer));

            // pump window messages while the swap runs on a background
            // thread, so the spinner and progress bar keep animating even
            // though this thread waits here
            var frame = new DispatcherFrame();
            swapTask.ContinueWith(_ => progress.Dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
            Dispatcher.PushFrame(frame);

            AutoUpgradeOutcome outcome;

            try
            {
                outcome = swapTask.GetAwaiter().GetResult();
            }
            catch
            {
                progress.AllowClose = true;
                progress.Close();
                throw;
            }

            if (outcome == AutoUpgradeOutcome.SignerMismatch || outcome == AutoUpgradeOutcome.VersionFloor)
            {
                Frontend.ShowMessageBox(
                    string.Format(Strings.Bootstrapper_AutoUpdateFailed, currentVer),
                    MessageBoxImage.Error
                );
            }
            else if (outcome == AutoUpgradeOutcome.Success)
            {
                progress.CompleteAll();
                PumpDispatcher(TimeSpan.FromMilliseconds(350));
            }
            else
            {
                // leave the failed phase's X on screen briefly; these
                // failures were silent before and stay silent apart from
                // the progress window itself
                PumpDispatcher(TimeSpan.FromMilliseconds(700));
            }

            progress.AllowClose = true;
            progress.Close();
        }

        private enum AutoUpgradeOutcome
        {
            Success,
            SignerMismatch,
            VersionFloor,
            LockFailed,
            BackupFailed,
            CopyFailed
        }

        /// <summary>
        /// The automatic-upgrade swap, run on a background thread so the
        /// progress window can animate: re-verify the signature, take the
        /// deployment lock, back the installed executable up, copy the
        /// downloaded executable into place (restoring the backup if the
        /// copy fails), and finish the install. The order, gates and
        /// failure behaviour are exactly the ones this flow always had;
        /// only the phase reporting is new. The lock is acquired and
        /// released on this thread, and the install-finishing step is
        /// marshalled back to the UI thread while the lock is still held.
        /// </summary>
        private static AutoUpgradeOutcome RunAutoUpgradeSwap(ManualUpdateProgressDialog progress, string? existingVer, string? currentVer)
        {
            const string LOG_IDENT = "Installer::HandleUpgrade";

            // re-checked here so the swap itself can never run below the
            // version floor, whatever its caller believed
            if (!Utilities.TryCompareVersions(existingVer ?? "", currentVer ?? "", out var versionComparison)
                || versionComparison != VersionComparison.LessThan)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Auto-upgrade aborted in swap: candidate version '{currentVer}' is not newer than installed version '{existingVer}'");
                progress.FailPhase(2);
                return AutoUpgradeOutcome.VersionFloor;
            }

            if (!SignatureVerifier.IsSignedBySameSignerAs(Paths.DistributablePath, Paths.Application))
            {
                App.Logger.WriteLine(LOG_IDENT, "Auto-upgrade aborted: the running executable is not signed by the same signer as the installed executable");
                progress.FailPhase(2);
                return AutoUpgradeOutcome.SignerMismatch;
            }

            // security check before replacing the installed copy:
            // signature integrity, revocation, PE sanity, version
            // identity, Defender/ClamAV scans
            var securityCheck = Seastrap.Utility.UpdateSecurityChecker
                .CheckAsync(Paths.DistributablePath, currentVer)
                .GetAwaiter().GetResult();
            if (!securityCheck.Passed)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Auto-upgrade aborted: security check failed ({securityCheck.Detail})");
                progress.FailPhase(2);
                return AutoUpgradeOutcome.SignerMismatch;
            }

            progress.CompletePhase(2);
            progress.SetPhase(3);

            App.Logger.WriteLine(LOG_IDENT, "Doing upgrade");

            Filesystem.AssertReadOnly(Paths.Application);

            // the lock must cover the whole swap below (backup, copy,
            // restore), not just the acquisition check: releasing it here
            // would let two concurrent upgraders interleave their file
            // operations and corrupt the installed executable
            using (var ipl = new InterProcessLock("AutoUpdater", TimeSpan.FromSeconds(5)))
            {
                if (!ipl.IsAcquired)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to update! (Could not obtain singleton mutex)");
                    progress.FailPhase(3);
                    return AutoUpgradeOutcome.LockFailed;
                }

                // safety backup of the installed executable, so a failed copy
                // can be rolled back instead of leaving a broken install behind
                string bakPath = Paths.Application + ".bak";
                bool backupCreated = false;

                try
                {
                    if (File.Exists(Paths.Application))
                    {
                        File.Copy(Paths.Application, bakPath, true);
                        backupCreated = true;
                        App.Logger.WriteLine(LOG_IDENT, $"Backed up the installed executable to {bakPath}");
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to back up the installed executable");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }

                // without a safety backup there is no way back from a failed
                // copy: leave the installed executable untouched in that case
                if (!backupCreated && File.Exists(Paths.Application))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Auto-upgrade aborted: the safety backup failed, leaving the installed executable untouched");
                    progress.FailPhase(3);
                    return AutoUpgradeOutcome.BackupFailed;
                }

                bool copyVerified = CopyExecutableIntoPlace(progress);

                if (copyVerified)
                {
                    // the source signature was verified, but a copy that
                    // was silently corrupted on the way into place would
                    // only be discovered at the next launch, when the
                    // installed copy no longer runs at all
                    try
                    {
                        copyVerified = CryptographicOperations.FixedTimeEquals(
                            ComputeSha256(Paths.DistributablePath),
                            ComputeSha256(Paths.Application));
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Failed to verify the copied executable");
                        App.Logger.WriteException(LOG_IDENT, ex);
                        copyVerified = false;
                    }

                    if (!copyVerified)
                        App.Logger.WriteLine(LOG_IDENT, "The copied executable does not match the downloaded executable, restoring the backup");
                }

                if (!copyVerified)
                {
                    progress.FailPhase(3, Strings.UpdateProgress_RestoringDetail);

                    if (backupCreated)
                    {
                        try
                        {
                            File.Copy(bakPath, Paths.Application, true);
                            App.Logger.WriteLine(LOG_IDENT, "Restored the installed executable from the safety backup");
                        }
                        catch (Exception ex)
                        {
                            App.Logger.WriteLine(LOG_IDENT, "Failed to restore the installed executable from the safety backup");
                            App.Logger.WriteException(LOG_IDENT, ex);
                        }
                    }

                    return AutoUpgradeOutcome.CopyFailed;
                }

                progress.CompletePhase(3);
                progress.SetPhase(4, detail: Strings.UpdateProgress_HandoffDetail);

                // finishing the install touches settings and the registry
                // exactly as it did when this whole flow ran on the UI
                // thread, so marshal it back there; the deployment lock
                // stays held by this thread throughout
                progress.Dispatcher.Invoke(() =>
                {
                    FinishUpgradeInstall(existingVer, currentVer, true);

                    // record the backup for the same stale-.bak cleanup the manual
                    // path gets, so an auto-upgrade backup does not linger forever.
                    // App.Version is stored (not the ProductVersion string) because
                    // the cleanup check compares against App.Version.
                    if (backupCreated)
                    {
                        App.State.Prop.PendingBakCleanupVersion = App.Version;
                        App.State.Save();
                    }
                });

                return AutoUpgradeOutcome.Success;
            }
        }

        /// <summary>
        /// Lets the UI thread render for a short while (progress-bar
        /// animation, a failed phase's X) without blocking it.
        /// </summary>
        private static void PumpDispatcher(TimeSpan duration)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = duration };

            timer.Tick += (_, _) =>
            {
                timer.Stop();
                frame.Continue = false;
            };

            timer.Start();
            Dispatcher.PushFrame(frame);
        }

        /// <summary>
        /// Copies the running executable over the installed one, retrying
        /// for a few seconds while the installed file is still locked.
        /// Returns false when the copy never succeeded.
        /// </summary>
        private static bool CopyExecutableIntoPlace(ManualUpdateProgressDialog progress)
        {
            const string LOG_IDENT = "Installer::HandleUpgrade";

            // prior to 2.8.0, auto-updating was handled with this... bruteforce method
            // now it's handled with the system mutex you see above, but we need to keep this logic for <2.8.0 versions
            for (int i = 1; i <= 10; i++)
            {
                try
                {
                    CopyFileWithProgress(Paths.DistributablePath, Paths.Application, FileMode.Create, (copied, total) =>
                    {
                        progress.SetPhaseProgress(
                            3,
                            total > 0 ? (double)copied / total : 0,
                            FormatCopyDetail(copied, total));
                    });

                    return true;
                }
                catch (Exception ex)
                {
                    if (i == 1)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Waiting for write permissions to update version");
                    }
                    else if (i == 10)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Failed to update! (Could not get write permissions after 10 tries/5 seconds)");
                        App.Logger.WriteException(LOG_IDENT, ex);
                        return false;
                    }

                    Thread.Sleep(500);
                }
            }

            return false;
        }

        /// <summary>
        /// Streams a file copy in chunks, reporting copied/total bytes as
        /// it goes (throttled, plus a final report) so the progress window
        /// can show a real percentage instead of an indeterminate bar.
        /// </summary>
        private static void CopyFileWithProgress(string sourcePath, string destinationPath, FileMode destinationMode, Action<long, long> report)
        {
            long total = new FileInfo(sourcePath).Length;
            long copied = 0;
            var lastReport = Stopwatch.StartNew();

            report(0, total);

            using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var destination = new FileStream(destinationPath, destinationMode, FileAccess.Write, FileShare.None);

            byte[] buffer = new byte[81920];
            int read;

            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                destination.Write(buffer, 0, read);
                copied += read;

                if (copied == total || lastReport.ElapsedMilliseconds >= 100)
                {
                    report(copied, total);
                    lastReport.Restart();
                }
            }

            destination.Flush();
            report(copied, total);
        }

        private static string FormatCopyDetail(long copied, long total)
        {
            const double megabyte = 1024 * 1024;

            return String.Format(
                CultureInfo.CurrentCulture,
                Strings.UpdateProgress_CopyDetail,
                copied / megabyte,
                total / megabyte);
        }

        /// <summary>
        /// The fine-grained manual upgrade: the user ran a Tide executable
        /// that is not the installed copy by hand, so every step is shown
        /// and confirmed instead of silently overwriting the install.
        /// Every way out of this method terminates the process: either the
        /// installed copy is launched in our place, or nothing is.
        /// </summary>
        private static void HandleManualUpgrade(string? existingVer, string? currentVer, bool md5Equal)
        {
            const string LOG_IDENT = "Installer::HandleUpgrade";

            string installedVersion = existingVer ?? "";
            string runningVersion = currentVer ?? "";

            // compare the signers of both executables up front: the dialog
            // shows who signed the running copy and warns when that differs
            // from the installed copy's signer
            using var runningCert = SignatureVerifier.GetSignerCertificate(Paths.DistributablePath);
            using var installedCert = SignatureVerifier.GetSignerCertificate(Paths.Application);

            // a certificate that is present but whose signature no longer
            // verifies means the file was changed after it was signed:
            // treat it exactly like a different signer
            bool runningSignatureIntact = runningCert is null || SignatureVerifier.VerifySignatureIntegrity(Paths.DistributablePath);

            // a running copy signed by anyone other than Tide's pinned
            // signer is a mismatch even when it agrees with the
            // installed copy (both could have been replaced); a
            // rotation where both signers are pinned is not
            bool runningPinned = runningCert is not null && TideSignerPin.IsPinnedSigner(runningCert);
            bool installedPinned = installedCert is not null && TideSignerPin.IsPinnedSigner(installedCert);
            bool rotation = TideSignerPin.IsThumbprintPinFilled && runningPinned && installedPinned;

            bool signerMismatch = (runningCert is null) != (installedCert is null)
                || (runningCert is not null && !runningPinned)
                || (runningCert is not null && installedCert is not null
                    && !rotation
                    && !String.Equals(runningCert.Thumbprint, installedCert.Thumbprint, StringComparison.OrdinalIgnoreCase))
                || !runningSignatureIntact;

            if (runningCert is null && installedCert is null)
                App.Logger.WriteLine(LOG_IDENT, "Manual update: both executables are unsigned");

            if (!runningSignatureIntact)
                App.Logger.WriteLine(LOG_IDENT, "Manual update: the running executable's signature does not verify");

            // comparing installed against running: GreaterThan means the
            // installed version is the newer one (a downgrade), LessThan
            // means the running version is newer, Equal is the same version
            if (!Utilities.TryCompareVersions(installedVersion, runningVersion, out var versionComparison))
            {
                // unparseable versions must not silently become "Equal"
                // (which would misclassify the update as a reinstall, or
                // even as a same-version handover): fall back to the
                // content comparison
                App.Logger.WriteLine(LOG_IDENT, $"Manual update: could not parse versions (installed '{installedVersion}', running '{runningVersion}')");
                versionComparison = md5Equal ? VersionComparison.Equal : VersionComparison.LessThan;
            }

            var forwardedStartInfo = BuildForwardedStartInfo();

            // another Tide instance is running from the install location:
            // ask before anything else, as it will have to be closed for
            // the executable to be replaced
            var otherInstances = GetOtherInstalledInstances();
            bool hasOtherInstances = otherInstances.Count > 0;

            foreach (var process in otherInstances)
                process.Dispose();

            if (hasOtherInstances)
            {
                var result = Frontend.ShowMessageBox(
                    Strings.ManualUpdate_AskCloseRunning,
                    MessageBoxImage.Question,
                    MessageBoxButton.YesNo
                );

                if (result != MessageBoxResult.Yes)
                {
                    CancelledExit();
                    return;
                }
            }

            // same version and identical contents: nothing to update, just
            // hand over to the installed copy
            if (versionComparison == VersionComparison.Equal && md5Equal)
            {
                Frontend.ShowMessageBox(
                    String.Format(Strings.ManualUpdate_SameVersionCurrent, runningVersion),
                    MessageBoxImage.Information
                );

                StartInstalledCopy(forwardedStartInfo);
                App.Terminate();
                return;
            }

            string signerName;

            if (runningCert is null)
            {
                signerName = Strings.ManualUpdate_SignerNone;
            }
            else
            {
                signerName = runningCert.GetNameInfo(X509NameType.SimpleName, false);

                if (String.IsNullOrEmpty(signerName))
                    signerName = runningCert.Subject;
            }

            // security check before offering the replacement:
            // signature integrity, revocation, PE sanity, version
            // identity, Defender/ClamAV scans
            var manualSecurityCheck = Seastrap.Utility.UpdateSecurityChecker
                .CheckAsync(Paths.DistributablePath, runningVersion)
                .GetAwaiter().GetResult();
            if (!manualSecurityCheck.Passed)
            {
                Frontend.ShowMessageBox(
                    string.Format(Strings.Bootstrapper_AutoUpdateFailed, runningVersion),
                    MessageBoxImage.Error
                );
                CancelledExit();
                return;
            }

            var dialog = new ManualUpdateDialog(new ManualUpdateDialogOptions
            {
                InstalledVersion = installedVersion,
                NewVersion = runningVersion,
                FileSizeText = FormatFileSize(new FileInfo(Paths.DistributablePath).Length),
                SignerName = signerName,
                IsDowngrade = versionComparison == VersionComparison.GreaterThan,
                SignerMismatch = signerMismatch,
                IsReinstall = versionComparison == VersionComparison.Equal
            });

            dialog.ShowDialog();

            if (dialog.Result != MessageBoxResult.OK)
            {
                CancelledExit();
                return;
            }

            Filesystem.AssertReadOnly(Paths.Application);

            string bakPath = Paths.Application + ".bak";

            var progress = ManualUpdateProgressDialog.CreateManual(installedVersion, runningVersion);
            progress.Show();

            var replaceTask = RunManualReplaceAsync(progress, bakPath, forwardedStartInfo);

            // pump window messages while the replace runs, so the progress
            // dialog stays responsive even though this thread waits here
            var frame = new DispatcherFrame();
            replaceTask.ContinueWith(_ => progress.Dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
            Dispatcher.PushFrame(frame);

            ManualReplaceOutcome outcome;

            try
            {
                outcome = replaceTask.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Manual update failed with an unexpected exception");
                App.Logger.WriteException(LOG_IDENT, ex);

                try
                {
                    progress.AllowClose = true;
                    progress.Close();
                }
                catch
                {
                }

                return;
            }

            if (outcome == ManualReplaceOutcome.Cancelled)
            {
                progress.AllowClose = true;
                progress.Close();

                CancelledExit();
                return;
            }

            if (outcome != ManualReplaceOutcome.Success)
                return; // the replace already reported the failure and terminated

            // the progress window stays up through the launching phase:
            // it only closes once the installed copy has been started
            try
            {
                FinishUpgradeInstall(existingVer, currentVer, false);

                // all three markers are compared against App.Version (or the
                // update feed's version, which uses the same format), so store
                // App.Version rather than the FileVersionInfo ProductVersion
                // string, whose format can differ (e.g. a trailing ".0") and
                // would leave every marker unmatched forever
                App.State.Prop.LastManualUpdateVersion = App.Version;
                App.State.Prop.PendingUpdateNoticeVersion = App.Version;
                App.State.Prop.PendingBakCleanupVersion = App.Version;
                App.State.Save();

                App.Logger.WriteLine(LOG_IDENT, $"Manual update from v{installedVersion} to v{runningVersion} finished, launching the installed copy");

                StartInstalledCopy(forwardedStartInfo);

                progress.CompleteAll(Strings.ManualUpdate_StageLaunching);
                PumpDispatcher(TimeSpan.FromMilliseconds(350));
            }
            finally
            {
                progress.AllowClose = true;
                progress.Close();
            }

            App.Terminate();
        }

        /// <summary>
        /// Every other process (never this one) that is running the
        /// installed Tide executable. Roblox processes can never match:
        /// the path must be the installed Tide executable, and the name
        /// fallback only accepts processes named exactly like Tide.
        /// </summary>
        private static List<Process> GetOtherInstalledInstances()
        {
            const string LOG_IDENT = "Installer::HandleUpgrade";

            var instances = new List<Process>();

            foreach (var process in Process.GetProcesses())
            {
                bool keep = false;

                try
                {
                    if (process.Id == Environment.ProcessId)
                        continue;

                    string? processPath = null;

                    try
                    {
                        processPath = process.MainModule?.FileName;
                    }
                    catch
                    {
                        // the module path could not be read; the process
                        // name fallback below decides instead
                    }

                    if (processPath is not null)
                    {
                        // the installed copy is the launcher, but a
                        // running instance's process path is the
                        // extracted managed copy in the launcher
                        // cache (or Paths.Application itself for
                        // pre-launcher installs): match both
                        if (String.Equals(processPath, Paths.Application, StringComparison.OrdinalIgnoreCase)
                            || String.Equals(processPath, Paths.Process, StringComparison.OrdinalIgnoreCase))
                        {
                            instances.Add(process);
                            keep = true;
                        }
                    }
                    else if (process.ProcessName == App.ProjectName)
                    {
                        instances.Add(process);
                        keep = true;
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
                finally
                {
                    // every process in the snapshot that is not handed to
                    // the caller must be disposed here, or the whole
                    // process table's handles leak
                    if (!keep)
                        process.Dispose();
                }
            }

            return instances;
        }

        /// <summary>
        /// A start info for relaunching the installed copy with the
        /// arguments this process was launched with, minus the -upgrade
        /// flag that marks an automatic update hand-off.
        /// </summary>
        private static ProcessStartInfo BuildForwardedStartInfo()
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = Paths.Application
            };

            foreach (string arg in App.LaunchSettings.Args)
            {
                // never forward a launch URI / auth ticket (the
                // update handover must not replay credentials) or
                // destructive/privileged modes into the relaunched
                // copy; mirrors UpdateManager's filter
                string trimmed = arg.Trim();
                string flag = trimmed.TrimStart('-');
                int sepIdx = flag.IndexOfAny(new[] { '=', ':' });
                if (sepIdx != -1)
                    flag = flag[..sepIdx];

                bool dangerous =
                    (trimmed.StartsWith("roblox", StringComparison.OrdinalIgnoreCase) && trimmed.Contains(':'))
                    || trimmed.Contains("authTicket", StringComparison.OrdinalIgnoreCase)
                    || trimmed.Contains("ticket=", StringComparison.OrdinalIgnoreCase)
                    || flag.Equals("upgrade", StringComparison.OrdinalIgnoreCase)
                    || flag.Equals("uninstall", StringComparison.OrdinalIgnoreCase)
                    || flag.Equals("quiet", StringComparison.OrdinalIgnoreCase)
                    || flag.Equals("classic-setup", StringComparison.OrdinalIgnoreCase)
                    || flag.Equals("classic-clear", StringComparison.OrdinalIgnoreCase)
                    || flag.Equals("make-delta", StringComparison.OrdinalIgnoreCase);

                if (!dangerous)
                    startInfo.ArgumentList.Add(arg);
            }

            return startInfo;
        }

        /// <summary>
        /// The shared way out of every user cancellation in the manual
        /// upgrade flow: say nothing was updated, then terminate.
        /// </summary>
        private static void CancelledExit()
        {
            Frontend.ShowMessageBox(Strings.ManualUpdate_Cancelled, MessageBoxImage.Information);
            App.Terminate();
        }

        // the same B/KB/MB/GB formatting as ManagerViewModel.FormatSize,
        // duplicated so the installer does not depend on a settings view model
        private static string FormatFileSize(long bytes)
        {
            const long kilobyte = 1024;
            const long megabyte = kilobyte * 1024;
            const long gigabyte = megabyte * 1024;

            if (bytes < kilobyte)
                return String.Format(CultureInfo.InvariantCulture, "{0} B", bytes);

            if (bytes < megabyte)
                return String.Format(CultureInfo.InvariantCulture, "{0} KB", bytes / kilobyte);

            if (bytes < gigabyte)
                return String.Format(CultureInfo.InvariantCulture, "{0} MB", bytes / megabyte);

            return String.Format(CultureInfo.InvariantCulture, "{0:0.0} GB", (double)bytes / gigabyte);
        }

        private enum ManualReplaceOutcome
        {
            Success,
            Cancelled,
            Failed
        }

        /// <summary>
        /// The manual replace itself, staged so the progress dialog can
        /// report each step: wait for deployments to finish, close the
        /// other Tide instances, back the installed executable up to .bak,
        /// copy the running executable into place, and verify the copy.
        /// A failure from the backup step onward restores the backup and
        /// reports here; a cancellation before the copy starts has
        /// changed nothing and is reported back to the caller.
        /// </summary>
        private static async Task<ManualReplaceOutcome> RunManualReplaceAsync(ManualUpdateProgressDialog progress, string bakPath, ProcessStartInfo forwardedStartInfo)
        {
            const string LOG_IDENT = "Installer::HandleUpgrade";

            var token = progress.CancelSource.Token;

            using var replaceLock = new InterProcessLock("AutoUpdater", TimeSpan.FromSeconds(5));

            if (!replaceLock.IsAcquired)
            {
                App.Logger.WriteLine(LOG_IDENT, "Manual update aborted: another update is already in progress");
                progress.FailPhase(0);
                await Task.Delay(450);
                progress.AllowClose = true;
                progress.Close();
                Frontend.ShowMessageBox(String.Format(Strings.ManualUpdate_Failed, Strings.ManualUpdate_DeploymentBusy), MessageBoxImage.Error);
                App.Terminate();
                return ManualReplaceOutcome.Failed;
            }

            // checklist indices, in CreateManual's order: waiting,
            // closing, backup, copying, verifying, launching
            int currentPhase = 0;

            try
            {
                // wait for any deployment or background update to finish:
                // replacing the executable underneath one would corrupt it
                currentPhase = 0;
                progress.SetPhase(0, Strings.ManualUpdate_StageWaiting,
                    String.Format(CultureInfo.CurrentCulture, Strings.UpdateProgress_WaitingDetail, 0));

                string[] deploymentMutexes =
                {
                    "Seastrap-Bootstrapper-Player",
                    "Seastrap-Bootstrapper-Studio",
                    "Seastrap-Bootstrapper-StudioAuth",
                    "Seastrap-Bootstrapper-Unknown",
                    "Seastrap-BackgroundUpdater-Player",
                    "Seastrap-BackgroundUpdater-Studio",
                    "Seastrap-BackgroundUpdater-StudioAuth",
                    "Seastrap-BackgroundUpdater-Unknown"
                };

                var waitStarted = Stopwatch.StartNew();

                while (deploymentMutexes.Any(Utilities.DoesMutexExist) && waitStarted.Elapsed < TimeSpan.FromSeconds(30))
                {
                    progress.SetPhaseDetail(0, String.Format(
                        CultureInfo.CurrentCulture,
                        Strings.UpdateProgress_WaitingDetail,
                        (int)waitStarted.Elapsed.TotalSeconds));

                    await Task.Delay(500, token);
                }

                if (deploymentMutexes.Any(Utilities.DoesMutexExist))
                {
                    progress.Hide();

                    var result = Frontend.ShowMessageBox(
                        Strings.ManualUpdate_DeploymentBusy,
                        MessageBoxImage.Warning,
                        MessageBoxButton.YesNo
                    );

                    if (result != MessageBoxResult.Yes)
                    {
                        progress.Show();
                        progress.CancelPhase(currentPhase);
                        await Task.Delay(450);
                        return ManualReplaceOutcome.Cancelled;
                    }

                    progress.Show();
                }

                if (token.IsCancellationRequested)
                {
                    progress.CancelPhase(currentPhase);
                    await Task.Delay(450);
                    return ManualReplaceOutcome.Cancelled;
                }

                progress.CompletePhase(0);

                // close the other Tide instances still holding the
                // installed executable open
                currentPhase = 1;
                progress.SetPhase(1, Strings.ManualUpdate_StageClosing);

                var otherInstances = GetOtherInstalledInstances();

                progress.SetPhaseDetail(1, String.Format(
                    CultureInfo.CurrentCulture,
                    Strings.UpdateProgress_ClosingDetail,
                    otherInstances.Count));

                foreach (var process in otherInstances)
                {
                    try
                    {
                        if (process.MainWindowHandle != IntPtr.Zero)
                            process.CloseMainWindow();
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }

                var closeStarted = Stopwatch.StartNew();

                while (closeStarted.Elapsed < TimeSpan.FromSeconds(10))
                {
                    otherInstances.RemoveAll(process =>
                    {
                        bool exited;

                        try
                        {
                            exited = process.HasExited;
                        }
                        catch
                        {
                            exited = true;
                        }

                        // removed entries are ours to dispose;
                        // RemoveAll alone leaked their handles
                        if (exited)
                            process.Dispose();

                        return exited;
                    });

                    progress.SetPhaseDetail(1, String.Format(
                        CultureInfo.CurrentCulture,
                        Strings.UpdateProgress_ClosingDetail,
                        otherInstances.Count));

                    if (otherInstances.Count == 0)
                        break;

                    await Task.Delay(250, token);
                }

                if (otherInstances.Count > 0)
                {
                    progress.Hide();

                    var result = Frontend.ShowMessageBox(
                        Strings.ManualUpdate_ForceKillAsk,
                        MessageBoxImage.Warning,
                        MessageBoxButton.YesNo
                    );

                    if (result != MessageBoxResult.Yes)
                    {
                        foreach (var process in otherInstances)
                            process.Dispose();

                        progress.Show();
                        progress.CancelPhase(currentPhase);
                        await Task.Delay(450);
                        return ManualReplaceOutcome.Cancelled;
                    }

                    progress.Show();

                    foreach (var process in otherInstances)
                    {
                        try
                        {
                            process.Kill();
                            process.WaitForExit(5000);
                        }
                        catch (Exception ex)
                        {
                            App.Logger.WriteException(LOG_IDENT, ex);
                        }
                    }
                }

                foreach (var process in otherInstances)
                    process.Dispose();

                if (token.IsCancellationRequested)
                {
                    progress.CancelPhase(currentPhase);
                    await Task.Delay(450);
                    return ManualReplaceOutcome.Cancelled;
                }

                progress.CompletePhase(1, "");
            }
            catch (OperationCanceledException)
            {
                progress.CancelPhase(currentPhase);
                await Task.Delay(450);
                return ManualReplaceOutcome.Cancelled;
            }
            catch (UnauthorizedAccessException ex)
            {
                // nothing has been replaced yet, so there is nothing to
                // restore: just report and exit
                App.Logger.WriteException(LOG_IDENT, ex);

                progress.FailPhase(currentPhase);
                await Task.Delay(450);

                progress.AllowClose = true;
                progress.Close();

                Frontend.ShowMessageBox(Strings.ManualUpdate_NotWritable, MessageBoxImage.Error);
                App.Terminate();

                return ManualReplaceOutcome.Failed;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Manual update failed before the replace started");
                App.Logger.WriteException(LOG_IDENT, ex);

                progress.FailPhase(currentPhase);
                await Task.Delay(450);

                progress.AllowClose = true;
                progress.Close();

                Frontend.ShowMessageBox(String.Format(Strings.ManualUpdate_Failed, ex.Message), MessageBoxImage.Error);
                App.Terminate();

                return ManualReplaceOutcome.Failed;
            }

            bool backupMoved = false;

            try
            {
                currentPhase = 2;
                progress.SetPhase(2, Strings.ManualUpdate_StageBackup);

                if (File.Exists(bakPath))
                    File.Delete(bakPath);

                File.Move(Paths.Application, bakPath);
                backupMoved = true;

                // from here on the install is in pieces on disk, so the
                // update can no longer be cancelled
                progress.SetCancellable(false);
                progress.CompletePhase(2);

                // copy and verify on a background thread so the spinner
                // and the byte-level progress keep animating; the work
                // itself (streamed copy, then SHA-256 of both files) is
                // the same as before
                currentPhase = 3;

                await Task.Run(() =>
                {
                    progress.SetPhase(3, Strings.ManualUpdate_StageCopying);

                    CopyFileWithProgress(Paths.DistributablePath, Paths.Application, FileMode.CreateNew, (copied, total) =>
                    {
                        progress.SetPhaseProgress(
                            3,
                            total > 0 ? (double)copied / total : 0,
                            FormatCopyDetail(copied, total));
                    });

                    long fileSize = new FileInfo(Paths.DistributablePath).Length;
                    progress.CompletePhase(3, FormatCopyDetail(fileSize, fileSize));

                    currentPhase = 4;
                    progress.SetPhase(4, Strings.ManualUpdate_StageVerifying);

                    // hashing both files: the source is the first half of
                    // the phase, the copy the second half
                    byte[] sourceHash = ComputeSha256(Paths.DistributablePath, (hashed, total) =>
                    {
                        progress.SetPhaseProgress(
                            4,
                            total > 0 ? hashed / (2.0 * total) : 0,
                            FormatCopyDetail(hashed, 2 * total));
                    });

                    byte[] copiedHash = ComputeSha256(Paths.Application, (hashed, total) =>
                    {
                        progress.SetPhaseProgress(
                            4,
                            total > 0 ? 0.5 + hashed / (2.0 * total) : 0.5,
                            FormatCopyDetail(total + hashed, 2 * total));
                    });

                    if (!CryptographicOperations.FixedTimeEquals(sourceHash, copiedHash))
                        throw new InvalidDataException("The copied executable does not match the running executable.");

                    progress.CompletePhase(4, FormatCopyDetail(2 * fileSize, 2 * fileSize));
                });

                currentPhase = 5;
                progress.SetPhase(5, Strings.ManualUpdate_StageLaunching,
                    Strings.UpdateProgress_HandoffDetail);

                // the caller finishes the install, starts the installed
                // copy, and only then closes this window
                return ManualReplaceOutcome.Success;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Manual update failed during the replace, restoring the previous version");
                App.Logger.WriteException(LOG_IDENT, ex);

                progress.FailPhase(currentPhase, Strings.UpdateProgress_RestoringDetail);

                bool restored = false;

                try
                {
                    if (!backupMoved)
                    {
                        // the failure happened before the installed
                        // executable was moved (e.g. the backup move
                        // itself failed): it is still intact in place,
                        // and deleting it here would destroy a working
                        // install with no backup to restore from
                        restored = File.Exists(Paths.Application);
                        App.Logger.WriteLine(LOG_IDENT, "The installed executable was never moved, leaving it untouched");
                    }
                    else
                    {
                        if (File.Exists(Paths.Application))
                            File.Delete(Paths.Application);

                        if (File.Exists(bakPath))
                        {
                            File.Move(bakPath, Paths.Application);
                            restored = true;
                        }
                    }
                }
                catch (Exception restoreEx)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to restore the previous version");
                    App.Logger.WriteException(LOG_IDENT, restoreEx);
                }

                // keep the failed phase's X visible for a moment before
                // the error dialogs take over
                await Task.Delay(600);

                progress.AllowClose = true;
                progress.Close();

                if (restored)
                {
                    if (ex is UnauthorizedAccessException)
                        Frontend.ShowMessageBox(Strings.ManualUpdate_NotWritable, MessageBoxImage.Error);
                    else
                        Frontend.ShowMessageBox(String.Format(Strings.ManualUpdate_Failed, ex.Message), MessageBoxImage.Error);

                    var result = Frontend.ShowMessageBox(
                        Strings.ManualUpdate_RestoreAsk,
                        MessageBoxImage.Question,
                        MessageBoxButton.YesNo
                    );

                    if (result == MessageBoxResult.Yes)
                        StartInstalledCopy(forwardedStartInfo);

                    App.Terminate();
                }
                else
                {
                    if (ex is UnauthorizedAccessException)
                        Frontend.ShowMessageBox(Strings.ManualUpdate_NotWritable, MessageBoxImage.Error);

                    Frontend.ShowMessageBox(Strings.ManualUpdate_RestoreFailed, MessageBoxImage.Error);
                    App.Terminate();
                }

                return ManualReplaceOutcome.Failed;
            }
        }

        /// <summary>
        /// SHA-256 of a file, streamed in chunks with byte progress so the
        /// verifying phase can show a real percentage.
        /// </summary>
        private static byte[] ComputeSha256(string filePath, Action<long, long>? report = null)
        {
            long total = new FileInfo(filePath).Length;
            long hashed = 0;
            var lastReport = Stopwatch.StartNew();

            report?.Invoke(0, total);

            using var stream = File.OpenRead(filePath);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            byte[] buffer = new byte[81920];
            int read;

            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                hashed += read;

                if (report is not null && (hashed == total || lastReport.ElapsedMilliseconds >= 100))
                {
                    report(hashed, total);
                    lastReport.Restart();
                }
            }

            report?.Invoke(hashed, total);

            return hash.GetHashAndReset();
        }

        /// <summary>
        /// Everything that has to happen once the new executable is in
        /// place: the uninstall registry values, the per-version settings
        /// migrations, and the upgrade bookkeeping. Shared by the automatic
        /// and manual upgrade paths; the manual path does its own
        /// user-facing reporting, so this stays free of path-specific UI.
        /// </summary>
        private static void FinishUpgradeInstall(string? existingVer, string? currentVer, bool isAutoUpgrade)
        {
            const string LOG_IDENT = "Installer::HandleUpgrade";

            using (var uninstallKey = Registry.CurrentUser.CreateSubKey(App.UninstallKey))
            {
                uninstallKey.SetValueSafe("DisplayVersion", App.Version);
                uninstallKey.SetValueSafe("Publisher", App.ProjectOwner);
            }

            // update migrations

            if (existingVer is not null)
            {
                if (Utilities.CompareVersions(existingVer, "2.2.0") == VersionComparison.LessThan)
                {
                    string path = Path.Combine(Paths.Integrations, "rbxfpsunlocker");

                    try
                    {
                        if (Directory.Exists(path))
                            SafeDirectoryDelete.DeleteRecursive(path);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }

                if (Utilities.CompareVersions(existingVer, "2.3.0") == VersionComparison.LessThan)
                {
                    string injectorLocation = Path.Combine(Paths.Modifications, "dxgi.dll");
                    string configLocation = Path.Combine(Paths.Modifications, "ReShade.ini");

                    // a locked leftover must not abort the whole
                    // upgrade finish (registry/settings saves below)
                    foreach (string legacyFile in new[] { injectorLocation, configLocation })
                    {
                        try
                        {
                            if (File.Exists(legacyFile))
                                File.Delete(legacyFile);
                        }
                        catch (Exception ex)
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"Could not delete the legacy file {legacyFile}");
                            App.Logger.WriteException(LOG_IDENT, ex);
                        }
                    }
                }

                if (Utilities.CompareVersions(existingVer, "2.6.0") == VersionComparison.LessThan)
                {
                    if (App.Settings.Prop.UseDisableAppPatch)
                    {
                        try
                        {
                            File.Delete(Path.Combine(Paths.Modifications, "ExtraContent\\places\\Mobile.rbxl"));
                        }
                        catch (Exception ex)
                        {
                            App.Logger.WriteException(LOG_IDENT, ex);
                        }

                        App.Settings.Prop.EnableActivityTracking = true;
                    }

                    if (App.Settings.Prop.BootstrapperStyle == BootstrapperStyle.ClassicFluentDialog)
                        App.Settings.Prop.BootstrapperStyle = BootstrapperStyle.FluentDialog;
                }

                if (Utilities.CompareVersions(existingVer, "2.8.0") == VersionComparison.LessThan)
                {
                    if (isAutoUpgrade)
                    {
                        if (App.LaunchSettings.Args.Length == 0)
                            App.LaunchSettings.RobloxLaunchMode = LaunchMode.Player;

                        string? query = App.LaunchSettings.Args.FirstOrDefault(x => x.Contains("roblox"));

                        if (query is not null)
                        {
                            App.LaunchSettings.RobloxLaunchMode = LaunchMode.Player;
                            App.LaunchSettings.RobloxLaunchArgs = query;
                        }
                    }

                    string oldDesktopPath = Path.Combine(Paths.Desktop, "Play Roblox.lnk");
                    string oldStartPath = Path.Combine(Paths.WindowsStartMenu, "Bloxstrap");

                    if (File.Exists(oldDesktopPath))
                        File.Move(oldDesktopPath, DesktopShortcut, true);

                    if (Directory.Exists(oldStartPath))
                    {
                        try
                        {
                            SafeDirectoryDelete.DeleteRecursive(oldStartPath);
                        }
                        catch (Exception ex)
                        {
                            App.Logger.WriteException(LOG_IDENT, ex);
                        }

                        Shortcut.Create(Paths.Application, "", StartMenuShortcut);
                    }

                    Registry.CurrentUser.DeleteSubKeyTree("Software\\Bloxstrap", false);

                    WindowsRegistry.RegisterPlayer();
                }

                if (Utilities.CompareVersions(existingVer, "2.8.2") == VersionComparison.LessThan)
                {
                    string robloxDirectory = Path.Combine(Paths.Base, "Roblox");

                    if (Directory.Exists(robloxDirectory))
                    {
                        try
                        {
                            SafeDirectoryDelete.DeleteRecursive(robloxDirectory);
                        }
                        catch (Exception ex)
                        {
                            App.Logger.WriteLine(LOG_IDENT, "Failed to delete the Roblox directory");
                            App.Logger.WriteException(LOG_IDENT, ex);
                        }
                    }
                }

                if (Utilities.CompareVersions(existingVer, "2.11.0") == VersionComparison.LessThan)
                {
                    JsonManager<RobloxState> legacyRobloxState = new();

                    if (legacyRobloxState.IsSaved)
                    {
                        if (legacyRobloxState.Load(false))
                        {
                            App.PlayerState.Prop.VersionGuid = legacyRobloxState.Prop.Player.VersionGuid;
                            App.PlayerState.Prop.PackageHashes = legacyRobloxState.Prop.Player.PackageHashes;
                            App.PlayerState.Prop.Size = legacyRobloxState.Prop.Player.Size;
                            App.PlayerState.Prop.ModManifest = legacyRobloxState.Prop.ModManifest;

                            App.StudioState.Prop.VersionGuid = legacyRobloxState.Prop.Studio.VersionGuid;
                            App.StudioState.Prop.PackageHashes = legacyRobloxState.Prop.Studio.PackageHashes;
                            App.StudioState.Prop.Size = legacyRobloxState.Prop.Studio.Size;
                        }

                        legacyRobloxState.Delete();
                    }
                }

                if (Utilities.CompareVersions(existingVer, "2.11.3") == VersionComparison.LessThan)
                {
                    App.FastFlags.SetValue("FFlagDebugGraphicsPreferD3D11", null);
                    App.FastFlags.SetValue("FFlagDebugGraphicsPreferD3D11FL10", null);
                }

                if (Utilities.CompareVersions(existingVer, "2.12.0") == VersionComparison.LessThan)
                {
                    // v2.12.0 --- the rename from Bloxstrap to Corestrap (oh man)

                    // do an effective re-install; create new shortcuts and update the reg key
                    var installer = new Installer();
                    installer.InstallLocation = Paths.Base;
                    installer.IsImplicitInstall = true;
                    installer.DoInstall();

                    if (App.Settings.Prop.BootstrapperTitle == "Bloxstrap")
                        App.Settings.Prop.BootstrapperTitle = App.ProjectName;

                    // clean up old version remnants that'll get left behind with the old name
                    var paths = new List<string>()
                    {
                        Paths.Application,
                        DesktopShortcut,
                        StartMenuShortcut
                    };

                    foreach (string path in paths)
                    {
                        string filename = Path.GetFileName(path);
                        string oldFilename = filename.Replace(App.ProjectName, "Bloxstrap");

                        string oldPath = path.Replace(filename, oldFilename);

                        try
                        {
                            File.Delete(oldPath);
                        }
                        catch
                        {
                        }
                    }

                    // Tide: the upstream Bloxstrap -> Corestrap rename announcement
                    // is not shown; the migration above runs silently.
                }

                App.Settings.Save();
                App.FastFlags.Save();
                App.State.Save();

                if (App.PlayerState.Loaded)
                    App.PlayerState.Save();

                if (App.StudioState.Loaded)
                    App.StudioState.Save();
            }

            // the hell is this for? when would it ever be null?
            if (currentVer is null)
                return;

            App.SendStat("installAction", "upgrade");

            if (isAutoUpgrade)
            {
#pragma warning disable CS0162 // Unreachable code detected
                if (OpenReleaseNotes)
                {
                    string releaseNoteVersion;
                    if (!string.IsNullOrEmpty(ForcedReleaseNotesVersion) && Version.TryParse(ForcedReleaseNotesVersion, out _))
                    {
                        if (!string.IsNullOrEmpty(existingVer))
                        {
                            // dont show release notes if existingVer is greater than or equal to ForcedReleaseNotesVersion
                            VersionComparison compareResult = Utilities.CompareVersions(existingVer, ForcedReleaseNotesVersion);
                            if (compareResult == VersionComparison.Equal || compareResult == VersionComparison.GreaterThan)
                                return;
                        }

                        releaseNoteVersion = ForcedReleaseNotesVersion;
                    }
                    else
                    {
                        releaseNoteVersion = currentVer;
                    }

                    // TODO: this is obsolete now
                    Utilities.ShellExecute($"https://github.com/{App.ProjectRepository}/wiki/Release-notes-for-Tide-v{releaseNoteVersion}");
                }
#pragma warning restore CS0162 // Unreachable code detected
            }

            // the manual path never shows the old "updated" message box
            // here: it launches the installed copy itself and leaves a
            // one-time notice in the launch menu instead
        }
    }
}
