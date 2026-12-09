using Seastrap.AppData;
using Seastrap.Integrations;
using Seastrap.Models;

namespace Seastrap
{
    public class Watcher : IDisposable
    {
        // wait briefly for the lock: the bootstrapper holds it while
        // spawning this process, so a zero-timeout attempt races the
        // bootstrapper releasing it and can lose, leaving the launch
        // with no watcher at all
        private readonly InterProcessLock _lock = new("Watcher", TimeSpan.FromSeconds(10));

        private readonly WatcherData? _watcherData;
        
        private readonly NotifyIconWrapper? _notifyIcon;

        public readonly ActivityWatcher? ActivityWatcher;

        public readonly DiscordRichPresence? RichPresence;

        public readonly FluxerPresence? FluxerPresence;

        private readonly CoPlayTracker? _coPlayTracker;

        private readonly Dictionary<int, DateTime> _autocloseStartTimes = new();
        private int _disposed;

        public Watcher()
        {
            const string LOG_IDENT = "Watcher";

            if (!_lock.IsAcquired)
            {
                App.Logger.WriteLine(LOG_IDENT, "Watcher instance already exists");
                return;
            }

            string? watcherDataArg = App.LaunchSettings.WatcherFlag.Data;

            if (String.IsNullOrEmpty(watcherDataArg))
            {
#if DEBUG
                string path = new RobloxPlayerData().ExecutablePath;
                if (!File.Exists(path))
                    throw new ApplicationException("Roblox player is not been installed");

                using var gameClientProcess = Process.Start(path);

                _watcherData = new() { ProcessId = gameClientProcess.Id };
#else
                throw new Exception("Watcher data not specified");
#endif
            }
            else
            {
                _watcherData = JsonSerializer.Deserialize<WatcherData>(Encoding.UTF8.GetString(Convert.FromBase64String(watcherDataArg)));
            }

            if (_watcherData is null)
                throw new Exception("Watcher data is invalid");

            // statistics (items 58/59): the watcher starting is the launch
            // signal available outside the bootstrapper, and by now the
            // bootstrapper has finished downloading, so sampling the
            // download cache here credits this launch's downloads. Both
            // are fire-and-forget safe: the recorder never throws.
            StatisticsRecorder.RecordLaunchAttempt();
            _ = Task.Run(StatisticsRecorder.SampleDownloadCache);

            if (App.Settings.Prop.EnableMultiInstance)
            {
                // the watcher is the long-lived process in a launch, so it is the
                // durable holder of the player's singleton mutex: acquire it here
                // and keep it for the watcher's whole lifetime (released in Dispose)
                MultiInstanceHandler.HoldSingletonMutex();
            }

            if (App.Settings.Prop.EnableActivityTracking)
            {
                ActivityWatcher = new(_watcherData.LogFile);

                // persist finished sessions so play statistics and server
                // rejoining keep working after this watcher process exits
                ActivityWatcher.OnGameLeave += (_, _) =>
                {
                    var activity = ActivityWatcher.History.FirstOrDefault();

                    if (activity is not null)
                        ActivityHistoryManager.Record(activity, activity.IsTeleport);
                };

                if (App.Settings.Prop.UseDisableAppPatch)
                {
                    ActivityWatcher.OnAppClose += delegate
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Received desktop app exit, closing Roblox");

                        try
                        {
                            using var process = Process.GetProcessById(_watcherData.ProcessId);
                            process.CloseMainWindow();
                        }
                        catch (Exception ex)
                        {
                            // the player may already have exited; that must
                            // not take the watcher down with it
                            App.Logger.WriteLine(LOG_IDENT, "Could not close Roblox on desktop app exit");
                            App.Logger.WriteException(LOG_IDENT, ex);
                        }
                    };
                }

                // a confirmed game join is a successful launch (item 58);
                // teleports fire this too, so only the first join of this
                // watcher process counts, keeping successes <= attempts
                bool launchSuccessRecorded = false;
                ActivityWatcher.OnGameJoin += (_, _) =>
                {
                    if (launchSuccessRecorded)
                        return;

                    launchSuccessRecorded = true;
                    StatisticsRecorder.RecordLaunchSuccess();
                };

                // friend co-play time from presence polls (item 56)
                _coPlayTracker = new CoPlayTracker(ActivityWatcher);

                if (App.Settings.Prop.UseDiscordRichPresence)
                    RichPresence = new(ActivityWatcher);

                if (App.Settings.Prop.UseFluxerPresence)
                    FluxerPresence = new(ActivityWatcher);
            }

            // apply the desired Roblox volume while the game runs, even
            // when the settings window is closed
            FeatureIntegration.StartAudioWatcherOnce();

            _notifyIcon = new(this);
        }

        public void KillRobloxProcess()
        {
            // _watcherData is null when another watcher already
            // holds the lock; the notify icon of such a watcher
            // must not crash on a null dereference
            if (_watcherData is null)
            {
                App.Logger.WriteLine("Watcher::KillRobloxProcess", "No watcher data (another watcher is running); nothing to kill");
                return;
            }

            CloseProcess(_watcherData.ProcessId, true);
        }

        public void CloseProcess(int pid, bool force = false)
        {
            const string LOG_IDENT = "Watcher::CloseProcess";

            try
            {
                using var process = Process.GetProcessById(pid);

                App.Logger.WriteLine(LOG_IDENT, $"Killing process '{process.ProcessName}' (pid={pid}, force={force})");

                if (process.HasExited)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"PID {pid} has already exited");
                    return;
                }

                if (force)
                    process.Kill();
                else
                    process.CloseMainWindow();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"PID {pid} could not be closed");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public async Task Run()
        {
            if (!_lock.IsAcquired || _watcherData is null)
                return;

            ActivityWatcher?.Start();

            // snapshot autoclose start times now, while the PIDs
            // still name the integrations this launch started
            if (_watcherData.AutoclosePids is not null)
            {
                foreach (int pid in _watcherData.AutoclosePids)
                {
                    try
                    {
                        using var autocloseProcess = Process.GetProcessById(pid);
                        _autocloseStartTimes[pid] = autocloseProcess.StartTime;
                    }
                    catch (Exception)
                    {
                        // already exited; nothing to close later
                    }
                }
            }

            // remember when the player process started so a recycled PID
            // is not mistaken for the player still running (which would
            // keep this watcher, its singleton mutex and the autoclose
            // list waiting on an unrelated process)
            DateTime? playerStartTime = null;

            try
            {
                using var playerProcess = Process.GetProcessById(_watcherData.ProcessId);
                playerStartTime = playerProcess.StartTime;
            }
            catch (Exception)
            {
                // already exited before the watcher got going
                playerStartTime = null;
            }

            // GetProcessesSafe returns fresh Process objects on every call;
            // dispose each snapshot after checking it, otherwise this loop
            // leaks a full process table's worth of handles every second
            while (playerStartTime is not null)
            {
                var processes = Utilities.GetProcessesSafe();
                bool playerRunning = processes.Any(x =>
                {
                    if (x.Id != _watcherData.ProcessId)
                        return false;

                    try
                    {
                        return x.StartTime == playerStartTime.Value;
                    }
                    catch (Exception)
                    {
                        return false;
                    }
                });

                foreach (var process in processes)
                    process.Dispose();

                if (!playerRunning)
                    break;

                await Task.Delay(1000);
            }

            if (_watcherData.AutoclosePids is not null)
            {
                foreach (int pid in _watcherData.AutoclosePids)
                {
                    // only close the process that was recorded at
                    // launch: a PID recycled during a long session
                    // belongs to something else entirely
                    if (_autocloseStartTimes.TryGetValue(pid, out DateTime recordedStart))
                    {
                        try
                        {
                            using var candidate = Process.GetProcessById(pid);

                            if (candidate.StartTime != recordedStart)
                            {
                                App.Logger.WriteLine("Watcher::Run", $"Autoclose PID {pid} was recycled; leaving the new process alone");
                                continue;
                            }
                        }
                        catch (Exception)
                        {
                            continue; // already gone
                        }
                    }

                    CloseProcess(pid);
                }
            }

            if (App.LaunchSettings.TestModeFlag.Active)
            {
                try
                {
                    using var testModeProcess = Process.Start(Paths.Process, "-settings -testmode");
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine("Watcher::Run", "Could not start the test-mode settings window");
                    App.Logger.WriteException("Watcher::Run", ex);
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            App.Logger.WriteLine("Watcher::Dispose", "Disposing Watcher");

            MultiInstanceHandler.ReleaseSingletonMutex();

            _notifyIcon?.Dispose();
            _coPlayTracker?.Dispose();
            RichPresence?.Dispose();
            FluxerPresence?.Dispose();
            ActivityWatcher?.Dispose();
            _lock.Dispose();

            GC.SuppressFinalize(this);
        }
    }
}
