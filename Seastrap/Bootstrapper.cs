using System.ComponentModel;
using System.Data;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Shell;

using Microsoft.Win32;

using Seastrap.AppData;
using Seastrap.RobloxInterfaces;
using Seastrap.UI.Elements.Bootstrapper.Base;

using ICSharpCode.SharpZipLib.Zip;

namespace Seastrap
{
    public class Bootstrapper
    {
        #region Properties
        private const int ProgressBarMaximum = 10000;

        private const double TaskbarProgressMaximumWpf = 1; // this can not be changed. keep it at 1.
        private const int TaskbarProgressMaximumWinForms = WinFormsDialogBase.TaskbarProgressMaximum;

        private const string AppSettings =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n" +
            "<Settings>\r\n" +
            "	<ContentFolder>content</ContentFolder>\r\n" +
            "	<BaseUrl>http://www.roblox.com</BaseUrl>\r\n" +
            "</Settings>\r\n";

        private readonly FastZipEvents _fastZipEvents = new();

        // Package downloads can exceed the shared client's 30s timeout on
        // slow connections; cancellation still applies.
        private static readonly HttpClient DownloadHttpClient = new(new HttpClientHandler
        {
            // no cookie container: package downloads carry no
            // credentials and must not store/resend CDN cookies
            UseCookies = false
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        private readonly CancellationTokenSource _cancelTokenSource = new();

        private IAppData AppData = default!;
        private LaunchMode _launchMode;
        private readonly bool? _useVngOverride;

        // selected Roblox instance for this launch (Player, non-VNG
        // only); null is the default install
        private RobloxInstance? _activeInstance;

        // version pin in force for this launch (instance pin, else the
        // default install's downgrader pin); empty follows latest
        private string _pinnedVersionGuid = String.Empty;

        // the CDN no longer serves the target version's manifest but
        // a complete folder for it is already on disk (e.g. deployed
        // from the community archive): launch it as-is instead of
        // failing the connectivity check or redeploying
        private bool _manifestUnavailableButComplete = false;

        private string ModificationsRoot => _activeInstance is null
            ? Paths.Modifications
            : InstanceManager.ModificationsDirectory(_activeInstance);

        private bool UseVng => AppData is RobloxPlayerData { UseVng: true };

        private string _launchCommandLine = App.LaunchSettings.RobloxLaunchArgs;
        private Version? _latestVersion = null;
        private string _latestVersionGuid = null!;
        private string _latestVersionDirectory = null!;
        private PackageManifest _versionPackageManifest = null!;
        private bool _channelFetched = false;

        private bool _isInstalling = false;
        private double _progressIncrement;
        private double _taskbarProgressIncrement;
        private double _taskbarProgressMaximum;
        private long _totalDownloadedBytes = 0;
        private bool _packageExtractionSuccess = true;

        private bool _mustUpgrade => App.LaunchSettings.ForceFlag.Active || App.State.Prop.ForceReinstall || String.IsNullOrEmpty(AppData.DistributionState.VersionGuid) || !IsVersionComplete(AppData.Directory);

        /// <summary>
        /// A version folder is only launchable when the executable and the
        /// critical content payload are present. Checking only the exe let
        /// an interrupted deployment become "current" while missing
        /// PlatformContent\pc, which made Roblox itself crash on launch.
        /// </summary>
        private bool IsVersionComplete(string directory)
        {
            try
            {
                if (String.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                    return false;

                if (!File.Exists(Path.Combine(directory, AppData.ExecutableName)))
                    return false;

                if (!File.Exists(Path.Combine(directory, "AppSettings.xml")))
                    return false;

                if (!IsStudioLaunch)
                {
                    string platformContent = Path.Combine(directory, "PlatformContent", "pc");
                    if (!Directory.Exists(platformContent) || !Directory.EnumerateFileSystemEntries(platformContent).Any())
                        return false;
                }

                string content = Path.Combine(directory, "content");
                if (!Directory.Exists(content) || !Directory.EnumerateFileSystemEntries(content).Any())
                    return false;

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("Bootstrapper::IsVersionComplete", $"Could not verify {directory}");
                App.Logger.WriteException("Bootstrapper::IsVersionComplete", ex);
                return false;
            }
        }

        private bool TryFallbackToCompleteVersion()
        {
            const string LOG_IDENT = "Bootstrapper::TryFallbackToCompleteVersion";

            try
            {
                if (!Directory.Exists(AppData.VersionsRoot))
                    return false;

                string current = AppData.DistributionState.VersionGuid;

                // a pin (or an explicit -version) is a deliberate
                // choice of build: falling back to whatever complete
                // folder is newest would silently launch a different
                // version than the one that was asked for, and would
                // move the current pointer off the pin. Only the
                // requested build itself may be fallen back to.
                string? requested = null;

                if (App.LaunchSettings.VersionFlag.Active && IsUsableVersionGuid(App.LaunchSettings.VersionFlag.Data))
                    requested = App.LaunchSettings.VersionFlag.Data;
                else if (!String.IsNullOrEmpty(_pinnedVersionGuid))
                    requested = _pinnedVersionGuid;

                var candidates = Directory.GetDirectories(AppData.VersionsRoot)
                    .Where(dir => !String.Equals(Path.GetFileName(dir), current, StringComparison.OrdinalIgnoreCase))
                    .Where(dir => requested is null
                        || String.Equals(Path.GetFileName(dir), requested, StringComparison.OrdinalIgnoreCase))
                    .Where(IsVersionComplete)
                    .OrderByDescending(dir => File.GetLastWriteTimeUtc(Path.Combine(dir, AppData.ExecutableName)))
                    .ToList();

                if (candidates.Count == 0)
                    return false;

                string fallback = Path.GetFileName(candidates[0]);
                App.Logger.WriteLine(LOG_IDENT, $"Current version {current} is incomplete; falling back to complete version {fallback}");
                AppData.DistributionState.VersionGuid = fallback;
                SaveDistributionStatePreservingPin();
                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Fallback to a complete version failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }
        /// <summary>
        /// Saves the distribution state without clobbering a pin
        /// another process set while this one was deploying. The
        /// state file is written whole, so saving this process's
        /// copy as-is would resurrect the pin value from when it
        /// started -- a background update finishing after the user
        /// pinned a version would silently un-pin it. The pin on
        /// disk right now wins; everything else is this process's
        /// to write.
        /// </summary>
        private void SaveDistributionStatePreservingPin()
        {
            // hold the same cross-process lock the downgrader takes
            // when setting the pin, so the re-read and the save are
            // one atomic step: without it a pin set between the two
            // is still clobbered. If the lock cannot be taken, save
            // anyway -- the deployment result must be recorded.
            using var ipl = new InterProcessLock(
                $"DistributionState-{AppData.DistributionStateManager.ClassName}",
                TimeSpan.FromSeconds(5));

            if (!ipl.IsAcquired)
                App.Logger.WriteLine("Bootstrapper::SaveDistributionStatePreservingPin", "Could not acquire the distribution state lock; saving without it");

            try
            {
                string location = AppData.DistributionStateManager.FileLocation;

                if (File.Exists(location))
                {
                    string contents = File.ReadAllText(location).TrimStart('\uFEFF');
                    var onDisk = JsonSerializer.Deserialize<DistributionState>(contents);

                    if (onDisk is not null)
                    {
                        AppData.DistributionState.PinnedVersionGuid = onDisk.PinnedVersionGuid ?? String.Empty;

                        // fields a newer Tide added meanwhile must
                        // survive this save too
                        if (onDisk.UnknownFields is not null)
                            AppData.DistributionState.UnknownFields = onDisk.UnknownFields;
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("Bootstrapper::SaveDistributionStatePreservingPin", "Could not re-read the pin before saving; saving as-is");
                App.Logger.WriteException("Bootstrapper::SaveDistributionStatePreservingPin", ex);
            }

            AppData.DistributionStateManager.Save();
        }

        /// <summary>
        /// Re-resolves the active instance and pin from disk. They
        /// are first resolved in the constructor, but a launch that
        /// waited on the bootstrapper mutex (or simply started
        /// before the user changed the selection/pin in the
        /// settings window) must not deploy or launch with the
        /// stale choice.
        /// </summary>
        private void RefreshActiveInstanceAndPin()
        {
            if (_launchMode != LaunchMode.Player || UseVng)
                return;

            _activeInstance = InstanceManager.ResolveActiveInstance();
            _pinnedVersionGuid = InstanceManager.GetActivePin(_activeInstance);

            if (_activeInstance is not null)
                App.Logger.WriteLine("Bootstrapper::RefreshActiveInstanceAndPin", $"Launching with instance '{_activeInstance.Name}' ({_activeInstance.Id})");

            if (!String.IsNullOrEmpty(_pinnedVersionGuid))
                App.Logger.WriteLine("Bootstrapper::RefreshActiveInstanceAndPin", $"Version pinned to {_pinnedVersionGuid}");
        }

        /// <summary>
        /// Stronger completeness for switching to an already
        /// deployed folder without redeploying: besides the basic
        /// launchability check, every package in the manifest must
        /// have left payload in its mapped folder, so a deployment
        /// that died halfway (but after the exe and content landed)
        /// is repaired by a redeploy instead of becoming current.
        /// </summary>
        private bool IsTargetCompleteForSwitch()
        {
            if (!IsVersionComplete(_latestVersionDirectory))
                return false;

            if (_versionPackageManifest is null || _versionPackageManifest.Count == 0)
                return false;

            foreach (var package in _versionPackageManifest)
            {
                // never extracted, and its folder is deleted after
                // a successful runtime install
                if (package.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    || package.Name == "WebView2RuntimeInstaller.zip")
                    continue;

                if (!AppData.PackageDirectoryMap.TryGetValue(package.Name, out string? packageDir)
                    || packageDir is null)
                    return false;

                string packageFolder = Path.Combine(_latestVersionDirectory, packageDir);

                try
                {
                    if (!Directory.Exists(packageFolder)
                        || !Directory.EnumerateFiles(packageFolder, "*", SearchOption.AllDirectories).Any())
                        return false;
                }
                catch
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Makes the already-complete target folder current without
        /// redeploying it. Switching between instances/pins used to
        /// go through UpgradeRoblox, which deletes the target
        /// folder and downloads it again on every switch -- and
        /// destroys the only copy when that download then fails.
        /// </summary>
        private void SwitchToCompleteTarget()
        {
            const string LOG_IDENT = "Bootstrapper::SwitchToCompleteTarget";

            App.Logger.WriteLine(LOG_IDENT, $"Switching to the complete folder for {_latestVersionGuid} without redeploying");

            MigrateCompatibilityFlags();

            AppData.DistributionState.VersionGuid = _latestVersionGuid;
            AppData.DistributionState.PackageHashes.Clear();

            foreach (var package in _versionPackageManifest)
                AppData.DistributionState.PackageHashes[package.Name] = package.Signature;

            int distributionSize = (int)(_versionPackageManifest.Sum(x => (long)x.Size + x.PackedSize) / 1024);
            AppData.DistributionState.Size = distributionSize;

            SaveDistributionStatePreservingPin();
            CleanupVersionsFolder();

            if (!IsStudioLaunch && !UseVng)
                VersionHistoryService.Record(_latestVersionGuid, _latestVersion?.ToString());
        }

        /// <summary>
        /// A pinned / explicitly versioned build that is already
        /// complete on disk must not become current (and launch)
        /// without ever having been verified: the folder could
        /// have been planted or tampered with after deployment,
        /// and the deploy-time integrity gate never ran for it.
        /// When a hash pin from a previous full verification
        /// exists, the pin check plus the player signature are
        /// enough (the folder may legitimately carry mod files
        /// from earlier launches, which a full re-verification
        /// would misjudge); on first sight the full gate runs.
        /// Failure refuses the switch and leaves the folder and
        /// the previous current version untouched.
        /// </summary>
        private async Task EnsurePinnedTargetVerifiedAsync()
        {
            const string LOG_IDENT = "Bootstrapper::EnsurePinnedTargetVerified";

            if (IsStudioLaunch || UseVng
                || !(InstanceManager.IsUsableVersionGuid(_pinnedVersionGuid)
                    || App.LaunchSettings.VersionFlag.Active)
                || !IsVersionComplete(_latestVersionDirectory))
                return;

            if (VerifiedBuildPins.HasPin(_latestVersionGuid))
            {
                var findings = VerifiedBuildPins.Check(_latestVersionGuid, _latestVersionDirectory);
                bool playerSigned = SignatureVerifier.VerifyPublisherSignature(
                    Path.Combine(_latestVersionDirectory, AppData.ExecutableName),
                    "ROBLOX CORPORATION");

                if (findings.Count == 0 && playerSigned)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Pinned build {_latestVersionGuid} matches its verified hash pin");
                    return;
                }

                App.Logger.WriteLine(LOG_IDENT,
                    $"Pinned build {_latestVersionGuid} no longer matches its verified hash pin ({findings.Count} finding(s), player signature {(playerSigned ? "ok" : "rejected")}); refusing to switch to it");
                throw new InvalidOperationException(
                    $"Pinned build {_latestVersionGuid} failed integrity verification; the previous version was kept.");
            }

            App.Logger.WriteLine(LOG_IDENT, $"Pinned build {_latestVersionGuid} is complete on disk but was never verified; running the full integrity gate before switching to it");
            ArchiveVersionService.LastIntegrityReport = null;

            IntegrityReport report = await BuildIntegrityVerifier.VerifyAsync(
                _latestVersionDirectory,
                _latestVersionGuid,
                new Progress<IntegrityLayer>(layer =>
                    SetStatus(ArchiveVersionService.IntegrityProgressText(layer))),
                _cancelTokenSource.Token,
                sourceDescription: "pinned-complete-folder",
                allowCache: true);

            ArchiveVersionService.LastIntegrityReport = report;

            if (!report.Passed)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Pinned build {_latestVersionGuid} failed integrity verification ({report.Findings.Count} finding(s)); refusing to switch to it");
                throw new InvalidOperationException(
                    $"Pinned build {_latestVersionGuid} failed integrity verification; the previous version was kept.");
            }

            App.Logger.WriteLine(LOG_IDENT, $"Pinned build {_latestVersionGuid} passed integrity verification");
        }

        private bool _noConnection = false;

        private AsyncMutex? _mutex;

        private int _appPid = 0;
        private DateTime? _appStartTime;
        private List<Task<bool>>? _extractionTasks;

        // per-game FastFlag session for this launch, if a profile applied
        private PerGameFastFlagLease? _perGameLease;
        private bool _perGameClientStarted = false;

        public IBootstrapperDialog? Dialog = null;

        public bool IsStudioLaunch => _launchMode != LaunchMode.Player;

        public string MutexName => $"{MutexNamePrefix}-{_launchMode}";
        public string BackgroundUpdaterMutexName => $"Seastrap-BackgroundUpdater-{_launchMode}";

        public string MutexNamePrefix { get; set; } = "Seastrap-Bootstrapper";
        public bool QuitIfMutexExists { get; set; } = false;
        #endregion

        #region Core
        public Bootstrapper(LaunchMode launchMode, bool? useVng = null)
        {
            _launchMode = launchMode;
            _useVngOverride = useVng;

            // https://github.com/icsharpcode/SharpZipLib/blob/master/src/ICSharpCode.SharpZipLib/Zip/FastZip.cs/#L669-L680
            // exceptions don't get thrown if we define events without actually binding to the failure events. probably a bug. ¯\_(ツ)_/¯
            _fastZipEvents.FileFailure += (_, e) =>
            {
                // only give a pass to font files (no idea whats wrong with them)
                if (!e.Name.EndsWith(".ttf"))
                    throw e.Exception;

                App.Logger.WriteLine("FastZipEvents::OnFileFailure", $"Failed to extract {e.Name}");
            };
            _fastZipEvents.DirectoryFailure += (_, e) => throw e.Exception;
            _fastZipEvents.ProcessFile += (_, e) => e.ContinueRunning = !_cancelTokenSource.IsCancellationRequested;

            SetupAppData();
        }

        private void SetupAppData()
        {
            if (IsStudioLaunch)
            {
                AppData = new RobloxStudioData();
            }
            else
            {
                bool useVng = _useVngOverride
                    ?? (App.LaunchSettings.VngFlag.Active
                        || (App.Settings.Prop.UseVng && !App.LaunchSettings.NoVngFlag.Active));
                AppData = new RobloxPlayerData(useVng);

                // instances and version pins are a regular-Player
                // feature: VNG deploys from its own root/channel and
                // must never inherit a pin or a mods folder
                _activeInstance = useVng ? null : InstanceManager.ResolveActiveInstance();
                _pinnedVersionGuid = useVng ? String.Empty : InstanceManager.GetActivePin(_activeInstance);

                if (_activeInstance is not null)
                {
                    App.Logger.WriteLine("Bootstrapper::SetupAppData", $"Launching with instance '{_activeInstance.Name}' ({_activeInstance.Id})");

                    if (!App.LaunchSettings.NoLaunchFlag.Active
                        && !App.LaunchSettings.BackgroundUpdaterFlag.Active)
                        InstanceManager.TouchLastUsed(_activeInstance.Id);
                }

                if (!String.IsNullOrEmpty(_pinnedVersionGuid))
                    App.Logger.WriteLine("Bootstrapper::SetupAppData", $"Version pinned to {_pinnedVersionGuid}");
            }

            Deployment.BinaryType = AppData.BinaryType;
        }

        private void SetStatus(string message)
        {
            App.Logger.WriteLine("Bootstrapper::SetStatus", message);

            message = message.Replace("{product}", AppData.ProductName);

            if (Dialog is not null)
                Dialog.Message = message;
        }

        private void UpdateProgressBar()
        {
            if (Dialog is null)
                return;

            // UI progress
            int progressValue = (int)Math.Floor(_progressIncrement * _totalDownloadedBytes);

            // bugcheck: if we're restoring a file from a package, it'll incorrectly increment the progress beyond 100
            // too lazy to fix properly so lol
            progressValue = Math.Clamp(progressValue, 0, ProgressBarMaximum);

            Dialog.ProgressValue = progressValue;

            // taskbar progress
            double taskbarProgressValue = _taskbarProgressIncrement * _totalDownloadedBytes;
            taskbarProgressValue = Math.Clamp(taskbarProgressValue, 0, _taskbarProgressMaximum);

            Dialog.TaskbarProgressValue = taskbarProgressValue;
        }

        private void HandleConnectionError(Exception exception)
        {
            const string LOG_IDENT = "Bootstrapper::HandleConnectionError";

            _noConnection = true;

            if (!String.IsNullOrEmpty(AppData.DistributionState.VersionGuid) && !IsVersionComplete(AppData.Directory))
                TryFallbackToCompleteVersion();

            App.Logger.WriteLine(LOG_IDENT, "Connectivity check failed");
            App.Logger.WriteException(LOG_IDENT, exception);

            string message = Strings.Dialog_Connectivity_BadConnection;

            if (exception is AggregateException)
                exception = exception.InnerException ?? exception;

            // https://gist.github.com/pizzaboxer/4b58303589ee5b14cc64397460a8f386
            if (exception is HttpRequestException && exception.InnerException is null)
                message = String.Format(Strings.Dialog_Connectivity_RobloxDown, "[status.roblox.com](https://status.roblox.com)");

            if (_mustUpgrade)
                message += $"\n\n{Strings.Dialog_Connectivity_RobloxUpgradeNeeded}\n\n{Strings.Dialog_Connectivity_TryAgainLater}";
            else
                message += $"\n\n{Strings.Dialog_Connectivity_RobloxUpgradeSkip}";

            Frontend.ShowConnectivityDialog(
                String.Format(Strings.Dialog_Connectivity_UnableToConnect, "Roblox"), 
                message, 
                _mustUpgrade ? MessageBoxImage.Error : MessageBoxImage.Warning,
                exception);

            if (_mustUpgrade)
                App.Terminate(ErrorCode.ERROR_CANCELLED);
        }
        
        public async Task Run()
        {
            const string LOG_IDENT = "Bootstrapper::Run";

            App.Logger.WriteLine(LOG_IDENT, "Running bootstrapper");

            // this is now always enabled as of v2.8.0
            if (Dialog is not null)
                Dialog.CancelEnabled = true;

            SetStatus(Strings.Bootstrapper_Status_Connecting);

            var connectionResult = await Deployment.InitializeConnectivity();

            App.Logger.WriteLine(LOG_IDENT, "Connectivity check finished");

            if (connectionResult is not null)
                HandleConnectionError(connectionResult);
            
            App.AssertWindowsOSVersion();

            // if we dont know our launch type, find out now!
            if (_launchMode == LaunchMode.Unknown)
            {
                await SafeGetLatestVersionInfo();

                if (_cancelTokenSource.IsCancellationRequested)
                {
                    Dialog?.CloseBootstrapper();
                    return;
                }

                if (_launchMode == LaunchMode.Unknown)
                    throw new ApplicationException("Failed to deduce launch type");
            }

            // ensure only one instance of the bootstrapper is running at the time
            // so that we don't have stuff like two updates happening simultaneously

            bool mutexExists = Utilities.DoesMutexExist(MutexName);

            if (mutexExists)
            {
                if (!QuitIfMutexExists)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"{MutexName} mutex exists, waiting...");
                    SetStatus(Strings.Bootstrapper_Status_WaitingOtherInstances);
                }
                else
                {
                    App.Logger.WriteLine(LOG_IDENT, $"{MutexName} mutex exists, exiting!");
                    return;
                }
            }

            // wait for mutex to be released if it's not yet
            await using var mutex = new AsyncMutex(false, MutexName);

            try
            {
                await mutex.AcquireAsync(_cancelTokenSource.Token);
            }
            catch (OperationCanceledException) when (_cancelTokenSource.IsCancellationRequested)
            {
                // cancelled while queued behind another deployment:
                // a quiet exit, not a faulted bootstrapper task
                App.Logger.WriteLine(LOG_IDENT, "Cancelled while waiting for the bootstrapper mutex");
                RestorePerGameFastFlagsIfClientNotStarted();
                Dialog?.CloseBootstrapper();
                return;
            }

            _mutex = mutex;

            // reload our configs since they've likely changed by now:
            // the settings window may have switched the selected
            // instance or set a pin while this launch was starting
            // or waiting on the mutex, and acting on the stale copy
            // would launch the wrong instance or upgrade past a pin
            App.Settings.Load(alertFailure: false);
            App.State.Load(alertFailure: false);
            AppData.DistributionStateManager.Load(alertFailure: false);
            RefreshActiveInstanceAndPin();

            // a background updater that was started before a pin was
            // set must not deploy the latest version over it
            if (App.LaunchSettings.BackgroundUpdaterFlag.Active
                && !String.IsNullOrEmpty(_pinnedVersionGuid))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Background updater stopping: version is pinned to {_pinnedVersionGuid}");
                return;
            }

            await SafeGetLatestVersionInfo();

            if (_cancelTokenSource.IsCancellationRequested)
            {
                RestorePerGameFastFlagsIfClientNotStarted();
                Dialog?.CloseBootstrapper();
                return;
            }

            if (!String.IsNullOrEmpty(AppData.DistributionState.VersionGuid) && !IsVersionComplete(AppData.Directory))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Current version {AppData.DistributionState.VersionGuid} is incomplete; repairing before launch");
                SetStatus(Strings.Bootstrapper_Status_RepairingIncomplete);

                if (_noConnection)
                    TryFallbackToCompleteVersion();
            }

            // archive-fallback version: complete on disk but expired
            // on the CDN, so there is no deployment to run; switch
            // current to it directly instead of upgrading
            if (_manifestUnavailableButComplete
                && !String.Equals(AppData.DistributionState.VersionGuid, _latestVersionGuid, StringComparison.OrdinalIgnoreCase)
                && IsVersionComplete(_latestVersionDirectory))
            {
                await EnsurePinnedTargetVerifiedAsync();
                App.Logger.WriteLine(LOG_IDENT, $"Switching to {_latestVersionGuid} from the complete folder on disk (CDN manifest unavailable)");
                AppData.DistributionState.VersionGuid = _latestVersionGuid;
                SaveDistributionStatePreservingPin();
            }

            if (_activeInstance is not null
                && !App.LaunchSettings.BackgroundUpdaterFlag.Active)
                InstanceManager.TouchLastUsed(_activeInstance.Id);

            CleanupVersionsFolder(); // cleanup after background updater

            bool allModificationsApplied = true;

            if (!_noConnection)
            {
                // switching to a version that is already completely
                // deployed (the normal instance/pin switch) only
                // moves the current pointer: redeploying would
                // delete that complete folder and download it again
                // on every switch. A forced reinstall still redeploys.
                if (!_manifestUnavailableButComplete
                    && !App.LaunchSettings.ForceFlag.Active
                    && !App.State.Prop.ForceReinstall
                    && !String.Equals(AppData.DistributionState.VersionGuid, _latestVersionGuid, StringComparison.OrdinalIgnoreCase)
                    && IsTargetCompleteForSwitch())
                {
                    await EnsurePinnedTargetVerifiedAsync();
                    SwitchToCompleteTarget();
                }

                // never redeploy an archive-fallback version: the CDN
                // cannot serve it, and UpgradeRoblox would delete the
                // only complete copy before failing
                if (!_manifestUnavailableButComplete
                    && (AppData.DistributionState.VersionGuid != _latestVersionGuid || _mustUpgrade))
                {
                    bool backgroundUpdaterMutexOpen = !App.LaunchSettings.BackgroundUpdaterFlag.Active && Utilities.DoesMutexExist(BackgroundUpdaterMutexName);

                    App.Logger.WriteLine(LOG_IDENT, $"Background updater running: {backgroundUpdaterMutexOpen}");

                    AsyncMutex? backgroundUpdaterHold = null;

                    if (backgroundUpdaterMutexOpen && _mustUpgrade)
                    {
                        // I am Forced Upgrade, killer of Background Updates.
                        // Setting the kill event is not enough on its own:
                        // the background process may still be extracting
                        // into (or deleting) the very version directory
                        // this upgrade is about to rebuild, so wait for it
                        // to actually go away, then hold its mutex for the
                        // duration of the upgrade so a fresh background
                        // updater cannot start deploying underneath us.
                        Utilities.KillBackgroundUpdater();

                        var killWaitStarted = Stopwatch.StartNew();

                        while (Utilities.DoesMutexExist(BackgroundUpdaterMutexName)
                            && killWaitStarted.Elapsed < TimeSpan.FromSeconds(15)
                            && !_cancelTokenSource.IsCancellationRequested)
                        {
                            await Task.Delay(100);
                        }

                        if (Utilities.DoesMutexExist(BackgroundUpdaterMutexName))
                            App.Logger.WriteLine(LOG_IDENT, "Background updater did not stop in time, upgrading anyway");
                        else
                        {
                            backgroundUpdaterHold = new AsyncMutex(false, BackgroundUpdaterMutexName);

                            try
                            {
                                await backgroundUpdaterHold.AcquireAsync(_cancelTokenSource.Token);
                            }
                            catch (OperationCanceledException)
                            {
                                await backgroundUpdaterHold.DisposeAsync();
                                backgroundUpdaterHold = null;
                            }
                        }

                        backgroundUpdaterMutexOpen = false;
                    }

                    try
                    {
                        if (!backgroundUpdaterMutexOpen)
                        {
                            if (IsEligibleForBackgroundUpdate())
                                StartBackgroundUpdater();
                            else
                            {
                                try
                                {
                                    await UpgradeRoblox();
                                }
                                catch
                                {
                                    // a failed upgrade must not leave the
                                    // installing flag set: Cancel() would
                                    // then delete the version directory of
                                    // an install that is no longer running
                                    _isInstalling = false;
                                    throw;
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (backgroundUpdaterHold is not null)
                            await backgroundUpdaterHold.DisposeAsync();
                    }
                }

                if (_cancelTokenSource.IsCancellationRequested)
                    return;

                // merge this game's FastFlag profile (if any) into the
                // shared ClientAppSettings.json before modifications copy
                // it into the version folder. A blocked launch (another
                // game's profile is active) must not proceed: the client
                // would read the other game's flags.
                if (!TryApplyPerGameFastFlags())
                {
                    Dialog?.CloseBootstrapper();
                    return;
                }

                try
                {
                    // we require deployment details for applying modifications for a worst case scenario,
                    // where we'd need to restore files from a package that isn't present on disk and needs to be redownloaded
                    allModificationsApplied = await ApplyModifications();
                }
                catch
                {
                    RestorePerGameFastFlagsIfClientNotStarted();
                    throw;
                }
            }
            else if (!TryApplyPerGameFastFlags())
            {
                Dialog?.CloseBootstrapper();
                return;
            }
            else
            {
                // offline launch: the full modification pass needs
                // deployment details, but the active instance's mods
                // and FastFlags must still reach the version folder.
                // Skipping them would launch with whatever the
                // previous instance/default left in that folder.
                allModificationsApplied = ApplyModificationsOffline();
            }

            // check registry entries for every launch, just in case the stock bootstrapper changes it back

            if (IsStudioLaunch)
                WindowsRegistry.RegisterStudio();
            else
                WindowsRegistry.RegisterPlayer();

            if (_launchMode != LaunchMode.Player)
                await mutex.ReleaseAsync();

            if (_cancelTokenSource.IsCancellationRequested)
                RestorePerGameFastFlagsIfClientNotStarted();

            if (!App.LaunchSettings.NoLaunchFlag.Active && !_cancelTokenSource.IsCancellationRequested)
            {
                if (!App.LaunchSettings.QuietFlag.Active)
                {
                    // show some balloon tips
                    if (!_packageExtractionSuccess)
                        Frontend.ShowBalloonTip(Strings.Bootstrapper_ExtractionFailed_Title, Strings.Bootstrapper_ExtractionFailed_Message, ToolTipIcon.Warning);
                    else if (!allModificationsApplied)
                        Frontend.ShowBalloonTip(Strings.Bootstrapper_ModificationsFailed_Title, Strings.Bootstrapper_ModificationsFailed_Message, ToolTipIcon.Warning);
                }

                StartRoblox();
            }

            await mutex.ReleaseAsync();

            Dialog?.CloseBootstrapper();
        }

        private RegistryKey GetChannelRegistryKey() => Registry.CurrentUser.CreateSubKey($"SOFTWARE\\ROBLOX Corporation\\Environments\\{AppData.RegistryName}\\Channel");

        private string? GetCurrentChannelFromArgs()
        {
            const string LOG_IDENT = "Bootstrapper::GetCurrentChannelFromArgs";

            if (App.LaunchSettings.ChannelFlag.Active && !string.IsNullOrEmpty(App.LaunchSettings.ChannelFlag.Data))
            {
                App.Logger.WriteLine(LOG_IDENT, "Got from channel arg");
                return App.LaunchSettings.ChannelFlag.Data.ToLowerInvariant();
            }

            Match match = Regex.Match(
                App.LaunchSettings.RobloxLaunchArgs,
                "channel:([a-zA-Z0-9-_]+)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
            );

            if (match.Success && match.Groups.Count == 2)
            {
                App.Logger.WriteLine(LOG_IDENT, "Got from launch URI");
                return match.Groups[1].Value.ToLowerInvariant();
            }

            if (_launchMode != LaunchMode.Unknown)
            {
                using RegistryKey key = GetChannelRegistryKey();
                if (key.GetValue("www.roblox.com") is string value && !String.IsNullOrEmpty(value))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Got from registry ({AppData.RegistryName})");
                    return value;
                }
            }
            else
            {
                App.Logger.WriteLine(LOG_IDENT, "Skipping registry check, unknown launch");
            }

            App.Logger.WriteLine(LOG_IDENT, "Could not find channel");
            return null;
        }

        private void FetchCurrentChannel()
        {
            const string LOG_IDENT = "Bootstrapper::FetchCurrentChannel";

            if (_channelFetched)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Channel has already been fetched");
                return;
            }

            string? channel = GetCurrentChannelFromArgs();

            // the channel comes from launch arguments, a launch URI
            // or the registry and is written back to the registry
            // and into deployment URLs: only the plain channel-name
            // shape may pass, anything else (separators, controls,
            // overlong values) falls back to production instead of
            // being persisted or logged verbatim
            if (!String.IsNullOrEmpty(channel)
                && !Regex.IsMatch(channel, @"^[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}$"))
            {
                App.Logger.WriteLine(LOG_IDENT, "Ignoring an unusable channel value from arguments/registry");
                channel = null;
            }

            if (!String.IsNullOrEmpty(channel))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Got channel as {channel}");

                Deployment.Channel = channel;

                if (!Deployment.IsDefaultChannel)
                    App.SendStat("robloxChannel", channel);
            }
            else
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not get channel, defaulting to {Deployment.DefaultChannel}");

                Deployment.Channel = Deployment.DefaultChannel;
            }

            _channelFetched = true;
        }

        private void UpdateChannelRegistry()
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey($"SOFTWARE\\ROBLOX Corporation\\Environments\\{AppData.RegistryName}\\Channel");
            key.SetValueSafe("www.roblox.com", Deployment.IsDefaultChannel ? "" : Deployment.Channel);
        }

        /// <summary>
        /// A version GUID taken from the launch arguments is used as a
        /// directory name under the versions root, so it must be a plain
        /// name: no separators, no traversal, nothing path-like. Roblox
        /// version GUIDs look like "version-0123456789abcdef".
        /// </summary>
        private static bool IsUsableVersionGuid(string? value)
        {
            if (String.IsNullOrEmpty(value) || value.Length > 64)
                return false;

            if (value is "." or ".." || value.Contains("..", StringComparison.Ordinal))
                return false;

            foreach (char c in value)
            {
                if (!Char.IsLetterOrDigit(c) && c is not '-' and not '_' and not '.')
                    return false;
            }

            return true;
        }

        private static bool IsUsablePackageName(string? value)
        {
            if (String.IsNullOrEmpty(value) || value.Length > 128 || value is "." or "..")
                return false;

            foreach (char c in value)
            {
                if (!Char.IsLetterOrDigit(c) && c is not '-' and not '_' and not '.')
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Will throw whatever HttpClient can throw
        /// </summary>
        /// <returns></returns>
        private async Task GetLatestVersionInfo()
        {
            const string LOG_IDENT = "Bootstrapper::GetLatestVersionInfo";

            // before we do anything, we need to query our channel
            // if it's set in the launch uri, we need to use it and set the registry key for it
            // else, check if the registry key for it exists, and use it
            // VNG always deploys from the production channel, and it must never
            // read or write the regular player's channel registry key
            if (UseVng)
                Deployment.Channel = Deployment.DefaultChannel;
            else
                FetchCurrentChannel();

            string? newVersionGuid = null;
            Version? newVersion = null;

            bool versionFlagUsable = App.LaunchSettings.VersionFlag.Active && IsUsableVersionGuid(App.LaunchSettings.VersionFlag.Data);

            if (App.LaunchSettings.VersionFlag.Active && !versionFlagUsable)
                App.Logger.WriteLine(LOG_IDENT, $"Ignoring the unusable version '{App.LaunchSettings.VersionFlag.Data}' from the launch arguments");

            // a version pin (downgrader / instance) holds this launch on
            // the pinned build: the latest-version lookup is skipped
            // entirely so the normal update flow cannot overwrite the
            // downgrade. An explicit -version argument still wins.
            bool pinUsable = !versionFlagUsable
                && !IsStudioLaunch
                && InstanceManager.IsUsableVersionGuid(_pinnedVersionGuid);

            if (pinUsable)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Version pinned to {_pinnedVersionGuid}; skipping the latest-version lookup");
                newVersionGuid = _pinnedVersionGuid;
                // the human version number is unknown without the API
            }
            else if (!versionFlagUsable)
            {
                ClientVersion clientVersion;

                try
                {
                    clientVersion = await Deployment.GetInfo();
                }
                catch (InvalidChannelException ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Resetting channel from {Deployment.Channel} because {ex.StatusCode}");

                    Deployment.Channel = Deployment.DefaultChannel;
                    clientVersion = await Deployment.GetInfo();
                }

                if (!UseVng)
                    UpdateChannelRegistry();

                // the GUID becomes a directory name that is later deleted
                // recursively, so a malformed value from the deployment
                // service must be rejected exactly like a malformed
                // version flag instead of being trusted as a path
                if (!IsUsableVersionGuid(clientVersion.VersionGuid))
                    throw new InvalidDataException($"Deployment service returned an unusable version GUID '{clientVersion.VersionGuid}'");

                newVersionGuid = clientVersion.VersionGuid;
                newVersion = Utilities.ParseVersionSafe(clientVersion.Version);

                // remember every published GUID Tide sees so it stays
                // available as a downgrade target later
                if (!IsStudioLaunch && !UseVng)
                    VersionHistoryService.Record(clientVersion.VersionGuid, clientVersion.Version);
            }
            else
            {
                App.Logger.WriteLine(LOG_IDENT, $"Version set to {App.LaunchSettings.VersionFlag.Data} from arguments");
                newVersionGuid = App.LaunchSettings.VersionFlag.Data;
                // we can't determine the version
            }

            if (newVersionGuid != _latestVersionGuid)
            {
                _latestVersionGuid = newVersionGuid!;
                _latestVersion = newVersion;

                // state belonging to the previous target must not
                // leak into this one: a manifest-unavailable verdict
                // for an old GUID would otherwise skip the upgrade
                // of a perfectly deployable new one
                _manifestUnavailableButComplete = false;
                _versionPackageManifest = null!;

                _latestVersionDirectory = Path.Combine(AppData.VersionsRoot, _latestVersionGuid);

                // a pinned / explicitly versioned Player build may
                // live under an era prefix other than channel/common
                // (root, zliveforbeta, ...): probe the official CDN
                // prefixes in order so manifest and packages both
                // come from the prefix that actually serves it. The
                // probe records the winner in Deployment.LocationPrefix.
                // Gone/Unknown here is not fatal by itself: the
                // manifest fetch below (and the complete-folder
                // fallback) decides, exactly as before.
                if ((pinUsable || versionFlagUsable) && !UseVng && !IsStudioLaunch)
                {
                    var probe = await VersionHistoryService.ProbeCdnAsync(_latestVersionGuid);
                    App.Logger.WriteLine(LOG_IDENT, $"CDN prefix probe for {_latestVersionGuid}: {probe.Outcome} (prefix '{probe.Prefix}')");
                }

                string pkgManifestUrl = Deployment.GetLocation($"/{_latestVersionGuid}-rbxPkgManifest.txt", UseVng);

                try
                {
                    // capped streaming read: a manifest is a few KB,
                    // and GetStringAsync would buffer however much a
                    // broken/hostile endpoint sends into memory
                    using var manifestResponse = await App.HttpClient.GetAsync(
                        pkgManifestUrl, HttpCompletionOption.ResponseHeadersRead, _cancelTokenSource.Token);
                    manifestResponse.EnsureSuccessStatusCode();

                    if (manifestResponse.RequestMessage?.RequestUri is Uri manifestFinalUri
                        && manifestFinalUri.Scheme != Uri.UriSchemeHttps)
                        throw new InvalidDataException("Package manifest was redirected away from HTTPS");

                    using var manifestBuffer = await HttpClientEx.ReadContentCappedAsync(
                        manifestResponse.Content, 1024 * 1024, _cancelTokenSource.Token);
                    string pkgManifestData = Encoding.UTF8.GetString(manifestBuffer.ToArray());

                    _versionPackageManifest = new(pkgManifestData);
                }
                catch (Exception ex) when (!_cancelTokenSource.IsCancellationRequested
                    && (pinUsable || versionFlagUsable) && IsVersionComplete(_latestVersionDirectory))
                {
                    // expired on the CDN but complete on disk (archive
                    // fallback): there is nothing to deploy, so carry
                    // on with an empty manifest and switch to the
                    // folder as-is
                    App.Logger.WriteLine(LOG_IDENT, $"Package manifest for {_latestVersionGuid} is unavailable ({ex.Message}); using the complete folder on disk");
                    _manifestUnavailableButComplete = true;
                    _versionPackageManifest = new("v0");
                }

                // package names go into download URLs and signatures become
                // file names under the downloads folder; neither may carry
                // path separators or traversal from a malformed manifest.
                // The whole manifest is validated before anything is
                // downloaded: duplicates would extract over each other,
                // non-positive or absurd sizes break the disk-space and
                // progress accounting, and a signature that is not an
                // MD5 hex digest can never match a real package.
                if (_versionPackageManifest.Count > 256)
                    throw new InvalidDataException("Package manifest contains too many entries");

                var seenPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long totalPackedSize = 0;
                long totalUnpackedSize = 0;

                foreach (var package in _versionPackageManifest)
                {
                    if (!IsUsablePackageName(package.Name)
                        || package.Signature.Length != 32
                        || package.Signature.Any(c => !Uri.IsHexDigit(c))
                        || package.PackedSize <= 0
                        || package.Size <= 0
                        || !seenPackages.Add(package.Name))
                        throw new InvalidDataException($"Package manifest contains an unusable package entry '{package.Name}' / '{package.Signature}'");

                    totalPackedSize += package.PackedSize;
                    totalUnpackedSize += package.Size;

                    if (totalPackedSize > 16L * 1024 * 1024 * 1024
                        || totalUnpackedSize > 32L * 1024 * 1024 * 1024)
                        throw new InvalidDataException("Package manifest declares implausibly large packages");
                }
            }

            // this can happen if version is set through arguments
            if (_launchMode == LaunchMode.Unknown)
            {
                if (_versionPackageManifest.Count != 0)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Identifying launch mode from package manifest");

                    bool isPlayer = _versionPackageManifest.Exists(x => x.Name == "RobloxApp.zip");
                    App.Logger.WriteLine(LOG_IDENT, $"isPlayer: {isPlayer}");

                    _launchMode = isPlayer ? LaunchMode.Player : LaunchMode.Studio;

                    SetupAppData(); // we need to set it up again

                    // lets set the registry now
                    if (!UseVng)
                        UpdateChannelRegistry();
                }
                else
                {
                    App.Logger.WriteLine(LOG_IDENT, "Could not identify launch mode as package manifest is empty");
                }
            }
        }

        private async Task SafeGetLatestVersionInfo()
        {
            if (!_noConnection)
            {
                try
                {
                    await GetLatestVersionInfo();
                }
                catch (OperationCanceledException) when (_cancelTokenSource.IsCancellationRequested)
                {
                    // the user cancelled; that is not a connection
                    // failure and must not raise the connectivity
                    // dialog (or mark the launch offline). Run()
                    // checks the token right after this call
                    App.Logger.WriteLine("Bootstrapper::SafeGetLatestVersionInfo", "Cancelled while fetching version info");
                }
                catch (Exception ex)
                {
                    HandleConnectionError(ex);
                }
            }
        }

        private bool IsEligibleForBackgroundUpdate()
        {
            const string LOG_IDENT = "Bootstrapper::IsEligibleForBackgroundUpdate";

            if (App.LaunchSettings.BackgroundUpdaterFlag.Active)
            {
                App.Logger.WriteLine(LOG_IDENT, "Not eligible: Is the background updater process");
                return false;
            }

            if (!App.Settings.Prop.BackgroundUpdatesEnabled)
            {
                App.Logger.WriteLine(LOG_IDENT, "Not eligible: Background updates disabled");
                return false;
            }

            if (_mustUpgrade)
            {
                App.Logger.WriteLine(LOG_IDENT, "Not eligible: Must upgrade is true");
                return false;
            }

            if (!String.IsNullOrEmpty(_pinnedVersionGuid))
            {
                App.Logger.WriteLine(LOG_IDENT, "Not eligible: Version is pinned");
                return false;
            }

            // at least 5GB of free space
            const long minimumFreeSpace = 5_000_000_000;
            long space = Filesystem.GetFreeDiskSpace(Paths.Base);
            if (space < minimumFreeSpace)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Not eligible: User has {space} free space, at least {minimumFreeSpace} is required");
                return false;
            }

            if (_latestVersion == default)
            {
                App.Logger.WriteLine(LOG_IDENT, "Not eligible: Latest version is undefined");
                return false;
            }

            Version? currentVersion = Utilities.GetRobloxVersion(AppData);
            if (currentVersion == default)
            {
                App.Logger.WriteLine(LOG_IDENT, "Not eligible: Current version is undefined");
                return false;
            }

            // always normally upgrade for downgrades
            if (currentVersion.Minor > _latestVersion.Minor)
            {
                App.Logger.WriteLine(LOG_IDENT, "Not eligible: Downgrade");
                return false;
            }

            // only background update if we're:
            // - one major update behind
            // - the same major update
            int diff = _latestVersion.Minor - currentVersion.Minor;
            if (diff == 0 || diff == 1)
            {
                App.Logger.WriteLine(LOG_IDENT, "Eligible");
                return true;
            }
            else
            {
                App.Logger.WriteLine(LOG_IDENT, $"Not eligible: Major version diff is {diff}");
                return false;
            }
        }

        private static long ParseLaunchPlaceId(string launchCommandLine)
        {
            // deeplinks carry placeId=..., roblox-player URIs carry it
            // URL-encoded inside placelauncherurl. Decode a bounded number
            // of times; never log the URI itself (it can carry tickets
            // and private-server access codes).
            string text = launchCommandLine ?? string.Empty;

            for (int i = 0; i < 3; i++)
            {
                var match = Regex.Match(text, @"placeId\s*=\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

                if (match.Success && long.TryParse(match.Groups[1].Value, out long placeId) && placeId > 0)
                    return placeId;

                string decoded;

                try
                {
                    decoded = Uri.UnescapeDataString(text);
                }
                catch (Exception)
                {
                    break;
                }

                if (decoded == text)
                    break;

                text = decoded;
            }

            return 0;
        }

        /// <summary>
        /// Apply the per-game FastFlag profile for this launch.
        /// Returns false when the launch must not proceed because the
        /// shared ClientAppSettings.json currently holds another game's
        /// merged flags (or is unreadable).
        /// </summary>
        private bool TryApplyPerGameFastFlags()
        {
            const string LOG_IDENT = "Bootstrapper::TryApplyPerGameFastFlags";

            // VNG never uses instances or their FastFlags folders, and
            // the per-game merge target is the active instance's file:
            // merging for a VNG launch would pollute that file while
            // the VNG client reads the shared folder's unmerged copy
            if (_launchMode != LaunchMode.Player
                || UseVng
                || App.LaunchSettings.BackgroundUpdaterFlag.Active
                || App.LaunchSettings.NoLaunchFlag.Active)
                return true;

            long placeId = ParseLaunchPlaceId(_launchCommandLine);

            if (placeId <= 0)
            {
                // generic launch with no known game: it would still read
                // ClientAppSettings.json, so an active session for some
                // other game blocks it too
                var pending = PerGameFastFlagService.GetPendingRecovery();

                if (pending is not null && (pending.AnyParticipantAlive || pending.IsCorrupt))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Launch blocked: a per-game FastFlag session is active");
                    Frontend.ShowMessageBox(Strings.Menu_PerGameFastFlags_LaunchBlocked, MessageBoxImage.Warning);
                    return false;
                }

                if (pending is not null)
                    PerGameFastFlagService.RecoverPendingRestore();

                return true;
            }

            var result = PerGameFastFlagService.ApplyForLaunch(placeId);
            _perGameLease = result.Lease;

            App.Logger.WriteLine(LOG_IDENT, $"Per-game FastFlags for place {placeId}: {result.Status}");

            if (_perGameLease is null && !result.CanLaunchWithoutProfile)
            {
                string message = result.Status == PerGameFastFlagApplyStatus.BlockedByActiveSession
                    ? Strings.Menu_PerGameFastFlags_LaunchBlocked
                    : Strings.Menu_PerGameFastFlags_LaunchFailed;

                Frontend.ShowMessageBox(message, MessageBoxImage.Warning);
                return false;
            }

            if (result.Status == PerGameFastFlagApplyStatus.Failed)
            {
                // fully rolled back: launching with the global flags is
                // safe, but tell the user the profile did not apply
                Frontend.ShowBalloonTip(
                    Strings.Menu_PerGameFastFlags_Title,
                    Strings.Menu_PerGameFastFlags_LaunchFailed,
                    ToolTipIcon.Warning);
            }

            return true;
        }

        private void RestorePerGameFastFlagsIfClientNotStarted()
        {
            if (_perGameLease is null || _perGameClientStarted)
                return;

            try
            {
                var result = PerGameFastFlagService.Restore(_perGameLease);
                App.Logger.WriteLine("Bootstrapper::RestorePerGameFastFlags", $"Restore after aborted launch: {result.Status}");
            }
            catch (Exception ex)
            {
                App.Logger.WriteException("Bootstrapper::RestorePerGameFastFlags", ex);
            }

            _perGameLease = null;
        }

        private void StartPerGameFastFlagRestoreWatcher()
        {
            const string LOG_IDENT = "Bootstrapper::StartPerGameFastFlagRestoreWatcher";

            if (_perGameLease is null || _appPid <= 0)
                return;

            PerGameFastFlagService.MarkClientStarted(_perGameLease, _appPid);

            try
            {
                string data = $"{_perGameLease.SessionId}|{_perGameLease.ParticipantId}|{_perGameLease.PlaceId}|{_appPid}";

                var startInfo = new ProcessStartInfo
                {
                    FileName = Paths.Process,
                    UseShellExecute = false
                };

                startInfo.ArgumentList.Add("-pergamefastflagwatcher");
                startInfo.ArgumentList.Add(data);

                using var watcherProcess = Process.Start(startInfo);
                App.Logger.WriteLine(LOG_IDENT, "Started per-game FastFlag restore watcher");
            }
            catch (Exception ex)
            {
                // the recovery file plus the recorded client pid keep the
                // session recoverable on the next Tide launch; restoring
                // now would pull the flags from under the running client
                App.Logger.WriteLine(LOG_IDENT, "Failed to start the per-game FastFlag restore watcher; recovery will happen on a later launch");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private void StartRoblox()
        {
            const string LOG_IDENT = "Bootstrapper::StartRoblox";

            SetStatus(Strings.Bootstrapper_Status_Starting);

            // a launch URI comes from the browser/OS and is externally influenced.
            // it is meant to be a single argument: reject anything that could break
            // out of argument quoting (quotes, whitespace, control characters), and
            // pass a valid URI through ArgumentList with no shell parsing involved.
            // internally generated argument strings (e.g. studio local file launches)
            // keep going through the plain Arguments string as before.
            string launchArgs = _launchCommandLine.Trim();

            bool isLaunchUri = launchArgs.StartsWith("roblox:", StringComparison.OrdinalIgnoreCase)
                || launchArgs.StartsWith("roblox-player:", StringComparison.OrdinalIgnoreCase)
                || launchArgs.StartsWith("roblox-studio:", StringComparison.OrdinalIgnoreCase)
                || launchArgs.StartsWith("roblox-studio-auth:", StringComparison.OrdinalIgnoreCase);

            if (isLaunchUri && launchArgs.Any(c => c == '"' || Char.IsWhiteSpace(c) || Char.IsControl(c)))
            {
                App.Logger.WriteLine(LOG_IDENT, "Launch URI contains invalid characters, aborting launch");
                RestorePerGameFastFlagsIfClientNotStarted();
                return;
            }

            bool runAsAdmin = _launchMode == LaunchMode.Player && ShouldRunAsAdmin();

            var startInfo = new ProcessStartInfo()
            {
                FileName = AppData.ExecutablePath,
                WorkingDirectory = AppData.Directory
            };

            if (isLaunchUri && !runAsAdmin)
            {
                startInfo.UseShellExecute = false;
                startInfo.ArgumentList.Add(launchArgs);
            }
            else
            {
                startInfo.Arguments = _launchCommandLine;
            }

            if (runAsAdmin)
            {
                startInfo.Verb = "runas";
                startInfo.UseShellExecute = true;
            }
            else if (_launchMode == LaunchMode.StudioAuth)
            {
                using var studioAuthProcess = Process.Start(startInfo);
                return;
            }

            string? logFileName = null;

            string rbxDir = Path.Combine(Paths.LocalAppData, "Roblox");
            if (!Directory.Exists(rbxDir))
                Directory.CreateDirectory(rbxDir);

            string rbxLogDir = Path.Combine(rbxDir, "logs");
            if (!Directory.Exists(rbxLogDir))
                Directory.CreateDirectory(rbxLogDir);

            using var logWatcher = new FileSystemWatcher()
            {
                Path = rbxLogDir,
                Filter = "*.log",
                EnableRaisingEvents = true
            };

            using var logCreatedEvent = new AutoResetEvent(false);

            logWatcher.Created += (_, e) =>
            {
                logWatcher.EnableRaisingEvents = false;
                logFileName = e.FullPath;
                logCreatedEvent.Set();
            };

            // v2.2.0 - byfron will trip if we keep a process handle open for over a minute, so we're doing this now
            try
            {
                using var process = Process.Start(startInfo)!;
                _appPid = process.Id;

                try { _appStartTime = process.StartTime; }
                catch { _appStartTime = null; }
                _perGameClientStarted = true;
                StartPerGameFastFlagRestoreWatcher();
                StartPostLaunchWatch();
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // 1223 = ERROR_CANCELLED, gets thrown if a UAC prompt is cancelled
                RestorePerGameFastFlagsIfClientNotStarted();
                return;
            }
            catch (Exception ex)
            {
                // a failed Process.Start does not mean the executable is
                // corrupt (antivirus interference, a transient lock, a UAC
                // race): never delete a working install over it. The real
                // error is logged and rethrown as-is.
                App.Logger.WriteLine(LOG_IDENT, "Failed to start Roblox");
                App.Logger.WriteException(LOG_IDENT, ex);
                RestorePerGameFastFlagsIfClientNotStarted();
                throw;
            }

            App.Logger.WriteLine(LOG_IDENT, $"Started Roblox (PID {_appPid}), waiting for log file");

            logCreatedEvent.WaitOne(TimeSpan.FromSeconds(15));

            if (String.IsNullOrEmpty(logFileName))
            {
                App.Logger.WriteLine(LOG_IDENT, "Unable to identify log file");
                Frontend.ShowPlayerErrorDialog();
                return;
            }
            else
            {
                App.Logger.WriteLine(LOG_IDENT, $"Got log file as {logFileName}");
            }

            _mutex?.ReleaseAsync();

            if (IsStudioLaunch)
                return;

            var autoclosePids = new List<int>();

            // launch custom integrations now
            foreach (var integration in App.Settings.Prop.CustomIntegrations)
            {
                // re-validate at the launch site with the same check
                // settings import applies (absolute local .exe path
                // only), so a hand-edited Settings.json or an older
                // Tide's settings cannot launch a relative, UNC,
                // device or non-.exe location. Only the integration
                // name and the location's file name are ever logged:
                // launch args may carry secrets and the full path is
                // the user's own folder layout.
                string logName = (integration.Name ?? "").Replace('\r', ' ').Replace('\n', ' ');
                string integrationLogFileName = Path.GetFileName(integration.Location ?? "").Replace('\r', ' ').Replace('\n', ' ');

                if (!SettingsTransfer.IsValidCustomIntegrationLocation(integration.Location))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Skipping custom integration '{logName}' ({integrationLogFileName}): location is not an absolute local .exe path");
                    continue;
                }

                // same for the arguments: no URLs, UNC paths,
                // environment expansion or shell metacharacters,
                // however they got into the settings. The arguments
                // themselves are never logged.
                if (!SettingsTransfer.IsValidCustomIntegrationLaunchArgs(integration.LaunchArgs))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Skipping custom integration '{logName}' ({integrationLogFileName}): launch arguments contain a URL, UNC path, environment expansion or shell metacharacters");
                    continue;
                }

                App.Logger.WriteLine(LOG_IDENT, $"Launching custom integration '{logName}' ({integrationLogFileName} - autoclose is {integration.AutoClose})");

                int pid = 0;

                try
                {
                    using var process = Process.Start(new ProcessStartInfo
                    {
                        FileName = integration.Location,
                        Arguments = (integration.LaunchArgs ?? "").Replace("\r\n", " "),
                        WorkingDirectory = Path.GetDirectoryName(integration.Location),
                        UseShellExecute = true
                    })!;

                    pid = process.Id;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to launch integration '{logName}' ({integrationLogFileName}): {ex.GetType().Name}");
                }

                if (integration.AutoClose && pid != 0)
                    autoclosePids.Add(pid);
            }

            // the watcher is also the durable holder of the multi-instance
            // singleton mutex, so it has to run whenever multi-instance is
            // on, not only when activity tracking or autoclose need it
            if (App.Settings.Prop.EnableActivityTracking || App.Settings.Prop.EnableMultiInstance || App.LaunchSettings.TestModeFlag.Active || autoclosePids.Any())
            {
                // zero timeout: when a watcher is already running (e.g. a
                // second multi-instance launch) waiting here would stall
                // this launch for the whole timeout and then give up
                // anyway; the watcher itself waits to acquire the lock, so
                // a duplicate spawn racing the first watcher is harmless
                using var ipl = new InterProcessLock("Watcher", TimeSpan.Zero);

                var watcherData = new WatcherData 
                { 
                    ProcessId = _appPid, 
                    LogFile = logFileName, 
                    AutoclosePids = autoclosePids
                };

                string watcherDataArg = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(watcherData)));

                // ArgumentList, not a hand-quoted string: the data is
                // base64 today, but no value should ever have to be
                // trusted to stay quote-free
                var watcherStartInfo = new ProcessStartInfo
                {
                    FileName = Paths.Process,
                    UseShellExecute = false
                };

                watcherStartInfo.ArgumentList.Add("-watcher");
                watcherStartInfo.ArgumentList.Add(watcherDataArg);

                if (App.LaunchSettings.TestModeFlag.Active)
                    watcherStartInfo.ArgumentList.Add("-testmode");

                if (ipl.IsAcquired)
                {
                    try
                    {
                        using var watcherProcess = Process.Start(watcherStartInfo);
                    }
                    catch (Exception ex)
                    {
                        // Roblox is already running at this point; failing
                        // to spawn its watcher must not fail the launch
                        App.Logger.WriteLine(LOG_IDENT, "Failed to start the watcher process");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }
            }

            // allow for window to show, since the log is created pretty far beforehand
            Thread.Sleep(1000);
        }

        /// <summary>
        /// Optional post-launch watch over the Player process
        /// (opt-in setting; archive-sourced/pinned builds are the
        /// ones it exists for). Player-only: Studio and VNG are
        /// unchanged. A watch failure must never fail the launch.
        /// </summary>
        private void StartPostLaunchWatch()
        {
            const string LOG_IDENT = "Bootstrapper::StartPostLaunchWatch";

            try
            {
                if (IsStudioLaunch || UseVng || _appPid <= 0)
                    return;

                // experimental restricted launch, independent of
                // the watch setting
                if (App.Settings.Prop.RestrictedLaunchEnabled)
                {
                    bool assigned = RestrictedLaunch.TryAssignToJobObject(_appPid, out string detail);
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Restricted launch for PID {_appPid}: {(assigned ? "assigned" : "not assigned")} ({detail})");
                }

                if (!App.Settings.Prop.PostLaunchWatchEnabled)
                    return;

                // a pinned / explicitly versioned launch is the
                // downgrade path, i.e. the build may have come
                // from a community archive rather than the CDN
                bool archiveSourced = InstanceManager.IsUsableVersionGuid(_pinnedVersionGuid)
                    || App.LaunchSettings.VersionFlag.Active;

                ProcessWatch.StartWatch(_appPid, AppData.Directory, archiveSourced);
                App.Logger.WriteLine(LOG_IDENT, $"Post-launch watch started for PID {_appPid} (archive-sourced: {archiveSourced})");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to start the post-launch watch");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private bool ShouldRunAsAdmin()
        {
            foreach (var root in WindowsRegistry.Roots)
            {
                using var key = root.OpenSubKey("SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers");

                if (key is null)
                    continue;

                string? flags = (string?)key.GetValue(AppData.ExecutablePath);

                if (flags is not null && flags.Contains("RUNASADMIN", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        public void Cancel()
        {
            const string LOG_IDENT = "Bootstrapper::Cancel";

            if (_cancelTokenSource.IsCancellationRequested)
                return;

            App.Logger.WriteLine(LOG_IDENT, "Cancelling launch...");

            _cancelTokenSource.Cancel();

            if (Dialog is not null)
                Dialog.CancelEnabled = false;

            if (_isInstalling)
            {
                try
                {
                    // clean up the partial install, but never the live
                    // version directory: a forced reinstall of the current
                    // version installs into that very directory, and
                    // deleting it would destroy the working install.
                    // The same applies to a pinned version (another
                    // instance may be waiting on exactly this folder)
                    // and to any folder that is already complete: a
                    // cancelled redeploy must not destroy a working
                    // copy, least of all one the CDN no longer serves
                    bool isLiveDirectory = !String.IsNullOrEmpty(_latestVersionGuid)
                        && String.Equals(_latestVersionGuid, AppData.DistributionState.VersionGuid, StringComparison.OrdinalIgnoreCase);
                    bool isPinnedDirectory = !String.IsNullOrEmpty(_latestVersionGuid)
                        && InstanceManager.GetAllPinnedVersionGuids().Contains(_latestVersionGuid);

                    // extraction tasks may still be writing into
                    // the folder on background threads: deleting
                    // underneath them races their writes (and the
                    // delete itself half-fails). An incomplete
                    // folder left behind is repaired or cleaned up
                    // by the next launch; a torn one is not better
                    bool extractionStillRunning = _extractionTasks is not null
                        && _extractionTasks.Any(task => !task.IsCompleted);

                    if (extractionStillRunning)
                        App.Logger.WriteLine(LOG_IDENT, "Extraction is still running; leaving the partial install for the next launch to repair instead of deleting under it");
                    else if (!isLiveDirectory && !isPinnedDirectory
                        && Directory.Exists(_latestVersionDirectory)
                        && !IsVersionComplete(_latestVersionDirectory))
                        SafeDirectoryDelete.DeleteRecursive(_latestVersionDirectory);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Could not fully clean up installation!");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }
            else if (_appPid != 0)
            {
                try
                {
                    using var process = Process.GetProcessById(_appPid);

                    // a recycled PID must never be killed in the
                    // client's place: only the exact process this
                    // launch started (same start time) may be ended
                    if (_appStartTime is not null && process.StartTime != _appStartTime.Value)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"PID {_appPid} now belongs to a different process; not killing it");
                    }
                    else if (!process.HasExited)
                    {
                        process.Kill();
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not stop the launched client (PID {_appPid})");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            Dialog?.CloseBootstrapper();

            App.SoftTerminate(ErrorCode.ERROR_CANCELLED);
        }
#endregion

        #region Roblox Install
        private static bool TryDeleteRobloxInDirectory(string dir)
        {
            // check if the roblox executable is present in the directory
            string clientPath = Path.Combine(dir, "RobloxPlayerBeta.exe");
            if (!File.Exists(clientPath))
            {
                clientPath = Path.Combine(dir, "RobloxStudioBeta.exe");
                if (!File.Exists(clientPath))
                    return true; // ok???
            }

            try
            {
                File.Delete(clientPath);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public void CleanupVersionsFolder()
        {
            const string LOG_IDENT = "Bootstrapper::CleanupVersionsFolder";

            if (App.LaunchSettings.BackgroundUpdaterFlag.Active)
            {
                App.Logger.WriteLine(LOG_IDENT, "Background updater tried to cleanup, stopping!");
                return;
            }

            // A background deployment writes a version folder that is not
            // recorded as current until it finishes. Cleaning up while it
            // runs can delete that in-progress deployment (or files it is
            // extracting), leaving a current-but-incomplete install.
            if (Utilities.DoesMutexExist(BackgroundUpdaterMutexName))
            {
                App.Logger.WriteLine(LOG_IDENT, "Background updater is running, skipping cleanup.");
                return;
            }

            // the other product shares this versions root and holds
            // a different mutex: its in-progress deployment target is
            // neither current nor pinned yet, so cleaning now could
            // delete the folder it is extracting into
            string[] otherDeploymentMutexes =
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

            if (otherDeploymentMutexes.Any(name =>
                    !String.Equals(name, MutexName, StringComparison.Ordinal)
                    && Utilities.DoesMutexExist(name)))
            {
                App.Logger.WriteLine(LOG_IDENT, "Another deployment is running, skipping cleanup.");
                return;
            }

            // current/pin GUIDs must be the ones on disk now, not
            // this process's possibly stale copies: a pin set in the
            // settings window after this process started would
            // otherwise look like a stale folder and be deleted
            foreach (var state in new[] { App.PlayerState, App.StudioState, App.VngState })
            {
                if (state.HasFileOnDiskChanged())
                    state.Load(alertFailure: false);
            }

            // only ever clean the versions root that belongs to the product
            // being deployed: the regular root keeps the player and studio
            // GUIDs, the VNG root keeps only the VNG GUID
            string versionsRoot = AppData.VersionsRoot;

            var keptGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (String.Equals(versionsRoot, Paths.VersionsVng, StringComparison.OrdinalIgnoreCase))
            {
                if (App.VngState.LoadFailed)
                {
                    App.Logger.WriteLine(LOG_IDENT, "VNG state is unreadable, skipping cleanup.");
                    return;
                }

                keptGuids.Add(App.VngState.Prop.VersionGuid);
            }
            else
            {
                // one unreadable state is enough to make its
                // product's current folder look stale
                if (App.PlayerState.LoadFailed || App.StudioState.LoadFailed)
                {
                    App.Logger.WriteLine(LOG_IDENT, "A distribution state is unreadable, skipping cleanup.");
                    return;
                }
                // pins live in InstanceStore.json; if it cannot be read
                // they are unknown, and deleting on that basis could
                // remove a pinned instance's only version folder
                if (InstanceManager.IsStoreUnreadable())
                {
                    App.Logger.WriteLine(LOG_IDENT, "Instance store is unreadable, skipping cleanup.");
                    return;
                }

                keptGuids.Add(App.PlayerState.Prop.VersionGuid);
                keptGuids.Add(App.StudioState.Prop.VersionGuid);

                // downgrader/instance pins: those version folders are
                // deliberate installs, not stale leftovers
                foreach (string pinnedGuid in InstanceManager.GetAllPinnedVersionGuids())
                    keptGuids.Add(pinnedGuid);
            }

            if (!String.IsNullOrEmpty(_latestVersionGuid))
                keptGuids.Add(_latestVersionGuid);

            // if the state files could not be loaded, every recorded GUID
            // is empty and every installed version would look stale: skip
            // cleanup entirely rather than deleting a working install
            if (keptGuids.All(x => String.IsNullOrEmpty(x)))
            {
                App.Logger.WriteLine(LOG_IDENT, "No version GUIDs are recorded, skipping cleanup.");
                return;
            }

            if (!Directory.Exists(versionsRoot))
            {
                App.Logger.WriteLine(LOG_IDENT, "Versions directory does not exist, skipping cleanup.");
                return;
            }

            foreach (string dir in Directory.GetDirectories(versionsRoot))
            {
                string dirName = Path.GetFileName(dir);

                // an archive-fallback deploy stages into
                // "<guid>.archive-staging-<stamp>" (and parks a
                // displaced folder as "<guid>.incomplete-<stamp>")
                // before the pin is recorded; deleting either
                // mid-deploy destroys the only copy being verified.
                // The deploy holds the bootstrapper mutex, so this
                // is defence in depth - but only for recent folders,
                // so crash orphans are still reclaimed eventually
                if ((dirName.Contains(".archive-staging-", StringComparison.OrdinalIgnoreCase)
                        || dirName.Contains(".incomplete-", StringComparison.OrdinalIgnoreCase))
                    && DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) < TimeSpan.FromHours(2))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Skipping recent archive staging folder {dirName}");
                    continue;
                }

                bool isArchiveLeftover = dirName.Contains(".archive-staging-", StringComparison.OrdinalIgnoreCase)
                    || dirName.Contains(".incomplete-", StringComparison.OrdinalIgnoreCase);

                // only version folders (and old archive leftovers)
                // are cleanup fodder: anything else in the root is
                // not Tide's to delete, and a link must never be
                // deleted through to its target
                if (!isArchiveLeftover && !InstanceManager.IsUsableVersionGuid(dirName))
                    continue;

                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                        continue;
                }
                catch
                {
                    continue;
                }

                if (!keptGuids.Contains(dirName))
                {
                    // TODO: this is too expensive
                    //Filesystem.AssertReadOnlyDirectory(dir);

                    // check if it's still being used first
                    // we dont want to accidentally delete the files of a running roblox instance
                    if (!TryDeleteRobloxInDirectory(dir))
                        continue;

                    try
                    {
                        SafeDirectoryDelete.DeleteRecursive(dir);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Failed to delete {dir}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }
            }
        }

        private void MigrateCompatibilityFlags()
        {
            const string LOG_IDENT = "Bootstrapper::MigrateCompatibilityFlags";

            string oldClientLocation = Path.Combine(AppData.VersionsRoot, AppData.DistributionState.VersionGuid, AppData.ExecutableName);
            string newClientLocation = Path.Combine(_latestVersionDirectory, AppData.ExecutableName);

            // move old compatibility flags for the old location
            using RegistryKey appFlagsKey = Registry.CurrentUser.CreateSubKey($"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\AppCompatFlags\\Layers");
            string? appFlags = appFlagsKey.GetValue(oldClientLocation) as string;

            if (appFlags is not null)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Migrating app compatibility flags from {oldClientLocation} to {newClientLocation}...");
                appFlagsKey.SetValueSafe(newClientLocation, appFlags);
                appFlagsKey.DeleteValueSafe(oldClientLocation);
            }
        }

        private bool IsRobloxRunning()
        {
            Process[] processes = Process.GetProcessesByName(AppData.ProcessName);

            foreach (Process process in processes)
                process.Dispose();

            return processes.Length > 0;
        }

        private void KillRobloxInstances()
        {
            const string LOG_IDENT = "Bootstrapper::KillRobloxInstances";

            List<Process> processes = new List<Process>();
            processes.AddRange(Process.GetProcessesByName(AppData.ProcessName));
            processes.AddRange(Process.GetProcessesByName("RobloxCrashHandler")); // roblox studio doesnt depend on crash handler being open, so this should be fine

            foreach (Process process in processes)
            {
                try
                {
                    process.Kill();
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to close process {process.Id}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            // Kill only signals the process; the version directory is
            // deleted and rebuilt right after this, so wait (bounded) for
            // the processes to actually exit and release their file locks
            var waitStarted = Stopwatch.StartNew();

            foreach (Process process in processes)
            {
                try
                {
                    int remaining = (int)(TimeSpan.FromSeconds(10) - waitStarted.Elapsed).TotalMilliseconds;

                    if (remaining > 0)
                        process.WaitForExit(remaining);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to wait for process {process.Id} to exit");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        private async Task GracefullyCloseRobloxInstances()
        {
            const string LOG_IDENT = "Bootstrapper::GracefullyCloseRobloxInstances";

            // bounded wait: a Studio window that never closes (unsaved
            // work prompt, no main window at all) must not hang the
            // upgrade forever; after the timeout the upgrade proceeds
            // into the new version directory and leaves the running
            // instance on the old one
            var closeStarted = Stopwatch.StartNew();

            while (closeStarted.Elapsed < TimeSpan.FromSeconds(30))
            {
                Process[] processes = Process.GetProcessesByName(AppData.ProcessName);

                if (processes.Length == 0)
                    break;

                foreach (Process process in processes)
                {
                    try
                    {
                        process.CloseMainWindow();
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Failed to close process {process.Id}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }

                try
                {
                    await Task.Delay(1000, _cancelTokenSource.Token);
                }
                catch (TaskCanceledException)
                {
                    return;
                }
            }

            var remaining = Process.GetProcessesByName(AppData.ProcessName);

            try
            {
                if (remaining.Length > 0)
                    App.Logger.WriteLine(LOG_IDENT, "Roblox instances are still running after the graceful-close timeout, continuing the upgrade anyway");
            }
            finally
            {
                foreach (var process in remaining)
                    process.Dispose();
            }
        }

        /// <summary>
        /// Waits for already-started package extractions to finish
        /// before giving up on a cancelled upgrade. Returning while
        /// they still write into the version folder lets the caller
        /// release the bootstrapper mutex (and Cancel delete the
        /// folder) underneath them, so the next launch can deploy
        /// into the same folder concurrently with a zombie
        /// extraction from this one.
        /// </summary>
        private async Task AwaitExtractionTasksQuietly(List<Task<bool>> extractionTasks)
        {
            if (extractionTasks.Count == 0)
                return;

            try
            {
                await Task.WhenAll(extractionTasks);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("Bootstrapper::UpgradeRoblox", "Package extraction did not finish cleanly after cancellation");
                App.Logger.WriteException("Bootstrapper::UpgradeRoblox", ex);
            }
        }

        private async Task UpgradeRoblox()
        {
            const string LOG_IDENT = "Bootstrapper::UpgradeRoblox";

            Directory.CreateDirectory(Paths.Base);
            Directory.CreateDirectory(Paths.Downloads);
            Directory.CreateDirectory(AppData.VersionsRoot);

            _isInstalling = true;

            if (!App.LaunchSettings.BackgroundUpdaterFlag.Active)
            {
                SetStatus(Strings.Bootstrapper_Status_ShuttingDown);

                if (IsStudioLaunch)
                    await GracefullyCloseRobloxInstances();
                else if (App.Settings.Prop.EnableMultiInstance && IsRobloxRunning())
                {
                    // multi-instance is on and a player is already running:
                    // killing it here would make every additional launch
                    // close the existing window, which is exactly what
                    // multi-instance exists to avoid. A new version installs
                    // into its own directory and a repair extracts over the
                    // live one, so proceed without killing; files locked by
                    // the running instance fail extraction individually and
                    // are logged, and the running instance keeps playing.
                    App.Logger.WriteLine(LOG_IDENT, "Multi-instance is enabled and Roblox is already running, skipping KillRobloxInstances for this upgrade/repair");
                }
                else
                    KillRobloxInstances();

                if (_cancelTokenSource.IsCancellationRequested)
                    return;

                // get a fully clean install, unless this is a reinstall
                // of the version that is already current: deleting the
                // live directory first would leave no working install at
                // all if the deployment then fails, so extract over it.
                // A complete non-current folder (a pinned version being
                // force-redeployed, say) gets the same protection:
                // extracting over it repairs it, deleting it first
                // destroys the only copy if the download then fails
                bool isLiveDirectory = String.Equals(_latestVersionGuid, AppData.DistributionState.VersionGuid, StringComparison.OrdinalIgnoreCase);

                if (!isLiveDirectory && Directory.Exists(_latestVersionDirectory)
                    && !IsVersionComplete(_latestVersionDirectory))
                {
                    try
                    {
                        SafeDirectoryDelete.DeleteRecursive(_latestVersionDirectory);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Failed to delete the latest version directory");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }
            }

            if (String.IsNullOrEmpty(AppData.DistributionState.VersionGuid))
                SetStatus(Strings.Bootstrapper_Status_Installing);
            else
                SetStatus(Strings.Bootstrapper_Status_Upgrading);

            Directory.CreateDirectory(_latestVersionDirectory);

            var cachedPackageHashes = Directory.GetFiles(Paths.Downloads).Select(x => Path.GetFileName(x));

            // package manifest states packed size and uncompressed size in exact bytes
            long totalSizeRequired = 0;

            // packed size only matters if we don't already have the package cached on disk
            // (long sums: a full Studio deployment is multiple gigabytes and
            // int sums overflow into a negative requirement)
            totalSizeRequired += _versionPackageManifest.Where(x => !cachedPackageHashes.Contains(x.Signature)).Sum(x => (long)x.PackedSize);
            totalSizeRequired += _versionPackageManifest.Sum(x => (long)x.Size);

            // headroom for AppSettings/state/logs and the mod copy
            // that follows: passing with exactly the package bytes
            // free still dies mid-deployment when those land
            totalSizeRequired += 64L * 1024 * 1024;

            if (Filesystem.GetFreeDiskSpace(Paths.Base) < totalSizeRequired)
            {
                Frontend.ShowMessageBox(Strings.Bootstrapper_NotEnoughSpace, MessageBoxImage.Error);
                App.Terminate(ErrorCode.ERROR_INSTALL_FAILURE);
                return;
            }

            if (Dialog is not null)
            {
                Dialog.ProgressStyle = ProgressBarStyle.Continuous;
                Dialog.TaskbarProgressState = TaskbarItemProgressState.Normal;

                Dialog.ProgressMaximum = ProgressBarMaximum;

                // compute total bytes to download
                long totalPackedSize = _versionPackageManifest.Sum(package => (long)package.PackedSize);
                _progressIncrement = (double)ProgressBarMaximum / totalPackedSize;

                if (Dialog is WinFormsDialogBase)
                    _taskbarProgressMaximum = (double)TaskbarProgressMaximumWinForms;
                else
                    _taskbarProgressMaximum = (double)TaskbarProgressMaximumWpf;

                _taskbarProgressIncrement = _taskbarProgressMaximum / (double)totalPackedSize;
            }

            var extractionTasks = new List<Task<bool>>();
            _extractionTasks = extractionTasks;

            foreach (var package in _versionPackageManifest)
            {
                if (_cancelTokenSource.IsCancellationRequested)
                {
                    await AwaitExtractionTasksQuietly(extractionTasks);
                    return;
                }

                // download all the packages synchronously
                await DownloadPackage(package);

                // we'll extract the runtime installer later if we need to
                if (package.Name == "WebView2RuntimeInstaller.zip")
                    continue;

                // extract the package async immediately after download
                extractionTasks.Add(Task.Run(() => ExtractPackage(package), _cancelTokenSource.Token));
            }

            if (_cancelTokenSource.IsCancellationRequested)
            {
                await AwaitExtractionTasksQuietly(extractionTasks);
                return;
            }

            if (Dialog is not null)
            {
                Dialog.ProgressStyle = ProgressBarStyle.Marquee;
                Dialog.TaskbarProgressState = TaskbarItemProgressState.Indeterminate;
                SetStatus(Strings.Bootstrapper_Status_Configuring);
            }

            bool[] extractionResults;

            try
            {
                extractionResults = await Task.WhenAll(extractionTasks);
            }
            catch (OperationCanceledException) when (_cancelTokenSource.IsCancellationRequested)
            {
                // extraction tasks started with the cancel token
                // fault as cancelled instead of reporting a result;
                // that is the user cancelling, not a failed deploy
                App.Logger.WriteLine(LOG_IDENT, "Package extraction cancelled");
                return;
            }

            if (_cancelTokenSource.IsCancellationRequested)
                return;

            if (extractionResults.Any(x => !x) || !_packageExtractionSuccess)
            {
                App.Logger.WriteLine(LOG_IDENT, "Extraction did not complete cleanly; keeping the previous version current");
                _isInstalling = false;
                throw new InvalidOperationException("Roblox package extraction was incomplete; the previous version was kept.");
            }

            App.Logger.WriteLine(LOG_IDENT, "Writing AppSettings.xml...");
            await File.WriteAllTextAsync(Path.Combine(_latestVersionDirectory, "AppSettings.xml"), AppSettings);

            if (_cancelTokenSource.IsCancellationRequested)
                return;

            if (App.State.Prop.PromptWebView2Install)
            {
                using var hklmKey = Registry.LocalMachine.OpenSubKey("SOFTWARE\\WOW6432Node\\Microsoft\\EdgeUpdate\\Clients\\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}");
                using var hkcuKey = Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\EdgeUpdate\\Clients\\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}");

                if (hklmKey is not null || hkcuKey is not null)
                {
                    // reset prompt state if the user has it installed
                    App.State.Prop.PromptWebView2Install = true;
                }
                else
                {
                    var result = Frontend.ShowMessageBox(Strings.Bootstrapper_WebView2NotFound, MessageBoxImage.Warning, MessageBoxButton.YesNo, MessageBoxResult.Yes);

                    if (result != MessageBoxResult.Yes)
                    {
                        App.State.Prop.PromptWebView2Install = false;
                    }
                    else
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Installing WebView2 runtime...");

                        var package = _versionPackageManifest.Find(x => x.Name == "WebView2RuntimeInstaller.zip");

                        if (package is null)
                        {
                            // only the optional runtime install is
                            // skipped; returning here would abandon the
                            // whole deployment before the new version is
                            // recorded as current, silently launching the
                            // old version instead
                            App.Logger.WriteLine(LOG_IDENT, "Skipped runtime install because package does not exist, has WebView2 been added in this Roblox version yet?");
                        }
                        else
                        {
                        string baseDirectory = Path.Combine(_latestVersionDirectory, AppData.PackageDirectoryMap[package.Name]);

                        bool extractionSuccessBefore = _packageExtractionSuccess;

                        if (!ExtractPackage(package))
                        {
                            // the optional runtime failing to extract is
                            // not a deployment failure
                            _packageExtractionSuccess = extractionSuccessBefore;
                            App.Logger.WriteLine(LOG_IDENT, "Skipped runtime install because the installer package could not be extracted");
                        }
                        else
                        {

                        SetStatus(Strings.Bootstrapper_Status_InstallingWebView2);

                        var startInfo = new ProcessStartInfo()
                        {
                            WorkingDirectory = baseDirectory,
                            FileName = Path.Combine(baseDirectory, "MicrosoftEdgeWebview2Setup.exe"),
                            Arguments = "/silent /install"
                        };

                        using (var runtimeInstaller = Process.Start(startInfo)!)
                        {
                            // bounded wait: a hung runtime installer
                            // must not hang the whole deployment
                            using var runtimeTimeout = CancellationTokenSource.CreateLinkedTokenSource(_cancelTokenSource.Token);
                            runtimeTimeout.CancelAfter(TimeSpan.FromMinutes(5));

                            try
                            {
                                await runtimeInstaller.WaitForExitAsync(runtimeTimeout.Token);
                            }
                            catch (OperationCanceledException) when (!_cancelTokenSource.IsCancellationRequested)
                            {
                                App.Logger.WriteLine(LOG_IDENT, "The WebView2 runtime installer did not finish in time; continuing without it");
                            }

                            if (runtimeInstaller.HasExited && runtimeInstaller.ExitCode != 0)
                                App.Logger.WriteLine(LOG_IDENT, $"The WebView2 runtime installer exited with code {runtimeInstaller.ExitCode}");
                        }

                        App.Logger.WriteLine(LOG_IDENT, "Finished installing runtime");

                        // only ever delete the installer's own folder,
                        // never the version directory itself
                        if (!String.Equals(baseDirectory, _latestVersionDirectory, StringComparison.OrdinalIgnoreCase)
                            && Directory.Exists(baseDirectory))
                            SafeDirectoryDelete.DeleteRecursive(baseDirectory);
                        }
                        }
                    }
                }
            }

            if (_cancelTokenSource.IsCancellationRequested)
                return;

            if (!IsVersionComplete(_latestVersionDirectory))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Deployment {_latestVersionGuid} is incomplete; keeping {AppData.DistributionState.VersionGuid} current");
                _isInstalling = false;
                throw new InvalidOperationException("Roblox deployment was incomplete; the previous version was kept.");
            }

            // Full integrity gate, same as every archive stage: a
            // pinned / explicitly versioned build fetched from an
            // era CDN prefix must still be verifiably Roblox's own
            // before it becomes current. Package MD5s only tie the
            // download to the manifest that was fetched alongside
            // it; the layered verification (Authenticode, PE/file
            // anomalies, hash pins, Defender, VirusTotal) ties it
            // back to Roblox. Normal latest-version updates, Studio
            // and VNG are deliberately unchanged.
            if (!IsStudioLaunch && !UseVng
                && (InstanceManager.IsUsableVersionGuid(_pinnedVersionGuid)
                    || App.LaunchSettings.VersionFlag.Active))
            {
                ArchiveVersionService.LastIntegrityReport = null;

                IntegrityReport report;

                try
                {
                    report = await BuildIntegrityVerifier.VerifyAsync(
                        _latestVersionDirectory,
                        _latestVersionGuid,
                        new Progress<IntegrityLayer>(layer =>
                            SetStatus(ArchiveVersionService.IntegrityProgressText(layer))),
                        _cancelTokenSource.Token,
                        sourceDescription: "cdn-pin",
                        allowCache: false);
                }
                catch (OperationCanceledException) when (_cancelTokenSource.IsCancellationRequested)
                {
                    return;
                }

                ArchiveVersionService.LastIntegrityReport = report;

                if (!report.Passed)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Deployment {_latestVersionGuid} failed integrity verification ({report.Findings.Count} finding(s)); keeping {AppData.DistributionState.VersionGuid} current");

                    string? quarantinePath = null;

                    try
                    {
                        // moves the deployed folder aside; nothing
                        // below may touch _latestVersionDirectory
                        quarantinePath = BuildQuarantine.Quarantine(
                            _latestVersionDirectory, _latestVersionGuid, report);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Could not quarantine the rejected deployment {_latestVersionGuid}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }

                    ArchiveVersionService.LastQuarantinePath = quarantinePath;
                    _isInstalling = false;
                    throw new InvalidOperationException(quarantinePath is null
                        ? "Roblox deployment failed integrity verification; the previous version was kept."
                        : $"Roblox deployment failed integrity verification and was quarantined to {quarantinePath}; the previous version was kept.");
                }

                ArchiveVersionService.LastQuarantinePath = null;
                App.Logger.WriteLine(LOG_IDENT, $"Deployment {_latestVersionGuid} passed integrity verification");
            }

            // finishing and cleanup

            MigrateCompatibilityFlags();

            AppData.DistributionState.VersionGuid = _latestVersionGuid;

            AppData.DistributionState.PackageHashes.Clear();

            foreach (var package in _versionPackageManifest)
                AppData.DistributionState.PackageHashes[package.Name] = package.Signature;

            // record the new version as current on disk before cleanup
            // deletes the old one: a crash in between must not leave the
            // saved state pointing at a version folder that is gone
            SaveDistributionStatePreservingPin();

            CleanupVersionsFolder();

            var allPackageHashes = new List<string>();

            allPackageHashes.AddRange(App.PlayerState.Prop.PackageHashes.Values);
            allPackageHashes.AddRange(App.StudioState.Prop.PackageHashes.Values);
            allPackageHashes.AddRange(App.VngState.Prop.PackageHashes.Values);

            if (!App.Settings.Prop.DebugDisableVersionPackageCleanup)
            {
                foreach (string hash in cachedPackageHashes)
                {
                    if (!allPackageHashes.Contains(hash))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Deleting unused package {hash}");

                        try
                        {
                            File.Delete(Path.Combine(Paths.Downloads, hash));
                        }
                        catch (Exception ex)
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"Failed to delete {hash}!");
                            App.Logger.WriteException(LOG_IDENT, ex);
                        }
                    }
                }
            }

            App.Logger.WriteLine(LOG_IDENT, "Registering approximate program size...");

            int distributionSize = (int)(_versionPackageManifest.Sum(x => (long)x.Size + x.PackedSize) / 1024);

            AppData.DistributionState.Size = distributionSize;

            int totalSize = App.PlayerState.Prop.Size + App.StudioState.Prop.Size + App.VngState.Prop.Size;

            using (var uninstallKey = Registry.CurrentUser.CreateSubKey(App.UninstallKey))
            {
                uninstallKey.SetValueSafe("EstimatedSize", totalSize);
            }

            App.Logger.WriteLine(LOG_IDENT, $"Registered as {totalSize} KB");

            App.State.Prop.ForceReinstall = false;

            App.State.Save();
            SaveDistributionStatePreservingPin();

            if (!IsStudioLaunch && !UseVng)
                VersionHistoryService.Record(_latestVersionGuid, _latestVersion?.ToString());

            _isInstalling = false;
        }

        private void StartBackgroundUpdater()
        {
            const string LOG_IDENT = "Bootstrapper::StartBackgroundUpdater";

            if (Utilities.DoesMutexExist(BackgroundUpdaterMutexName))
            {
                App.Logger.WriteLine(LOG_IDENT, "Background updater already running");
                return;
            }

            App.Logger.WriteLine(LOG_IDENT, "Starting background updater");

            // the background process must deploy for the same instance
            // (or explicitly the default install) as this launch: it
            // resolves the saved selection afresh, so without this a
            // pinned selected instance would make it redeploy the pin
            // and apply that instance's mods instead of updating
            var startInfo = new ProcessStartInfo
            {
                FileName = Paths.Process,
                UseShellExecute = false
            };

            startInfo.ArgumentList.Add("-backgroundupdater");
            startInfo.ArgumentList.Add(_launchMode.ToString());

            if (_launchMode == LaunchMode.Player)
            {
                startInfo.ArgumentList.Add("-instance");
                startInfo.ArgumentList.Add(_activeInstance?.Id ?? "default");
            }

            try
            {
                using var backgroundUpdater = Process.Start(startInfo);

                if (backgroundUpdater is null)
                    App.Logger.WriteLine(LOG_IDENT, "The background updater did not start; the update will happen on a later launch");
            }
            catch (Exception ex)
            {
                // a background update is optional: failing to spawn
                // it must not fail the launch in front of the user
                App.Logger.WriteLine(LOG_IDENT, "Could not start the background updater; continuing with the launch");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>
        /// Offline counterpart of ApplyModifications: copies the
        /// active instance's (or default) mod files into the current
        /// version folder. Restoring files that were removed from
        /// the mods folder needs package downloads, so that part is
        /// left for the next online launch; copying what is present
        /// is what keeps an offline instance launch from silently
        /// using another instance's mods and FastFlags.
        /// </summary>
        private bool ApplyModificationsOffline()
        {
            const string LOG_IDENT = "Bootstrapper::ApplyModificationsOffline";
            bool success = true;

            try
            {
                if (!Directory.Exists(ModificationsRoot)
                    || String.IsNullOrEmpty(AppData.DistributionState.VersionGuid)
                    || !Directory.Exists(AppData.Directory))
                    return true;

                foreach (string file in Directory.GetFiles(ModificationsRoot, "*.*", SearchOption.AllDirectories))
                {
                    string relativeFile = Path.GetRelativePath(ModificationsRoot, file);

                    if (relativeFile == "README.txt"
                        || relativeFile.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!App.Settings.Prop.UseFastFlagManager && _perGameLease is null
                        && String.Equals(relativeFile, "ClientSettings\\ClientAppSettings.json", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (_launchMode == LaunchMode.Player
                        && relativeFile.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string target = Path.Combine(AppData.Directory, relativeFile);

                    try
                    {
                        if (File.Exists(target) && MD5Hash.FromFile(file) == MD5Hash.FromFile(target))
                            continue;

                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        Filesystem.AssertReadOnly(target);
                        File.Copy(file, target, true);
                        Filesystem.AssertReadOnly(target);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Failed to apply modification offline ({relativeFile})");
                        App.Logger.WriteException(LOG_IDENT, ex);
                        success = false;
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to apply modifications offline");
                App.Logger.WriteException(LOG_IDENT, ex);
                success = false;
            }

            return success;
        }

        private async Task<bool> ApplyModifications()
        {
            const string LOG_IDENT = "Bootstrapper::ApplyModifications";

            bool success = true;

            // modifications belong in the version that is about to run.
            // That is the latest directory only for the background updater
            // (which has just made it current) or when it already is the
            // current version; when a background update was merely
            // started, the latest directory is a not-yet-current
            // deployment and writing mods there both misses the launching
            // version and pollutes the pending one
            string targetDirectory = App.LaunchSettings.BackgroundUpdaterFlag.Active
                || String.IsNullOrEmpty(AppData.DistributionState.VersionGuid)
                ? _latestVersionDirectory
                : AppData.Directory;

            SetStatus(Strings.Bootstrapper_Status_ApplyingModifications);

            // version folders are shared between instances: when
            // another player is already running (multi-instance) and
            // this launch targets the same version folder, applying
            // this instance's mods overwrites files under the running
            // client. Different pinned versions use different folders
            // and are unaffected; same-version concurrency is a known
            // limitation, logged so it is diagnosable after the fact
            if (_launchMode == LaunchMode.Player
                && App.Settings.Prop.EnableMultiInstance
                && !App.LaunchSettings.BackgroundUpdaterFlag.Active
                && IsRobloxRunning())
            {
                App.Logger.WriteLine(LOG_IDENT,
                    $"Another Roblox Player is running; modifications for {(_activeInstance is null ? "the default install" : $"instance '{_activeInstance.Name}'")} are applied to the shared version folder {targetDirectory} and may overwrite files of a running client on the same version");
            }

            // handle file mods
            App.Logger.WriteLine(LOG_IDENT, "Checking file mods...");

            // manifest has been moved to State.json
            File.Delete(Path.Combine(Paths.Base, "ModManifest.txt"));

            List<string> modFolderFiles = new();

            Directory.CreateDirectory(ModificationsRoot);

            // check custom font mod
            // instead of replacing the fonts themselves, we'll just alter the font family manifests

            string modFontFamiliesFolder = Path.Combine(ModificationsRoot, "content\\fonts\\families");

            string? appliedFont = Paths.GetAppliedCustomFont(ModificationsRoot);
            string? appliedBoldFont = Paths.GetAppliedCustomFontBold(ModificationsRoot);

            if (appliedFont is not null)
            {
                App.Logger.WriteLine(LOG_IDENT, "Begin font check");

                Directory.CreateDirectory(modFontFamiliesFolder);

                // the asset references use the applied files' real names,
                // so a .otf font is referenced as CustomFont.otf
                string regularFontAsset = "rbxasset://fonts/" + Path.GetFileName(appliedFont);
                string boldFontAsset = appliedBoldFont is null ? regularFontAsset : "rbxasset://fonts/" + Path.GetFileName(appliedBoldFont);

                // lets make sure the content/fonts/families path exists in the version directory
                string contentFolder = Path.Combine(targetDirectory, "content");
                Directory.CreateDirectory(contentFolder);

                string fontsFolder = Path.Combine(contentFolder, "fonts");
                Directory.CreateDirectory(fontsFolder);

                string familiesFolder = Path.Combine(fontsFolder, "families");
                Directory.CreateDirectory(familiesFolder);

                // one fixed set of writing options so the generated files
                // are deterministic across runs and can be compared
                // against what a previous run generated
                var fontJsonWriteOptions = new JsonSerializerOptions { WriteIndented = true };

                var sourceFamilyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (string jsonFilePath in Directory.GetFiles(familiesFolder, "*.json"))
                {
                    string jsonFilename = Path.GetFileName(jsonFilePath);
                    string modFilepath = Path.Combine(modFontFamiliesFolder, jsonFilename);

                    sourceFamilyNames.Add(jsonFilename);

                    // one bad family file must never abort the whole
                    // modification pass, so every file is handled in its
                    // own try/catch and logged by name
                    try
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Setting font for {jsonFilename}");

                        // rewrite through JsonNode so that only each
                        // face's assetId changes and every other field
                        // and value of the source file is preserved
                        // exactly as the client shipped it
                        if (System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(jsonFilePath)) is not System.Text.Json.Nodes.JsonObject fontFamilyData)
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"Skipping {jsonFilename}: its root is not a JSON object");
                            continue;
                        }

                        if (fontFamilyData["faces"] is not System.Text.Json.Nodes.JsonArray fontFaces)
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"Skipping {jsonFilename}: it has no faces array");
                            continue;
                        }

                        foreach (var fontFaceNode in fontFaces)
                        {
                            if (fontFaceNode is not System.Text.Json.Nodes.JsonObject fontFace)
                                continue;

                            // a missing weight counts as regular (400);
                            // heavy faces use the bold file when the
                            // applied font has one, and fall back to the
                            // regular file otherwise
                            int weight = 400;

                            if (fontFace["weight"] is System.Text.Json.Nodes.JsonValue weightValue)
                            {
                                if (weightValue.TryGetValue<int>(out int parsedWeight))
                                    weight = parsedWeight;
                                else if (weightValue.TryGetValue<double>(out double parsedDoubleWeight))
                                    weight = (int)parsedDoubleWeight;
                            }

                            fontFace["assetId"] = weight >= 600 ? boldFontAsset : regularFontAsset;
                        }

                        string transformed = fontFamilyData.ToJsonString(fontJsonWriteOptions);

                        // regenerate only when the result actually
                        // differs from the generated file (or it does not
                        // exist yet); the transform is idempotent, so an
                        // already-modded source yields identical output
                        string? existing = File.Exists(modFilepath) ? File.ReadAllText(modFilepath) : null;

                        if (existing != transformed)
                            File.WriteAllText(modFilepath, transformed);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Failed to set font for {jsonFilename}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }

                // remove generated files whose source family no longer
                // exists in the version folder
                if (Directory.Exists(modFontFamiliesFolder))
                {
                    foreach (string generatedFilePath in Directory.GetFiles(modFontFamiliesFolder, "*.json"))
                    {
                        if (sourceFamilyNames.Contains(Path.GetFileName(generatedFilePath)))
                            continue;

                        try
                        {
                            File.Delete(generatedFilePath);
                        }
                        catch (Exception ex)
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"Failed to delete stale font family file {Path.GetFileName(generatedFilePath)}");
                            App.Logger.WriteException(LOG_IDENT, ex);
                        }
                    }
                }

                App.Logger.WriteLine(LOG_IDENT, "End font check");
            }
            else
            {
                if (Directory.Exists(modFontFamiliesFolder))
                    SafeDirectoryDelete.DeleteRecursive(modFontFamiliesFolder);

                // no regular font is applied, so any applied-font file
                // still lying around (e.g. a lone bold leftover) is stray
                // and gets removed as well
                foreach (string strayFontPath in Paths.AllCustomFontPathsIn(ModificationsRoot))
                {
                    if (!File.Exists(strayFontPath))
                        continue;

                    try
                    {
                        Filesystem.AssertReadOnly(strayFontPath);
                        File.Delete(strayFontPath);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Failed to delete stray font file {Path.GetFileName(strayFontPath)}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }
            }

            foreach (string file in Directory.GetFiles(ModificationsRoot, "*.*", SearchOption.AllDirectories))
            {
                if (_cancelTokenSource.IsCancellationRequested)
                    return true;

                // get relative directory path (GetRelativePath, not
                // substring arithmetic: a ModificationsRoot with a
                // trailing separator would eat the first character
                // of every relative path)
                string relativeFile = Path.GetRelativePath(ModificationsRoot, file);

                // v1.7.0 - README has been moved to the preferences menu now
                if (relativeFile == "README.txt")
                {
                    File.Delete(file);
                    continue;
                }

                if (!App.Settings.Prop.UseFastFlagManager && _perGameLease is null && String.Equals(relativeFile, "ClientSettings\\ClientAppSettings.json", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (relativeFile.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (_launchMode == LaunchMode.Player && relativeFile.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase))
                    continue;

                modFolderFiles.Add(relativeFile);

                string fileModFolder = Path.Combine(ModificationsRoot, relativeFile);
                string fileVersionFolder = Path.Combine(targetDirectory, relativeFile);

                if (File.Exists(fileVersionFolder) && MD5Hash.FromFile(fileModFolder) == MD5Hash.FromFile(fileVersionFolder))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"{relativeFile} already exists in the version folder, and is a match");
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(fileVersionFolder)!);

                Filesystem.AssertReadOnly(fileVersionFolder);
                try
                {
                    File.Copy(fileModFolder, fileVersionFolder, true);
                    Filesystem.AssertReadOnly(fileVersionFolder);
                    App.Logger.WriteLine(LOG_IDENT, $"{relativeFile} has been copied to the version folder");
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to apply modification ({relativeFile})");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    success = false;
                }
            }

            // the manifest is primarily here to keep track of what files have been
            // deleted from the modifications folder, so that we know when to restore the original files from the downloaded packages
            // now check for files that have been deleted from the mod folder according to the manifest

            var fileRestoreMap = new Dictionary<string, List<string>>();

            foreach (string fileLocation in AppData.DistributionState.ModManifest)
            {
                if (modFolderFiles.Contains(fileLocation))
                    continue;

                // manifest entries come from a state file on disk and are
                // combined into paths that get deleted from or restored
                // into; a rooted or traversing entry must never reach
                // outside the version folder
                if (Path.IsPathRooted(fileLocation)
                    || fileLocation.Split(new char[] { '/', '\\' }).Any(segment =>
                        segment == ".." || segment.Contains(':')
                        || segment.EndsWith('.') || segment.EndsWith(' ')))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Ignoring unusable mod manifest entry '{fileLocation}'");
                    continue;
                }

                // longest matching package folder wins, compared
                // case-insensitively (the manifest preserves the
                // case the mod file had on disk, the map is
                // canonical): SingleOrDefault threw when two map
                // folders prefix-matched, and a case difference
                // made the file look packageless and got it
                // deleted instead of restored
                var packageMapEntry = AppData.PackageDirectoryMap
                    .Where(x => !String.IsNullOrEmpty(x.Value)
                        && fileLocation.StartsWith(x.Value, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(x => x.Value.Length)
                    .FirstOrDefault();
                string packageName = packageMapEntry.Key;

                // package doesn't exist, likely mistakenly placed file
                if (String.IsNullOrEmpty(packageName))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"{fileLocation} was removed as a mod but does not belong to a package");

                    string versionFileLocation = Path.Combine(targetDirectory, fileLocation);

                    if (File.Exists(versionFileLocation))
                        File.Delete(versionFileLocation);

                    continue;
                }

                string fileName = fileLocation.Substring(packageMapEntry.Value.Length);

                if (!fileRestoreMap.ContainsKey(packageName))
                    fileRestoreMap[packageName] = new();

                fileRestoreMap[packageName].Add(fileName);

                App.Logger.WriteLine(LOG_IDENT, $"{fileLocation} was removed as a mod, restoring from {packageName}");
            }

            foreach (var entry in fileRestoreMap)
            {
                var package = _versionPackageManifest.Find(x => x.Name == entry.Key);

                if (package is null)
                {
                    // no manifest entry to restore from (e.g. an
                    // archive-fallback version the CDN no longer
                    // serves, whose manifest is empty): the previous
                    // instance's mod files stay in the shared version
                    // folder for this launch. That must not pass
                    // silently as a successful modification pass
                    App.Logger.WriteLine(LOG_IDENT, $"Cannot restore {String.Join(", ", entry.Value)} from {entry.Key}: package is not in the version manifest, stale mod files may remain");
                    success = false;
                    continue;
                }

                if (package is not null)
                {
                    if (_cancelTokenSource.IsCancellationRequested)
                        return true;

                    try
                    {
                        await DownloadPackage(package);

                        if (!ExtractPackage(package, entry.Value, targetDirectory))
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"Failed to restore files from {package.Name}");
                            success = false;
                        }
                    }
                    catch (Exception ex)
                    {
                        // a failed restore leaves a modded or missing
                        // file behind; report it through the result
                        // instead of aborting the launch or hiding it
                        App.Logger.WriteLine(LOG_IDENT, $"Failed to restore files from {package.Name}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                        success = false;
                    }
                }
            }

            // make sure we're not overwriting a new update
            // if we're the background update process, always overwrite
            if (App.LaunchSettings.BackgroundUpdaterFlag.Active || !AppData.DistributionStateManager.HasFileOnDiskChanged())
            {
                AppData.DistributionState.ModManifest = modFolderFiles;
                SaveDistributionStatePreservingPin();
            }
            else
            {
                App.Logger.WriteLine(LOG_IDENT, $"{AppData.DistributionStateManager.ClassName} disk mismatch, not saving ModManifest");
            }

            App.Logger.WriteLine(LOG_IDENT, $"Finished checking file mods");

            if (!success)
                App.Logger.WriteLine(LOG_IDENT, "Failed to apply all modifications");

            return success;
        }

        private async Task DownloadPackage(Package package)
        {
            string LOG_IDENT = $"Bootstrapper::DownloadPackage.{package.Name}";
            
            if (_cancelTokenSource.IsCancellationRequested)
                return;

            Directory.CreateDirectory(Paths.Downloads);

            string packageUrl = Deployment.GetLocation($"/{_latestVersionGuid}-{package.Name}", UseVng);
            string robloxPackageLocation = Path.Combine(Paths.LocalAppData, "Roblox", "Downloads", package.Signature);

            if (File.Exists(package.DownloadPath))
            {
                var file = new FileInfo(package.DownloadPath);

                string calculatedMD5 = MD5Hash.FromFile(package.DownloadPath);

                if (calculatedMD5 != package.Signature)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Package is corrupted ({calculatedMD5} != {package.Signature})! Deleting and re-downloading...");
                    file.Delete();
                }
                else
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Package is already downloaded, skipping...");

                    _totalDownloadedBytes += package.PackedSize;
                    UpdateProgressBar();

                    return;
                }
            }
            else if (File.Exists(robloxPackageLocation))
            {
                // let's cheat! if the stock bootstrapper already previously downloaded the file,
                // then we can just copy the one from there

                App.Logger.WriteLine(LOG_IDENT, $"Found existing copy at '{robloxPackageLocation}'! Copying to Downloads folder...");
                File.Copy(robloxPackageLocation, package.DownloadPath);

                // the copy gets the same MD5 verification as every other path:
                // the file name being a known package hash proves nothing about the contents
                string calculatedMD5 = MD5Hash.FromFile(package.DownloadPath);

                if (calculatedMD5 != package.Signature)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Package copied from the Roblox Downloads folder is corrupted ({calculatedMD5} != {package.Signature})! Deleting and falling back to download...");
                    File.Delete(package.DownloadPath);
                }
                else
                {
                    _totalDownloadedBytes += package.PackedSize;
                    UpdateProgressBar();

                    return;
                }
            }

            if (File.Exists(package.DownloadPath))
                return;

            const int maxTries = 5;

            // HTTPS mirrors, mirroring Deployment.BaseUrls. downloads are never
            // retried over plain HTTP; a failed mirror fails over to another HTTPS one.
            string[] packageMirrors = new string[]
            {
                "https://setup.rbxcdn.com",
                "https://setup-aws.rbxcdn.com",
                "https://setup-ak.rbxcdn.com",
                "https://s3.amazonaws.com/setup.roblox.com"
            };

            var triedPackageUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { packageUrl };

            App.Logger.WriteLine(LOG_IDENT, "Downloading...");

            var buffer = new byte[4096];

            for (int i = 1; i <= maxTries; i++)
            {
                if (_cancelTokenSource.IsCancellationRequested)
                    return;

                long totalBytesRead = 0;

                try
                {
                    using var response = await DownloadHttpClient.GetAsync(packageUrl, HttpCompletionOption.ResponseHeadersRead, _cancelTokenSource.Token);

                    // without this an error page body is downloaded and
                    // then reported as a fatal checksum failure instead
                    // of a retryable HTTP error
                    response.EnsureSuccessStatusCode();

                    // redirects are followed by the default handler;
                    // a downgrade to plain HTTP must never be accepted
                    // for package bytes
                    if (response.RequestMessage?.RequestUri is Uri finalUri
                        && finalUri.Scheme != Uri.UriSchemeHttps)
                        throw new HttpRequestException("Package download was redirected away from HTTPS");

                    if (response.Content.Headers.ContentLength is long declaredLength
                        && declaredLength > package.PackedSize)
                        throw new HttpRequestException("Package download is larger than the manifest declares");
                    await using var stream = await response.Content.ReadAsStreamAsync(_cancelTokenSource.Token);
                    await using var fileStream = new FileStream(package.DownloadPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete);

                    while (true)
                    {
                        if (_cancelTokenSource.IsCancellationRequested)
                        {
                            stream.Close();
                            fileStream.Close();
                            return;
                        }

                        int bytesRead = await stream.ReadAsync(buffer, _cancelTokenSource.Token);

                        if (bytesRead == 0)
                            break;

                        totalBytesRead += bytesRead;

                        // enforce the manifest's packed size while
                        // streaming: the MD5 check afterwards cannot
                        // un-fill a disk an endless body filled
                        if (totalBytesRead > package.PackedSize)
                            throw new HttpRequestException("Package download is larger than the manifest declares");

                        await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), _cancelTokenSource.Token);

                        _totalDownloadedBytes += bytesRead;
                        UpdateProgressBar();
                    }

                    string hash = MD5Hash.FromStream(fileStream);

                    if (hash != package.Signature)
                        throw new ChecksumFailedException($"Failed to verify download of {packageUrl}\n\nExpected hash: {package.Signature}\nGot hash: {hash}");

                    App.Logger.WriteLine(LOG_IDENT, $"Finished downloading! ({totalBytesRead} bytes total)");
                    break;
                }
                catch (Exception ex)
                {
                    if (_cancelTokenSource.IsCancellationRequested)
                    {
                        if (File.Exists(package.DownloadPath))
                            File.Delete(package.DownloadPath);

                        return;
                    }

                    App.Logger.WriteLine(LOG_IDENT, $"An exception occurred after downloading {totalBytesRead} bytes. ({i}/{maxTries})");
                    App.Logger.WriteException(LOG_IDENT, ex);

                    if (ex.GetType() == typeof(ChecksumFailedException))
                    {
                        App.SendStat("packageDownloadState", "httpFail");

                        Frontend.ShowConnectivityDialog(
                            Strings.Dialog_Connectivity_UnableToDownload,
                            Strings.Dialog_Connectivity_UnableToDownloadReason,
                            MessageBoxImage.Error,
                            ex
                        );

                        App.Terminate(ErrorCode.ERROR_CANCELLED);
                    }
                    else if (i >= maxTries)
                        throw;

                    if (File.Exists(package.DownloadPath))
                        File.Delete(package.DownloadPath);

                    _totalDownloadedBytes -= totalBytesRead;
                    UpdateProgressBar();

                    // never downgrade to HTTP: fail over to another HTTPS
                    // mirror instead, for connection failures as well as
                    // mid-download IO failures
                    if (ex is IOException or HttpRequestException)
                    {
                        string resource = $"/{_latestVersionGuid}-{package.Name}";

                        string? nextUrl = packageMirrors
                            .Select(mirror => mirror + (UseVng ? "/vng" : Deployment.LocationPrefix) + resource)
                            .FirstOrDefault(url => triedPackageUrls.Add(url));

                        if (nextUrl is not null)
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"Retrying download over HTTPS mirror {nextUrl}...");
                            packageUrl = nextUrl;
                        }
                    }
                }
            }
        }

        private bool ExtractPackage(Package package, List<string>? files = null, string? targetDirectory = null)
        {
            const string LOG_IDENT = "Bootstrapper::ExtractPackage";

            // The manifest also lists the stock installer executable; it
            // is downloaded for completeness but never extracted.
            if (package.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return true;

            // defence-in-depth on top of the extraction library: reject zip-slip
            // entry names and zip-bomb sizes before anything is written to disk
            if (!ZipSafety.ValidateArchive(package.DownloadPath, 20000, 8L * 1024 * 1024 * 1024, LOG_IDENT, allowLeadingRootSeparator: true))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Package {package.Name} failed archive safety validation, aborting extraction");
                _packageExtractionSuccess = false;
                return false;
            }

            string? packageDir = AppData.PackageDirectoryMap.GetValueOrDefault(package.Name);

            if (packageDir is null)
            {
                App.Logger.WriteLine(LOG_IDENT, $"WARNING: {package.Name} was not found in the package map!");
                _packageExtractionSuccess = false;
                return false;
            }

            string packageFolder = Path.Combine(targetDirectory ?? _latestVersionDirectory, packageDir);
            string? fileFilter = null;

            // for sharpziplib, each file in the filter needs to be a regex
            if (files is not null)
            {
                var regexList = new List<string>();

                foreach (string file in files)
                {
                    // Roblox entries may carry a leading separator and may
                    // use either separator character; the restore list
                    // uses Windows separators without a leading one
                    string pattern = Regex.Escape(file).Replace("\\\\", "[\\\\/]");
                    regexList.Add("^[\\\\/]?" + pattern + "$");
                }

                fileFilter = String.Join(';', regexList);
            }

            App.Logger.WriteLine(LOG_IDENT, $"Extracting {package.Name}...");

            var fastZip = new FastZip(_fastZipEvents);
            fastZip.RestoreDateTimeOnExtract = false;
            fastZip.RestoreAttributesOnExtract = false;

            try
            {
                fastZip.ExtractZip(package.DownloadPath, packageFolder, fileFilter);
            }
            catch (Exception ex)
            {
                // extraction runs in parallel via Task.WhenAll; letting this
                // throw would surface only the first failure while sibling
                // extractions keep writing into the version folder, racing
                // the caller's cleanup. Report as a failed package instead
                // so every task finishes and the aggregate check decides.
                App.Logger.WriteLine(LOG_IDENT, $"Package {package.Name} failed to extract");
                App.Logger.WriteException(LOG_IDENT, ex);
                _packageExtractionSuccess = false;
                return false;
            }

            App.Logger.WriteLine(LOG_IDENT, $"Finished extracting {package.Name}");

            if (files is null && !String.IsNullOrEmpty(packageDir))
            {
                bool hasPayload = Directory.Exists(packageFolder)
                    && Directory.EnumerateFiles(packageFolder, "*", SearchOption.AllDirectories).Any();
                if (!hasPayload)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Package {package.Name} produced no files in {packageFolder}");
                    _packageExtractionSuccess = false;
                    return false;
                }
            }

            if (files is not null)
            {
                // a filter that matches nothing extracts nothing and
                // SharpZipLib reports no error, so verify the restored
                // files actually landed on disk
                foreach (string file in files)
                {
                    if (!File.Exists(Path.Combine(packageFolder, file)))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Package {package.Name} did not restore {file}");
                        _packageExtractionSuccess = false;
                        return false;
                    }
                }
            }

            return true;
        }
        #endregion
    }
}
