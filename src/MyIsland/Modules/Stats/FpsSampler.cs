using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MyIsland.Core;

namespace MyIsland.Modules.Stats;

public enum FpsSource { None, EtwGame, EtwVideo, DdaVideo }
public readonly record struct FpsSample(int? Fps, bool Available, FpsSource Source);

/// <summary>Samples foreground presentation events. Compositor ticks cannot identify application frames.</summary>
internal sealed partial class FpsSampler : IDisposable
{
    readonly string _sessionName = $"MyIslandFpsTrace-{Environment.ProcessId}";
    const ulong InvalidTrace = ulong.MaxValue;
    const uint RealTime = 0x100, EventRecord = 0x10000000, StopTrace = 1;
    const int PropertiesSize = 248, LogfileSize = 448;
    static readonly Guid Dxgi = new("ca11c036-0102-4a2d-a6ad-f03cfed5d3c9");
    static readonly Guid D3d9 = new("783aca0a-790e-4d7f-8451-aa850511c6b9");
    static readonly Guid DxgKrnl = new("802ec45a-1e99-4b83-9920-87c98277ba9d");
    static FpsSampler? _consumer;
    readonly object _gate = new(), _events = new();
    volatile bool _running, _active;
    volatile uint _renderPid;
    volatile bool _trackVideo;
    int _presentCount, _kernelCount;
    readonly Dictionary<nint, int> _chains = new();
    readonly Dictionary<nint, int> _priorChains = new();
    int _mpoCount;
    FpsTarget _target;
    nint _foreground;
    uint _foregroundPid;
    long _lastStamp;
    int _previousCount;
    double _previousSeconds;
    int _emptyGameTicks;
    FpsTargetMode _lastMode;
    volatile bool _playing;
    int _generation, _checking;
    string _browserName = "";
    ulong _session, _trace = InvalidTrace;
    uint? _startTraceStatus;
    bool _diagnosticTargetChanged;
    FpsTargetMode? _loggedMode;
    FpsSource? _loggedSource;
    string _loggedChains = "";
    long _lastChainLog, _lastDiagnosticLog;
    Thread? _thread;
    VideoDesktopSampler? _desktop;

    public bool IsRunning => _running;

    public void Start()
    {
        lock (_gate)
        {
            if (_running) return;
            _running = true;
            _lastStamp = Stopwatch.GetTimestamp();
            _previousCount = 0;
            _previousSeconds = 0;
            _emptyGameTicks = 0;
            _lastMode = FpsTargetMode.Idle;
            _target = default;
            _renderPid = 0;
            _startTraceStatus = null;
            _loggedMode = null;
            _loggedSource = null;
            _loggedChains = "";
            _lastChainLog = _lastDiagnosticLog = 0;
            ClearEvents();
            _foreground = 0;
            _foregroundPid = 0;
            UpdateTarget();
            TryStartEtw();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_running) return;
            _running = false;
            _active = false;
            Interlocked.Increment(ref _generation);
            _renderPid = 0;
            _desktop?.Dispose();
            _desktop = null;
            if (_session != 0 || _trace != InvalidTrace) StopNative(_session, _trace, _thread);
            _session = 0; _trace = InvalidTrace; _thread = null;
            if (ReferenceEquals(_consumer, this)) _consumer = null;
            ClearEvents();
        }
    }

    public FpsSample Sample()
    {
        lock (_gate)
        {
            if (!_running) return new(null, true, FpsSource.None);
            var now = Stopwatch.GetTimestamp();
            var seconds = (now - _lastStamp) / (double)Stopwatch.Frequency;
            _lastStamp = now;
            UpdateTarget();
            int present, kernel, mpo, chain;
            KeyValuePair<nint, int>[] chains;
            lock (_events)
            {
                present = _presentCount; kernel = _kernelCount; mpo = _mpoCount;
                chain = SelectVideoChain(_chains, _priorChains);
                chains = _trackVideo && _chains.Count > 0 ? _chains.ToArray() : [];
                _priorChains.Clear();
                foreach (var pair in _chains) _priorChains.Add(pair.Key, pair.Value);
                _presentCount = _kernelCount = _mpoCount = 0;
                _chains.Clear();
            }
            var mode = FpsTargetResolver.Classify(_target.Mode, _target.Browser, _playing, mpo > 0, present > 0 || kernel > 0);
            if (_target.Mode == FpsTargetMode.Game && mode == FpsTargetMode.Idle && _lastMode == FpsTargetMode.Game
                && ++_emptyGameTicks == 1)
                mode = FpsTargetMode.Game;
            else if (mode != FpsTargetMode.Idle) _emptyGameTicks = 0;
            _lastMode = mode;
            if (mode != FpsTargetMode.Video && _desktop is not null)
            {
                _desktop.Dispose(); _desktop = null;
            }
            if (mode == FpsTargetMode.Idle)
            {
                _previousCount = 0; _previousSeconds = 0;
                return FinishSample(mode, new(null, true, FpsSource.None), chains);
            }

            int frames;
            FpsSource source;
            if (mode == FpsTargetMode.Video)
            {
                // MPO is the most specific event. Without it, keep swap chains separate.
                frames = mpo > 0 ? mpo : chain;
                source = FpsSource.EtwVideo;
                if (frames == 0 && present == 0 && kernel == 0)
                {
                    _desktop ??= new VideoDesktopSampler(_target.Window);
                    frames = _desktop.TakeFrames();
                    source = FpsSource.DdaVideo;
                }
                else if (_desktop is not null)
                {
                    _desktop.Dispose(); _desktop = null;
                    _previousCount = 0; _previousSeconds = 0;
                }
            }
            else
            {
                // DXGI and D3D9 presentations take precedence over kernel events.
                frames = present > 0 ? present : kernel;
                source = FpsSource.EtwGame;
            }
            // Two intervals absorb a delayed ETW flush without reporting a one-frame compositor rate.
            var totalSeconds = seconds + _previousSeconds;
            var totalFrames = frames + _previousCount;
            _previousCount = frames;
            _previousSeconds = seconds;
            if (seconds < 0.1 || totalFrames == 0)
                return FinishSample(mode, new(null, _active || source == FpsSource.DdaVideo, FpsSource.None), chains);
            return FinishSample(mode, new((int)Math.Clamp(Math.Round(totalFrames / totalSeconds), 0, 999), true, source), chains);
        }
    }

    void LogDiagnostics(FpsTargetMode mode, FpsSource source, KeyValuePair<nint, int>[] chains)
    {
        // Log transitions immediately. Limit changes to the set of video chains so busy UI surfaces cannot flood the log.
        var ordered = mode == FpsTargetMode.Video ? chains.OrderBy(p => (long)p.Key).ToArray() : [];
        var signature = string.Join(",", ordered.Select(p => $"0x{p.Key:X}"));
        var now = Stopwatch.GetTimestamp();
        var transition = _diagnosticTargetChanged || _loggedMode != mode
            || (_loggedSource != source && (_lastDiagnosticLog == 0
                || Stopwatch.GetElapsedTime(_lastDiagnosticLog, now) >= TimeSpan.FromSeconds(5)));
        var chainsChanged = mode == FpsTargetMode.Video && signature != _loggedChains
            && (_lastChainLog == 0 || Stopwatch.GetElapsedTime(_lastChainLog, now) >= TimeSpan.FromSeconds(5));
        if (!transition && !chainsChanged) return;

        var counts = mode == FpsTargetMode.Video
            ? string.Join(", ", ordered.Select(p => $"0x{p.Key:X}={p.Value}")) : "";
        Log.Info($"FPS targetPid={_renderPid} mode={mode} source={source} StartTraceW={_startTraceStatus?.ToString() ?? "not available"} swapChains=[{counts}]");
        _diagnosticTargetChanged = false;
        _loggedMode = mode;
        _loggedSource = source;
        _loggedChains = signature;
        _lastDiagnosticLog = now;
        if (mode != FpsTargetMode.Video) _lastChainLog = 0;
        else if (ordered.Length > 0) _lastChainLog = now;
    }

    FpsSample FinishSample(FpsTargetMode mode, FpsSample sample, KeyValuePair<nint, int>[] chains)
    {
        LogDiagnostics(mode, sample.Source, chains);
        return sample;
    }

    void UpdateTarget()
    {
        var (window, pid) = FpsTargetResolver.Foreground();
        if (window == _foreground && pid == _foregroundPid)
        {
            if (_target.Browser && Interlocked.CompareExchange(ref _checking, 1, 0) == 0)
                CheckBrowser(_generation, _browserName);
            return;
        }
        _foreground = window; _foregroundPid = pid;
        _diagnosticTargetChanged = true;
        _lastChainLog = 0;
        var generation = Interlocked.Increment(ref _generation);
        _playing = false;
        _target = FpsTargetResolver.Resolve(window, pid);
        _renderPid = _target.RenderPid;
        _trackVideo = _target.Browser || _target.Mode == FpsTargetMode.Video;
        _browserName = _target.Browser ? FpsTargetResolver.NameFor(pid) : "";
        _previousCount = 0; _previousSeconds = 0;
        _emptyGameTicks = 0; _lastMode = FpsTargetMode.Idle;
        ClearEvents();
        if (_desktop is not null) { _desktop.Dispose(); _desktop = null; }
        if (_target.Browser && Interlocked.CompareExchange(ref _checking, 1, 0) == 0)
            CheckBrowser(generation, _browserName);
    }

    async void CheckBrowser(int generation, string name)
    {
        try
        {
            var playing = await FpsTargetResolver.BrowserPlaying(name).ConfigureAwait(false);
            if (generation == Volatile.Read(ref _generation)) _playing = playing;
        }
        finally { Interlocked.Exchange(ref _checking, 0); }
    }

    void ClearEvents()
    {
        lock (_events) { _presentCount = _kernelCount = _mpoCount = 0; _chains.Clear(); _priorChains.Clear(); }
    }

    // A stable, slower chain is a video candidate when no MPO event identifies it.
    // Reject transient UI chains and avoid adding together independent surfaces.
    internal static int SelectVideoChain(IReadOnlyDictionary<nint, int> current, IReadOnlyDictionary<nint, int> prior)
    {
        var best = 0;
        foreach (var (id, count) in current)
        {
            if (count < 10 || count > 120 || !prior.TryGetValue(id, out var last) || last < 10) continue;
            if (Math.Abs(count - last) > Math.Max(count, last) * 0.25) continue;
            if (best == 0 || count < best) best = count;
        }
        return best;
    }

    public static string BrushKeyFor(int? fps) => fps switch
    {
        null => "TextTertiaryBrush", >= 55 => "SuccessBrush", >= 30 => "WarningBrush", _ => "DangerBrush"
    };

    public static string FormatValue(int? fps, bool available) => fps is { } v ? v.ToString() : available ? "--" : "n/a";
    public void Dispose() => Stop();

    unsafe void TryStartEtw()
    {
        ulong session = 0;
        try
        {
            byte* props = stackalloc byte[PropertiesSize];
            InitProperties(props);
            var status = StartTraceW(out session, _sessionName, props);
            _startTraceStatus = status;
            Log.Info($"FPS StartTraceW status={status}");
            if (status != 0) { Log.Warn($"FPS StartTraceW failed: {status}"); return; }
            var dxgi = Dxgi; var d3d9 = D3d9; var kernel = DxgKrnl;
            var a = EnableTraceEx2(session, ref dxgi, 1, 4, ulong.MaxValue, 0, 0, 0);
            var b = EnableTraceEx2(session, ref d3d9, 1, 4, ulong.MaxValue, 0, 0, 0);
            var c = EnableTraceEx2(session, ref kernel, 1, 4, 0x40, 0, 0, 0);
            if (a != 0) Log.Warn($"FPS DXGI EnableTraceEx2 failed: {a}");
            if (b != 0) Log.Warn($"FPS D3D9 EnableTraceEx2 failed: {b}");
            if (c != 0) Log.Warn($"FPS DxgKrnl EnableTraceEx2 failed: {c}");
            if (a != 0 && b != 0 && c != 0) { StopNative(session, InvalidTrace, null); return; }
            byte* logfile = stackalloc byte[LogfileSize];
            new Span<byte>(logfile, LogfileSize).Clear();
            fixed (char* name = _sessionName)
            {
                *(nint*)(logfile + 8) = (nint)name;
                *(uint*)(logfile + 28) = RealTime | EventRecord;
                delegate* unmanaged[Stdcall]<byte*, void> callback = &OnEventRecord;
                *(nint*)(logfile + 424) = (nint)callback;
                var trace = OpenTraceW(logfile);
                if (trace == InvalidTrace)
                {
                    Log.Warn($"FPS OpenTraceW failed: {Marshal.GetLastWin32Error()}");
                    StopNative(session, InvalidTrace, null); return;
                }
                _session = session; _trace = trace;
                _consumer = this; _active = true;
                _thread = new Thread(() =>
                {
                    try
                    {
                        var h = trace;
                        var result = ProcessTrace(&h, 1, 0, 0);
                        if (_active && result != 0) Log.Warn($"FPS ProcessTrace failed: {result}");
                    }
                    catch (Exception ex) { Log.Warn("FPS trace consumer stopped", ex); }
                    finally { _active = false; }
                }) { IsBackground = true, Name = "MyIsland.FpsEtw", Priority = ThreadPriority.BelowNormal };
                _thread.Start();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("FPS ETW startup failed", ex);
            if (session != 0) StopNative(session, _trace, _thread);
            _session = 0; _trace = InvalidTrace; _active = false;
        }
    }

    unsafe void InitProperties(byte* p)
    {
        new Span<byte>(p, PropertiesSize).Clear();
        *(uint*)(p + 0) = PropertiesSize;
        *(uint*)(p + 40) = 1;
        *(uint*)(p + 44) = 0x20000;
        *(uint*)(p + 48) = 64;
        *(uint*)(p + 52) = 2;
        *(uint*)(p + 56) = 16;
        *(uint*)(p + 64) = RealTime;
        *(uint*)(p + 68) = 1;
        *(uint*)(p + 116) = 120;
    }

    unsafe void StopNative(ulong session, ulong trace, Thread? thread)
    {
        try
        {
            if (session != 0)
            {
                byte* props = stackalloc byte[PropertiesSize];
                InitProperties(props);
                ControlTraceW(session, _sessionName, props, StopTrace);
            }
        }
        catch (Exception ex) { Log.Warn("FPS trace stop failed", ex); }
        try { if (trace != InvalidTrace) CloseTrace(trace); } catch (Exception) { }
        try { thread?.Join(500); } catch (Exception) { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static unsafe void OnEventRecord(byte* record)
    {
        var self = _consumer;
        if (self is null || !self._active || *(uint*)(record + 12) != self._renderPid || self._renderPid == 0) return;
        var id = *(ushort*)(record + 40);
        var opcode = *(record + 45);
        var provider = *(Guid*)(record + 24);
        var dxgi = provider == Dxgi && opcode == 1 && (id == 42 || id == 55);
        var d3d = provider == D3d9 && opcode == 1 && id == 1;
        var kernel = provider == DxgKrnl && opcode == 0 && id == 184;
        if (!dxgi && !d3d && !kernel) return;
        lock (self._events)
        {
            if (dxgi || d3d) self._presentCount++;
            else self._kernelCount++;
            if (!self._trackVideo || !dxgi) return;
            if (id == 55) self._mpoCount++;
            if (*(ushort*)(record + 86) < 8) return;
            var data = *(byte**)(record + 96);
            if (data == null) return;
            var chain = *(nint*)data;
            if (chain != 0 && (self._chains.Count < 32 || self._chains.ContainsKey(chain)))
                self._chains[chain] = self._chains.GetValueOrDefault(chain) + 1;
        }
    }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)] private static unsafe partial uint StartTraceW(out ulong handle, string name, byte* properties);
    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)] private static unsafe partial uint ControlTraceW(ulong handle, string name, byte* properties, uint code);
    [LibraryImport("advapi32.dll")] private static partial uint EnableTraceEx2(ulong handle, ref Guid provider, uint code, byte level, ulong any, ulong all, uint timeout, nint parameters);
    [LibraryImport("advapi32.dll", SetLastError = true)] private static unsafe partial ulong OpenTraceW(byte* logfile);
    [LibraryImport("advapi32.dll")] private static unsafe partial uint ProcessTrace(ulong* handles, uint count, nint start, nint end);
    [LibraryImport("advapi32.dll")] private static partial uint CloseTrace(ulong handle);
}
