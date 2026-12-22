using System.Diagnostics;
using System.Runtime.InteropServices;
using MyIsland.Core;

namespace MyIsland.Modules.Media;

/// <summary>
/// Per-application audio session volume controller via Windows Core Audio (WASAPI <see cref="ISimpleAudioVolume"/>).
/// Controls only the target media app's audio session(s) without affecting the system master endpoint volume.
/// </summary>
internal sealed partial class MediaVolumeCom : IDisposable
{
    const int FlowRender = 0;
    const int RoleMultimedia = 1;
    const int ClsCtxAll = 23;
    const int StateActive = 1;
    const int StateExpired = 2;
    const uint ProcessQueryLimitedInformation = 0x1000;

    static readonly string[] ChromiumBrowsers = ["Chrome", "Edge", "Brave", "Cốc Cốc", "Opera"];
    static Guid _self = Guid.NewGuid();

    readonly object _gate = new();
    readonly int _ownPid = Environment.ProcessId;
    readonly List<TrackedSession> _sessions = [];
    readonly DeviceCallback _deviceCb;
    readonly SessionNotification _sessionCb;

    IMMDeviceEnumerator? _enum;
    IAudioSessionManager2? _mgr;
    string _targetAumid = "";
    string _targetApp = "";
    int _dirty;
    int _running;
    bool _disposed;

    float? _pendingLevel;
    bool? _pendingMute;

    /// <summary>Raised on a worker thread when availability, level (0..1), or mute changes.</summary>
    public event Action<bool, float, bool>? Changed;

    public MediaVolumeCom()
    {
        _deviceCb = new DeviceCallback(this);
        _sessionCb = new SessionNotification(this);
    }

    /// <summary>Sets the SMTC session target to track and refreshes matching audio sessions.</summary>
    public void SetTarget(string? aumid, string? appName)
    {
        lock (_gate)
        {
            var nextAumid = aumid ?? "";
            var nextApp = appName ?? "";
            if (string.Equals(_targetAumid, nextAumid, StringComparison.Ordinal) &&
                string.Equals(_targetApp, nextApp, StringComparison.Ordinal))
                return;
            _targetAumid = nextAumid;
            _targetApp = nextApp;
            _pendingLevel = null;
            _pendingMute = null;
        }
        ScheduleRefresh();
    }

    public void Refresh() => ScheduleRefresh();

    public void SetLevel(float level)
    {
        lock (_gate)
        {
            _pendingLevel = Math.Clamp(level, 0f, 1f);
        }
        ScheduleWrite();
    }

    public void SetMute(bool mute)
    {
        lock (_gate)
        {
            _pendingMute = mute;
        }
        ScheduleWrite();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ClearSessionsLocked();
            ReleaseManagerLocked();
            if (_enum is not null)
            {
                try { _enum.UnregisterEndpointNotificationCallback(_deviceCb); } catch { }
                _enum = null;
            }
        }
    }

    void ScheduleRefresh()
    {
        if (Volatile.Read(ref _disposed)) return;
        Interlocked.Or(ref _dirty, 1);
        PumpStart();
    }

    void ScheduleWrite()
    {
        if (Volatile.Read(ref _disposed)) return;
        Interlocked.Or(ref _dirty, 2);
        PumpStart();
    }

    void PumpStart()
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) == 0)
            _ = Task.Run(Pump);
    }

    async Task Pump()
    {
        while (!Volatile.Read(ref _disposed))
        {
            try
            {
                await Task.Delay(25).ConfigureAwait(false);
                var flags = Interlocked.Exchange(ref _dirty, 0);
                if ((flags & 1) != 0) ReconcileSessions();
                if ((flags & 2) != 0) FlushPendingWrites();
            }
            catch (Exception ex)
            {
                Log.Warn("App volume refresh failed", ex);
            }
            Volatile.Write(ref _running, 0);
            if (Volatile.Read(ref _dirty) == 0 || Interlocked.CompareExchange(ref _running, 1, 0) != 0)
                return;
        }
    }

    void EnsureManagerLocked()
    {
        if (_disposed) return;
        if (_enum is null)
        {
            _enum = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            try { _enum.RegisterEndpointNotificationCallback(_deviceCb); } catch { }
        }
        if (_mgr is not null) return;
        if (_enum.GetDefaultAudioEndpoint(FlowRender, RoleMultimedia, out var dev) != 0 || dev is null)
            return;
        var iid = typeof(IAudioSessionManager2).GUID;
        if (dev.Activate(ref iid, ClsCtxAll, 0, out var obj) != 0 || obj is not IAudioSessionManager2 mgr)
            return;
        try { mgr.RegisterSessionNotification(_sessionCb); } catch { }
        _mgr = mgr;
    }

    void ReleaseManagerLocked()
    {
        if (_mgr is null) return;
        try { _mgr.UnregisterSessionNotification(_sessionCb); } catch { }
        _mgr = null;
    }

    void ClearSessionsLocked()
    {
        foreach (var s in _sessions) s.Dispose();
        _sessions.Clear();
    }

    void ResetDevice()
    {
        lock (_gate)
        {
            ClearSessionsLocked();
            ReleaseManagerLocked();
        }
        ScheduleRefresh();
    }

    void ReconcileSessions()
    {
        string targetAumid, targetApp;
        IAudioSessionManager2? mgr;
        lock (_gate)
        {
            if (_disposed) return;
            targetAumid = _targetAumid;
            targetApp = _targetApp;
            EnsureManagerLocked();
            mgr = _mgr;
        }

        if (mgr is null || (targetAumid.Length == 0 && targetApp.Length == 0))
        {
            lock (_gate) ClearSessionsLocked();
            Changed?.Invoke(false, 0f, false);
            return;
        }

        var candidates = new List<(int Score, int State, IAudioSessionControl Ctrl, ISimpleAudioVolume Vol)>();
        try
        {
            if (mgr.GetSessionEnumerator(out var enumerator) != 0 || enumerator is null)
            {
                lock (_gate) ClearSessionsLocked();
                Changed?.Invoke(false, 0f, false);
                return;
            }
            enumerator.GetCount(out var count);
            for (var i = 0; i < count; i++)
            {
                if (enumerator.GetSession(i, out var ctrl) != 0 || ctrl is null) continue;
                try
                {
                    if (ctrl.GetState(out var state) != 0 || state == StateExpired) continue;
                    if (ctrl is not IAudioSessionControl2 ctrl2) continue;
                    if (ctrl2.IsSystemSoundsSession() == 0) continue;
                    ctrl2.GetProcessId(out var pid);
                    if (pid == 0 || pid == (uint)_ownPid) continue;

                    string? sessionId = null;
                    try { ctrl2.GetSessionIdentifier(out sessionId); } catch { }

                    var (procName, procAumid) = ReadProcessIdentity(pid);
                    var score = MatchScore(targetAumid, targetApp, procAumid, procName, sessionId);
                    if (score <= 0) continue;
                    if (ctrl is not ISimpleAudioVolume vol) continue;
                    candidates.Add((score, state, ctrl, vol));
                }
                catch
                {
                    // Skip transient or protected audio sessions.
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("Enumerating audio sessions failed", ex);
            ResetDevice();
            return;
        }

        if (candidates.Count == 0)
        {
            lock (_gate) ClearSessionsLocked();
            Changed?.Invoke(false, 0f, false);
            return;
        }

        var maxScore = candidates.Max(c => c.Score);
        var best = candidates.Where(c => c.Score == maxScore)
            .OrderByDescending(c => c.State == StateActive ? 1 : 0)
            .ToList();

        float level = 1f;
        bool muted = false;
        var hasValue = false;

        lock (_gate)
        {
            if (_disposed) return;
            ClearSessionsLocked();
            foreach (var item in best)
            {
                var tracked = new TrackedSession(this, item.Ctrl, item.Vol);
                _sessions.Add(tracked);
                if (!hasValue && tracked.TryRead(out var lv, out var mt))
                {
                    level = lv;
                    muted = mt;
                    hasValue = true;
                }
            }
        }

        Changed?.Invoke(hasValue, level, muted);
    }

    void OnTrackedVolumeChanged(TrackedSession sender, float newVolume, bool newMute)
    {
        bool isPrimary;
        lock (_gate)
        {
            if (_disposed) return;
            isPrimary = _sessions.Count > 0 && ReferenceEquals(_sessions[0], sender);
        }
        if (isPrimary) Changed?.Invoke(true, newVolume, newMute);
    }

    void FlushPendingWrites()
    {
        float? level;
        bool? mute;
        List<TrackedSession> snapshot;
        lock (_gate)
        {
            if (_disposed) return;
            level = _pendingLevel;
            mute = _pendingMute;
            _pendingLevel = null;
            _pendingMute = null;
            snapshot = [.. _sessions];
        }
        if (snapshot.Count == 0) return;

        foreach (var s in snapshot)
        {
            if (level is { } lv) s.TrySetLevel(lv);
            if (mute is { } mt) s.TrySetMute(mt);
        }
    }

    /// <summary>
    /// Scores how well an audio session matches the selected SMTC session.
    /// Returns 0 when unrelated; higher values win when multiple sessions exist.
    /// </summary>
    internal static int MatchScore(string targetAumid, string targetAppName, string? sessionAumid, string? sessionProcessName, string? sessionIdentifier)
    {
        if (string.IsNullOrWhiteSpace(targetAumid) && string.IsNullOrWhiteSpace(targetAppName))
            return 0;

        if (!string.IsNullOrWhiteSpace(sessionAumid) && !string.IsNullOrWhiteSpace(targetAumid))
        {
            if (string.Equals(sessionAumid, targetAumid, StringComparison.OrdinalIgnoreCase))
                return 100;

            var targetPkg = PackageFamilyOf(targetAumid);
            var sessionPkg = PackageFamilyOf(sessionAumid);
            if (targetPkg.Length > 0 && string.Equals(targetPkg, sessionPkg, StringComparison.OrdinalIgnoreCase))
                return 90;
        }

        if (!string.IsNullOrWhiteSpace(sessionIdentifier) && targetAumid.Length >= 4 &&
            sessionIdentifier.Contains(targetAumid, StringComparison.OrdinalIgnoreCase))
            return 88;

        var procNormalized = !string.IsNullOrWhiteSpace(sessionProcessName)
            ? MediaProvider.NormalizeAppName(sessionProcessName)
            : "";

        if (procNormalized.Length > 0)
        {
            if (ExtractPwaHostBrowser(targetAumid) is { } pwaHost &&
                string.Equals(procNormalized, pwaHost, StringComparison.OrdinalIgnoreCase))
                return 85;

            var targetNorm = !string.IsNullOrWhiteSpace(targetAumid) ? MediaProvider.NormalizeAppName(targetAumid) : "";
            if (targetNorm.Length > 0 && string.Equals(procNormalized, targetNorm, StringComparison.OrdinalIgnoreCase))
                return 80;

            if (!string.IsNullOrWhiteSpace(targetAppName) &&
                string.Equals(procNormalized, targetAppName, StringComparison.OrdinalIgnoreCase))
                return 75;

            if ((targetAumid.Contains("_crx_", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(targetAppName, "YouTube Music", StringComparison.OrdinalIgnoreCase)) &&
                ChromiumBrowsers.Contains(procNormalized, StringComparer.OrdinalIgnoreCase))
                return 60;
        }

        return 0;
    }

    static string PackageFamilyOf(string aumid)
    {
        var bang = aumid.IndexOf('!');
        return bang > 0 ? aumid[..bang] : "";
    }

    static string? ExtractPwaHostBrowser(string aumid)
    {
        var idx = aumid.IndexOf("._crx_", StringComparison.OrdinalIgnoreCase);
        if (idx <= 0) return null;
        return MediaProvider.NormalizeAppName(aumid[..idx]);
    }

    static unsafe (string? ProcessName, string? Aumid) ReadProcessIdentity(uint pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == 0)
        {
            try
            {
                using var p = Process.GetProcessById((int)pid);
                return (p.ProcessName, null);
            }
            catch { return (null, null); }
        }

        try
        {
            string? procName = null;
            var pathBuf = stackalloc char[512];
            uint pathLen = 512;
            if (QueryFullProcessImageName(handle, 0, pathBuf, ref pathLen) && pathLen > 0)
            {
                var full = new string(pathBuf, 0, (int)pathLen);
                procName = Path.GetFileNameWithoutExtension(full);
            }

            string? aumid = null;
            uint aumidLen = 256;
            var aumidBuf = stackalloc char[256];
            if (GetApplicationUserModelId(handle, ref aumidLen, aumidBuf) == 0 && aumidLen > 1)
                aumid = new string(aumidBuf, 0, (int)aumidLen - 1);

            return (procName, aumid);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    sealed class TrackedSession : IAudioSessionEvents, IDisposable
    {
        readonly MediaVolumeCom _owner;
        readonly IAudioSessionControl _ctrl;
        readonly ISimpleAudioVolume _vol;
        bool _disposed;

        public TrackedSession(MediaVolumeCom owner, IAudioSessionControl ctrl, ISimpleAudioVolume vol)
        {
            _owner = owner;
            _ctrl = ctrl;
            _vol = vol;
            try { _ctrl.RegisterAudioSessionNotification(this); } catch { }
        }

        public bool TryRead(out float level, out bool muted)
        {
            level = 1f;
            muted = false;
            try
            {
                return _vol.GetMasterVolume(out level) == 0 && _vol.GetMute(out muted) == 0;
            }
            catch { return false; }
        }

        public void TrySetLevel(float level)
        {
            try { _vol.SetMasterVolume(Math.Clamp(level, 0f, 1f), ref _self); }
            catch (Exception ex) { Log.Warn("Set app volume failed", ex); }
        }

        public void TrySetMute(bool mute)
        {
            try { _vol.SetMute(mute, ref _self); }
            catch (Exception ex) { Log.Warn("Set app mute failed", ex); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _ctrl.UnregisterAudioSessionNotification(this); } catch { }
        }

        int IAudioSessionEvents.OnDisplayNameChanged(string newDisplayName, ref Guid eventContext) => 0;
        int IAudioSessionEvents.OnIconPathChanged(string newIconPath, ref Guid eventContext) => 0;
        int IAudioSessionEvents.OnChannelVolumeChanged(uint channelCount, nint newChannelVolumeArray, uint changedChannel, ref Guid eventContext) => 0;
        int IAudioSessionEvents.OnGroupingParamChanged(ref Guid newGroupingParam, ref Guid eventContext) => 0;

        int IAudioSessionEvents.OnSimpleVolumeChanged(float newVolume, bool newMute, ref Guid eventContext)
        {
            if (eventContext != _self)
                _owner.OnTrackedVolumeChanged(this, newVolume, newMute);
            return 0;
        }

        int IAudioSessionEvents.OnStateChanged(int newState)
        {
            _owner.ScheduleRefresh();
            return 0;
        }

        int IAudioSessionEvents.OnSessionDisconnected(int disconnectReason)
        {
            _owner.ScheduleRefresh();
            return 0;
        }
    }

    sealed class SessionNotification(MediaVolumeCom owner) : IAudioSessionNotification
    {
        public int OnSessionCreated(IAudioSessionControl newSession)
        {
            owner.ScheduleRefresh();
            return 0;
        }
    }

    sealed class DeviceCallback(MediaVolumeCom owner) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState) => 0;
        public int OnDeviceAdded(string pwstrDeviceId) => 0;
        public int OnDeviceRemoved(string pwstrDeviceId) => 0;
        public int OnPropertyValueChanged(string pwstrDeviceId, PROPERTYKEY key) => 0;

        public int OnDefaultDeviceChanged(int flow, int role, string pwstrDefaultDeviceId)
        {
            if (flow == FlowRender && role == RoleMultimedia)
                owner.ResetDevice();
            return 0;
        }
    }

    // ---------- P/Invoke & COM interop ----------

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(nint hProcess, uint dwFlags, char* lpExeName, ref uint lpdwSize);

    [LibraryImport("kernel32.dll")]
    private static unsafe partial int GetApplicationUserModelId(nint hProcess, ref uint applicationUserModelIdLength, char* applicationUserModelId);

    [StructLayout(LayoutKind.Sequential)]
    struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out nint devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice? device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
    }

    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string pwstrDefaultDeviceId);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PROPERTYKEY key);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, nint activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? iface);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(nint audioSessionGuid, uint streamFlags, out IAudioSessionControl? sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(nint audioSessionGuid, uint streamFlags, out ISimpleAudioVolume? audioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator? sessionEnum);
        [PreserveSig] int RegisterSessionNotification(IAudioSessionNotification sessionNotification);
        [PreserveSig] int UnregisterSessionNotification(IAudioSessionNotification sessionNotification);
        [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, nint duckNotification);
        [PreserveSig] int UnregisterDuckNotification(nint duckNotification);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int sessionCount);
        [PreserveSig] int GetSession(int sessionIndex, out IAudioSessionControl? session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string retVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string retVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid retVal);
        [PreserveSig] int SetGroupingParam(ref Guid @override, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IAudioSessionEvents newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IAudioSessionEvents newNotifications);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string retVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string retVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
        [PreserveSig] int GetGroupingParam(out Guid retVal);
        [PreserveSig] int SetGroupingParam(ref Guid @override, ref Guid eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IAudioSessionEvents newNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IAudioSessionEvents newNotifications);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);
        [PreserveSig] int GetProcessId(out uint retVal);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("24918ACC-64B3-37C1-8CA9-74A66E9957A8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEvents
    {
        [PreserveSig] int OnDisplayNameChanged([MarshalAs(UnmanagedType.LPWStr)] string newDisplayName, ref Guid eventContext);
        [PreserveSig] int OnIconPathChanged([MarshalAs(UnmanagedType.LPWStr)] string newIconPath, ref Guid eventContext);
        [PreserveSig] int OnSimpleVolumeChanged(float newVolume, [MarshalAs(UnmanagedType.Bool)] bool newMute, ref Guid eventContext);
        [PreserveSig] int OnChannelVolumeChanged(uint channelCount, nint newChannelVolumeArray, uint changedChannel, ref Guid eventContext);
        [PreserveSig] int OnGroupingParamChanged(ref Guid newGroupingParam, ref Guid eventContext);
        [PreserveSig] int OnStateChanged(int state);
        [PreserveSig] int OnSessionDisconnected(int disconnectReason);
    }

    [ComImport, Guid("641DD20B-4D41-49CC-AB1B-17129A4B6D0B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionNotification
    {
        [PreserveSig] int OnSessionCreated(IAudioSessionControl newSession);
    }
}
