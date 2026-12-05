using Seastrap.AppData;
using Seastrap.Integrations;
using Seastrap.Models;

namespace Seastrap
{
    public class Watcher : IDisposable
    {
        private readonly InterProcessLock _lock = new("Watcher");

        private readonly WatcherData? _watcherData;
        
        private readonly NotifyIconWrapper? _notifyIcon;

        public readonly ActivityWatcher? ActivityWatcher;

        public readonly DiscordRichPresence? RichPresence;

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

                if (App.Settings.Prop.UseDiscordRichPresence)
                    RichPresence = new(ActivityWatcher);
            }

            _notifyIcon = new(this);
        }

        public void KillRobloxProcess() => CloseProcess(_watcherData!.ProcessId, true);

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

            // GetProcessesSafe returns fresh Process objects on every call;
            // dispose each snapshot after checking it, otherwise this loop
            // leaks a full process table's worth of handles every second
            while (true)
            {
                var processes = Utilities.GetProcessesSafe();
                bool playerRunning = processes.Any(x => x.Id == _watcherData.ProcessId);

                foreach (var process in processes)
                    process.Dispose();

                if (!playerRunning)
                    break;

                await Task.Delay(1000);
            }

            if (_watcherData.AutoclosePids is not null)
            {
                foreach (int pid in _watcherData.AutoclosePids)
                    CloseProcess(pid);
            }

            if (App.LaunchSettings.TestModeFlag.Active)
                Process.Start(Paths.Process, "-settings -testmode");
        }

        public void Dispose()
        {
            App.Logger.WriteLine("Watcher::Dispose", "Disposing Watcher");

            MultiInstanceHandler.ReleaseSingletonMutex();

            _notifyIcon?.Dispose();
            RichPresence?.Dispose();
            ActivityWatcher?.Dispose();
            _lock.Dispose();

            GC.SuppressFinalize(this);
        }
    }
}
