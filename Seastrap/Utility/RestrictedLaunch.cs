using System.Runtime.InteropServices;

namespace Seastrap.Utility
{
    /// <summary>
    /// Opt-in experimental launch restriction for the Player
    /// process (Settings.RestrictedLaunchEnabled, default off).
    ///
    /// What this does: after the Player has started, assigns it
    /// to a Windows Job Object with deliberately conservative
    /// limits (see <see cref="TryAssignToJobObject"/>). A job
    /// object is one of the few restrictions that can be applied
    /// to an already-running process from outside, without
    /// injection, hooking, or restructuring how Tide launches
    /// the client.
    ///
    /// What this deliberately does NOT do, and why:
    ///
    ///  - Low-integrity token. Integrity level is a property of
    ///    the process token and can only be set at creation
    ///    time (CreateProcessAsUser with a lowered token, or a
    ///    restricted token via CreateRestrictedToken). It
    ///    cannot be retrofitted onto a running process, and
    ///    Tide does not create the Player process directly with
    ///    a token it controls in a way that could carry one
    ///    without restructuring the launch path. Even if it
    ///    could, a low-integrity Player would very likely break:
    ///    the client writes logs, settings, screenshots and
    ///    cache under the user profile, reads/writes registry
    ///    keys, talks to named pipes and shared memory created
    ///    at medium integrity (including its own anti-cheat
    ///    components), and low-integrity processes are denied
    ///    write access to almost all of that by mandatory
    ///    integrity control. The expected outcome is a client
    ///    that fails to start or crashes, not a safer client.
    ///    Honest documentation beats a broken client, so low
    ///    integrity is not applied and no helper pretends
    ///    otherwise.
    ///
    ///  - Kill-on-job-close (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE).
    ///    That would terminate the Player the moment Tide (the
    ///    job handle owner) exits, which is a normal thing for
    ///    Tide to do while a game is running. Never set here.
    ///
    ///  - Active-process limit. The genuine client spawns child
    ///    processes it needs (crash handler, WebView2 helpers,
    ///    anti-cheat components). Capping the job at one process
    ///    would break those spawns. Not set; breakaway is
    ///    explicitly allowed instead so children that
    ///    legitimately need to leave the job (e.g. an updater
    ///    or a browser handoff) are not trapped by it. That
    ///    weakens containment -- a malicious build's children
    ///    can break away too -- and that trade-off is accepted
    ///    and documented rather than hidden: this feature is a
    ///    seatbelt for a build that already passed integrity
    ///    verification, not a sandbox for a hostile one. The
    ///    real defence against a hostile build is not launching
    ///    it (BuildIntegrityVerifier) and watching it if it does
    ///    run (ProcessWatch).
    ///
    ///  - CPU rate / priority / working-set caps. Throttling
    ///    the game to protect against a hypothetical miner would
    ///    punish every legitimate session. Not set. The only
    ///    resource cap is a generous per-process commit limit
    ///    far above anything the genuine client uses, purely as
    ///    a runaway-allocation backstop.
    ///
    /// Failure is always soft: if assignment fails (the Player
    /// is already in a job that forbids nesting/breakaway --
    /// anti-cheat and some launchers do this -- or access is
    /// denied), the caller logs <c>detail</c> and the launch
    /// proceeds unrestricted. This feature must never be the
    /// reason a game does not start.
    /// </summary>
    public static class RestrictedLaunch
    {
        private const string LOG_IDENT = "RestrictedLaunch";

        /// <summary>True when the user opted in. Default off.</summary>
        public static bool IsEnabled
        {
            get
            {
                try
                {
                    return App.Settings.Prop.RestrictedLaunchEnabled;
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Japanese explanation of what restricted launch can
        /// and cannot do, for settings UI / dialogs. Kept next
        /// to the implementation so the text cannot drift away
        /// from the behaviour.
        /// </summary>
        public static string DescribeLimitations() =>
            "制限付き起動（実験的機能）は、起動済みのRobloxプロセスをWindowsのジョブオブジェクトに入れ、" +
            "一部のUI操作（Windows終了・画面設定変更・システムパラメータ変更・グローバルアトム操作）と" +
            "極端なメモリ確保だけを制限します。\n" +
            "・Tideを閉じてもRobloxは終了しません（kill-on-closeは使いません）。\n" +
            "・子プロセス数の制限はしません（クラッシュハンドラやWebView2など、正規クライアントが必要とする子プロセスを壊さないため）。\n" +
            "・低整合性レベル（low integrity）は適用しません。起動後に付けることはできず、付けるとプロファイルへの書き込みや" +
            "アンチチートとの通信が壊れてクライアントがまともに動かなくなる可能性が高いためです。\n" +
            "・これはサンドボックスではありません。悪意のあるビルドを閉じ込めるものではなく、" +
            "検証を通ったビルドへの追加のシートベルトです。";

        // Job handles are retained for the lifetime of the Tide
        // process, one per restricted launch. Closing the last
        // handle would destroy the job object and drop the
        // limits while the Player keeps running; retaining the
        // handle is what keeps the restrictions in force. The
        // Player is NOT killed when Tide exits because
        // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE is never set --
        // handle retention is about the limits, not the
        // client's lifetime.
        private static readonly List<IntPtr> RetainedJobHandles = new();
        private static readonly object RetainedLock = new();

        /// <summary>
        /// Assigns the process <paramref name="processId"/> to a
        /// new job object with conservative limits. Returns
        /// false (with a Japanese <paramref name="detail"/> for
        /// log/UI) when the feature is disabled or assignment
        /// fails; the caller should log and continue the launch
        /// either way. Never throws, never kills the process.
        /// </summary>
        public static bool TryAssignToJobObject(int processId, out string detail)
        {
            detail = "";

            if (!IsEnabled)
            {
                detail = "制限付き起動は設定で無効です。";
                return false;
            }

            if (processId <= 0)
            {
                detail = "対象プロセスIDが不正です。";
                return false;
            }

            IntPtr job = IntPtr.Zero;
            IntPtr process = IntPtr.Zero;

            try
            {
                job = CreateJobObject(IntPtr.Zero, null);

                if (job == IntPtr.Zero)
                {
                    detail = $"ジョブオブジェクトを作成できませんでした（Win32エラー {Marshal.GetLastWin32Error()}）。制限なしで起動を続けます。";
                    App.Logger.WriteLine(LOG_IDENT, detail);
                    return false;
                }

                if (!ApplyLimits(job))
                {
                    detail = $"ジョブの制限を設定できませんでした（Win32エラー {Marshal.GetLastWin32Error()}）。制限なしで起動を続けます。";
                    App.Logger.WriteLine(LOG_IDENT, detail);
                    return false;
                }

                // AssignProcessToJobObject requires a handle with
                // PROCESS_SET_QUOTA | PROCESS_TERMINATE. Ask for
                // exactly that and nothing more -- in particular
                // not PROCESS_ALL_ACCESS against a process that
                // may be running anti-cheat.
                process = OpenProcess(PROCESS_SET_QUOTA | PROCESS_TERMINATE, false, (uint)processId);

                if (process == IntPtr.Zero)
                {
                    detail = $"Robloxプロセスを開けませんでした（Win32エラー {Marshal.GetLastWin32Error()}）。制限なしで起動を続けます。";
                    App.Logger.WriteLine(LOG_IDENT, detail);
                    return false;
                }

                if (!AssignProcessToJobObject(job, process))
                {
                    // The common cause is the process already
                    // belonging to a job that does not permit
                    // nesting/breakaway (anti-cheat, some
                    // launchers, Windows' own job for packaged
                    // apps). That is not an error worth blocking
                    // a launch over.
                    detail = $"Robloxプロセスをジョブに入れられませんでした（Win32エラー {Marshal.GetLastWin32Error()}）。" +
                        "既に別のジョブに属している可能性があります。制限なしで起動を続けます。";
                    App.Logger.WriteLine(LOG_IDENT, detail);
                    return false;
                }

                lock (RetainedLock)
                    RetainedJobHandles.Add(job);

                // Ownership transferred to RetainedJobHandles;
                // the finally block must not close it.
                job = IntPtr.Zero;

                detail = "Robloxプロセスを制限付きジョブに入れました（UI制限＋メモリ上限のみ。Tide終了時にRobloxは終了しません）。";
                App.Logger.WriteLine(LOG_IDENT, $"Assigned process {processId} to restricted job object");
                return true;
            }
            catch (Exception ex)
            {
                detail = $"制限付き起動の適用中にエラーが発生しました（{ex.GetType().Name}）。制限なしで起動を続けます。";
                App.Logger.WriteLine(LOG_IDENT, $"TryAssignToJobObject({processId}) failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
            finally
            {
                if (process != IntPtr.Zero)
                    CloseHandle(process);

                if (job != IntPtr.Zero)
                    CloseHandle(job);
            }
        }

        /// <summary>
        /// The conservative limit set. Every flag here was
        /// chosen to be invisible to a genuine client session;
        /// see the class remarks for what is deliberately absent
        /// (kill-on-close, active-process cap, CPU/priority/
        /// working-set caps, clipboard restrictions -- the game
        /// legitimately uses the clipboard for copy/paste).
        /// </summary>
        private static bool ApplyLimits(IntPtr job)
        {
            var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    // BREAKAWAY_OK: children that ask to leave
                    // the job may. Without it, legitimate helper
                    // spawns that request breakaway fail outright.
                    // PROCESS_MEMORY: enables the generous commit
                    // cap below. Nothing else -- notably not
                    // KILL_ON_JOB_CLOSE and not ACTIVE_PROCESS.
                    LimitFlags = JOB_OBJECT_LIMIT_BREAKAWAY_OK | JOB_OBJECT_LIMIT_PROCESS_MEMORY
                },
                // 32 GiB per-process commit backstop. The genuine
                // client stays far below this even in heavy
                // places; the cap only stops a runaway allocation
                // loop from taking the whole machine down with
                // it. It is a backstop, not a resource policy.
                ProcessMemoryLimit = (IntPtr)(32L * 1024 * 1024 * 1024)
            };

            int limitsSize = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();

            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, (uint)limitsSize))
                return false;

            // UI restrictions that a game client has no business
            // needing: shutting Windows down, changing display
            // settings or system parameters, and manipulating
            // global atoms. Clipboard read/write, desktop
            // switching, IME and handle access are left alone --
            // the genuine client (and its overlay/WebView2
            // helpers) uses those.
            var uiLimits = new JOBOBJECT_BASIC_UI_RESTRICTIONS
            {
                UIRestrictionsClass = JOB_OBJECT_UILIMIT_EXITWINDOWS
                    | JOB_OBJECT_UILIMIT_GLOBALATOMS
                    | JOB_OBJECT_UILIMIT_DISPLAYSETTINGS
                    | JOB_OBJECT_UILIMIT_SYSTEMPARAMETERS
            };

            int uiSize = Marshal.SizeOf<JOBOBJECT_BASIC_UI_RESTRICTIONS>();

            return SetInformationJobObject(job, JobObjectBasicUIRestrictions, ref uiLimits, (uint)uiSize);
        }

        #region Job object interop

        private const uint PROCESS_TERMINATE = 0x0001;
        private const uint PROCESS_SET_QUOTA = 0x0100;

        private const int JobObjectBasicUIRestrictions = 4;
        private const int JobObjectExtendedLimitInformation = 9;

        private const uint JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x00000100;
        private const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x00000800;
        // Deliberately never used; named here so a future edit
        // has to delete this comment to enable it:
        // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000 would
        // kill the Player when Tide exits.
        // JOB_OBJECT_LIMIT_ACTIVE_PROCESS = 0x00000008 would cap
        // child processes the genuine client needs.

        private const uint JOB_OBJECT_UILIMIT_GLOBALATOMS = 0x00000020;
        private const uint JOB_OBJECT_UILIMIT_DISPLAYSETTINGS = 0x00000010;
        private const uint JOB_OBJECT_UILIMIT_EXITWINDOWS = 0x00000080;
        private const uint JOB_OBJECT_UILIMIT_SYSTEMPARAMETERS = 0x00000008;

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public IntPtr MinimumWorkingSetSize;
            public IntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public IntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public IntPtr ProcessMemoryLimit;
            public IntPtr JobMemoryLimit;
            public IntPtr PeakProcessMemoryUsed;
            public IntPtr PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_UI_RESTRICTIONS
        {
            public uint UIRestrictionsClass;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr jobAttributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass,
            ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint infoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass,
            ref JOBOBJECT_BASIC_UI_RESTRICTIONS info, uint infoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        #endregion
    }
}
