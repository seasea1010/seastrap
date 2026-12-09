using System.Runtime.InteropServices;

namespace Seastrap.Utility
{
    /// <summary>
    /// Snapshot of the Roblox player's Windows audio sessions on the
    /// default render device.
    /// </summary>
    public sealed class RobloxAudioState
    {
        /// <summary>A RobloxPlayerBeta process exists (session or not).</summary>
        public bool IsProcessRunning { get; init; }

        /// <summary>Audio sessions belonging to Roblox processes.</summary>
        public int SessionCount { get; init; }

        /// <summary>
        /// Current session volume, 0..1, or null when there is no session.
        /// When several sessions disagree this is the first session's
        /// volume; applying a volume always writes to every session.
        /// </summary>
        public float? Volume { get; init; }

        /// <summary>True when any Roblox session is muted.</summary>
        public bool IsMuted { get; init; }

        /// <summary>
        /// Stable identifiers of the sessions seen, for detecting a newly
        /// appeared session that still needs the desired volume applied.
        /// </summary>
        public IReadOnlyList<string> SessionInstanceIds { get; init; } = Array.Empty<string>();

        /// <summary>Non-null when the audio stack could not be queried.</summary>
        public string? ErrorMessage { get; init; }

        public bool HasSession => SessionCount > 0;
    }

    /// <summary>The volume Tide should keep Roblox at, when enabled.</summary>
    public readonly struct RobloxAudioDesiredState
    {
        public bool Enabled { get; }
        public float Volume { get; }
        public bool Muted { get; }

        public RobloxAudioDesiredState(bool enabled, float volume, bool muted)
        {
            Enabled = enabled;
            // Math.Clamp passes NaN through, and NaN volume into COM
            // is undefined; treat non-finite as full volume
            Volume = Single.IsFinite(volume) ? Math.Clamp(volume, 0f, 1f) : 1f;
            Muted = muted;
        }
    }

    /// <summary>
    /// Reads and sets the Windows per-application volume of the Roblox
    /// player (RobloxPlayerBeta) through the Core Audio session APIs
    /// (IMMDeviceEnumerator / IAudioSessionManager2 / ISimpleAudioVolume),
    /// dependency-free via hand-written COM interop. CsWin32 would need
    /// new NativeMethods.txt entries, so the interfaces are declared here.
    ///
    /// Lifetime/threading rules: no COM object is ever cached. Every call
    /// creates the enumerator/device/manager/session objects it needs,
    /// uses them on the calling thread, and releases them before
    /// returning, so default-device changes and Roblox restarts are picked
    /// up naturally and nothing can go stale. Calls never throw; failures
    /// (no audio device, device unplugged mid-call, ...) come back in
    /// <see cref="RobloxAudioState.ErrorMessage"/> or as a false return.
    /// Safe to call from a background (MTA) thread or the UI (STA) thread;
    /// the work is a handful of in-process COM calls.
    /// </summary>
    public static class RobloxAudioService
    {
        public const string RobloxProcessName = "RobloxPlayerBeta";

        /// <summary>Current Roblox session volume/mute, if any session exists.</summary>
        public static RobloxAudioState GetState()
        {
            var processIds = GetRobloxProcessIds();

            if (processIds.Count == 0)
                return new RobloxAudioState { IsProcessRunning = false };

            try
            {
                using var sessions = EnumerateRobloxSessions(processIds);

                return new RobloxAudioState
                {
                    IsProcessRunning = true,
                    SessionCount = sessions.Count,
                    Volume = sessions.Count > 0 ? sessions[0].Volume : null,
                    IsMuted = sessions.Any(x => x.Muted),
                    SessionInstanceIds = sessions.Select(x => x.InstanceId).ToList()
                };
            }
            catch (Exception ex)
            {
                LogFailure("GetState", ex);

                return new RobloxAudioState
                {
                    IsProcessRunning = true,
                    ErrorMessage = ex.Message
                };
            }
        }

        /// <summary>
        /// Applies volume (0..1) and mute to every current Roblox audio
        /// session. Returns how many sessions were updated; 0 with a null
        /// error simply means Roblox has no session right now.
        /// </summary>
        public static int TrySetVolume(float volume, bool muted, out string? error)
        {
            error = null;
            volume = Single.IsFinite(volume) ? Math.Clamp(volume, 0f, 1f) : 1f;

            var processIds = GetRobloxProcessIds();

            if (processIds.Count == 0)
                return 0;

            try
            {
                using var sessions = EnumerateRobloxSessions(processIds);
                int applied = 0;
                var eventContext = Guid.Empty;

                foreach (var session in sessions)
                {
                    try
                    {
                        session.SimpleVolume.SetMasterVolume(volume, ref eventContext);
                        session.SimpleVolume.SetMute(muted, ref eventContext);
                        applied++;
                    }
                    catch (Exception ex)
                    {
                        // one session dying (Roblox closing) must not stop
                        // the others from being updated
                        LogFailure("TrySetVolume(session)", ex);
                        error ??= ex.Message;
                    }
                }

                return applied;
            }
            catch (Exception ex)
            {
                LogFailure("TrySetVolume", ex);
                error = ex.Message;
                return 0;
            }
        }

        /// <summary>Applies a desired state when it is enabled.</summary>
        public static int ApplyDesired(RobloxAudioDesiredState desired, out string? error)
        {
            error = null;

            if (!desired.Enabled)
                return 0;

            return TrySetVolume(desired.Volume, desired.Muted, out error);
        }

        /// <summary>
        /// Starts a background watcher that reapplies the desired volume
        /// whenever a new Roblox audio session appears (Roblox launched,
        /// device switched) or the desired value itself changes. It does
        /// not fight the user: a session that was already seen is left
        /// alone, so changing Roblox in the Windows volume mixer sticks
        /// until the next launch or desired-value change.
        ///
        /// Intended to be started once by the coordinator (e.g. at app
        /// startup) with a provider that reads the current settings, so
        /// the volume is applied even while the Media page is closed.
        /// Dispose the returned handle to stop it.
        /// </summary>
        public static IDisposable StartDesiredVolumeWatcher(
            Func<RobloxAudioDesiredState> desiredProvider,
            TimeSpan? interval = null)
        {
            // clamp: a zero/negative interval either throws from
            // Timer or turns the watcher into a busy COM poll loop
            TimeSpan clamped = interval is TimeSpan requested
                ? TimeSpan.FromMilliseconds(Math.Clamp(requested.TotalMilliseconds, 500, 60000))
                : TimeSpan.FromSeconds(2);

            return new DesiredVolumeWatcher(desiredProvider, clamped);
        }

        private sealed class DesiredVolumeWatcher : IDisposable
        {
            private readonly Func<RobloxAudioDesiredState> _desiredProvider;
            private readonly Timer _timer;
            private readonly HashSet<string> _seenSessions = new();
            private RobloxAudioDesiredState? _lastDesired;
            private int _tickInProgress;
            private volatile bool _disposed;

            public DesiredVolumeWatcher(Func<RobloxAudioDesiredState> desiredProvider, TimeSpan interval)
            {
                _desiredProvider = desiredProvider;
                _timer = new Timer(Tick, null, TimeSpan.Zero, interval);
            }

            private void Tick(object? state)
            {
                if (_disposed || Interlocked.Exchange(ref _tickInProgress, 1) != 0)
                    return;

                try
                {
                    RobloxAudioDesiredState desired;

                    try
                    {
                        desired = _desiredProvider();
                    }
                    catch (Exception ex)
                    {
                        LogFailure("DesiredVolumeWatcher(provider)", ex);
                        return;
                    }

                    if (!desired.Enabled)
                    {
                        // forget what was seen so re-enabling reapplies
                        // to the sessions that exist at that point
                        _seenSessions.Clear();
                        _lastDesired = null;
                        return;
                    }

                    var current = GetState();

                    if (!current.HasSession)
                    {
                        _seenSessions.Clear();
                        return;
                    }

                    bool desiredChanged = _lastDesired is not { } last
                        || last.Volume != desired.Volume
                        || last.Muted != desired.Muted;

                    bool hasNewSession = current.SessionInstanceIds.Any(id => !_seenSessions.Contains(id));

                    if (desiredChanged || hasNewSession)
                        ApplyDesired(desired, out _);

                    _seenSessions.Clear();
                    foreach (string id in current.SessionInstanceIds)
                        _seenSessions.Add(id);

                    _lastDesired = desired;
                }
                catch (Exception ex)
                {
                    // a watcher tick must never take the process down
                    LogFailure("DesiredVolumeWatcher", ex);
                }
                finally
                {
                    Interlocked.Exchange(ref _tickInProgress, 0);
                }
            }

            public void Dispose()
            {
                _disposed = true;
                _timer.Dispose();
            }
        }

        private static HashSet<uint> GetRobloxProcessIds()
        {
            var ids = new HashSet<uint>();

            try
            {
                foreach (var process in Process.GetProcessesByName(RobloxProcessName))
                {
                    using (process)
                    {
                        try
                        {
                            ids.Add((uint)process.Id);
                        }
                        catch
                        {
                            // process exited while enumerating
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogFailure("GetRobloxProcessIds", ex);
            }

            return ids;
        }

        private sealed class SessionHandle : IDisposable
        {
            public string InstanceId { get; }
            public float Volume { get; }
            public bool Muted { get; }
            public ISimpleAudioVolume SimpleVolume { get; }

            private readonly List<object> _comObjects;

            public SessionHandle(string instanceId, float volume, bool muted,
                ISimpleAudioVolume simpleVolume, List<object> comObjects)
            {
                InstanceId = instanceId;
                Volume = volume;
                Muted = muted;
                SimpleVolume = simpleVolume;
                _comObjects = comObjects;
            }

            public void Dispose()
            {
                foreach (object comObject in _comObjects)
                    ReleaseComObject(comObject);

                _comObjects.Clear();
            }
        }

        private sealed class SessionList : List<SessionHandle>, IDisposable
        {
            public void Dispose()
            {
                foreach (var session in this)
                    session.Dispose();

                Clear();
            }
        }

        /// <summary>
        /// Enumerates the default render device's sessions and keeps the
        /// ones owned by <paramref name="processIds"/>. Throws on COM
        /// failure; callers convert that into an error state. Every COM
        /// object created here is released before returning except the
        /// ones handed to the returned session handles.
        /// </summary>
        private static SessionList EnumerateRobloxSessions(HashSet<uint> processIds)
        {
            var result = new SessionList();

            object? enumeratorObject = null;
            IMMDevice? device = null;
            object? managerObject = null;
            IAudioSessionEnumerator? sessionEnumerator = null;

            try
            {
                var enumeratorType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator)
                    ?? throw new InvalidOperationException("MMDeviceEnumerator class is unavailable.");

                enumeratorObject = Activator.CreateInstance(enumeratorType)
                    ?? throw new InvalidOperationException("Could not create MMDeviceEnumerator.");

                var enumerator = (IMMDeviceEnumerator)enumeratorObject;

                enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device);

                var managerId = IID_IAudioSessionManager2;
                device.Activate(ref managerId, CLSCTX_ALL, IntPtr.Zero, out managerObject);
                var manager = (IAudioSessionManager2)managerObject;

                manager.GetSessionEnumerator(out sessionEnumerator);
                sessionEnumerator.GetCount(out int count);

                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl? control = null;

                    try
                    {
                        sessionEnumerator.GetSession(i, out control);

                        if (control is not IAudioSessionControl2 control2)
                            continue;

                        control2.GetProcessId(out uint processId);

                        if (processId == 0 || !processIds.Contains(processId))
                            continue;

                        if (control is not ISimpleAudioVolume simpleVolume)
                            continue;

                        simpleVolume.GetMasterVolume(out float volume);
                        simpleVolume.GetMute(out bool muted);

                        string instanceId;

                        try
                        {
                            control2.GetSessionInstanceIdentifier(out instanceId);
                        }
                        catch
                        {
                            // fall back to the pid: still detects a fresh
                            // Roblox launch, just not a same-pid restart
                            instanceId = $"pid:{processId}";
                        }

                        // the handle owns the RCW from here on
                        result.Add(new SessionHandle(
                            instanceId, volume, muted, simpleVolume,
                            new List<object> { control }));
                        control = null;
                    }
                    catch (Exception ex)
                    {
                        // a single broken/expired session is skipped; the
                        // rest of the enumeration still counts
                        LogFailure("EnumerateRobloxSessions(session)", ex);
                    }
                    finally
                    {
                        if (control is not null)
                            ReleaseComObject(control);
                    }
                }

                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
            finally
            {
                if (sessionEnumerator is not null)
                    ReleaseComObject(sessionEnumerator);

                if (managerObject is not null)
                    ReleaseComObject(managerObject);

                if (device is not null)
                    ReleaseComObject(device);

                if (enumeratorObject is not null)
                    ReleaseComObject(enumeratorObject);
            }
        }

        private static void ReleaseComObject(object comObject)
        {
            try
            {
                if (Marshal.IsComObject(comObject))
                    Marshal.FinalReleaseComObject(comObject);
            }
            catch
            {
                // releasing must never throw into callers
            }
        }

        private static void LogFailure(string operation, Exception ex)
        {
            try
            {
                App.Logger.WriteLine($"RobloxAudioService::{operation}", "Core Audio operation failed");
                App.Logger.WriteException($"RobloxAudioService::{operation}", ex);
            }
            catch
            {
                // logging is best-effort in a service that must not throw
            }
        }

        #region Core Audio COM interop

        private const uint CLSCTX_ALL = 0x17;

        private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

        private enum EDataFlow
        {
            eRender = 0,
            eCapture = 1,
            eAll = 2
        }

        private enum ERole
        {
            eConsole = 0,
            eMultimedia = 1,
            eCommunications = 2
        }

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            void EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IntPtr devices);
            void GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice device);
            void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
            void RegisterEndpointNotificationCallback(IntPtr client);
            void UnregisterEndpointNotificationCallback(IntPtr client);
        }

        [ComImport]
        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            void Activate(ref Guid iid, uint clsCtx, IntPtr activationParams,
                [MarshalAs(UnmanagedType.IUnknown)] out object instance);
            void OpenPropertyStore(uint access, out IntPtr properties);
            void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            void GetState(out uint state);
        }

        [ComImport]
        [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            // IAudioSessionManager
            void GetAudioSessionControl(ref Guid sessionGuid, uint streamFlags, out IntPtr sessionControl);
            void GetSimpleAudioVolume(ref Guid sessionGuid, uint streamFlags, out IntPtr simpleVolume);

            // IAudioSessionManager2
            void GetSessionEnumerator(out IAudioSessionEnumerator sessionEnumerator);
            void RegisterSessionNotification(IntPtr notification);
            void UnregisterSessionNotification(IntPtr notification);
            void RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr notification);
            void UnregisterDuckNotification(IntPtr notification);
        }

        [ComImport]
        [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            void GetCount(out int count);
            void GetSession(int index, out IAudioSessionControl session);
        }

        [ComImport]
        [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl
        {
            void GetState(out int state);
            void GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);
            void SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string displayName, ref Guid eventContext);
            void GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);
            void SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string iconPath, ref Guid eventContext);
            void GetGroupingParam(out Guid groupingParam);
            void SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);
            void RegisterAudioSessionNotification(IntPtr notification);
            void UnregisterAudioSessionNotification(IntPtr notification);
        }

        // IAudioSessionControl2 derives from IAudioSessionControl in COM;
        // the full vtable (base methods first, in order) is repeated here
        // because .NET COM interop does not inherit interface vtables.
        [ComImport]
        [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            // IAudioSessionControl
            void GetState(out int state);
            void GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);
            void SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string displayName, ref Guid eventContext);
            void GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);
            void SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string iconPath, ref Guid eventContext);
            void GetGroupingParam(out Guid groupingParam);
            void SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);
            void RegisterAudioSessionNotification(IntPtr notification);
            void UnregisterAudioSessionNotification(IntPtr notification);

            // IAudioSessionControl2
            void GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string identifier);
            void GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string identifier);
            void GetProcessId(out uint processId);
            void IsSystemSoundsSession();
            void SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
        }

        [ComImport]
        [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            void SetMasterVolume(float level, ref Guid eventContext);
            void GetMasterVolume(out float level);
            void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
            void GetMute(out bool mute);
        }

        #endregion
    }
}
