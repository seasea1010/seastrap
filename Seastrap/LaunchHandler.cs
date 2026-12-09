using System.Windows;

using Windows.Win32;
using Windows.Win32.Foundation;

using Seastrap.UI.Elements.Dialogs;
using Seastrap.Enums;

namespace Seastrap
{
    public static class LaunchHandler
    {
        public static void ProcessNextAction(NextAction action, bool isUnfinishedInstall = false)
        {
            const string LOG_IDENT = "LaunchHandler::ProcessNextAction";

            switch (action)
            {
                case NextAction.LaunchSettings:
                    App.Logger.WriteLine(LOG_IDENT, "Opening settings");
                    LaunchSettings();
                    break;

                case NextAction.LaunchRoblox:
                    App.Logger.WriteLine(LOG_IDENT, "Opening Roblox");
                    LaunchRoblox(LaunchMode.Player);
                    break;

                case NextAction.LaunchRobloxStudio:
                    App.Logger.WriteLine(LOG_IDENT, "Opening Roblox Studio");
                    LaunchRoblox(LaunchMode.Studio);
                    break;

                default:
                    App.Logger.WriteLine(LOG_IDENT, "Closing");
                    App.Terminate(isUnfinishedInstall ? ErrorCode.ERROR_INSTALL_USEREXIT : ErrorCode.ERROR_SUCCESS);
                    break;
            }
        }

        public static void ProcessLaunchArgs()
        {
            const string LOG_IDENT = "LaunchHandler::ProcessLaunchArgs";

            // this order is specific

            if (App.LaunchSettings.HelpFlag.Active)
            {
                CliCommands.ShowHelp();
                App.Terminate();
            }
            else if (App.LaunchSettings.DiagnosticsFlag.Active)
            {
                CliCommands.WriteDiagnostics();
                App.Terminate();
            }
            else if (App.LaunchSettings.MakeDeltaFlag.Active)
            {
                CliCommands.MakeDelta(App.LaunchSettings.Args);
                App.Terminate();
            }
            else if (App.LaunchSettings.TrayFlag.Active)
            {
                App.Logger.WriteLine(LOG_IDENT, "Opening tray resident");
                TrayResident.Run();
                App.Terminate();
            }
            else if (App.LaunchSettings.HelpPageFlag.Active)
            {
                App.Logger.WriteLine(LOG_IDENT, "Opening help page");
                var about = new UI.Elements.About.MainWindow();
                about.Loaded += (_, _) => about.Navigate(typeof(UI.Elements.About.Pages.HelpPage));
                about.Show();
                // keep the process alive until the window closes
                var frame = new System.Windows.Threading.DispatcherFrame();
                about.Closed += (_, _) => frame.Continue = false;
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                App.Terminate();
            }
            else if (App.LaunchSettings.NotificationsFlag.Active)
            {
                App.Logger.WriteLine(LOG_IDENT, "Opening settings at notifications");
                UI.Elements.Settings.MainWindow.InitialPageType = typeof(UI.Elements.Settings.Pages.PlatformPage);
                LaunchSettings();
            }
            else if (App.LaunchSettings.CheckUpdateFlag.Active)
            {
                if (PortableMode.IsActive)
                {
                    Frontend.ShowMessageBox(Strings.Cli_PortableNoUpdate, System.Windows.MessageBoxImage.Information);
                    App.Terminate();
                    return;
                }
                App.Logger.WriteLine(LOG_IDENT, "Running one update check");
                // not blocking: the check shows dialogs through the
                // dispatcher, so waiting on it here would deadlock.
                // The process stays alive (no window, explicit
                // terminate) until the check finishes.
                _ = UpdateManager.CheckForUpdatesAsync()
                    .ContinueWith(t =>
                    {
                        // a faulted check must not vanish silently:
                        // the process still terminates, but the
                        // failure is on record first
                        if (t.IsFaulted && t.Exception is not null)
                        {
                            App.Logger.WriteLine(LOG_IDENT, "The update check failed");
                            App.Logger.WriteException(LOG_IDENT, t.Exception.GetBaseException());
                        }

                        App.Terminate();
                    }, TaskScheduler.Default);
            }
            else if (App.LaunchSettings.UninstallFlag.Active)
            {
                if (PortableMode.IsActive)
                {
                    // a portable copy must not uninstall the installed
                    // copy: the uninstaller deletes the registry
                    // uninstall key, unregisters the protocol handlers
                    // and cleans the data folder, all of which belong
                    // to the installed Tide, not to this portable one.
                    // Removing a portable copy is deleting its folder.
                    App.Logger.WriteLine(LOG_IDENT, "Refusing -uninstall in portable mode");
                    Frontend.ShowMessageBox("Uninstall is not available in portable mode. To remove this portable copy, delete its folder; the installed copy is untouched.", System.Windows.MessageBoxImage.Information);
                    App.Terminate();
                    return;
                }

                App.Logger.WriteLine(LOG_IDENT, "Opening uninstaller");
                LaunchUninstaller();
            }
            else if (App.LaunchSettings.MenuFlag.Active)
            {
                App.Logger.WriteLine(LOG_IDENT, "Opening settings");
                LaunchSettings();
            }
            else if (App.LaunchSettings.PerGameFastFlagWatcherFlag.Active)
            {
                App.Logger.WriteLine(LOG_IDENT, "Opening per-game FastFlag restore watcher");
                LaunchPerGameFastFlagWatcher();
            }
            else if (App.LaunchSettings.LaunchMonitorFlag.Active)
            {
                App.Logger.WriteLine(LOG_IDENT, "Opening launch monitor");
                LaunchLaunchMonitor();
            }
            else if (App.LaunchSettings.ProcessWatchFlag.Active)
            {
                App.Logger.WriteLine(LOG_IDENT, "Opening post-launch watch companion");
                LaunchProcessWatch();
            }
            else if (App.LaunchSettings.WatcherFlag.Active)
            {
                App.Logger.WriteLine(LOG_IDENT, "Opening watcher");
                LaunchWatcher();
            }
            else if (App.LaunchSettings.BackgroundUpdaterFlag.Active)
            {
                App.Logger.WriteLine(LOG_IDENT, "Opening background updater");
                LaunchBackgroundUpdater();
            }
            else if (App.LaunchSettings.RobloxLaunchMode != LaunchMode.None)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Opening bootstrapper ({App.LaunchSettings.RobloxLaunchMode})");
                LaunchRoblox(App.LaunchSettings.RobloxLaunchMode);
            }
            else if (!App.LaunchSettings.QuietFlag.Active)
            {
                App.Logger.WriteLine(LOG_IDENT, "Opening menu");
                LaunchMenu();
            }
            else
            {
                App.Logger.WriteLine(LOG_IDENT, "Closing - quiet flag active");
                App.Terminate();
            }
        }

        public static void LaunchInstaller()
        {
            using var interlock = new InterProcessLock("Installer");

            if (!interlock.IsAcquired)
            {
                Frontend.ShowMessageBox(Strings.Dialog_AlreadyRunning_Installer, MessageBoxImage.Stop);
                App.Terminate();
                return;
            }

            if (App.LaunchSettings.UninstallFlag.Active)
            {
                Frontend.ShowMessageBox(Strings.Bootstrapper_FirstRunUninstall, MessageBoxImage.Error);
                App.Terminate(ErrorCode.ERROR_INVALID_FUNCTION);
                return;
            }

            if (App.LaunchSettings.QuietFlag.Active)
            {
                var installer = new Installer();

                if (!installer.CheckInstallLocation())
                    App.Terminate(ErrorCode.ERROR_INSTALL_FAILURE);

                installer.DoInstall();

                interlock.Dispose();

                ProcessLaunchArgs();
            }
            else
            {
#if QA_BUILD
                Frontend.ShowMessageBox("You are about to install a QA build of Tide. The red window border indicates that this is a QA build.\n\nQA builds are handled completely separately of your standard installation, like a virtual environment.", MessageBoxImage.Information);
#endif

                new LanguageSelectorDialog().ShowDialog();

                var installer = new UI.Elements.Installer.MainWindow();
                installer.ShowDialog();

                interlock.Dispose();

                ProcessNextAction(installer.CloseAction, !installer.Finished);
            }

        }

        public static void LaunchUninstaller()
        {
            using var interlock = new InterProcessLock("Uninstaller");

            if (!interlock.IsAcquired)
            {
                Frontend.ShowMessageBox(Strings.Dialog_AlreadyRunning_Uninstaller, MessageBoxImage.Stop);
                App.Terminate();
                return;
            }

            bool confirmed = false;
            bool keepData = true;

            if (App.LaunchSettings.QuietFlag.Active)
            {
                confirmed = true;
            }
            else
            {
                var dialog = new UninstallerDialog();
                dialog.ShowDialog();

                confirmed = dialog.Confirmed;
                keepData = dialog.KeepData;
            }

            if (!confirmed)
            {
                App.Terminate();
                return;
            }

            Installer.DoUninstall(keepData);

            Frontend.ShowMessageBox(Strings.Bootstrapper_SuccessfullyUninstalled, MessageBoxImage.Information);

            // only now start the delayed self-delete countdown:
            // starting it before the dialog let it fire (and fail
            // on the still-running exe) while the user read it
            Installer.ScheduleDelayedUninstallDelete();

            App.Terminate();
        }

        public static void LaunchSettings()
        {
            const string LOG_IDENT = "LaunchHandler::LaunchSettings";

            using var interlock = new InterProcessLock("Settings");

            if (interlock.IsAcquired)
            {
                FeatureIntegration.StartInteractiveFeaturesOnce();
                TrayResident.EnsureStartedFromSettings();
                PluginApi.RunHook("onSettingsOpen");

                var ownProcesses = Process.GetProcessesByName(App.ProjectName);
                bool showAlreadyRunningWarning = ownProcesses.Length > 1;

                foreach (var ownProcess in ownProcesses)
                    ownProcess.Dispose();

                var window = new UI.Elements.Settings.MainWindow(showAlreadyRunningWarning);

                // typically we'd use Show(), but we need to block to ensure IPL stays in scope
                window.ShowDialog();
            }
            else
            {
                App.Logger.WriteLine(LOG_IDENT, "Found an already existing menu window");

                var allProcesses = Utilities.GetProcessesSafe();

                try
                {
                    var process = allProcesses.Where(x => x.MainWindowTitle == Strings.Menu_Title).FirstOrDefault();

                    if (process is not null)
                        PInvoke.SetForegroundWindow((HWND)process.MainWindowHandle);
                }
                finally
                {
                    // GetProcessesSafe hands over a full process
                    // table of handles; every entry is ours to close
                    foreach (var entry in allProcesses)
                        entry.Dispose();
                }

                App.Terminate();
            }
        }

        public static void LaunchMenu()
        {
            FeatureIntegration.StartInteractiveFeaturesOnce();

            var dialog = new LaunchMenuDialog();
            dialog.ShowDialog();

            ProcessNextAction(dialog.CloseAction);
        }

        public static void LaunchRoblox(LaunchMode launchMode)
        {
            const string LOG_IDENT = "LaunchHandler::LaunchRoblox";

            if (launchMode == LaunchMode.None)
                throw new InvalidOperationException("No Roblox launch mode set");

            if (!File.Exists(Path.Combine(Paths.System, "mfplat.dll")))
            {
                Frontend.ShowMessageBox(Strings.Bootstrapper_WMFNotFound, MessageBoxImage.Error);

                if (!App.LaunchSettings.QuietFlag.Active)
                    Utilities.ShellExecute("https://support.microsoft.com/en-us/topic/media-feature-pack-list-for-windows-n-editions-c1c6fffa-d052-8338-7a79-a4bb980a700a");

                App.Terminate(ErrorCode.ERROR_FILE_NOT_FOUND);
            }

            if (launchMode == LaunchMode.Player && App.Settings.Prop.EnableMultiInstance)
            {
                // hold the player's singleton mutex before it starts so that this
                // launch isn't handed over to an already running instance. this
                // process is short-lived, so this only bridges the gap until the
                // watcher process starts and takes over holding the mutex.
                if (!MultiInstanceHandler.HoldSingletonMutex())
                    App.Logger.WriteLine(LOG_IDENT, "Multi-instance singleton objects could not be fully acquired (an already running player likely owns them; it must be closed once after enabling multi-instance), this launch may be handed over to the already running instance and close it");
            }

            bool singletonMutexExists = Mutex.TryOpenExisting(MultiInstanceHandler.SingletonMutexName, out var singletonMutex);
            singletonMutex?.Dispose();

            if (App.Settings.Prop.ConfirmLaunches && !App.Settings.Prop.EnableMultiInstance && launchMode != LaunchMode.Studio && singletonMutexExists)
            {
                // this currently doesn't work very well since it relies on checking the existence of the singleton mutex
                // which often hangs around for a few seconds after the window closes
                // it would be better to have this rely on the activity tracker when we implement IPC in the planned refactoring

                var result = Frontend.ShowMessageBox(Strings.Bootstrapper_ConfirmLaunch, MessageBoxImage.Warning, MessageBoxButton.YesNo);

                if (result != MessageBoxResult.Yes)
                {
                    App.Terminate();
                    return;
                }
            }

            if (launchMode == LaunchMode.Player)
            {
                // per-game instance auto-select, launch preset,
                // pinned-account switch and the optional
                // pre-launch checklist; false means the user
                // declined the checklist
                if (!InstanceLaunchService.PreparePlayerLaunch())
                {
                    App.Terminate();
                    return;
                }

                // measure this launch and watch for a crash from a
                // companion process; deploy-only (-nolaunch) runs
                // have no client to measure
                if (!App.LaunchSettings.NoLaunchFlag.Active)
                    LaunchMonitor.SpawnForCurrentLaunch();
            }

            // start bootstrapper and show the bootstrapper modal if we're not running silently
            App.Logger.WriteLine(LOG_IDENT, "Initializing bootstrapper");
            App.Bootstrapper = new Bootstrapper(launchMode);
            IBootstrapperDialog? dialog = null;

            if (!App.LaunchSettings.QuietFlag.Active)
            {
                App.Logger.WriteLine(LOG_IDENT, "Initializing bootstrapper dialog");
                dialog = App.Settings.Prop.BootstrapperStyle.GetNew();
                App.Bootstrapper.Dialog = dialog;
                dialog.Bootstrapper = App.Bootstrapper;
            }

            Task.Run(App.Bootstrapper.Run).ContinueWith(t =>
            {
                App.Logger.WriteLine(LOG_IDENT, "Bootstrapper task has finished");

                if (t.IsFaulted)
                {
                    App.Logger.WriteLine(LOG_IDENT, "An exception occurred when running the bootstrapper");

                    if (t.Exception is not null)
                        App.FinalizeExceptionHandling(t.Exception);
                }

                App.Terminate();
            });

            dialog?.ShowBootstrapper();

            App.Logger.WriteLine(LOG_IDENT, "Exiting");
        }

        /// <summary>
        /// Long-lived companion for one Player launch: measures
        /// how long the client took to appear, records how it
        /// exited, and relaunches it after a crash when the
        /// instance opted in. See Utility/LaunchMonitor.cs.
        /// </summary>
        public static void LaunchLaunchMonitor()
        {
            Task.Run(() => LaunchMonitor.RunAsync(App.LaunchSettings.LaunchMonitorFlag.Data)).ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    App.Logger.WriteLine("LaunchHandler::LaunchLaunchMonitor", "An exception occurred when running the launch monitor");

                    if (t.Exception is not null)
                        App.FinalizeExceptionHandling(t.Exception);
                }

                App.Terminate();
            });
        }

        /// <summary>
        /// Long-lived companion for the post-launch behaviour
        /// watch. See Utility/ProcessWatch.cs.
        /// </summary>
        public static void LaunchProcessWatch()
        {
            Task.Run(() => ProcessWatch.RunCompanionAsync(App.LaunchSettings.ProcessWatchFlag.Data)).ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    App.Logger.WriteLine("LaunchHandler::LaunchProcessWatch", "An exception occurred when running the post-launch watch");

                    if (t.Exception is not null)
                        App.FinalizeExceptionHandling(t.Exception);
                }

                App.Terminate();
            });
        }

        public static void LaunchWatcher()
        {
            const string LOG_IDENT = "LaunchHandler::LaunchWatcher";

            // this whole topology is a bit confusing, bear with me:
            // main thread: strictly UI only, handles showing of the notification area icon, context menu, server details dialog
            // - server information task: queries server location, invoked if either the explorer notification is shown or the server details dialog is opened
            // - discord rpc thread: handles rpc connection with discord
            //    - discord rich presence tasks: handles querying and displaying of game information, invoked on activity watcher events
            // - watcher task: runs activity watcher + waiting for roblox to close, terminates when it has

            var watcher = new Watcher();

            Task.Run(watcher.Run).ContinueWith(t => 
            {
                App.Logger.WriteLine(LOG_IDENT, "Watcher task has finished");

                watcher.Dispose();

                if (t.IsFaulted)
                {
                    App.Logger.WriteLine(LOG_IDENT, "An exception occurred when running the watcher");

                    if (t.Exception is not null)
                        App.FinalizeExceptionHandling(t.Exception);
                }

                App.Terminate();
            });
        }

        /// <summary>
        /// Long-lived companion for one per-game FastFlag session: waits
        /// for the Roblox client to exit, then restores the global
        /// FastFlags. Runs as its own process (not the activity watcher,
        /// which is a singleton) so multi-instance launches each get
        /// their restore. Flag data is
        /// "sessionId|participantId|placeId|clientPid" -- identifiers
        /// only, no flag values and no secrets.
        /// </summary>
        public static void LaunchPerGameFastFlagWatcher()
        {
            const string LOG_IDENT = "LaunchHandler::LaunchPerGameFastFlagWatcher";

            string data = App.LaunchSettings.PerGameFastFlagWatcherFlag.Data ?? string.Empty;
            string[] parts = data.Split('|');

            if (parts.Length != 4
                || !long.TryParse(parts[2], out long placeId)
                || !int.TryParse(parts[3], out int clientPid)
                || clientPid <= 0)
            {
                App.Logger.WriteLine(LOG_IDENT, "Invalid per-game FastFlag watcher data, closing");
                App.Terminate();
                return;
            }

            var lease = new PerGameFastFlagLease(parts[0], parts[1], placeId);
            PerGameFastFlagService.AdoptParticipant(lease);
            PerGameFastFlagService.MarkClientStarted(lease, clientPid);

            // the desired Roblox volume should also be applied while
            // only the game (and this watcher) is running
            FeatureIntegration.StartAudioWatcherOnce();

            Task.Run(async () =>
            {
                try
                {
                    DateTime? clientStartTime = null;

                    try
                    {
                        using var client = Process.GetProcessById(clientPid);
                        clientStartTime = client.StartTime;
                    }
                    catch (Exception)
                    {
                        // already exited; restore right away below
                    }

                    while (clientStartTime is not null)
                    {
                        bool running;

                        try
                        {
                            using var client = Process.GetProcessById(clientPid);
                            running = !client.HasExited && client.StartTime == clientStartTime.Value;
                        }
                        catch (Exception)
                        {
                            running = false;
                        }

                        if (!running)
                            break;

                        await Task.Delay(2000);
                    }

                    var result = PerGameFastFlagService.Restore(lease);
                    App.Logger.WriteLine(LOG_IDENT, $"Per-game FastFlags restore finished: {result.Status}");
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Per-game FastFlag restore watcher failed");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
                finally
                {
                    App.Terminate();
                }
            });
        }

        public static void LaunchBackgroundUpdater()
        {
            const string LOG_IDENT = "LaunchHandler::LaunchBackgroundUpdater";

            // Activate some LaunchFlags we need
            App.LaunchSettings.QuietFlag.Active = true;
            App.LaunchSettings.NoLaunchFlag.Active = true;

            if (!Enum.TryParse(App.LaunchSettings.BackgroundUpdaterFlag.Data, out LaunchMode launchMode))
                throw new ApplicationException($"Invalid launch mode arg ({App.LaunchSettings.BackgroundUpdaterFlag.Data})");

            if (launchMode != LaunchMode.Player && launchMode != LaunchMode.Studio)
                throw new ApplicationException($"Unsupported launch mode {launchMode} provided");

            App.Logger.WriteLine(LOG_IDENT, "Initializing bootstrapper");
            App.Bootstrapper = new Bootstrapper(launchMode)
            {
                MutexNamePrefix = "Seastrap-BackgroundUpdater",
                QuitIfMutexExists = true
            };

            CancellationTokenSource cts = new CancellationTokenSource();

            Task.Run(() =>
            {
                App.Logger.WriteLine(LOG_IDENT, "Started event waiter");

                using EventWaitHandle handle = new EventWaitHandle(false, EventResetMode.AutoReset, "Seastrap-BackgroundUpdaterKillEvent");

                // wait on the kill event OR cancellation: the token
                // alone (as a Task.Run token) only stops the task
                // from starting, it cannot interrupt WaitOne, so a
                // finished background updater left this waiter (and
                // its handle) parked for the rest of the process
                int signaled = WaitHandle.WaitAny(new WaitHandle[] { handle, cts.Token.WaitHandle });

                if (signaled != 0)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Event waiter stopped without a close event");
                    return;
                }

                App.Logger.WriteLine(LOG_IDENT, "Received close event, killing it all!");
                App.Bootstrapper.Cancel();
            });

            Task.Run(App.Bootstrapper.Run).ContinueWith(t =>
            {
                App.Logger.WriteLine(LOG_IDENT, "Bootstrapper task has finished");
                cts.Cancel(); // stop event waiter

                if (t.IsFaulted)
                {
                    App.Logger.WriteLine(LOG_IDENT, "An exception occurred when running the bootstrapper");

                    if (t.Exception is not null)
                        App.FinalizeExceptionHandling(t.Exception);
                }

                App.Terminate();
            });

            App.Logger.WriteLine(LOG_IDENT, "Exiting");
        }
    }
}
