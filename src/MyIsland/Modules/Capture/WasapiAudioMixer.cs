using System.Runtime.InteropServices;
using MyIsland.Core;

namespace MyIsland.Modules.Capture;

/// <summary>
/// Pure Windows WASAPI audio capture &amp; real-time mixer:
/// supports independent System Audio (WASAPI Loopback) and Microphone (WASAPI Capture), resamples to 48 kHz stereo float32,
/// and mixes active streams cleanly into 16-bit PCM frames for AAC encoding.
/// </summary>
internal sealed unsafe partial class WasapiAudioMixer : IDisposable
{
    public const int TargetSampleRate = 48000;
    public const int TargetChannels = 2;

    const uint CLSCTX_ALL = 23;
    const uint COINIT_MULTITHREADED = 0;
    const int EDataFlow_Render = 0;
    const int EDataFlow_Capture = 1;
    const int ERole_Console = 0;
    const int ERole_Communications = 2;
    const uint AUDCLNT_SHAREMODE_SHARED = 0;
    const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    const ushort WAVE_FORMAT_PCM = 1;
    const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");
    static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00aa00389b71");

    [StructLayout(LayoutKind.Sequential)]
    struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WAVEFORMATEXTENSIBLE
    {
        public WAVEFORMATEX Format;
        public ushort Samples;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(ref Guid rclsid, nint pUnkOuter, uint dwClsContext, ref Guid riid, out nint ppv);

    [LibraryImport("ole32.dll")]
    private static partial void CoTaskMemFree(nint pv);

    sealed class CaptureEndpoint : IDisposable
    {
        readonly bool _loopback;
        readonly Func<bool> _isPaused;
        readonly float[] _ring = new float[TargetSampleRate * TargetChannels * 2]; // 2 seconds stereo ring buffer
        readonly object _lock = new();
        int _writePos, _readPos, _count;
        Thread? _thread;
        volatile bool _stop;

        public CaptureEndpoint(bool loopback, Func<bool> isPaused)
        {
            _loopback = loopback;
            _isPaused = isPaused;
        }

        public bool Active { get; private set; }

        public bool Start()
        {
            using var ready = new ManualResetEventSlim(false);
            bool ok = false;
            _thread = new Thread(() =>
            {
                int hrCom = CoInitializeEx(0, COINIT_MULTITHREADED);
                bool comOwned = hrCom is 0 or 1;
                try
                {
                    ok = RunLoop(ready);
                }
                catch (Exception ex)
                {
                    Log.Warn($"WASAPI {( _loopback ? "loopback" : "mic" )} error", ex);
                    if (!ready.IsSet) ready.Set();
                }
                finally
                {
                    if (comOwned) CoUninitialize();
                }
            })
            {
                IsBackground = true,
                Name = _loopback ? "MyIsland.Capture.Loopback" : "MyIsland.Capture.Mic",
            };
            _thread.Start();
            ready.Wait(1500);
            Active = ok;
            return ok;
        }

        bool RunLoop(ManualResetEventSlim ready)
        {
            var clsid = CLSID_MMDeviceEnumerator;
            var iidEnum = IID_IMMDeviceEnumerator;
            if (CoCreateInstance(ref clsid, 0, CLSCTX_ALL, ref iidEnum, out nint enumerator) != 0 || enumerator == 0)
            {
                ready.Set();
                return false;
            }

            nint device = 0, client = 0, capture = 0, mixFmtPtr = 0;
            try
            {
                int flow = _loopback ? EDataFlow_Render : EDataFlow_Capture;
                int role = _loopback ? ERole_Console : ERole_Communications;
                if (CallGetDefaultEndpoint(enumerator, flow, role, out device) != 0 || device == 0)
                {
                    if (!_loopback) CallGetDefaultEndpoint(enumerator, flow, ERole_Console, out device);
                }
                if (device == 0) { ready.Set(); return false; }

                var iidClient = IID_IAudioClient;
                if (CallActivate(device, ref iidClient, CLSCTX_ALL, 0, out client) != 0 || client == 0)
                {
                    ready.Set();
                    return false;
                }

                if (CallGetMixFormat(client, out mixFmtPtr) != 0 || mixFmtPtr == 0)
                {
                    ready.Set();
                    return false;
                }

                var fmt = Marshal.PtrToStructure<WAVEFORMATEX>(mixFmtPtr);
                bool isFloat = fmt.wFormatTag == WAVE_FORMAT_IEEE_FLOAT;
                if (fmt.wFormatTag == WAVE_FORMAT_EXTENSIBLE && fmt.cbSize >= 22)
                {
                    var ext = Marshal.PtrToStructure<WAVEFORMATEXTENSIBLE>(mixFmtPtr);
                    isFloat = ext.SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
                }

                long hnsBuffer = 1_000_000; // 100 ms
                uint flags = _loopback ? AUDCLNT_STREAMFLAGS_LOOPBACK : 0;
                if (CallInitialize(client, AUDCLNT_SHAREMODE_SHARED, flags, hnsBuffer, 0, mixFmtPtr, 0) != 0)
                {
                    ready.Set();
                    return false;
                }

                var iidCap = IID_IAudioCaptureClient;
                if (CallGetService(client, ref iidCap, out capture) != 0 || capture == 0)
                {
                    ready.Set();
                    return false;
                }

                if (CallStart(client) != 0)
                {
                    ready.Set();
                    return false;
                }

                ready.Set();

                int srcRate = (int)Math.Max(8000, fmt.nSamplesPerSec);
                int srcCh = Math.Max(1, (int)fmt.nChannels);
                int srcBits = Math.Max(8, (int)fmt.wBitsPerSample);
                int blockAlign = Math.Max(1, (int)fmt.nBlockAlign);

                while (!_stop)
                {
                    Thread.Sleep(8);
                    while (!_stop && CallGetNextPacketSize(capture, out uint packetFrames) == 0 && packetFrames > 0)
                    {
                        if (CallGetBuffer(capture, out nint data, out uint numFrames, out uint bufFlags, out _, out _) != 0)
                            break;
                        try
                        {
                            if (!_isPaused() && numFrames > 0)
                            {
                                bool silent = (bufFlags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || data == 0;
                                PushResampled(data, (int)numFrames, silent, srcRate, srcCh, srcBits, blockAlign, isFloat);
                            }
                        }
                        finally
                        {
                            CallReleaseBuffer(capture, numFrames);
                        }
                    }
                }

                CallStop(client);
                return true;
            }
            finally
            {
                if (mixFmtPtr != 0) CoTaskMemFree(mixFmtPtr);
                ComRelease(capture);
                ComRelease(client);
                ComRelease(device);
                ComRelease(enumerator);
            }
        }

        void PushResampled(nint dataPtr, int srcFrames, bool silent, int srcRate, int srcCh, int srcBits, int blockAlign, bool isFloat)
        {
            double ratio = (double)TargetSampleRate / srcRate;
            int outFrames = Math.Max(1, (int)Math.Round(srcFrames * ratio));
            var stereo = new float[outFrames * TargetChannels];

            if (!silent)
            {
                byte* raw = (byte*)dataPtr;
                for (int i = 0; i < outFrames; i++)
                {
                    double srcIdx = i / ratio;
                    int f0 = Math.Clamp((int)srcIdx, 0, srcFrames - 1);
                    int f1 = Math.Clamp(f0 + 1, 0, srcFrames - 1);
                    float frac = (float)(srcIdx - f0);

                    ReadStereoSample(raw + f0 * blockAlign, srcCh, srcBits, isFloat, out float l0, out float r0);
                    ReadStereoSample(raw + f1 * blockAlign, srcCh, srcBits, isFloat, out float l1, out float r1);
                    stereo[i * 2] = l0 + (l1 - l0) * frac;
                    stereo[i * 2 + 1] = r0 + (r1 - r0) * frac;
                }
            }

            lock (_lock)
            {
                for (int i = 0; i < stereo.Length; i++)
                {
                    if (_count == _ring.Length)
                    {
                        _readPos = (_readPos + 1) % _ring.Length;
                        _count--;
                    }
                    _ring[_writePos] = stereo[i];
                    _writePos = (_writePos + 1) % _ring.Length;
                    _count++;
                }
            }
        }

        public int ReadAvailableStereoFloats(float[] dst, int maxSamples)
        {
            lock (_lock)
            {
                int avail = Math.Min(maxSamples, _count);
                for (int i = 0; i < avail; i++)
                {
                    dst[i] = _ring[_readPos];
                    _readPos = (_readPos + 1) % _ring.Length;
                }
                _count -= avail;
                return avail;
            }
        }

        public void Dispose()
        {
            _stop = true;
            _thread?.Join(800);
        }
    }

    static void ReadStereoSample(byte* frame, int channels, int bits, bool isFloat, out float left, out float right)
    {
        left = ReadChannel(frame, 0, bits, isFloat);
        right = channels > 1 ? ReadChannel(frame, 1, bits, isFloat) : left;
    }

    static float ReadChannel(byte* frame, int ch, int bits, bool isFloat)
    {
        byte* p = frame + ch * (bits / 8);
        if (isFloat && bits == 32) return Math.Clamp(*(float*)p, -1f, 1f);
        if (bits == 16) return *(short*)p / 32768f;
        if (bits == 32) return *(int*)p / 2147483648f;
        if (bits == 24)
        {
            int val = p[0] | (p[1] << 8) | ((sbyte)p[2] << 16);
            return val / 8388608f;
        }
        return 0f;
    }

    /// <summary>Pure mixing helper (unit-tested): sums loopback &amp; mic float channels into 16-bit interleaved PCM with soft-clipping.</summary>
    public static byte[] MixToPcm16(ReadOnlySpan<float> loopback, ReadOnlySpan<float> mic, int sampleCount)
    {
        var pcm = new byte[sampleCount * 2];
        for (int i = 0; i < sampleCount; i++)
        {
            float a = i < loopback.Length ? loopback[i] : 0f;
            float b = i < mic.Length ? mic[i] : 0f;
            float mixed = Math.Clamp(a + b, -1f, 1f);
            short s = (short)Math.Round(mixed * 32767f);
            pcm[i * 2] = (byte)(s & 0xFF);
            pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return pcm;
    }

    readonly CaptureEndpoint? _loopback;
    readonly CaptureEndpoint? _mic;
    readonly float[] _bufA = new float[TargetSampleRate * TargetChannels / 10];
    readonly float[] _bufB = new float[TargetSampleRate * TargetChannels / 10];

    public WasapiAudioMixer(bool captureSystemAudio, bool captureMic, Func<bool> isPaused)
    {
        if (captureSystemAudio)
        {
            var ep = new CaptureEndpoint(loopback: true, isPaused);
            if (ep.Start()) _loopback = ep;
            else ep.Dispose();
        }
        if (captureMic)
        {
            var ep = new CaptureEndpoint(loopback: false, isPaused);
            if (ep.Start()) _mic = ep;
            else ep.Dispose();
        }
    }

    public bool HasAnySource => _loopback is not null || _mic is not null;

    /// <summary>Reads exactly <paramref name="frames"/> stereo 16-bit PCM frames (48 kHz), padding silence if loopback is idle.</summary>
    public byte[] ReadMixedPcm16(int frames)
    {
        int samples = frames * TargetChannels;
        int gotA = 0, gotB = 0;
        if (_loopback is not null)
        {
            gotA = _loopback.ReadAvailableStereoFloats(_bufA, Math.Min(samples, _bufA.Length));
        }
        if (_mic is not null)
        {
            gotB = _mic.ReadAvailableStereoFloats(_bufB, Math.Min(samples, _bufB.Length));
        }
        return MixToPcm16(_bufA.AsSpan(0, gotA), _bufB.AsSpan(0, gotB), samples);
    }

    public void Dispose()
    {
        _loopback?.Dispose();
        _mic?.Dispose();
    }

    // ---------- WASAPI COM vtable calls ----------

    static void ComRelease(nint unk)
    {
        if (unk == 0) return;
        ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)unk)[2])(unk);
    }

    static int CallGetDefaultEndpoint(nint enumerator, int flow, int role, out nint device)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)(*(nint**)enumerator)[4];
        fixed (nint* p = &device) return fn(enumerator, flow, role, p);
    }

    static int CallActivate(nint device, ref Guid iid, uint clsCtx, nint activationParams, out nint iface)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)(*(nint**)device)[3];
        fixed (Guid* pIid = &iid)
        fixed (nint* pOut = &iface)
            return fn(device, pIid, clsCtx, activationParams, pOut);
    }

    static int CallGetMixFormat(nint client, out nint waveFormat)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)client)[8];
        fixed (nint* p = &waveFormat) return fn(client, p);
    }

    static int CallInitialize(nint client, uint shareMode, uint flags, long hnsBufDur, long hnsPeriod, nint fmt, nint sessionGuid)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, uint, long, long, nint, nint, int>)(*(nint**)client)[3];
        return fn(client, shareMode, flags, hnsBufDur, hnsPeriod, fmt, sessionGuid);
    }

    static int CallStart(nint client) => ((delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)client)[10])(client);
    static int CallStop(nint client) => ((delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)client)[11])(client);

    static int CallGetService(nint client, ref Guid iid, out nint service)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)client)[14];
        fixed (Guid* pIid = &iid)
        fixed (nint* pOut = &service)
            return fn(client, pIid, pOut);
    }

    static int CallGetNextPacketSize(nint capture, out uint frames)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint*, int>)(*(nint**)capture)[5];
        fixed (uint* p = &frames) return fn(capture, p);
    }

    static int CallGetBuffer(nint capture, out nint data, out uint numFrames, out uint flags, out ulong devPos, out ulong qpcPos)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, ulong*, ulong*, int>)(*(nint**)capture)[3];
        fixed (nint* pData = &data)
        fixed (uint* pFrames = &numFrames, pFlags = &flags)
        fixed (ulong* pDev = &devPos, pQpc = &qpcPos)
            return fn(capture, pData, pFrames, pFlags, pDev, pQpc);
    }

    static int CallReleaseBuffer(nint capture, uint numFrames) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, int>)(*(nint**)capture)[4])(capture, numFrames);
}
