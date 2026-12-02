using System.Diagnostics;
using System.Runtime.InteropServices;
using MyIsland.Core;

namespace MyIsland.Modules.Capture;

internal sealed record RecordingFinishResult(
    bool Success,
    string FilePath,
    string ThumbnailPath,
    int Width,
    int Height,
    long DurationMs,
    long FileSizeBytes,
    string? ErrorMessage = null);

/// <summary>
/// Pure Windows Media Foundation (IMFSinkWriter) H.264 + AAC .mp4 recorder running on background threads.
/// Zero external FFmpeg dependency. Uses DXGI Desktop Duplication with GDI fallback and WASAPI audio mixing.
/// </summary>
internal sealed unsafe partial class MfMp4Recorder : IDisposable
{
    const uint MF_VERSION = 0x00020070;
    const uint MFSTARTUP_NOSOCKET = 1;
    const uint COINIT_MULTITHREADED = 0;

    static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fe1bdf5c7788");
    static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");

    static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    static readonly Guid MF_MT_AAC_PAYLOAD_TYPE = new("bfbabe79-7434-4d1c-94f0-72a3b9e17188");
    static readonly Guid MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION = new("7632f0e6-95ff-43af-b22b-5f7e3c3c9436");

    static readonly Guid MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("a634a91c-822b-41b9-a494-4de4643612b0");
    static readonly Guid MF_SINK_WRITER_DISABLE_THROTTLING = new("08b845d8-2b74-4afe-9d53-be16d2d5ae4f");

    static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00AA00389B71");
    static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71");
    static readonly Guid MFAudioFormat_AAC = new("00001610-0000-0010-8000-00AA00389B71");
    static readonly Guid MFAudioFormat_PCM = new("00000001-0000-0010-8000-00AA00389B71");

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("mfplat.dll")]
    private static partial int MFStartup(uint version, uint dwFlags);

    [LibraryImport("mfplat.dll")]
    private static partial int MFShutdown();

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateAttributes(out nint ppMFAttributes, uint cInitialSize);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateMediaType(out nint ppMFType);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateMemoryBuffer(uint cbMaxLength, out nint ppBuffer);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateSample(out nint ppIMFSample);

    [LibraryImport("mfreadwrite.dll", EntryPoint = "MFCreateSinkWriterFromURL", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MFCreateSinkWriterFromURL(string pwszOutputURL, nint pByteStream, nint pAttributes, out nint ppSinkWriter);

    readonly RecordingStateMachine _sm;
    readonly PixelRect _region;
    readonly int _fps;
    readonly int _bitrate;
    readonly bool _recordCursor;
    readonly bool _sysAudio;
    readonly bool _micAudio;
    readonly string _finalPath;
    readonly string _tempPath;
    readonly CaptureLibrary _library;
    readonly object _writerLock = new();

    Thread? _videoThread;
    Thread? _audioThread;
    volatile bool _stopRequested;
    volatile string? _fatalError;
    string _thumbPath = "";

    public MfMp4Recorder(
        RecordingStateMachine sm,
        PixelRect region,
        int fps,
        int bitrate,
        bool recordCursor,
        bool systemAudio,
        bool micAudio,
        string finalPath,
        CaptureLibrary library)
    {
        _sm = sm;
        _region = region;
        _fps = Math.Clamp(fps, 15, 60);
        _bitrate = Math.Max(500_000, bitrate);
        _recordCursor = recordCursor;
        _sysAudio = systemAudio;
        _micAudio = micAudio;
        _finalPath = finalPath;
        _tempPath = finalPath + ".tmp.mp4";
        _library = library;
    }

    public Task<RecordingFinishResult> RunAsync()
    {
        var tcs = new TaskCompletionSource<RecordingFinishResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _videoThread = new Thread(() =>
        {
            int hrCom = CoInitializeEx(0, COINIT_MULTITHREADED);
            bool comOwned = hrCom is 0 or 1;
            bool mfOwned = MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET) == 0;
            try
            {
                var res = RecordLoop();
                tcs.TrySetResult(res);
            }
            catch (Exception ex)
            {
                Log.Error("Screen recording failed", ex);
                tcs.TrySetResult(new RecordingFinishResult(false, _finalPath, "", _region.Width, _region.Height, 0, 0, ex.Message));
            }
            finally
            {
                if (mfOwned) MFShutdown();
                if (comOwned) CoUninitialize();
            }
        })
        {
            IsBackground = true,
            Name = "MyIsland.Capture.Mp4",
        };
        _videoThread.Start();
        return tcs.Task;
    }

    public void RequestStop() => _stopRequested = true;

    RecordingFinishResult RecordLoop()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_finalPath)!);
        if (File.Exists(_tempPath)) try { File.Delete(_tempPath); } catch { }

        using var audio = (_sysAudio || _micAudio)
            ? new WasapiAudioMixer(_sysAudio, _micAudio, () => _sm.Phase != RecordingPhase.Recording)
            : null;
        bool hasAudio = audio is { HasAnySource: true };

        nint attrs = 0, writer = 0;
        uint videoStream = 0, audioStream = 0;

        try
        {
            CheckHr(MFCreateAttributes(out attrs, 2), "MFCreateAttributes");
            CallSetUINT32(attrs, MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);
            CallSetUINT32(attrs, MF_SINK_WRITER_DISABLE_THROTTLING, 1);
            CheckHr(MFCreateSinkWriterFromURL(_tempPath, 0, attrs, out writer), "MFCreateSinkWriterFromURL");

            ConfigureVideoStream(writer, _region.Width, _region.Height, _fps, _bitrate, out videoStream);
            if (hasAudio)
                ConfigureAudioStream(writer, out audioStream);

            CheckHr(CallBeginWriting(writer), "BeginWriting");

            using var screen = new DxgiScreenSource(_region, _recordCursor);
            var frameBgra = new byte[_region.Width * _region.Height * 4];
            long frameDuration100Ns = 10_000_000L / _fps;
            double frameIntervalMs = 1000.0 / _fps;

            if (hasAudio && audio is not null)
            {
                _audioThread = new Thread(() => AudioPump(writer, audioStream, audio))
                {
                    IsBackground = true,
                    Name = "MyIsland.Capture.AudioPump",
                };
                _audioThread.Start();
            }

            bool thumbSaved = false;
            long lastWrittenTs = -1;
            var swFrame = new Stopwatch();

            while (!_stopRequested && _fatalError is null)
            {
                if (_sm.Phase == RecordingPhase.Paused)
                {
                    Thread.Sleep(25);
                    continue;
                }
                if (_sm.Phase != RecordingPhase.Recording)
                {
                    break;
                }

                swFrame.Restart();
                long ts = _sm.Elapsed100Ns;
                if (ts <= lastWrittenTs) ts = lastWrittenTs + 10_000;

                if (screen.CaptureFrame(frameBgra))
                {
                    if (!thumbSaved)
                    {
                        thumbSaved = true;
                        _thumbPath = _library.SaveVideoThumbnail(frameBgra, _region.Width, _region.Height, _region.Width * 4);
                    }
                    WriteVideoFrame(writer, videoStream, frameBgra, _region.Width, _region.Height, ts, frameDuration100Ns);
                    lastWrittenTs = ts;
                }

                double elapsedMs = swFrame.Elapsed.TotalMilliseconds;
                int sleepMs = (int)Math.Floor(frameIntervalMs - elapsedMs);
                if (sleepMs > 1) Thread.Sleep(sleepMs);
            }

            if (lastWrittenTs < 0 && _fatalError is null && screen.CaptureFrame(frameBgra))
            {
                if (!thumbSaved)
                {
                    thumbSaved = true;
                    _thumbPath = _library.SaveVideoThumbnail(frameBgra, _region.Width, _region.Height, _region.Width * 4);
                }
                WriteVideoFrame(writer, videoStream, frameBgra, _region.Width, _region.Height, 0, frameDuration100Ns);
                lastWrittenTs = 0;
            }

            _stopRequested = true;
            _audioThread?.Join(1500);

            if (_fatalError is not null)
                throw new InvalidOperationException(_fatalError);

            lock (_writerLock)
                CheckHr(CallFinalize(writer), "SinkWriter.Finalize");
        }
        finally
        {
            ComRelease(writer);
            ComRelease(attrs);
        }

        if (!File.Exists(_tempPath))
            return new RecordingFinishResult(false, _finalPath, _thumbPath, _region.Width, _region.Height, 0, 0, "Không tạo được tệp video.");

        if (File.Exists(_finalPath)) File.Delete(_finalPath);
        File.Move(_tempPath, _finalPath);
        var info = new FileInfo(_finalPath);
        long durMs = (long)Math.Max(0, _sm.Elapsed.TotalMilliseconds);

        return new RecordingFinishResult(
            true,
            _finalPath,
            _thumbPath,
            _region.Width,
            _region.Height,
            durMs,
            info.Length);
    }

    void AudioPump(nint writer, uint audioStream, WasapiAudioMixer mixer)
    {
        const int chunkFrames = WasapiAudioMixer.TargetSampleRate / 50; // 20ms = 960 stereo frames
        const long chunkDur100Ns = 200_000L; // 20 ms
        long lastTs = -1;

        try
        {
            while (!_stopRequested && _fatalError is null)
            {
                if (_sm.Phase == RecordingPhase.Paused)
                {
                    Thread.Sleep(20);
                    continue;
                }
                if (_sm.Phase != RecordingPhase.Recording) break;

                long ts = _sm.Elapsed100Ns;
                if (ts <= lastTs) ts = lastTs + chunkDur100Ns;
                var pcm = mixer.ReadMixedPcm16(chunkFrames);
                WriteAudioFrame(writer, audioStream, pcm, ts, chunkDur100Ns);
                lastTs = ts;
                Thread.Sleep(18);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("AudioPump failed", ex);
            _fatalError ??= ex.Message;
        }
    }

    void WriteVideoFrame(nint writer, uint streamIdx, byte[] bgra, int width, int height, long sampleTime100Ns, long duration100Ns)
    {
        int len = bgra.Length;
        nint buf = 0, sample = 0;
        try
        {
            CheckHr(MFCreateMemoryBuffer((uint)len, out buf), "MFCreateMemoryBuffer");
            CheckHr(CallBufferLock(buf, out nint ptr, out _, out _), "IMFMediaBuffer.Lock");
            try { Marshal.Copy(bgra, 0, ptr, len); }
            finally { CallBufferUnlock(buf); }
            CheckHr(CallSetCurrentLength(buf, (uint)len), "SetCurrentLength");

            CheckHr(MFCreateSample(out sample), "MFCreateSample");
            CheckHr(CallAddBuffer(sample, buf), "AddBuffer");
            CheckHr(CallSetSampleTime(sample, sampleTime100Ns), "SetSampleTime");
            CheckHr(CallSetSampleDuration(sample, duration100Ns), "SetSampleDuration");

            lock (_writerLock)
                CheckHr(CallWriteSample(writer, streamIdx, sample), "WriteSample(Video)");
        }
        finally
        {
            ComRelease(sample);
            ComRelease(buf);
        }
    }

    void WriteAudioFrame(nint writer, uint streamIdx, byte[] pcm, long sampleTime100Ns, long duration100Ns)
    {
        nint buf = 0, sample = 0;
        try
        {
            CheckHr(MFCreateMemoryBuffer((uint)pcm.Length, out buf), "MFCreateMemoryBuffer(Audio)");
            CheckHr(CallBufferLock(buf, out nint ptr, out _, out _), "IMFMediaBuffer.Lock(Audio)");
            try { Marshal.Copy(pcm, 0, ptr, pcm.Length); }
            finally { CallBufferUnlock(buf); }
            CheckHr(CallSetCurrentLength(buf, (uint)pcm.Length), "SetCurrentLength(Audio)");

            CheckHr(MFCreateSample(out sample), "MFCreateSample(Audio)");
            CheckHr(CallAddBuffer(sample, buf), "AddBuffer(Audio)");
            CheckHr(CallSetSampleTime(sample, sampleTime100Ns), "SetSampleTime(Audio)");
            CheckHr(CallSetSampleDuration(sample, duration100Ns), "SetSampleDuration(Audio)");

            lock (_writerLock)
                CheckHr(CallWriteSample(writer, streamIdx, sample), "WriteSample(Audio)");
        }
        finally
        {
            ComRelease(sample);
            ComRelease(buf);
        }
    }

    static void ConfigureVideoStream(nint writer, int w, int h, int fps, int bitrate, out uint streamIndex)
    {
        nint outType = 0, inType = 0;
        try
        {
            CheckHr(MFCreateMediaType(out outType), "MFCreateMediaType(H264)");
            CallSetGUID(outType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
            CallSetGUID(outType, MF_MT_SUBTYPE, MFVideoFormat_H264);
            CallSetUINT32(outType, MF_MT_AVG_BITRATE, (uint)bitrate);
            CallSetUINT32(outType, MF_MT_INTERLACE_MODE, 2); // Progressive
            CallSetUINT64(outType, MF_MT_FRAME_SIZE, ((ulong)(uint)w << 32) | (uint)h);
            CallSetUINT64(outType, MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1UL);
            CallSetUINT64(outType, MF_MT_PIXEL_ASPECT_RATIO, (1UL << 32) | 1UL);
            CheckHr(CallAddStream(writer, outType, out streamIndex), "AddStream(Video)");

            CheckHr(MFCreateMediaType(out inType), "MFCreateMediaType(RGB32)");
            CallSetGUID(inType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
            CallSetGUID(inType, MF_MT_SUBTYPE, MFVideoFormat_RGB32);
            CallSetUINT32(inType, MF_MT_INTERLACE_MODE, 2);
            CallSetUINT32(inType, MF_MT_DEFAULT_STRIDE, (uint)(w * 4)); // top-down stride
            CallSetUINT64(inType, MF_MT_FRAME_SIZE, ((ulong)(uint)w << 32) | (uint)h);
            CallSetUINT64(inType, MF_MT_FRAME_RATE, ((ulong)(uint)fps << 32) | 1UL);
            CallSetUINT64(inType, MF_MT_PIXEL_ASPECT_RATIO, (1UL << 32) | 1UL);
            CheckHr(CallSetInputMediaType(writer, streamIndex, inType, 0), "SetInputMediaType(Video)");
        }
        finally
        {
            ComRelease(inType);
            ComRelease(outType);
        }
    }

    static void ConfigureAudioStream(nint writer, out uint streamIndex)
    {
        nint outType = 0, inType = 0;
        try
        {
            CheckHr(MFCreateMediaType(out outType), "MFCreateMediaType(AAC)");
            CallSetGUID(outType, MF_MT_MAJOR_TYPE, MFMediaType_Audio);
            CallSetGUID(outType, MF_MT_SUBTYPE, MFAudioFormat_AAC);
            CallSetUINT32(outType, MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
            CallSetUINT32(outType, MF_MT_AUDIO_SAMPLES_PER_SECOND, WasapiAudioMixer.TargetSampleRate);
            CallSetUINT32(outType, MF_MT_AUDIO_NUM_CHANNELS, WasapiAudioMixer.TargetChannels);
            CallSetUINT32(outType, MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 24000); // 192 kbps AAC
            CallSetUINT32(outType, MF_MT_AAC_PAYLOAD_TYPE, 0);
            CallSetUINT32(outType, MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29);
            CheckHr(CallAddStream(writer, outType, out streamIndex), "AddStream(Audio)");

            CheckHr(MFCreateMediaType(out inType), "MFCreateMediaType(PCM)");
            CallSetGUID(inType, MF_MT_MAJOR_TYPE, MFMediaType_Audio);
            CallSetGUID(inType, MF_MT_SUBTYPE, MFAudioFormat_PCM);
            CallSetUINT32(inType, MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
            CallSetUINT32(inType, MF_MT_AUDIO_SAMPLES_PER_SECOND, WasapiAudioMixer.TargetSampleRate);
            CallSetUINT32(inType, MF_MT_AUDIO_NUM_CHANNELS, WasapiAudioMixer.TargetChannels);
            CallSetUINT32(inType, MF_MT_AUDIO_BLOCK_ALIGNMENT, WasapiAudioMixer.TargetChannels * 2);
            CallSetUINT32(inType, MF_MT_AUDIO_AVG_BYTES_PER_SECOND, WasapiAudioMixer.TargetSampleRate * WasapiAudioMixer.TargetChannels * 2);
            CheckHr(CallSetInputMediaType(writer, streamIndex, inType, 0), "SetInputMediaType(Audio)");
        }
        finally
        {
            ComRelease(inType);
            ComRelease(outType);
        }
    }

    static void CheckHr(int hr, string op)
    {
        if (hr < 0) throw new COMException($"{op} failed (0x{hr:X8})", hr);
    }

    public void Dispose()
    {
        _stopRequested = true;
        _videoThread?.Join(1500);
        _audioThread?.Join(1000);
    }

    // ---------- Media Foundation COM vtable helpers ----------

    static void ComRelease(nint unk)
    {
        if (unk == 0) return;
        ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)unk)[2])(unk);
    }

    static int CallSetUINT32(nint attrs, Guid key, uint value) =>
        ((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)(*(nint**)attrs)[21])(attrs, &key, value);

    static int CallSetUINT64(nint attrs, Guid key, ulong value) =>
        ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)(*(nint**)attrs)[22])(attrs, &key, value);

    static int CallSetGUID(nint attrs, Guid key, Guid value) =>
        ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)(*(nint**)attrs)[24])(attrs, &key, &value);

    static int CallAddStream(nint writer, nint mediaType, out uint streamIndex)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, uint*, int>)(*(nint**)writer)[3];
        fixed (uint* p = &streamIndex) return fn(writer, mediaType, p);
    }

    static int CallSetInputMediaType(nint writer, uint streamIndex, nint mediaType, nint encParams) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)(*(nint**)writer)[4])(writer, streamIndex, mediaType, encParams);

    static int CallBeginWriting(nint writer) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)writer)[5])(writer);

    static int CallWriteSample(nint writer, uint streamIndex, nint sample) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint, int>)(*(nint**)writer)[6])(writer, streamIndex, sample);

    static int CallFinalize(nint writer) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)writer)[11])(writer);

    static int CallBufferLock(nint buf, out nint ptr, out uint maxLen, out uint curLen)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, int>)(*(nint**)buf)[3];
        fixed (nint* pPtr = &ptr)
        fixed (uint* pMax = &maxLen, pCur = &curLen)
            return fn(buf, pPtr, pMax, pCur);
    }

    static int CallBufferUnlock(nint buf) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)buf)[4])(buf);

    static int CallSetCurrentLength(nint buf, uint len) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, int>)(*(nint**)buf)[6])(buf, len);

    static int CallSetSampleTime(nint sample, long hnsTime) =>
        ((delegate* unmanaged[Stdcall]<nint, long, int>)(*(nint**)sample)[36])(sample, hnsTime);

    static int CallSetSampleDuration(nint sample, long hnsDuration) =>
        ((delegate* unmanaged[Stdcall]<nint, long, int>)(*(nint**)sample)[38])(sample, hnsDuration);

    static int CallAddBuffer(nint sample, nint buf) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)sample)[42])(sample, buf);
}
