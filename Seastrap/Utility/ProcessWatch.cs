using System.Runtime.InteropServices;
using System.Windows;

using Microsoft.Win32;

namespace Seastrap.Utility
{
    /// <summary>
    /// Lightweight post-launch behaviour watch for the Player
    /// process. Alert-only: this class never kills, suspends,
    /// injects into, or hooks the Player. It observes from
    /// outside with the same tools any unprivileged process
    /// has -- a Toolhelp process snapshot, FileSystemWatcher,
    /// registry/folder diffs, and the TCP connection table --
    /// for roughly the first three minutes after launch, which
    /// is when a stealer payload bundled with a tampered build
    /// does its work (grab cookies, drop a second stage,
    /// install persistence, phone home).
    ///
    /// What it can see:
    ///  - Descendant processes of the Player tree, flagging
    ///    shell/scripting/download tools (cmd, PowerShell,
    ///    rundll32, mshta, certutil, bitsadmin, ...) that a
    ///    genuine game client has no reason to spawn.
    ///  - Writes/changes to browser cookie &amp; login stores
    ///    (Chrome/Edge/Brave "Network\Cookies", "Login Data",
    ///    "Local State"; Firefox cookies.sqlite / logins.json /
    ///    key4.db) and to Tide's own account vault files
    ///    (Accounts.json / .bak, Settings.json under Paths.Base).
    ///  - New Run/RunOnce registry values and new Startup-folder
    ///    entries (persistence), diffed against a launch-time
    ///    snapshot.
    ///  - New executable/script files dropped in %TEMP%,
    ///    Downloads, and the AppData roots (non-recursive).
    ///  - TCP connections owned by the Player tree, logged as
    ///    IP:port, flagging endpoints that resolve from a
    ///    webhook/paste/file-host denylist and remote ports
    ///    other than 80/443.
    ///
    /// What it CANNOT see -- read this before trusting a quiet
    /// watch:
    ///  - Reads. FileSystemWatcher fires on writes/changes, not
    ///    on reads, and there is no unprivileged way to watch
    ///    another process's file reads without injection or a
    ///    kernel driver, neither of which Tide does. A stealer
    ///    that only *reads* a cookie store and exfiltrates it
    ///    may leave no file event at all. Last-access times are
    ///    polled as a weak supplement, but NTFS last-access
    ///    updates are commonly disabled or delayed by hours, so
    ///    a read usually does not move them either.
    ///  - Attribution. A file event says *something* touched
    ///    the file during the window, not that the Player did.
    ///    Browsers rewrite their cookie stores constantly while
    ///    running, and Tide itself writes Settings.json when
    ///    settings change. Alerts say so; treat them as "look
    ///    at this", not as proof.
    ///  - Short-lived children. Polling every ~2.5 s can miss a
    ///    child that starts and exits between polls, and files
    ///    created and deleted between polls.
    ///  - UDP. Only the TCP table is polled. Roblox gameplay
    ///    traffic is UDP and is not logged; a payload using UDP
    ///    or DNS tunnelling is invisible here.
    ///  - Denylist completeness. Webhook/paste/file-host
    ///    domains are resolved once at watch start; CDN
    ///    rotation, a domain not on the list, or a bare IP all
    ///    evade the match. The full endpoint log is the
    ///    evidence; the denylist is only a tripwire on top.
    ///  - Anything after the window, or after the Player exits
    ///    (a final diff runs at exit, then the watch stops; a
    ///    delayed payload that waits out the window is not
    ///    covered).
    ///
    /// Alerts are throttled to one message box per category per
    /// launch (everything is still logged under ident
    /// "ProcessWatch"), because a stealer tripping the same
    /// check fifty times must not bury the user in dialogs.
    /// The Player is never terminated automatically: a false
    /// positive must not cost the user their game session, and
    /// killing the client mid-exfiltration would destroy the
    /// very evidence the log is collecting. The alert tells the
    /// user how to end the process themselves.
    /// </summary>
    public static class ProcessWatch
    {
        private const string LOG_IDENT = "ProcessWatch";

        private static readonly TimeSpan WatchDuration = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(2500);

        // Child process names (no extension, lower-case) that a
        // genuine Roblox client has no business spawning. These
        // are the usual living-off-the-land download/execute
        // tools a bundled stealer reaches for.
        private static readonly HashSet<string> SuspiciousChildNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "cmd", "powershell", "pwsh", "rundll32", "regsvr32", "mshta",
            "wscript", "cscript", "certutil", "bitsadmin", "curl", "wget",
            "reg", "regasm", "regsvcs", "installutil", "msbuild", "wmic",
            "forfiles", "pcalua", "conhost"
        };

        // conhost is spawned by Windows itself for console
        // children, so it is only suspicious as a direct signal
        // that *some* console child existed; it stays on the
        // list but the alert wording covers the ambiguity. (If
        // this proves noisy in practice, drop "conhost" first.)

        // Domains whose whole purpose is receiving uploaded
        // data or hosting dropped files. Resolved to IPs at
        // watch start; a Player-tree TCP connection to one of
        // those IPs is flagged. Reverse DNS is not used: it is
        // unreliable and usually absent for these endpoints.
        private static readonly string[] EgressDenylistDomains =
        {
            "discord.com", "discordapp.com", "canary.discord.com",
            "api.telegram.org", "pastebin.com", "raw.githubusercontent.com",
            "transfer.sh", "file.io", "anonfiles.com", "webhook.site",
            "grabify.link", "iplogger.org", "catbox.moe",
            "litterbox.catbox.moe", "0x0.st", "tmpfiles.org",
            "gofile.io", "pixeldrain.com", "filebin.net"
        };

        private static readonly HashSet<string> DroppedFileExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".bat", ".cmd", ".ps1", ".vbs", ".scr", ".com", ".msi", ".jar"
        };

        // One watch per Player PID at a time; a duplicate
        // StartWatch for the same process is a caller bug or a
        // relaunch race, not a reason to double-alert.
        private static readonly HashSet<int> ActiveWatches = new();
        private static readonly object ActiveLock = new();

        /// <summary>
        /// Starts watching the Player process
        /// <paramref name="processId"/> (launched from
        /// <paramref name="versionFolder"/>) in the background
        /// and returns immediately. <paramref name="archiveSourced"/>
        /// records that the build came from a community archive
        /// rather than the Roblox CDN; it is logged and shown in
        /// alerts, and callers use it to decide their default
        /// (archive builds are the ones this watch exists for).
        /// The user's setting still wins: when
        /// Settings.PostLaunchWatchEnabled is off, this returns
        /// without watching anything, archive build or not.
        /// Never throws.
        /// </summary>
        public sealed class CompanionData
        {
            public int ProcessId { get; set; }
            public string VersionFolder { get; set; } = String.Empty;
            public bool ArchiveSourced { get; set; }
        }

        /// <summary>
        /// Spawns the watch in a companion process ("-processwatch").
        /// The bootstrapper process that calls this exits seconds
        /// after the client starts (LaunchHandler terminates it as
        /// soon as Bootstrapper.Run returns), so a watch task started
        /// in-process was killed with it and the three-minute window
        /// never actually ran. Best-effort: a companion that fails
        /// to start must never fail the launch.
        /// </summary>
        public static void StartWatch(int processId, string versionFolder, bool archiveSourced)
        {
            try
            {
                if (processId <= 0)
                    return;

                bool enabled;

                try
                {
                    enabled = App.Settings.Prop.PostLaunchWatchEnabled;
                }
                catch
                {
                    enabled = true;
                }

                if (!enabled)
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Post-launch watch disabled in settings; not watching process {processId}");
                    return;
                }

                var data = new CompanionData
                {
                    ProcessId = processId,
                    VersionFolder = versionFolder ?? String.Empty,
                    ArchiveSourced = archiveSourced
                };

                string arg = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data)));

                var startInfo = new ProcessStartInfo
                {
                    FileName = Paths.Process,
                    UseShellExecute = false
                };

                startInfo.ArgumentList.Add("-processwatch");
                startInfo.ArgumentList.Add(arg);

                using var companion = Process.Start(startInfo);

                if (companion is null)
                    App.Logger.WriteLine(LOG_IDENT, "Post-launch watch companion did not start");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to start the post-launch watch companion; the launch continues without it");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>Companion-process entry point; runs the watch to completion.</summary>
        public static async Task RunCompanionAsync(string? dataArg)
        {
            CompanionData? data = null;

            try
            {
                if (!String.IsNullOrEmpty(dataArg))
                    data = JsonSerializer.Deserialize<CompanionData>(
                        Encoding.UTF8.GetString(Convert.FromBase64String(dataArg)));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Invalid post-launch watch companion data");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            if (data is null || data.ProcessId <= 0)
                return;

            StartWatchCore(data.ProcessId, data.VersionFolder, data.ArchiveSourced);

            // StartWatchCore runs the watch on a background task;
            // keep this companion alive until it finishes instead of
            // exiting (and killing the watch) right away
            while (true)
            {
                lock (ActiveLock)
                {
                    if (!ActiveWatches.Contains(data.ProcessId))
                        return;
                }

                await Task.Delay(500);
            }
        }

        private static void StartWatchCore(int processId, string versionFolder, bool archiveSourced)
        {
            try
            {
                if (processId <= 0)
                    return;

                bool enabled;

                try
                {
                    enabled = App.Settings.Prop.PostLaunchWatchEnabled;
                }
                catch
                {
                    enabled = true;
                }

                if (!enabled)
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Post-launch watch disabled in settings; not watching process {processId}");
                    return;
                }

                lock (ActiveLock)
                {
                    if (!ActiveWatches.Add(processId))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Already watching process {processId}; ignoring duplicate");
                        return;
                    }
                }

                App.Logger.WriteLine(LOG_IDENT,
                    $"Starting post-launch watch on process {processId} " +
                    $"(version folder: {versionFolder}, archive-sourced: {archiveSourced}, " +
                    $"window: {WatchDuration.TotalMinutes:0} min, poll: {PollInterval.TotalSeconds:0.0} s)");

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await WatchAsync(processId, versionFolder ?? "", archiveSourced);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Watch on process {processId} failed");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                    finally
                    {
                        lock (ActiveLock)
                            ActiveWatches.Remove(processId);
                    }
                });
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "StartWatch failed");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static async Task WatchAsync(int rootPid, string versionFolder, bool archiveSourced)
        {
            var state = new WatchState(rootPid, versionFolder, archiveSourced);

            try
            {
                state.TakeBaselines();
                state.StartSensitiveFileWatchers();

                // Resolve the egress denylist up front, in
                // parallel with a hard cap, so a slow DNS server
                // cannot eat the early part of the window when
                // a payload is most active. Endpoints seen
                // before resolution finishes are still logged
                // and are re-checked against the denylist on
                // later polls while the connection lives.
                Task resolveTask = state.ResolveDenylistAsync();

                DateTimeOffset deadline = DateTimeOffset.Now + WatchDuration;
                bool rootSeen = false;
                bool rootExited = false;

                while (DateTimeOffset.Now < deadline)
                {
                    bool rootAlive = state.PollProcesses();

                    if (rootAlive)
                        rootSeen = true;
                    else if (rootSeen)
                    {
                        rootExited = true;
                        App.Logger.WriteLine(LOG_IDENT,
                            $"Player process {rootPid} exited during the watch window; running final checks");
                        break;
                    }

                    state.PollSensitiveFiles();
                    state.PollPersistence();
                    state.PollDroppedFiles();
                    state.PollEgress();

                    await Task.Delay(PollInterval);
                }

                // Final diffs: persistence and dropped files are
                // exactly the things a payload leaves behind as
                // it exits, so check once more even when the
                // window simply ran out.
                state.PollPersistence();
                state.PollDroppedFiles();
                state.PollSensitiveFiles();

                try
                {
                    await Task.WhenAny(resolveTask, Task.Delay(TimeSpan.FromSeconds(2)));
                }
                catch
                {
                    // resolution failure already logged inside
                }

                App.Logger.WriteLine(LOG_IDENT,
                    $"Watch on process {rootPid} finished " +
                    $"(root seen: {rootSeen}, root exited during window: {rootExited}, " +
                    $"descendants seen: {state.DescendantCount}, " +
                    $"distinct TCP endpoints: {state.DistinctEndpointCount}, " +
                    $"alert categories fired: {(state.AlertedCategories.Count == 0 ? "none" : String.Join(", ", state.AlertedCategories))})");
            }
            finally
            {
                state.DisposeWatchers();
            }
        }

        /// <summary>All mutable state for one watch.</summary>
        private sealed class WatchState
        {
            private readonly int _rootPid;
            private readonly string _versionFolder;
            private readonly bool _archiveSourced;
            private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;

            // Player tree: root plus every descendant ever seen.
            // Accumulating (rather than recomputing from the
            // root each poll) keeps grandchildren in scope after
            // an intermediate child exits and reparents them.
            private readonly HashSet<int> _treePids = new();
            private readonly Dictionary<int, string> _descendantNames = new();
            private string? _rootName;

            private readonly HashSet<string> _alertedCategories = new(StringComparer.Ordinal);
            private readonly object _alertLock = new();

            // Sensitive files: path -> (exists, length, write, access)
            private readonly Dictionary<string, (bool Exists, long Length, DateTime WriteUtc, DateTime AccessUtc)>
                _sensitiveBaseline = new(StringComparer.OrdinalIgnoreCase);
            private readonly List<FileSystemWatcher> _watchers = new();

            // Persistence baselines.
            private Dictionary<string, string> _runBaseline = new(StringComparer.OrdinalIgnoreCase);
            private HashSet<string> _startupBaseline = new(StringComparer.OrdinalIgnoreCase);
            private bool _persistenceBaselineTaken;

            // Dropped-file baselines, per directory.
            private readonly Dictionary<string, HashSet<string>> _droppedBaseline =
                new(StringComparer.OrdinalIgnoreCase);

            // Egress.
            private readonly Dictionary<string, string> _denylistIps = new(StringComparer.OrdinalIgnoreCase);
            private readonly object _denylistLock = new();
            private readonly HashSet<string> _seenConnections = new(StringComparer.Ordinal);
            private readonly HashSet<string> _distinctEndpoints = new(StringComparer.Ordinal);

            public WatchState(int rootPid, string versionFolder, bool archiveSourced)
            {
                _rootPid = rootPid;
                _versionFolder = versionFolder;
                _archiveSourced = archiveSourced;
                _treePids.Add(rootPid);
            }

            public int DescendantCount => _descendantNames.Count;
            public int DistinctEndpointCount => _distinctEndpoints.Count;

            public IReadOnlyCollection<string> AlertedCategories
            {
                get
                {
                    lock (_alertLock)
                        return _alertedCategories.ToList();
                }
            }

            // -------------------------------------------------
            // Alerting: one message box per category, everything
            // logged. Never kills the Player.
            // -------------------------------------------------

            private void Alert(string category, string headline, string detail)
            {
                App.Logger.WriteLine(LOG_IDENT, $"ALERT [{category}] {headline} -- {detail}");

                lock (_alertLock)
                {
                    if (!_alertedCategories.Add(category))
                        return; // already alerted for this category; log-only from here
                }

                string message =
                    "Tide の起動後チェックで、気になる動きを見つけました。\n\n" +
                    headline + "\n" + detail + "\n\n" +
                    (_archiveSourced
                        ? "このビルドは有志アーカイブ由来です。心当たりがない場合は、Roblox を終了し、" +
                          "このバージョンを使わないことをおすすめします。\n"
                        : "心当たりがない場合は、Roblox を終了して様子を見てください。\n") +
                    "Tide は Roblox を自動終了していません（誤検知でゲームを落とさないためです）。" +
                    "詳しい記録は Tide のログ（ProcessWatch）に残っています。";

                // Show on a side task: a modal dialog must not
                // stall the polling loop, or the payload gets a
                // free pass while the user reads the first alert.
                _ = Task.Run(() =>
                {
                    try
                    {
                        Frontend.ShowMessageBox(message, MessageBoxImage.Warning);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Fluent alert dialog failed; falling back to plain message box");
                        App.Logger.WriteException(LOG_IDENT, ex);

                        try
                        {
                            MessageBox.Show(message, "Tide", MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                        catch (Exception fallbackEx)
                        {
                            App.Logger.WriteException(LOG_IDENT, fallbackEx);
                        }
                    }
                });
            }

            // -------------------------------------------------
            // Baselines
            // -------------------------------------------------

            public void TakeBaselines()
            {
                foreach (string path in SensitiveFilePaths())
                    _sensitiveBaseline[path] = StatFile(path);

                App.Logger.WriteLine(LOG_IDENT,
                    $"Watching {_sensitiveBaseline.Count} sensitive file(s) " +
                    $"({_sensitiveBaseline.Count(kv => kv.Value.Exists)} present)");

                _runBaseline = SnapshotRunKeys();
                _startupBaseline = SnapshotStartupFolder();
                _persistenceBaselineTaken = true;

                foreach (string dir in DroppedFileDirectories())
                {
                    HashSet<string>? files = ScanDroppedDirectory(dir);

                    if (files is not null)
                        _droppedBaseline[dir] = files;
                }
            }

            private static (bool Exists, long Length, DateTime WriteUtc, DateTime AccessUtc) StatFile(string path)
            {
                try
                {
                    var info = new FileInfo(path);

                    if (!info.Exists)
                        return (false, 0, DateTime.MinValue, DateTime.MinValue);

                    return (true, info.Length, info.LastWriteTimeUtc, info.LastAccessTimeUtc);
                }
                catch
                {
                    return (false, 0, DateTime.MinValue, DateTime.MinValue);
                }
            }

            /// <summary>
            /// Browser credential stores + Tide's own vault
            /// files. Only paths whose parent directory exists
            /// are returned, so machines without a given browser
            /// do not accumulate dead watchers.
            /// </summary>
            private static List<string> SensitiveFilePaths()
            {
                var paths = new List<string>();
                string localAppData = Paths.LocalAppData;
                string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

                // Chromium-family browsers: per-profile cookie
                // and login stores, plus the profile-root
                // "Local State" file holding the DPAPI-wrapped
                // key that decrypts them -- the file a stealer
                // needs most.
                string[] chromiumRoots =
                {
                    Path.Combine(localAppData, @"Google\Chrome\User Data"),
                    Path.Combine(localAppData, @"Microsoft\Edge\User Data"),
                    Path.Combine(localAppData, @"BraveSoftware\Brave-Browser\User Data"),
                    Path.Combine(localAppData, @"Vivaldi\User Data")
                };

                foreach (string root in chromiumRoots)
                {
                    if (!Directory.Exists(root))
                        continue;

                    paths.Add(Path.Combine(root, "Local State"));

                    foreach (string profile in EnumerateProfileDirs(root))
                    {
                        paths.Add(Path.Combine(profile, @"Network\Cookies"));
                        paths.Add(Path.Combine(profile, "Login Data"));
                    }
                }

                // Firefox: cookies, saved logins, and the key
                // database that decrypts them.
                string firefoxProfiles = Path.Combine(roaming, @"Mozilla\Firefox\Profiles");

                if (Directory.Exists(firefoxProfiles))
                {
                    foreach (string profile in SafeEnumerateDirectories(firefoxProfiles).Take(8))
                    {
                        paths.Add(Path.Combine(profile, "cookies.sqlite"));
                        paths.Add(Path.Combine(profile, "logins.json"));
                        paths.Add(Path.Combine(profile, "key4.db"));
                    }
                }

                // Tide's own account vault: Accounts.json holds
                // the CookieVault-protected .ROBLOSECURITY
                // cookies (plus its .bak rotation), Settings.json
                // holds protected API keys/tokens. Note Tide
                // itself writes Settings.json on settings
                // changes, so that one can alert innocently --
                // the alert text says so.
                if (Paths.Initialized && !String.IsNullOrEmpty(Paths.Base))
                {
                    paths.Add(Path.Combine(Paths.Base, "Accounts.json"));
                    paths.Add(Path.Combine(Paths.Base, "Accounts.json.bak"));
                    paths.Add(Path.Combine(Paths.Base, "Settings.json"));
                }

                return paths
                    .Where(p => Directory.Exists(Path.GetDirectoryName(p) ?? ""))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(64)
                    .ToList();
            }

            private static IEnumerable<string> EnumerateProfileDirs(string userDataRoot)
            {
                return SafeEnumerateDirectories(userDataRoot)
                    .Where(dir =>
                    {
                        string name = Path.GetFileName(dir);
                        return String.Equals(name, "Default", StringComparison.OrdinalIgnoreCase)
                            || name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase);
                    })
                    .Take(8);
            }

            private static List<string> SafeEnumerateDirectories(string root)
            {
                try
                {
                    return Directory.EnumerateDirectories(root).ToList();
                }
                catch
                {
                    return new List<string>();
                }
            }

            // -------------------------------------------------
            // Sensitive files: watcher + timestamp polling.
            // Reads are invisible (see class remarks); this
            // catches writes, replacements, and deletions.
            // -------------------------------------------------

            public void StartSensitiveFileWatchers()
            {
                foreach (string path in _sensitiveBaseline.Keys)
                {
                    string? directory = Path.GetDirectoryName(path);
                    string fileName = Path.GetFileName(path);

                    if (String.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                        continue;

                    try
                    {
                        var watcher = new FileSystemWatcher(directory, fileName)
                        {
                            NotifyFilter = NotifyFilters.LastWrite
                                | NotifyFilters.LastAccess
                                | NotifyFilters.Size
                                | NotifyFilters.FileName,
                            IncludeSubdirectories = false
                        };

                        watcher.Changed += (_, e) => OnSensitiveTouch(e.FullPath, "変更");
                        watcher.Created += (_, e) => OnSensitiveTouch(e.FullPath, "作成");
                        watcher.Deleted += (_, e) => OnSensitiveTouch(e.FullPath, "削除");
                        watcher.Renamed += (_, e) => OnSensitiveTouch(e.FullPath, "名前変更");
                        watcher.Error += (_, e) =>
                            App.Logger.WriteLine(LOG_IDENT, $"Sensitive-file watcher error: {e.GetException().Message}");

                        watcher.EnableRaisingEvents = true;
                        _watchers.Add(watcher);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Could not watch sensitive file {path}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }
            }

            public void DisposeWatchers()
            {
                foreach (FileSystemWatcher watcher in _watchers)
                {
                    try
                    {
                        watcher.EnableRaisingEvents = false;
                        watcher.Dispose();
                    }
                    catch
                    {
                        // best effort; the watch is over either way
                    }
                }

                _watchers.Clear();
            }

            private void OnSensitiveTouch(string path, string what)
            {
                // Ignore touches in the first moments that are
                // really our own baseline stat? Stat does not
                // write, so no grace period is needed -- but a
                // browser that was already running will trip
                // this on its own schedule. The wording carries
                // that caveat instead of suppressing the signal.
                Alert("SensitiveFile",
                    "ブラウザや Tide の認証情報ファイルに触れた動きがありました。",
                    $"{what}: {path}\n" +
                    "注意：ブラウザ自体が動いていると、そのブラウザが自分の Cookie ファイルを更新することでも反応します。" +
                    "ブラウザを開いていないのに出た場合は特に注意してください。" +
                    "（読み取りだけの場合は検知できないことがあります）");
            }

            public void PollSensitiveFiles()
            {
                foreach (string path in _sensitiveBaseline.Keys.ToList())
                {
                    var before = _sensitiveBaseline[path];
                    var now = StatFile(path);

                    if (now == before)
                        continue;

                    _sensitiveBaseline[path] = now;

                    // Only a last-access move, with size and
                    // write time unchanged, is even possibly a
                    // read -- and NTFS usually does not record
                    // those promptly. Log it, but do not alert
                    // on access-time alone; alert on content
                    // changes (exists/length/write-time).
                    bool contentChanged = now.Exists != before.Exists
                        || now.Length != before.Length
                        || now.WriteUtc != before.WriteUtc;

                    if (contentChanged)
                    {
                        OnSensitiveTouch(path, "変更（ポーリング検知）");
                    }
                    else
                    {
                        App.Logger.WriteLine(LOG_IDENT,
                            $"Sensitive file access-time moved (possible read, weak signal): {path}");
                    }
                }
            }

            // -------------------------------------------------
            // Child processes (Toolhelp snapshot; no WMI, no
            // injection). Returns whether the root is alive.
            // -------------------------------------------------

            public bool PollProcesses()
            {
                List<(int Pid, int ParentPid, string Name)> snapshot = SnapshotProcesses();

                if (snapshot.Count == 0)
                    return _rootName is not null; // snapshot failed; assume prior state

                var byPid = new Dictionary<int, (int ParentPid, string Name)>();
                var children = new Dictionary<int, List<int>>();

                foreach (var (pid, parentPid, name) in snapshot)
                {
                    byPid[pid] = (parentPid, name);

                    if (!children.TryGetValue(parentPid, out List<int>? list))
                        children[parentPid] = list = new List<int>();

                    list.Add(pid);
                }

                bool rootAlive = byPid.TryGetValue(_rootPid, out var rootInfo);

                if (rootAlive)
                {
                    if (_rootName is null)
                    {
                        _rootName = rootInfo.Name;
                        App.Logger.WriteLine(LOG_IDENT, $"Player root process {_rootPid} is '{_rootName}'");
                    }
                    else if (!String.Equals(_rootName, rootInfo.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        // PID reuse: the Player exited and an
                        // unrelated process took its PID. Treat
                        // as exit rather than adopting a stranger
                        // into the tree.
                        App.Logger.WriteLine(LOG_IDENT,
                            $"PID {_rootPid} now belongs to '{rootInfo.Name}' (was '{_rootName}'); treating Player as exited");
                        rootAlive = false;
                    }
                }

                // Grow the tree breadth-first from everything
                // already known to belong to it.
                var frontier = new Queue<int>(_treePids.Where(byPid.ContainsKey));
                var visited = new HashSet<int>();

                while (frontier.Count > 0)
                {
                    int parent = frontier.Dequeue();

                    if (!visited.Add(parent))
                        continue;

                    if (!children.TryGetValue(parent, out List<int>? kids))
                        continue;

                    foreach (int kid in kids)
                    {
                        if (kid == _rootPid || !byPid.TryGetValue(kid, out var kidInfo))
                            continue;

                        bool isNew = _treePids.Add(kid);
                        frontier.Enqueue(kid);

                        if (!isNew)
                            continue;

                        _descendantNames[kid] = kidInfo.Name;
                        App.Logger.WriteLine(LOG_IDENT,
                            $"Player descendant: pid {kid} '{kidInfo.Name}' (parent {parent})");

                        string bareName = Path.GetFileNameWithoutExtension(kidInfo.Name);

                        if (SuspiciousChildNames.Contains(bareName))
                        {
                            Alert("ChildProcess",
                                "Roblox から、通常は起動しないはずのツールが起動しました。",
                                $"プロセス: {kidInfo.Name}（PID {kid}）\n" +
                                "コマンドプロンプトや PowerShell、ダウンロード用ツールなどは、正規の Roblox クライアントが起動するものではありません。" +
                                "何かをダウンロード・実行している可能性があります。");
                        }
                    }
                }

                return rootAlive;
            }

            private static List<(int Pid, int ParentPid, string Name)> SnapshotProcesses()
            {
                var result = new List<(int, int, string)>();
                IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);

                if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"CreateToolhelp32Snapshot failed (Win32 error {Marshal.GetLastWin32Error()})");
                    return result;
                }

                try
                {
                    var entry = new PROCESSENTRY32W
                    {
                        dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>()
                    };

                    if (!Process32FirstW(snapshot, ref entry))
                        return result;

                    do
                    {
                        result.Add(((int)entry.th32ProcessID, (int)entry.th32ParentProcessID,
                            entry.szExeFile ?? ""));
                        entry.dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>();
                    }
                    while (Process32NextW(snapshot, ref entry));
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Process snapshot failed");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
                finally
                {
                    CloseHandle(snapshot);
                }

                return result;
            }

            // -------------------------------------------------
            // Persistence: Run/RunOnce + Startup folder diffs.
            // -------------------------------------------------

            private static Dictionary<string, string> SnapshotRunKeys()
            {
                var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (string subKey in new[]
                {
                    @"Software\Microsoft\Windows\CurrentVersion\Run",
                    @"Software\Microsoft\Windows\CurrentVersion\RunOnce"
                })
                {
                    try
                    {
                        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(subKey, writable: false);

                        if (key is null)
                            continue;

                        foreach (string name in key.GetValueNames())
                            values[$"{subKey}\\{name}"] = key.GetValue(name)?.ToString() ?? "";
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Could not read HKCU\\{subKey}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }

                return values;
            }

            private static HashSet<string> SnapshotStartupFolder()
            {
                var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                try
                {
                    string startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);

                    if (Directory.Exists(startup))
                    {
                        foreach (string file in Directory.EnumerateFiles(startup))
                            entries.Add(Path.GetFileName(file));
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Could not list Startup folder");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }

                return entries;
            }

            public void PollPersistence()
            {
                if (!_persistenceBaselineTaken)
                    return;

                Dictionary<string, string> runNow = SnapshotRunKeys();

                foreach (var (name, value) in runNow)
                {
                    if (!_runBaseline.TryGetValue(name, out string? before))
                    {
                        Alert("Persistence",
                            "Windows 起動時に自動実行される項目が新しく追加されました。",
                            $"レジストリ: HKCU\\{name} = {value}\n" +
                            "Roblox の起動直後に自動起動項目が増えるのは、マルウェアが居座るための典型的な動きです。");
                    }
                    else if (!String.Equals(before, value, StringComparison.Ordinal))
                    {
                        Alert("Persistence",
                            "Windows 起動時の自動実行項目が書き換えられました。",
                            $"レジストリ: HKCU\\{name}\n変更前: {before}\n変更後: {value}");
                    }
                }

                _runBaseline = runNow;

                HashSet<string> startupNow = SnapshotStartupFolder();

                foreach (string entry in startupNow)
                {
                    if (!_startupBaseline.Contains(entry))
                    {
                        Alert("Persistence",
                            "スタートアップフォルダに新しいファイルが追加されました。",
                            $"ファイル: {entry}\n" +
                            "Windows 起動時に自動で実行される場所です。心当たりがない場合は注意してください。");
                    }
                }

                _startupBaseline = startupNow;
            }

            // -------------------------------------------------
            // Dropped executables/scripts outside the version
            // folder (non-recursive scans of the usual drop
            // zones, diffed against launch-time baselines).
            // -------------------------------------------------

            private static List<string> DroppedFileDirectories()
            {
                var dirs = new List<string>
                {
                    Path.GetTempPath(),
                    Path.Combine(Paths.UserProfile, "Downloads"),
                    Paths.LocalAppData,
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
                };

                return dirs
                    .Where(d => !String.IsNullOrEmpty(d) && Directory.Exists(d))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            private HashSet<string>? ScanDroppedDirectory(string directory)
            {
                try
                {
                    var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
                    {
                        if (!DroppedFileExtensions.Contains(Path.GetExtension(file)))
                            continue;

                        // Tide's own install/base tree and the
                        // version folder are expected places for
                        // binaries; the watch is about drops
                        // *outside* them. (These scans are
                        // non-recursive, so this mainly matters
                        // when Base itself is an AppData root.)
                        if (IsUnder(file, _versionFolder) || (Paths.Initialized && IsUnder(file, Paths.Base)))
                            continue;

                        files.Add(file);
                    }

                    return files;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not scan drop zone {directory}: {ex.Message}");
                    return null;
                }
            }

            private static bool IsUnder(string file, string? directory)
            {
                if (String.IsNullOrEmpty(directory))
                    return false;

                string fullDir = Path.GetFullPath(directory).TrimEnd('\\') + "\\";
                return Path.GetFullPath(file).StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
            }

            public void PollDroppedFiles()
            {
                foreach (string dir in DroppedFileDirectories())
                {
                    HashSet<string>? now = ScanDroppedDirectory(dir);

                    if (now is null)
                        continue;

                    if (!_droppedBaseline.TryGetValue(dir, out HashSet<string>? before))
                    {
                        // First successful scan becomes the
                        // baseline; alerting on everything that
                        // was already there would be noise.
                        _droppedBaseline[dir] = now;
                        continue;
                    }

                    foreach (string file in now)
                    {
                        if (before.Contains(file))
                            continue;

                        // A file whose timestamps predate the
                        // watch was not dropped by this launch
                        // (e.g. it appeared via a sync client
                        // restoring old files); log, don't alert.
                        bool recent = false;

                        try
                        {
                            var info = new FileInfo(file);
                            recent = info.CreationTimeUtc >= _startedAt.UtcDateTime.AddSeconds(-10)
                                || info.LastWriteTimeUtc >= _startedAt.UtcDateTime.AddSeconds(-10);
                        }
                        catch
                        {
                            recent = true;
                        }

                        if (recent)
                        {
                            Alert("DroppedFile",
                                "Roblox の起動直後に、実行できるファイルが新しく置かれました。",
                                $"ファイル: {file}\n" +
                                "一時フォルダやダウンロードフォルダへの実行ファイルの配置は、追加のマルウェアを落とす動きの可能性があります。");
                        }
                        else
                        {
                            App.Logger.WriteLine(LOG_IDENT,
                                $"New executable-like file appeared but predates the watch: {file}");
                        }
                    }

                    _droppedBaseline[dir] = now;
                }
            }

            // -------------------------------------------------
            // Egress: TCP table for the Player tree. UDP (game
            // traffic, DNS) is not visible here -- see remarks.
            // -------------------------------------------------

            public async Task ResolveDenylistAsync()
            {
                var tasks = EgressDenylistDomains.Select(async domain =>
                {
                    try
                    {
                        IPAddress[] addresses = await Dns.GetHostAddressesAsync(domain);

                        lock (_denylistLock)
                        {
                            foreach (IPAddress address in addresses)
                                _denylistIps[address.ToString()] = domain;
                        }
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Denylist domain {domain} did not resolve: {ex.Message}");
                    }
                }).ToList();

                Task all = Task.WhenAll(tasks);
                Task finished = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(5)));

                if (finished != all)
                    App.Logger.WriteLine(LOG_IDENT, "Denylist DNS resolution timed out after 5 s; using partial results");

                lock (_denylistLock)
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Egress denylist resolved to {_denylistIps.Count} IP(s) from {EgressDenylistDomains.Length} domain(s)");
                }
            }

            public void PollEgress()
            {
                foreach (var (pid, remoteAddress, remotePort, state) in SnapshotTcpConnections())
                {
                    if (!_treePids.Contains(pid))
                        continue;

                    // LISTEN rows and unspecified remotes are
                    // not egress.
                    if (state == MIB_TCP_STATE_LISTEN || remotePort == 0
                        || remoteAddress == "0.0.0.0" || remoteAddress == "::")
                        continue;

                    string endpoint = $"{remoteAddress}:{remotePort}";
                    _distinctEndpoints.Add(endpoint);

                    string connectionKey = $"{pid}|{endpoint}|{state}";

                    if (_seenConnections.Add(connectionKey))
                    {
                        App.Logger.WriteLine(LOG_IDENT,
                            $"Player tree TCP: pid {pid} -> {endpoint} (state {TcpStateName(state)})");
                    }

                    string? denylistDomain;

                    lock (_denylistLock)
                        _denylistIps.TryGetValue(remoteAddress, out denylistDomain);

                    if (denylistDomain is not null)
                    {
                        Alert("EgressDenylist",
                            "Roblox が、データ送信先として悪用されやすいサービスへ接続しました。",
                            $"接続先: {endpoint}（{denylistDomain} に解決されたアドレス）\n" +
                            "Webhook やファイル共有・貼り付けサイトへの接続は、盗んだ情報を送り出す動きの可能性があります。" +
                            "（CDN のアドレス共有で誤判定することもあります）");
                    }
                    else if (remotePort is not (80 or 443))
                    {
                        Alert("EgressUnusualPort",
                            "Roblox が、通常とは違うポートへ接続しました。",
                            $"接続先: {endpoint}\n" +
                            "Roblox の通常の通信は主に 443 番ポートです。心当たりのない接続先でないか、ログで確認してください。");
                    }
                }
            }

            private static string TcpStateName(uint state) => state switch
            {
                1 => "CLOSED",
                2 => "LISTEN",
                3 => "SYN_SENT",
                4 => "SYN_RCVD",
                5 => "ESTABLISHED",
                6 => "FIN_WAIT1",
                7 => "FIN_WAIT2",
                8 => "CLOSE_WAIT",
                9 => "CLOSING",
                10 => "LAST_ACK",
                11 => "TIME_WAIT",
                12 => "DELETE_TCB",
                _ => state.ToString(CultureInfo.InvariantCulture)
            };

            private static List<(int Pid, string RemoteAddress, int RemotePort, uint State)> SnapshotTcpConnections()
            {
                var result = new List<(int, string, int, uint)>();
                result.AddRange(SnapshotTcpConnectionsV4());
                result.AddRange(SnapshotTcpConnectionsV6());
                return result;
            }

            private static List<(int Pid, string RemoteAddress, int RemotePort, uint State)> SnapshotTcpConnectionsV4()
            {
                var result = new List<(int, string, int, uint)>();
                IntPtr table = ReadTcpTable(AF_INET, out int rowCount, out int rowSize);

                if (table == IntPtr.Zero)
                    return result;

                try
                {
                    int expectedRowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();

                    if (rowSize < expectedRowSize)
                        return result;

                    for (int i = 0; i < rowCount; i++)
                    {
                        IntPtr rowPtr = IntPtr.Add(table, 4 + i * rowSize);
                        var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rowPtr);
                        string remote = new IPAddress(BitConverter.GetBytes(row.dwRemoteAddr)).ToString();

                        result.Add(((int)row.dwOwningPid, remote, NetworkPort(row.dwRemotePort), row.dwState));
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "IPv4 TCP table parse failed");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
                finally
                {
                    Marshal.FreeHGlobal(table);
                }

                return result;
            }

            private static List<(int Pid, string RemoteAddress, int RemotePort, uint State)> SnapshotTcpConnectionsV6()
            {
                var result = new List<(int, string, int, uint)>();
                IntPtr table = ReadTcpTable(AF_INET6, out int rowCount, out int rowSize);

                if (table == IntPtr.Zero)
                    return result;

                try
                {
                    int expectedRowSize = Marshal.SizeOf<MIB_TCP6ROW_OWNER_PID>();

                    if (rowSize < expectedRowSize)
                        return result;

                    for (int i = 0; i < rowCount; i++)
                    {
                        IntPtr rowPtr = IntPtr.Add(table, 4 + i * rowSize);
                        var row = Marshal.PtrToStructure<MIB_TCP6ROW_OWNER_PID>(rowPtr);
                        string remote = new IPAddress(row.ucRemoteAddr).ToString();

                        result.Add(((int)row.dwOwningPid, remote, NetworkPort(row.dwRemotePort), row.dwState));
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "IPv6 TCP table parse failed");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
                finally
                {
                    Marshal.FreeHGlobal(table);
                }

                return result;
            }

            /// <summary>
            /// Reads the owner-PID TCP table for one address
            /// family into unmanaged memory (caller frees).
            /// Row size is derived from the returned byte count
            /// rather than assumed, so a Windows version with a
            /// larger row struct cannot misalign the parse.
            /// </summary>
            private static IntPtr ReadTcpTable(int addressFamily, out int rowCount, out int rowSize)
            {
                rowCount = 0;
                rowSize = 0;

                int size = 0;
                uint probe = GetExtendedTcpTable(IntPtr.Zero, ref size, false,
                    addressFamily, TCP_TABLE_OWNER_PID_ALL, 0);

                if (size <= 4)
                {
                    if (probe != ERROR_INSUFFICIENT_BUFFER)
                        App.Logger.WriteLine(LOG_IDENT,
                            $"GetExtendedTcpTable probe failed (family {addressFamily}, error {probe})");

                    return IntPtr.Zero;
                }

                // The table can grow between probe and read;
                // retry a few times with the size Windows asks
                // for instead of failing the poll.
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    IntPtr buffer = Marshal.AllocHGlobal(size);
                    int actualSize = size;
                    uint result = GetExtendedTcpTable(buffer, ref actualSize, false,
                        addressFamily, TCP_TABLE_OWNER_PID_ALL, 0);

                    if (result == 0)
                    {
                        rowCount = Marshal.ReadInt32(buffer);

                        if (rowCount <= 0)
                        {
                            Marshal.FreeHGlobal(buffer);
                            rowCount = 0;
                            return IntPtr.Zero;
                        }

                        rowSize = (actualSize - 4) / rowCount;
                        return buffer;
                    }

                    Marshal.FreeHGlobal(buffer);

                    if (result != ERROR_INSUFFICIENT_BUFFER || actualSize <= size)
                    {
                        App.Logger.WriteLine(LOG_IDENT,
                            $"GetExtendedTcpTable failed (family {addressFamily}, error {result})");
                        return IntPtr.Zero;
                    }

                    size = actualSize;
                }

                return IntPtr.Zero;
            }

            // Ports in the TCP table are stored in network byte
            // order in the low 16 bits of a DWORD.
            private static int NetworkPort(uint value)
                => (int)(((value & 0xFF) << 8) | ((value >> 8) & 0xFF));
        }

        #region Interop

        private const uint TH32CS_SNAPPROCESS = 0x00000002;

        private const int AF_INET = 2;
        private const int AF_INET6 = 23;
        private const int TCP_TABLE_OWNER_PID_ALL = 5;
        private const uint ERROR_INSUFFICIENT_BUFFER = 122;
        private const uint MIB_TCP_STATE_LISTEN = 2;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MIB_TCPROW_OWNER_PID
        {
            public uint dwState;
            public uint dwLocalAddr;
            public uint dwLocalPort;
            public uint dwRemoteAddr;
            public uint dwRemotePort;
            public uint dwOwningPid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MIB_TCP6ROW_OWNER_PID
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] ucLocalAddr;
            public uint dwLocalScopeId;
            public uint dwLocalPort;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] ucRemoteAddr;
            public uint dwRemoteScopeId;
            public uint dwRemotePort;
            public uint dwState;
            public uint dwOwningPid;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr tcpTable, ref int size,
            bool sort, int ipVersion, int tableClass, uint reserved);

        #endregion
    }
}
