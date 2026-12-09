namespace Seastrap.Utility
{
    /// <summary>
    /// Companion process for one Player launch ("-launchmonitor"),
    /// spawned by LaunchHandler just before the bootstrapper runs.
    /// The bootstrapper process itself exits as soon as the client
    /// is up, so launch-time measurement, crash detection and
    /// auto-restart need a process that outlives the session --
    /// this one. It is deliberately not the activity watcher:
    /// that is a singleton (one per machine), while multi-instance
    /// launches each need their own monitor.
    ///
    /// What it does:
    /// 1. waits for a new RobloxPlayerBeta process to appear
    ///    (claiming it via a temp file so two monitors never
    ///    track the same client), and records how long that took
    ///    from the launch start;
    /// 2. waits for that client to exit and records its runtime
    ///    and exit code -- a non-zero exit code is treated as a
    ///    crash;
    /// 3. when the instance opted into auto-restart and the
    ///    client crashed, relaunches it (same instance, same
    ///    place when known), rate-limited so a crash loop cannot
    ///    spin forever.
    ///
    /// The monitor data carries identifiers only: instance id,
    /// place id, timestamps. No tickets, no cookies, no URIs.
    /// </summary>
    internal static class LaunchMonitor
    {
        private const string LOG_IDENT = "LaunchMonitor";

        private static readonly TimeSpan AppearanceTimeout = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan ShortExitThreshold = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(30);
        private const int MaxRestartsInWindow = 2;

        public sealed class MonitorData
        {
            public string InstanceId { get; set; } = String.Empty;
            public string InstanceName { get; set; } = String.Empty;
            public long PlaceId { get; set; }
            public long StartedUtcTicks { get; set; }
            public bool AutoRestartOnCrash { get; set; }
        }

        /// <summary>
        /// Spawns the monitor for the launch that is about to
        /// happen. Best-effort: a monitor that fails to start
        /// must never fail the launch itself.
        /// </summary>
        public static void SpawnForCurrentLaunch()
        {
            try
            {
                var instance = InstanceManager.ResolveActiveInstance();
                var extras = instance is null
                    ? new InstanceLaunchExtras()
                    : InstanceLaunchService.GetExtras(instance.Id);

                var data = new MonitorData
                {
                    InstanceId = instance?.Id ?? String.Empty,
                    InstanceName = instance?.Name ?? String.Empty,
                    PlaceId = InstanceLaunchService.ParseLaunchPlaceId(App.LaunchSettings.RobloxLaunchArgs),
                    StartedUtcTicks = DateTime.UtcNow.Ticks,
                    AutoRestartOnCrash = extras.AutoRestartOnCrash
                };

                string arg = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data)));

                var startInfo = new ProcessStartInfo
                {
                    FileName = Paths.Process,
                    UseShellExecute = false
                };

                startInfo.ArgumentList.Add("-launchmonitor");
                startInfo.ArgumentList.Add(arg);

                using var monitor = Process.Start(startInfo);

                if (monitor is null)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Launch monitor did not start; the launch continues without measurement");
                    return;
                }

                App.Logger.WriteLine(LOG_IDENT, $"Launch monitor started for instance '{data.InstanceId}' place {data.PlaceId}");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to start the launch monitor; the launch continues without measurement");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public static async Task RunAsync(string? dataArg)
        {
            MonitorData? data = null;

            try
            {
                if (!String.IsNullOrEmpty(dataArg))
                    data = JsonSerializer.Deserialize<MonitorData>(
                        Encoding.UTF8.GetString(Convert.FromBase64String(dataArg)));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Invalid launch monitor data");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            if (data is null)
                return;

            // an instance id from the command line is only ever
            // used as a store key and a -instance argument; reject
            // anything that is not a usable id up front
            if (!String.IsNullOrEmpty(data.InstanceId)
                && !InstanceManager.IsUsableInstanceId(data.InstanceId))
                data.InstanceId = String.Empty;

            // out-of-range ticks from a hand-edited command line
            // must not throw out of RunAsync before the try below
            var startedUtc = data.StartedUtcTicks >= DateTime.MinValue.Ticks
                && data.StartedUtcTicks <= DateTime.MaxValue.Ticks
                    ? new DateTime(data.StartedUtcTicks, DateTimeKind.Utc)
                    : DateTime.UtcNow;

            if (startedUtc > DateTime.UtcNow || startedUtc < DateTime.UtcNow - AppearanceTimeout)
                startedUtc = DateTime.UtcNow;

            string entryId = Guid.NewGuid().ToString("N");
            string? claimPath = null;
            Process? client = null;

            try
            {
                var preExisting = GetPlayerPids();
                DateTime deadline = startedUtc + AppearanceTimeout;

                while (DateTime.UtcNow < deadline)
                {
                    foreach (int pid in GetPlayerPids().Except(preExisting))
                    {
                        claimPath = TryClaim(pid);

                        if (claimPath is null)
                            continue; // another monitor tracks this client

                        try
                        {
                            client = Process.GetProcessById(pid);
                        }
                        catch (Exception)
                        {
                            ReleaseClaim(claimPath);
                            claimPath = null;
                            continue;
                        }

                        break;
                    }

                    if (client is not null)
                        break;

                    await Task.Delay(PollInterval);
                }

                if (client is null)
                {
                    // no new client appeared: the launch may have
                    // been handed to an already-running client, the
                    // deploy may have failed, or the user cancelled.
                    // Recorded honestly as a timeout, not a crash.
                    InstanceLaunchService.AddHistoryEntry(new LaunchHistoryEntry
                    {
                        Id = entryId,
                        StartedUtc = startedUtc,
                        InstanceId = data.InstanceId,
                        InstanceName = data.InstanceName,
                        PlaceId = data.PlaceId,
                        AppearanceMs = null,
                        Outcome = "Timeout"
                    });

                    App.Logger.WriteLine(LOG_IDENT, "No new Player process appeared; recording a launch timeout");
                    return;
                }

                long appearanceMs = Math.Max(0, (long)(DateTime.UtcNow - startedUtc).TotalMilliseconds);
                DateTime clientStartUtc;

                try
                {
                    clientStartUtc = client.StartTime.ToUniversalTime();
                }
                catch (Exception)
                {
                    clientStartUtc = DateTime.UtcNow;
                }

                InstanceLaunchService.AddHistoryEntry(new LaunchHistoryEntry
                {
                    Id = entryId,
                    StartedUtc = startedUtc,
                    InstanceId = data.InstanceId,
                    InstanceName = data.InstanceName,
                    PlaceId = data.PlaceId,
                    AppearanceMs = appearanceMs,
                    Outcome = "Running"
                });

                App.Logger.WriteLine(LOG_IDENT, $"Player process {client.Id} appeared after {appearanceMs} ms");

                await client.WaitForExitAsync();

                int? exitCode = null;

                try
                {
                    exitCode = client.ExitCode;
                }
                catch (Exception ex)
                {
                    // the exit code of a non-child process is not
                    // always readable; unknown is recorded as such
                    App.Logger.WriteLine(LOG_IDENT, "Could not read the Player exit code");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }

                TimeSpan runtime = DateTime.UtcNow - clientStartUtc;
                if (runtime < TimeSpan.Zero)
                    runtime = TimeSpan.Zero;

                bool crashed = exitCode is not null && exitCode.Value != 0;
                string outcome = crashed
                    ? "Crashed"
                    : runtime < ShortExitThreshold
                        ? "ShortExit"
                        : "Exited";

                InstanceLaunchService.UpdateHistoryEntry(entryId, entry =>
                {
                    entry.Outcome = outcome;
                    entry.ExitCode = exitCode;
                    entry.RuntimeSeconds = (long)runtime.TotalSeconds;
                });

                App.Logger.WriteLine(LOG_IDENT, $"Player exited: outcome={outcome} exitCode={exitCode?.ToString() ?? "unknown"} runtime={(long)runtime.TotalSeconds}s");

                if (crashed && data.AutoRestartOnCrash)
                    await TryAutoRestartAsync(data, entryId);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Launch monitor failed");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            finally
            {
                client?.Dispose();
                ReleaseClaim(claimPath);
            }
        }

        private static async Task TryAutoRestartAsync(MonitorData data, string entryId)
        {
            int recentRestarts = InstanceLaunchService.CountRecentRestarts(
                data.InstanceId, data.PlaceId, RestartWindow);

            if (recentRestarts >= MaxRestartsInWindow)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Auto-restart suppressed: {recentRestarts} restart(s) already in the last {RestartWindow.TotalMinutes:0} minutes");
                return;
            }

            // a short pause so a crash-on-start client does not
            // relaunch in a tight loop against a still-closing one
            await Task.Delay(TimeSpan.FromSeconds(3));

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = Paths.Process,
                    UseShellExecute = false
                };

                if (data.PlaceId > 0)
                    startInfo.ArgumentList.Add(GameLauncher.BuildJoinDeeplink(data.PlaceId));
                else
                    startInfo.ArgumentList.Add("-player");

                startInfo.ArgumentList.Add("-instance");
                startInfo.ArgumentList.Add(String.IsNullOrEmpty(data.InstanceId) ? "default" : data.InstanceId);

                using var relaunched = Process.Start(startInfo);

                if (relaunched is null)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Auto-restart process did not start");
                    return;
                }

                InstanceLaunchService.UpdateHistoryEntry(entryId, entry => entry.Restarted = true);
                App.Logger.WriteLine(LOG_IDENT, $"Auto-restarted instance '{data.InstanceId}' place {data.PlaceId} after a crash");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Auto-restart failed");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static HashSet<int> GetPlayerPids()
        {
            var pids = new HashSet<int>();

            try
            {
                var processes = Process.GetProcessesByName(App.RobloxPlayerAppName);

                try
                {
                    foreach (var process in processes)
                        pids.Add(process.Id);
                }
                finally
                {
                    foreach (var process in processes)
                        process.Dispose();
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not list Player processes");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return pids;
        }

        /// <summary>
        /// Claims a client pid for this monitor via a create-new
        /// temp file, so simultaneous monitors (multi-instance)
        /// never both track -- or both auto-restart -- one client.
        /// </summary>
        private static string? TryClaim(int pid)
        {
            try
            {
                Directory.CreateDirectory(Paths.Temp);
                string path = Path.Combine(Paths.Temp, $"launchmonitor-{pid}.claim");

                if (TryCreateClaim(path))
                    return path;

                // A claim whose owning monitor is gone (killed,
                // crashed, machine slept through a cleanup) would
                // otherwise block tracking forever once the client
                // pid is recycled. The claim records the owner's
                // pid + start time; only a provably dead owner
                // lets us take over, and CreateNew still decides
                // the race between two monitors doing so.
                if (!IsClaimOwnerAlive(path))
                {
                    ReleaseClaim(path);

                    if (TryCreateClaim(path))
                        return path;
                }

                return null; // another live monitor tracks this client
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not claim the Player process");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static bool TryCreateClaim(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(stream);
                writer.Write($"{Environment.ProcessId}:{Process.GetCurrentProcess().StartTime.Ticks}");
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }

        private static bool IsClaimOwnerAlive(string path)
        {
            try
            {
                string[] parts = File.ReadAllText(path).Trim().Split(':');

                if (parts.Length != 2
                    || !Int32.TryParse(parts[0], out int ownerPid)
                    || !Int64.TryParse(parts[1], out long ownerStartTicks))
                {
                    // an old-format or half-written claim: age is
                    // the only signal, and a live monitor holds its
                    // claim for the whole session, so treat a
                    // recent one as owned and an old one as stale
                    return File.GetLastWriteTimeUtc(path) > DateTime.UtcNow - AppearanceTimeout;
                }

                using var owner = Process.GetProcessById(ownerPid);
                return owner.StartTime.Ticks == ownerStartTicks;
            }
            catch (Exception)
            {
                return false; // owner gone or claim unreadable/gone
            }
        }

        private static void ReleaseClaim(string? claimPath)
        {
            if (String.IsNullOrEmpty(claimPath))
                return;

            try
            {
                if (File.Exists(claimPath))
                    File.Delete(claimPath);
            }
            catch (Exception)
            {
                // a leftover claim only means a future client that
                // reuses this pid goes untracked; never fatal
            }
        }
    }
}
