using System.Reflection;
using System.Windows;
using System.Windows.Shell;
using System.Windows.Threading;

using Microsoft.Win32;

using Windows.Win32;
using Windows.Win32.Foundation;

namespace Seastrap
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        // TODO: move the rest of these to StaticContent.cs at some point
#if QA_BUILD
        public const string ProjectName = "Tide-QA";
#else
        public const string ProjectName = "Tide";
#endif
        public const string ProjectOwner = "seasea1010";
        public const string ProjectRepository = "seasea1010/seastrap";

        public const string RobloxPlayerAppName = "RobloxPlayerBeta";
        public const string RobloxStudioAppName = "RobloxStudioBeta";

        // simple shorthand for extremely frequently used and long string - this goes under HKCU
        // Tide uses its own subkey name (upstream kept the legacy Bloxstrap name for compatibility)
        public const string UninstallKey = $@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Tide";

        public static LaunchSettings LaunchSettings { get; private set; } = null!;

        public static BuildMetadataAttribute BuildMetadata = Assembly.GetExecutingAssembly().GetCustomAttribute<BuildMetadataAttribute>()!;

        public static string Version = Assembly.GetExecutingAssembly().GetName().Version!.ToString()[..^2];

        public static Bootstrapper? Bootstrapper { get; set; } = null!;

        public static bool IsActionBuild => !String.IsNullOrEmpty(BuildMetadata.CommitRef);

        public static bool IsProductionBuild => IsActionBuild && BuildMetadata.CommitRef.StartsWith("tag", StringComparison.Ordinal);

        public static bool IsPlayerInstalled => App.PlayerState.IsSaved && !String.IsNullOrEmpty(App.PlayerState.Prop.VersionGuid);

        public static bool IsStudioInstalled => App.StudioState.IsSaved && !String.IsNullOrEmpty(App.StudioState.Prop.VersionGuid);

        public static readonly Logger Logger = new();

        public static readonly Dictionary<string, BaseTask> PendingSettingTasks = new();

        public static readonly JsonManager<Settings> Settings = new();

        public static readonly JsonManager<State> State = new();

        public static readonly LazyJsonManager<DistributionState> PlayerState = new(nameof(PlayerState));

        public static readonly LazyJsonManager<DistributionState> StudioState = new(nameof(StudioState));

        public static readonly LazyJsonManager<DistributionState> VngState = new(nameof(VngState));

        public static readonly FastFlagManager FastFlags = new();

        public static readonly AccountManager Accounts = new();

        public static readonly FavoritesManager Favorites = new();

        // shared client for unauthenticated requests. UseCookies is off:
        // nothing relies on a cookie container (authenticated calls set
        // the Cookie header explicitly, on AuthenticatedHttpClient), and
        // a container would silently store and resend whatever cookies
        // any endpoint set. Redirects stay on here because several
        // public endpoints legitimately redirect.
        public static readonly HttpClient HttpClient = new(
            new RobloxCookieGuardHandler(
                new HttpClientLoggingHandler(
                    new HttpClientHandler
                    {
                        AutomaticDecompression = DecompressionMethods.All,
                        UseCookies = false
                    }
                ),
                // this client follows redirects, so no Cookie header
                // may ever ride it (see RobloxCookieGuardHandler)
                forbidAnyCookie: true
            )
        );

        // dedicated client for requests carrying the account cookie in
        // a header. AllowAutoRedirect is off so the cookie can never be
        // forwarded to a redirect target that was not re-validated
        // against the Roblox host allowlist; a 3xx surfaces to the
        // caller as a failed response instead. UseCookies is off so no
        // container cookie is merged in or stored alongside the
        // explicitly-set header.
        public static readonly HttpClient AuthenticatedHttpClient = new(
            new RobloxCookieGuardHandler(
                new HttpClientLoggingHandler(
                    new HttpClientHandler
                    {
                        AutomaticDecompression = DecompressionMethods.All,
                        AllowAutoRedirect = false,
                        UseCookies = false
                    }
                )
            )
        );

        private static int _showingExceptionDialog = 0;

        private static string? _webUrl = null;
        public static string WebUrl
        {
            get {
                if (_webUrl != null)
                    return _webUrl;

                string url = ConstructSeastrapWebUrl();
                if (Settings.Loaded) // only cache if settings are done loading
                    _webUrl = url;
                return url;
            }
        }
        
        public static void Terminate(ErrorCode exitCode = ErrorCode.ERROR_SUCCESS)
        {
            int exitCodeNum = (int)exitCode;

            Logger.WriteLine("App::Terminate", $"Terminating with exit code {exitCodeNum} ({exitCode})");

            Environment.Exit(exitCodeNum);
        }

        public static void SoftTerminate(ErrorCode exitCode = ErrorCode.ERROR_SUCCESS)
        {
            int exitCodeNum = (int)exitCode;

            Logger.WriteLine("App::SoftTerminate", $"Terminating with exit code {exitCodeNum} ({exitCode})");

            var dispatcher = Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                Terminate(exitCode);
                return;
            }

            dispatcher.Invoke(() => Current.Shutdown(exitCodeNum));
        }

        void GlobalExceptionHandler(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            e.Handled = true;

            Logger.WriteLine("App::GlobalExceptionHandler", "An exception occurred");

            FinalizeExceptionHandling(e.Exception);
        }

        public static void FinalizeExceptionHandling(AggregateException ex)
        {
            foreach (var innerEx in ex.InnerExceptions)
                Logger.WriteException("App::FinalizeExceptionHandling", innerEx);

            FinalizeExceptionHandling(ex.GetBaseException(), false);
        }

        public static void FinalizeExceptionHandling(Exception ex, bool log = true)
        {
            if (log)
                Logger.WriteException("App::FinalizeExceptionHandling", ex);

            if (Interlocked.Exchange(ref _showingExceptionDialog, 1) != 0)
                return;

            try
            {
                SendLog();

                if (Bootstrapper?.Dialog != null)
                {
                    if (Bootstrapper.Dialog.TaskbarProgressValue == 0)
                        Bootstrapper.Dialog.TaskbarProgressValue = 1; // make sure it's visible

                    Bootstrapper.Dialog.TaskbarProgressState = TaskbarItemProgressState.Error;
                }

                Frontend.ShowExceptionDialog(ex);
            }
            catch (Exception dialogEx)
            {
                // Showing the dialog must never replace termination
                // with a zombie process whose exception was marked
                // handled.
                Logger.WriteLine("App::FinalizeExceptionHandling", "Failed to show the exception dialog");
                Logger.WriteException("App::FinalizeExceptionHandling", dialogEx);
            }
            finally
            {
                Terminate(ErrorCode.ERROR_INSTALL_FAILURE);
            }
        }

        public static string ConstructSeastrapWebUrl()
        {
            // dont let user switch web environment if debug mode is not on
            if (Settings.Prop.WebEnvironment == WebEnvironment.Production || !Settings.Prop.DeveloperMode)
                return "services.corestrap.app";

            string? sub = Settings.Prop.WebEnvironment.GetDescription();
            return $"services-{sub}.corestrap.app";
        }

        public static bool CanSendLogs()
        {
            // Tide: telemetry to the upstream services (services.corestrap.app) is
            // disabled entirely. SendLog and SendStat both gate on this, so logs and
            // stats are never sent to the original project's servers.
            return false;
        }

        public static async void SendStat(string key, string value)
        {
            if (!Settings.Prop.EnableAnalytics || !CanSendLogs())
                return;

            try
            {
                using var response = await HttpClient.GetAsync(
                    $"https://{WebUrl}/metrics/post?key={Uri.EscapeDataString(key)}&value={Uri.EscapeDataString(value)}");
            }
            catch (Exception ex)
            {
                Logger.WriteException("App::SendStat", ex);
            }
        }

        public static async void SendLog()
        {
            if (!Settings.Prop.EnableAnalytics || !CanSendLogs())
                return;

            try
            {
                using var content = new StringContent(Logger.AsDocument);
                using var response = await HttpClient.PostAsync(
                    $"https://{WebUrl}/metrics/post-exception",
                    content
                );
            }
            catch (Exception ex)
            {
                Logger.WriteException("App::SendLog", ex);
            }
        }

        public static void AssertWindowsOSVersion()
        {
            const string LOG_IDENT = "App::AssertWindowsOSVersion";

            int major = Environment.OSVersion.Version.Major;
            if (major < 10) // Windows 10 and newer only
            {
                Logger.WriteLine(LOG_IDENT, $"Detected unsupported Windows version ({Environment.OSVersion.Version}).");

                if (!LaunchSettings.QuietFlag.Active)
                    Frontend.ShowMessageBox(Strings.App_OSDeprecation_Win7_81, MessageBoxImage.Error);

                Terminate(ErrorCode.ERROR_INVALID_FUNCTION);
            }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            const string LOG_IDENT = "App::OnStartup";

            Locale.Initialize();

            base.OnStartup(e);

            Logger.WriteLine(LOG_IDENT, $"Starting {ProjectName} v{Version}");

            string userAgent = $"{ProjectName}/{Version}";

            if (IsActionBuild)
            {
                Logger.WriteLine(LOG_IDENT, $"Compiled {BuildMetadata.Timestamp.ToFriendlyString()} from commit {BuildMetadata.CommitHash} ({BuildMetadata.CommitRef})");

                if (IsProductionBuild)
                    userAgent += $" (Production)";
                else
                    userAgent += $" (Artifact {BuildMetadata.CommitHash}, {BuildMetadata.CommitRef})";
            }
            else
            {
                Logger.WriteLine(LOG_IDENT, $"Compiled {BuildMetadata.Timestamp.ToFriendlyString()} from {BuildMetadata.Machine}");

#if QA_BUILD
                userAgent += " (QA)";
#else
                userAgent += $" (Build {Convert.ToBase64String(Encoding.UTF8.GetBytes(BuildMetadata.Machine))})";
#endif
            }

            Logger.WriteLine(LOG_IDENT, $"OSVersion: {Environment.OSVersion}");

            Logger.WriteLine(LOG_IDENT, $"Loaded from {Paths.Process}");
            Logger.WriteLine(LOG_IDENT, $"Temp path is {Paths.Temp}");
            Logger.WriteLine(LOG_IDENT, $"WindowsStartMenu path is {Paths.WindowsStartMenu}");

            // To customize application configuration such as set high DPI settings or default font,
            // see https://aka.ms/applicationconfiguration.
            ApplicationConfiguration.Initialize();

            HttpClient.Timeout = TimeSpan.FromSeconds(30);
            HttpClient.DefaultRequestHeaders.Add("User-Agent", userAgent);

            AuthenticatedHttpClient.Timeout = TimeSpan.FromSeconds(30);
            AuthenticatedHttpClient.DefaultRequestHeaders.Add("User-Agent", userAgent);

            LaunchSettings = new LaunchSettings(e.Args);

            if (LaunchSettings.ClassicSetupFlag.Active)
            {
                ClassicSetupMode.Run();
                Terminate();
                return;
            }

            // portable mode (item 93): explicit -portable flag or a
            // Tide.portable marker beside the exe keeps all data in
            // TideData beside the exe and skips the registry/installer
            // entirely. Checked before the installation lookup so a
            // portable copy never touches the installed copy's data.
            if (PortableMode.TryResolve(out string? portableData) && portableData is not null)
            {
                Logger.WriteLine(LOG_IDENT, $"Portable mode: using data folder '{portableData}'");
                Paths.Initialize(portableData);
                Directory.CreateDirectory(Paths.Logs);
                Logger.Initialize(LaunchSettings.UninstallFlag.Active);
                Settings.Load();
                Settings.Prop.Normalize();
                State.Load();
                FastFlags.Load();
                if (!Locale.SupportedLocales.ContainsKey(Settings.Prop.Locale))
                {
                    Settings.Prop.Locale = "nil";
                    Settings.Save();
                }
                Locale.Set(Settings.Prop.Locale);
                // no automatic update in portable mode: the upgrade
                // swap targets the installed exe path, which a portable
                // copy deliberately does not have. Updating is replacing
                // the exe by hand; TideData is kept as-is.
                Logger.WriteLine(LOG_IDENT, "Automatic updates are disabled in portable mode");
                PluginApi.RunHook("onStartup");
                LaunchHandler.ProcessLaunchArgs();
                Logger.WriteLine(LOG_IDENT, "Startup finished (portable)");
                return;
            }

            // installation check begins here
            using var uninstallKey = Registry.CurrentUser.OpenSubKey(UninstallKey);
            string? installLocation = null;
            bool fixInstallLocation = false;
            
            if (uninstallKey?.GetValue("InstallLocation") is string value)
            {
                if (Directory.Exists(value))
                {
                    installLocation = value;
                }
                else
                {
                    // check if user profile folder has been renamed
                    var match = Regex.Match(value, @"^[a-zA-Z]:\\Users\\([^\\]+)", RegexOptions.IgnoreCase);

                    if (match.Success)
                    {
                        string newLocation = value.Replace(match.Value, Paths.UserProfile, StringComparison.InvariantCultureIgnoreCase);

                        if (Directory.Exists(newLocation))
                        {
                            installLocation = newLocation;
                            fixInstallLocation = true;
                        }
                    }
                }
            }

            // silently change install location if we detect a portable run
            if (installLocation is null && Directory.GetParent(Paths.DistributablePath)?.FullName is string processDir)
            {
                var files = Directory.GetFiles(processDir).Select(x => Path.GetFileName(x)).ToArray();

                // check if settings.json and state.json are the only files in the folder
                if (files.Length <= 3 && files.Contains("Settings.json") && files.Contains("State.json"))
                {
                    installLocation = processDir;
                    fixInstallLocation = true;
                }
            }

            if (fixInstallLocation && installLocation is not null)
            {
                var installer = new Installer
                {
                    InstallLocation = installLocation,
                    IsImplicitInstall = true
                };

                if (installer.CheckInstallLocation())
                {
                    Logger.WriteLine(LOG_IDENT, $"Changing install location to '{installLocation}'");
                    installer.DoInstall();
                }
                else
                {
                    // force reinstall
                    installLocation = null;
                }
            }

            if (installLocation is null)
            {
                Logger.Initialize(true);
                Logger.WriteLine(LOG_IDENT, "Not installed, launching the installer");
                AssertWindowsOSVersion(); // prevent new installs from unsupported operating systems
                LaunchHandler.LaunchInstaller();
            }
            else
            {
                Paths.Initialize(installLocation);

                Logger.WriteLine(LOG_IDENT, "Entering main logic");
                
                // v2.12.0 --- this is immensely dumb and i'm sorry
                // the auto updater will expect the old version to already be present at the path
                // but the old version is at Bloxstrap.exe and the new version will look for Tide.exe
                // so we need to trick it by coping the old version over
                try
                {
                    if (File.Exists(Paths.ApplicationOld) && !File.Exists(Paths.Application))
                        File.Copy(Paths.ApplicationOld, Paths.Application);

                    // ensure executable is in the install directory
                    if (Paths.DistributablePath != Paths.Application && !File.Exists(Paths.Application))
                    {
                        Logger.WriteLine(LOG_IDENT, "Copying to install directory");
                        File.Copy(Paths.DistributablePath, Paths.Application);
                    }
                }
                catch (Exception ex)
                {
                    // a locked or unwritable install directory must not
                    // abort startup before it has even begun: log it and
                    // keep running from the current location
                    Logger.WriteLine(LOG_IDENT, "Failed to copy the executable into the install directory");
                    Logger.WriteException(LOG_IDENT, ex);
                }

                Logger.Initialize(LaunchSettings.UninstallFlag.Active);

                if (!Logger.Initialized && !Logger.NoWriteMode)
                {
                    // a plain menu launch of the installed copy while Tide
                    // is already running should just bring the existing
                    // window forward instead of dying silently
                    if (Paths.DistributablePath == Paths.Application && LaunchSettings.RobloxLaunchMode == LaunchMode.None && LaunchSettings.MenuFlag.Active)
                    {
                        try
                        {
                            foreach (var process in Process.GetProcessesByName(ProjectName))
                            {
                                using var processHandle = process;
                                try
                                {
                                    if (process.Id == Environment.ProcessId)
                                        continue;

                                    if (process.MainWindowHandle == IntPtr.Zero)
                                        continue;

                                    string? processPath = null;

                                    try
                                    {
                                        processPath = process.MainModule?.FileName;
                                    }
                                    catch
                                    {
                                    }

                                    if (processPath is null || (!String.Equals(processPath, Paths.Application, StringComparison.OrdinalIgnoreCase) && !String.Equals(processPath, Paths.Process, StringComparison.OrdinalIgnoreCase)))
                                        continue;

                                    PInvoke.SetForegroundWindow((HWND)process.MainWindowHandle);

                                    Logger.WriteLine(LOG_IDENT, "Brought the existing Tide window to the foreground");
                                    break;
                                }
                                catch (Exception ex)
                                {
                                    Logger.WriteException(LOG_IDENT, ex);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Logger.WriteException(LOG_IDENT, ex);
                        }
                    }

                    Logger.WriteLine(LOG_IDENT, "Possible duplicate launch detected, terminating.");
                    Terminate();
                }

                Settings.Load();

                // a hand-edited Settings.json can carry null strings or
                // undefined enum values that would otherwise throw during
                // startup (locale lookup) or on every window (theme style)
                Settings.Prop.Normalize();

                State.Load();

                // if a previous per-game FastFlag session ended without
                // restoring (crash, killed watcher), put the global
                // FastFlags back before anything reads them. Deferred
                // automatically while that game is still running.
                try
                {
                    PerGameFastFlagService.RecoverPendingRestore();
                }
                catch (Exception ex)
                {
                    Logger.WriteLine(LOG_IDENT, "Per-game FastFlag recovery check failed");
                    Logger.WriteException(LOG_IDENT, ex);
                }

                FastFlags.Load();

                if (!Locale.SupportedLocales.ContainsKey(Settings.Prop.Locale))
                {
                    Settings.Prop.Locale = "nil";
                    Settings.Save();
                }

                Logger.WriteLine(LOG_IDENT, $"Developer mode: {Settings.Prop.DeveloperMode}");
                Logger.WriteLine(LOG_IDENT, $"Web environment: {Settings.Prop.WebEnvironment}");

                Locale.Set(Settings.Prop.Locale);

                UpdateManager.Initialize();

                PluginApi.RunHook("onStartup");

                // item 50: scheduled mod/theme update check (badge
                // only; no-op unless enabled and the interval elapsed)
                try
                {
                    ModThemeAutoUpdateService.CheckOnStartupIfDue();
                }
                catch (Exception ex)
                {
                    Logger.WriteLine(LOG_IDENT, "Scheduled mod/theme update check failed to start");
                    Logger.WriteException(LOG_IDENT, ex);
                }

                if (!LaunchSettings.BypassUpdateCheck)
                    Installer.HandleUpgrade();

                LaunchHandler.ProcessLaunchArgs();
            }

            // a manual update leaves a .bak of the previous version next to
            // the installed executable; once the version it backed up has
            // been replaced and this copy is running fine, it is stale
            if (Paths.DistributablePath == Paths.Application && State.Loaded && State.Prop.PendingBakCleanupVersion == Version && File.Exists(Paths.Application + ".bak"))
            {
                try
                {
                    File.Delete(Paths.Application + ".bak");
                    State.Prop.PendingBakCleanupVersion = "";
                    State.Save();
                    Logger.WriteLine(LOG_IDENT, "Deleted the stale manual-update backup");
                }
                catch (Exception ex)
                {
                    Logger.WriteException(LOG_IDENT, ex);
                }
            }

            // you must *explicitly* call terminate when everything is done, it won't be called implicitly
            Logger.WriteLine(LOG_IDENT, "Startup finished");
        }
    }
}
