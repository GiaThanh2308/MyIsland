using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MyIsland.Modules.Stats;

/// <summary>Source used by <see cref="FpsSampler"/> for the latest reading.</summary>
public enum FpsSource { None, Etw, Dwm }

/// <summary>One immutable FPS sample posted from the thread pool.</summary>
public readonly record struct FpsSample(int? Fps, bool Available, FpsSource Source);

/// <summary>
/// Real-time FPS sampler for Game mode. Zero overhead when stopped (never runs outside Game mode or when the FPS segment is hidden).
/// Uses a dual-tier, anti-cheat-safe native approach (no DLL injection, no PROCESS_VM_READ):
/// 1. Primary (exact per-process Present FPS): real-time ETW trace on Microsoft-Windows-DXGI (Present/MPO) and Microsoft-Windows-D3D9
///    when permitted (elevated or member of Performance Log Users). Filters to the foreground process ID in O(1) with Interlocked.Increment.
/// 2. Automatic fallback (standard non-admin users): DWM compositor frame count via DwmGetCompositionTimingInfo (1 cheap call per second).
/// </summary>
internal sealed unsafe partial class FpsSampler : IDisposable
{
    const string SessionName = "MyIslandFpsTrace";
    const ulong InvalidTraceHandle = ulong.MaxValue;
    const uint WnodeFlagTracedGuid = 0x00020000;
    const uint EventTraceRealTimeMode = 0x00000100;
    const uint EventTraceControlStop = 1;
    const uint ProcessTraceModeRealTime = 0x00000100;
    const uint ProcessTraceModeEventRecord = 0x10000000;
    const uint EventControlCodeEnableProvider = 1;
    const byte TraceLevelInformation = 4;
    const uint ErrorAccessDenied = 5;
    const uint ErrorAlreadyExists = 183;

    // Verified x64 offsets & sizes for Windows 10/11 SDK headers.
    const int PropsStructSize = 120;      // sizeof(EVENT_TRACE_PROPERTIES)
    const int LoggerNameBufChars = 64;    // UTF-16 chars reserved immediately after EVENT_TRACE_PROPERTIES
    const int PropsTotalSize = PropsStructSize + LoggerNameBufChars * 2;
    const int LogfileStructSize = 448;    // sizeof(EVENT_TRACE_LOGFILEW) on x64
    const int LogfileLoggerNameOffset = 8;
    const int LogfileProcessTraceModeOffset = 28;
    const int LogfileEventRecordCallbackOffset = 424;
    const int EventRecordProcessIdOffset = 12;
    const int EventRecordProviderIdOffset = 24;
    const int EventRecordIdOffset = 40;
    const int EventRecordOpcodeOffset = 45;

    static readonly Guid DxgiProvider = new("ca11c036-0102-4a2d-a6ad-f03cfed5d3c9");
    static readonly Guid D3d9Provider = new("783aca0a-790e-4d7f-8451-aa850511c6b9");
    const ulong DxgiEventsKeyword = 0x2; // "Events" keyword from wevtutil gp Microsoft-Windows-DXGI
    const ushort DxgiPresentEventId = 42;
    const ushort DxgiMpoPresentEventId = 55;
    const ushort D3d9PresentEventId = 1;
    const byte OpcodeStart = 1;

    static readonly uint SelfPid = (uint)Environment.ProcessId;
    static volatile uint _targetPid;
    static int _etwFrameCount;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct UnsignedRatio { public uint Numerator; public uint Denominator; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct DwmTimingInfo
    {
        public uint cbSize;
        public UnsignedRatio rateRefresh;
        public ulong qpcRefreshPeriod;
        public UnsignedRatio rateCompose;
        public ulong qpcVBlank;
        public ulong cRefresh;
        public uint cDXRefresh;
        public ulong qpcCompose;
        public ulong cFrame;
        public uint cDXPresent;
        public ulong cRefreshFrame;
        public ulong cFrameSubmitted;
        public uint cDXPresentSubmitted;
        public ulong cFrameConfirmed;
        public uint cDXPresentConfirmed;
        public ulong cRefreshConfirmed;
        public uint cDXRefreshConfirmed;
        public ulong cFramesLate;
        public uint cFramesOutstanding;
        public ulong cFrameDisplayed;
        public ulong qpcFrameDisplayed;
        public ulong cRefreshFrameDisplayed;
        public ulong cFrameComplete;
        public ulong qpcFrameComplete;
        public ulong cFramePending;
        public ulong qpcFramePending;
        public ulong cFramesDisplayed;
        public ulong cFramesComplete;
        public ulong cFramesPending;
        public ulong cFramesAvailable;
        public ulong cFramesDropped;
        public ulong cFramesMissed;
        public ulong cRefreshNextDisplayed;
        public ulong cRefreshNextPresented;
        public ulong cRefreshesDisplayed;
        public ulong cRefreshesPresented;
        public ulong cRefreshStarted;
        public ulong cPixelsReceived;
        public ulong cPixelsDrawn;
        public ulong cBuffersEmpty;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct EnableTraceParameters
    {
        public uint Version;
        public uint EnableProperty;
        public uint ControlFlags;
        public Guid SourceId;
        public nint EnableFilterDesc;
        public uint FilterDescCount;
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetCompositionTimingInfo(nint hwnd, ref DwmTimingInfo timingInfo);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint StartTraceW(out ulong sessionHandle, string instanceName, byte* properties);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ControlTraceW(ulong sessionHandle, string? instanceName, byte* properties, uint controlCode);

    [LibraryImport("advapi32.dll")]
    private static partial uint EnableTraceEx2(ulong traceHandle, ref Guid providerId, uint controlCode, byte level,
        ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, EnableTraceParameters* enableParameters);

    [LibraryImport("advapi32.dll")]
    private static partial ulong OpenTraceW(byte* logfile);

    [LibraryImport("advapi32.dll")]
    private static partial uint ProcessTrace(ulong* handleArray, uint handleCount, nint startTime, nint endTime);

    [LibraryImport("advapi32.dll")]
    private static partial uint CloseTrace(ulong traceHandle);

    readonly object _gate = new();
    bool _running, _etwDenied, _etwActive, _etwSawFrameForPid, _dwmPrimed;
    int _etwEmptyTicks;
    ulong _sessionHandle, _traceHandle = InvalidTraceHandle;
    Thread? _etwThread;
    ulong _lastDwmFrame;
    long _lastStamp;
    uint _lastPid;

    public bool IsRunning => _running;

    /// <summary>Starts sampling (attempts ETW first when permitted; always keeps DWM baseline ready as fallback).</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_running) return;
            _running = true;
            ResetCounters();
            PrimeDwm();
            UpdateTargetPid();
            if (!_etwDenied) TryStartEtw();
        }
    }

    /// <summary>Stops ETW trace thread immediately and clears baselines so re-entry produces no bogus spike.</summary>
    public void Stop()
    {
        Thread? thread;
        ulong session, trace;
        lock (_gate)
        {
            if (!_running) return;
            _running = false;
            _etwActive = false;
            thread = _etwThread; _etwThread = null;
            session = _sessionHandle; _sessionHandle = 0;
            trace = _traceHandle; _traceHandle = InvalidTraceHandle;
            ResetCounters();
        }

        if (session != 0 || trace != InvalidTraceHandle)
            StopEtwNative(session, trace, thread);
    }

    /// <summary>Computes FPS over the elapsed interval since the previous call (thread pool).</summary>
    public FpsSample Sample()
    {
        lock (_gate)
        {
            if (!_running) return new FpsSample(null, true, FpsSource.None);

            var now = Stopwatch.GetTimestamp();
            var dt = _lastStamp > 0 ? (now - _lastStamp) / (double)Stopwatch.Frequency : 0;
            _lastStamp = now;

            var pidChanged = UpdateTargetPid();
            var etwFrames = Interlocked.Exchange(ref _etwFrameCount, 0);
            var dwmFps = ReadDwmFps(dt);

            if (pidChanged)
            {
                _etwSawFrameForPid = false;
                _etwEmptyTicks = 0;
            }

            if (_etwActive && dt >= 0.1)
            {
                if (etwFrames > 0)
                {
                    _etwSawFrameForPid = true;
                    _etwEmptyTicks = 0;
                    return new FpsSample(ClampFps(etwFrames / dt), true, FpsSource.Etw);
                }

                // Wait up to 2 ticks for a non-DXGI/non-D3D9 app before displaying DWM rate as fallback.
                if (_etwSawFrameForPid)
                    return new FpsSample(0, true, FpsSource.Etw);
                if (++_etwEmptyTicks < 2)
                    return new FpsSample(dwmFps, dwmFps is not null, dwmFps is not null ? FpsSource.Dwm : FpsSource.Etw);
            }

            if (dwmFps is { } d)
                return new FpsSample(d, true, FpsSource.Dwm);

            return new FpsSample(null, _dwmPrimed || _etwActive, FpsSource.None);
        }
    }

    /// <summary>Maps an FPS value to the semantic brush resource key.</summary>
    public static string BrushKeyFor(int? fps) => fps switch
    {
        null => "TextTertiaryBrush",
        >= 55 => "SuccessBrush",
        >= 30 => "WarningBrush",
        _ => "DangerBrush",
    };

    /// <summary>Pure helper for formatting the numeric part of the FPS readout.</summary>
    public static string FormatValue(int? fps, bool available) =>
        fps is { } v ? v.ToString() : (available ? "--" : "n/a");

    void ResetCounters()
    {
        Interlocked.Exchange(ref _etwFrameCount, 0);
        _dwmPrimed = false;
        _lastDwmFrame = 0;
        _lastStamp = 0;
        _lastPid = 0;
        _targetPid = 0;
        _etwSawFrameForPid = false;
        _etwEmptyTicks = 0;
    }

    bool UpdateTargetPid()
    {
        var fg = GetForegroundWindow();
        if (fg == 0) return false;
        GetWindowThreadProcessId(fg, out var pid);
        if (pid == 0 || pid == SelfPid || pid == _lastPid) return false;
        _lastPid = pid;
        _targetPid = pid;
        Interlocked.Exchange(ref _etwFrameCount, 0);
        return true;
    }

    void PrimeDwm()
    {
        var ti = new DwmTimingInfo { cbSize = (uint)Marshal.SizeOf<DwmTimingInfo>() };
        if (DwmGetCompositionTimingInfo(0, ref ti) == 0)
        {
            _lastDwmFrame = ti.cFrame;
            _lastStamp = Stopwatch.GetTimestamp();
            _dwmPrimed = true;
        }
    }

    int? ReadDwmFps(double dt)
    {
        var ti = new DwmTimingInfo { cbSize = (uint)Marshal.SizeOf<DwmTimingInfo>() };
        if (DwmGetCompositionTimingInfo(0, ref ti) != 0)
        {
            _dwmPrimed = false;
            return null;
        }

        if (!_dwmPrimed || dt < 0.1 || ti.cFrame < _lastDwmFrame)
        {
            _lastDwmFrame = ti.cFrame;
            _dwmPrimed = true;
            return null;
        }

        var delta = ti.cFrame - _lastDwmFrame;
        _lastDwmFrame = ti.cFrame;
        return ClampFps(delta / dt);
    }

    static int ClampFps(double value) => (int)Math.Clamp(Math.Round(value), 0, 999);

    void TryStartEtw()
    {
        try
        {
            var props = stackalloc byte[PropsTotalSize];
            InitProperties(props);

            var status = StartTraceW(out var session, SessionName, props);
            if (status == ErrorAlreadyExists)
            {
                // Clean up a stale session from a previous crash and retry once.
                var stopBuf = stackalloc byte[PropsTotalSize];
                InitProperties(stopBuf);
                ControlTraceW(0, SessionName, stopBuf, EventTraceControlStop);
                InitProperties(props);
                status = StartTraceW(out session, SessionName, props);
            }

            if (status == ErrorAccessDenied)
            {
                _etwDenied = true;
                return;
            }
            if (status != 0) return;

            var dxgi = DxgiProvider;
            var d3d9 = D3d9Provider;
            var s1 = EnableTraceEx2(session, ref dxgi, EventControlCodeEnableProvider, TraceLevelInformation, DxgiEventsKeyword, 0, 0, null);
            var s2 = EnableTraceEx2(session, ref d3d9, EventControlCodeEnableProvider, TraceLevelInformation, ulong.MaxValue, 0, 0, null);
            if (s1 != 0 && s2 != 0)
            {
                StopEtwNative(session, InvalidTraceHandle, null);
                return;
            }

            var logfile = stackalloc byte[LogfileStructSize];
            new Span<byte>(logfile, LogfileStructSize).Clear();
            fixed (char* namePtr = SessionName)
            {
                *(nint*)(logfile + LogfileLoggerNameOffset) = (nint)namePtr;
                *(uint*)(logfile + LogfileProcessTraceModeOffset) = ProcessTraceModeRealTime | ProcessTraceModeEventRecord;
                delegate* unmanaged[Stdcall]<byte*, void> cb = &OnEventRecord;
                *(nint*)(logfile + LogfileEventRecordCallbackOffset) = (nint)cb;

                var trace = OpenTraceW(logfile);
                if (trace == InvalidTraceHandle)
                {
                    StopEtwNative(session, InvalidTraceHandle, null);
                    return;
                }

                _sessionHandle = session;
                _traceHandle = trace;
                _etwActive = true;
                _etwThread = new Thread(() =>
                {
                    var h = trace;
                    try { ProcessTrace(&h, 1, 0, 0); }
                    catch { /* trace closed */ }
                })
                {
                    IsBackground = true,
                    Name = "MyIsland.FpsEtw",
                    Priority = ThreadPriority.BelowNormal,
                };
                _etwThread.Start();
            }
        }
        catch
        {
            _etwDenied = true;
            _etwActive = false;
        }
    }

    static void InitProperties(byte* props)
    {
        new Span<byte>(props, PropsTotalSize).Clear();
        *(uint*)(props + 0) = PropsTotalSize;          // Wnode.BufferSize
        *(uint*)(props + 40) = 1;                      // Wnode.ClientContext = QPC
        *(uint*)(props + 44) = WnodeFlagTracedGuid;    // Wnode.Flags
        *(uint*)(props + 48) = 64;                     // BufferSize (KB)
        *(uint*)(props + 52) = 2;                      // MinimumBuffers
        *(uint*)(props + 56) = 16;                     // MaximumBuffers
        *(uint*)(props + 64) = EventTraceRealTimeMode; // LogFileMode
        *(uint*)(props + 68) = 1;                      // FlushTimer (1s)
        *(uint*)(props + 116) = PropsStructSize;       // LoggerNameOffset
    }

    static void StopEtwNative(ulong session, ulong trace, Thread? thread)
    {
        try
        {
            if (session != 0)
            {
                var props = stackalloc byte[PropsTotalSize];
                InitProperties(props);
                ControlTraceW(session, SessionName, props, EventTraceControlStop);
            }
        }
        catch { }
        try { if (trace != InvalidTraceHandle) CloseTrace(trace); } catch { }
        try { thread?.Join(500); } catch { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static void OnEventRecord(byte* record)
    {
        var pid = *(uint*)(record + EventRecordProcessIdOffset);
        var target = _targetPid;
        if (target == 0 || pid != target) return;

        var opcode = *(record + EventRecordOpcodeOffset);
        if (opcode != OpcodeStart) return;

        var id = *(ushort*)(record + EventRecordIdOffset);
        var provider = *(Guid*)(record + EventRecordProviderIdOffset);
        if ((provider == DxgiProvider && (id == DxgiPresentEventId || id == DxgiMpoPresentEventId)) ||
            (provider == D3d9Provider && id == D3d9PresentEventId))
        {
            Interlocked.Increment(ref _etwFrameCount);
        }
    }

    public void Dispose() => Stop();
}
