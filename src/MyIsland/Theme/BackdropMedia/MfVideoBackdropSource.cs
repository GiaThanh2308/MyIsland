using System.Runtime.InteropServices;
using MyIsland.Core;
using SkiaSharp;

namespace MyIsland.Theme.BackdropMedia;

/// <summary>
/// Streaming MP4 video decoder using Windows Media Foundation (<c>IMFSourceReader</c>) via COM interop.
/// Zero audio decoding, zero frame-list caching, forces alpha to 0xFF on RGB32 output, handles negative stride,
/// downscales directly during copy into a single reusable <see cref="SKBitmap"/>, and loops seamlessly on EOF.
/// </summary>
internal sealed unsafe class MfVideoBackdropSource : IBackdropMediaSource
{
    const uint MF_VERSION = 0x00020070;
    const uint MFSTARTUP_NOSOCKET = 0x1;
    const uint MF_SOURCE_READER_ALL_STREAMS = 0xFFFFFFFE;
    const uint MF_SOURCE_READER_FIRST_VIDEO_STREAM = 0xFFFFFFFC;
    const uint MF_SOURCE_READERF_ERROR = 0x00000001;
    const uint MF_SOURCE_READERF_ENDOFSTREAM = 0x00000002;
    const uint MF_SOURCE_READERF_STREAMTICK = 0x00000100;
    const ushort VT_I8 = 20;

    static readonly Guid MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING = new("FB394F3D-CCF1-42EE-BBB3-F9B845D5681D");
    static readonly Guid MF_READWRITE_DISABLE_CONVERTERS = new("98D5B065-1374-4847-8D5D-31520FEE7156");
    static readonly Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    static readonly Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    static readonly Guid MF_MT_FRAME_SIZE = new("1652C33D-D6B2-4012-B834-72030849A37D");
    static readonly Guid MF_MT_DEFAULT_STRIDE = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
    static readonly Guid MF_MT_FRAME_RATE = new("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0");
    static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71");

    static readonly object MfLock = new();
    static int _mfRefCount;

    static bool AcquireMf()
    {
        lock (MfLock)
        {
            if (_mfRefCount == 0)
            {
                int hr = MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET);
                if (hr < 0)
                {
                    Log.Warn($"MFStartup failed: 0x{hr:X8}");
                    return false;
                }
            }
            _mfRefCount++;
            return true;
        }
    }

    static void ReleaseMf()
    {
        lock (MfLock)
        {
            if (_mfRefCount <= 0) return;
            _mfRefCount--;
            if (_mfRefCount == 0)
            {
                try { _ = MFShutdown(); } catch { }
            }
        }
    }

    IMFSourceReader? _reader;
    SKBitmap? _frame;
    readonly int _srcWidth;
    readonly int _srcHeight;
    readonly int _srcStride;
    readonly int _outWidth;
    readonly int _outHeight;
    readonly int _defaultFrameMs;
    readonly int[] _xMap;
    readonly int[] _yMap;
    long _lastTimestamp100ns = long.MinValue;
    long _nextTargetTimestamp100ns = long.MinValue;
    long _position100ns;
    bool _disposed;

    MfVideoBackdropSource(IMFSourceReader reader, int srcWidth, int srcHeight, int srcStride, int outWidth, int outHeight, int defaultFrameMs)
    {
        _reader = reader;
        _srcWidth = srcWidth;
        _srcHeight = srcHeight;
        _srcStride = srcStride;
        _outWidth = outWidth;
        _outHeight = outHeight;
        _defaultFrameMs = defaultFrameMs;

        // Precompute source coordinate maps for direct streaming downscale during RGB32->BGRA copy.
        _xMap = new int[outWidth];
        for (int x = 0; x < outWidth; x++)
            _xMap[x] = Math.Min(srcWidth - 1, (int)((long)x * srcWidth / outWidth));

        _yMap = new int[outHeight];
        for (int y = 0; y < outHeight; y++)
            _yMap[y] = Math.Min(srcHeight - 1, (int)((long)y * srcHeight / outHeight));

        _frame = new SKBitmap(new SKImageInfo(outWidth, outHeight, SKColorType.Bgra8888, SKAlphaType.Opaque));
    }

    public static MfVideoBackdropSource? Open(string path, int maxWidth, int maxHeight, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = "Video file not found.";
            return null;
        }

        if (!AcquireMf())
        {
            error = "Windows Media Foundation failed to initialize.";
            return null;
        }

        IMFAttributes? attrs = null;
        IMFSourceReader? reader = null;
        IMFMediaType? reqType = null;
        IMFMediaType? curType = null;
        var handedOff = false;

        try
        {
            int hr = MFCreateAttributes(out attrs, 2);
            if (hr < 0 || attrs is null)
            {
                error = $"MFCreateAttributes failed (0x{hr:X8}).";
                return null;
            }

            _ = attrs.SetUINT32(in MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, 1);
            _ = attrs.SetUINT32(in MF_READWRITE_DISABLE_CONVERTERS, 0);

            hr = MFCreateSourceReaderFromURL(path, attrs, out reader);
            if (hr < 0 || reader is null)
            {
                error = $"Cannot open video file (0x{hr:X8}).";
                Log.Warn($"MfVideoBackdropSource failed to open '{Path.GetFileName(path)}': 0x{hr:X8}");
                return null;
            }

            // Disable all streams (especially audio), enable ONLY the first video stream.
            hr = reader.SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS, false);
            if (hr < 0)
            {
                error = $"Failed to disable non-video streams (0x{hr:X8}).";
                return null;
            }

            hr = reader.SetStreamSelection(MF_SOURCE_READER_FIRST_VIDEO_STREAM, true);
            if (hr < 0)
            {
                error = "No supported video stream found in this file.";
                Log.Warn($"MfVideoBackdropSource: no video stream in '{Path.GetFileName(path)}' (0x{hr:X8})");
                return null;
            }

            hr = MFCreateMediaType(out reqType);
            if (hr < 0 || reqType is null)
            {
                error = $"MFCreateMediaType failed (0x{hr:X8}).";
                return null;
            }

            _ = reqType.SetGUID(in MF_MT_MAJOR_TYPE, in MFMediaType_Video);
            _ = reqType.SetGUID(in MF_MT_SUBTYPE, in MFVideoFormat_RGB32);

            hr = reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, reqType);
            if (hr < 0)
            {
                error = $"Video codec is not supported on this PC (0x{hr:X8}).";
                Log.Warn($"MfVideoBackdropSource: codec unsupported for '{Path.GetFileName(path)}' (0x{hr:X8})");
                return null;
            }

            hr = reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, out curType);
            if (hr < 0 || curType is null)
            {
                error = $"Failed to query decoded video format (0x{hr:X8}).";
                return null;
            }

            hr = curType.GetUINT64(in MF_MT_FRAME_SIZE, out ulong frameSize);
            if (hr < 0)
            {
                error = "Video frame size is missing.";
                return null;
            }

            int srcW = (int)(frameSize >> 32);
            int srcH = (int)(frameSize & 0xFFFFFFFF);
            if (srcW <= 0 || srcH <= 0)
            {
                error = "Video has invalid frame dimensions.";
                return null;
            }

            int stride;
            if (curType.GetUINT32(in MF_MT_DEFAULT_STRIDE, out uint rawStride) >= 0)
                stride = unchecked((int)rawStride);
            else
                stride = srcW * 4;

            if (stride == 0) stride = srcW * 4;

            int defaultFrameMs = 42; // ~24 fps fallback
            if (curType.GetUINT64(in MF_MT_FRAME_RATE, out ulong frameRate) >= 0)
            {
                uint num = (uint)(frameRate >> 32);
                uint den = (uint)(frameRate & 0xFFFFFFFF);
                if (num > 0 && den > 0)
                    defaultFrameMs = Math.Clamp((int)Math.Round(1000.0 * den / num), 8, 500);
            }

            var (outW, outH) = BackdropMediaProbe.FitWithin(srcW, srcH, maxWidth, maxHeight);
            handedOff = true;
            return new MfVideoBackdropSource(reader, srcW, srcH, stride, outW, outH, defaultFrameMs);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Warn($"MfVideoBackdropSource open exception for '{Path.GetFileName(path)}'", ex);
            return null;
        }
        finally
        {
            if (curType is not null) Marshal.ReleaseComObject(curType);
            if (reqType is not null) Marshal.ReleaseComObject(reqType);
            if (attrs is not null) Marshal.ReleaseComObject(attrs);
            if (!handedOff)
            {
                if (reader is not null) Marshal.ReleaseComObject(reader);
                ReleaseMf();
            }
        }
    }

    public bool IsAnimated => true;
    public int PixelWidth => _outWidth;
    public int PixelHeight => _outHeight;
    public long Position => _position100ns;

    public bool TryDecodeNextFrame(int minFrameIntervalMs, out SKBitmap? frame, out int delayMs)
    {
        frame = null;
        delayMs = _defaultFrameMs;
        if (_disposed || _reader is null || _frame is null) return false;

        var minInterval100ns = Math.Max(0, minFrameIntervalMs) * 10_000L;
        int eosCount = 0;
        int skipped = 0;
        const int maxSkipPerCall = 12;

        while (true)
        {
            IMFSample? sample = null;
            try
            {
                int hr = _reader.ReadSample(
                    MF_SOURCE_READER_FIRST_VIDEO_STREAM,
                    0,
                    out _,
                    out uint flags,
                    out long timestamp100ns,
                    out sample);

                if (hr < 0 || (flags & MF_SOURCE_READERF_ERROR) != 0)
                {
                    Log.Warn($"MfVideoBackdropSource ReadSample failed: 0x{hr:X8}, flags=0x{flags:X8}");
                    return false;
                }

                if ((flags & MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                {
                    if (++eosCount > 1) return false;
                    Reset();
                    continue;
                }

                if ((flags & MF_SOURCE_READERF_STREAMTICK) != 0 || sample is null)
                    continue;

                // Frame drop/skip: when video FPS exceeds cap (e.g. 60 FPS -> 24 or 16 FPS), drop early samples cheaply.
                if (minInterval100ns > 0 && _nextTargetTimestamp100ns != long.MinValue
                    && timestamp100ns < _nextTargetTimestamp100ns && skipped < maxSkipPerCall)
                {
                    skipped++;
                    continue;
                }

                if (!CopySampleToFrame(sample))
                    return false;

                int computedDelay = _defaultFrameMs;
                if (_lastTimestamp100ns != long.MinValue && timestamp100ns > _lastTimestamp100ns)
                {
                    long deltaMs = (timestamp100ns - _lastTimestamp100ns) / 10_000L;
                    computedDelay = (int)Math.Clamp(deltaMs, 16, 250);
                }

                _lastTimestamp100ns = timestamp100ns;
                _position100ns = Math.Max(0, timestamp100ns);
                if (minInterval100ns > 0)
                {
                    _nextTargetTimestamp100ns = timestamp100ns + minInterval100ns;
                    delayMs = Math.Max(computedDelay, minFrameIntervalMs);
                }
                else
                {
                    _nextTargetTimestamp100ns = long.MinValue;
                    delayMs = computedDelay;
                }

                frame = _frame;
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn("MfVideoBackdropSource frame decode failed", ex);
                return false;
            }
            finally
            {
                if (sample is not null) Marshal.ReleaseComObject(sample);
            }
        }
    }

    bool CopySampleToFrame(IMFSample sample)
    {
        IMFMediaBuffer? buffer = null;
        bool locked = false;
        try
        {
            int hr = sample.ConvertToContiguousBuffer(out buffer);
            if (hr < 0 || buffer is null) return false;

            hr = buffer.Lock(out nint srcPtr, out _, out uint curLen);
            if (hr < 0 || srcPtr == 0 || curLen == 0) return false;
            locked = true;

            int absStride = Math.Abs(_srcStride);
            bool bottomUp = _srcStride < 0;
            long minNeeded = (long)absStride * (_srcHeight - 1) + (long)_srcWidth * 4;
            if (curLen < minNeeded && absStride * _srcHeight > curLen)
            {
                // Clamp safely if driver reports tight buffer without trailing stride padding.
                if (curLen < (long)_srcWidth * 4) return false;
            }

            byte* srcBase = (byte*)srcPtr;
            byte* dstBase = (byte*)_frame!.GetPixels();
            int dstStride = _frame.RowBytes;
            bool exactSize = _outWidth == _srcWidth && _outHeight == _srcHeight;

            if (exactSize)
            {
                for (int y = 0; y < _outHeight; y++)
                {
                    int srcY = bottomUp ? (_srcHeight - 1 - y) : y;
                    long offset = (long)srcY * absStride;
                    if (offset + (long)_srcWidth * 4 > curLen) break;
                    uint* srcRow = (uint*)(srcBase + offset);
                    uint* dstRow = (uint*)(dstBase + y * dstStride);
                    for (int x = 0; x < _outWidth; x++)
                        dstRow[x] = srcRow[x] | 0xFF000000u; // force alpha opaque (RGB32 has X=0)
                }
            }
            else
            {
                for (int y = 0; y < _outHeight; y++)
                {
                    int mappedY = _yMap[y];
                    int srcY = bottomUp ? (_srcHeight - 1 - mappedY) : mappedY;
                    long offset = (long)srcY * absStride;
                    if (offset + (long)_srcWidth * 4 > curLen) break;
                    uint* srcRow = (uint*)(srcBase + offset);
                    uint* dstRow = (uint*)(dstBase + y * dstStride);
                    for (int x = 0; x < _outWidth; x++)
                        dstRow[x] = srcRow[_xMap[x]] | 0xFF000000u;
                }
            }

            _frame.NotifyPixelsChanged();
            return true;
        }
        finally
        {
            if (locked && buffer is not null) _ = buffer.Unlock();
            if (buffer is not null) Marshal.ReleaseComObject(buffer);
        }
    }

    public void Reset() => Seek(0);

    public void Seek(long position100ns)
    {
        if (_disposed || _reader is null) return;
        _lastTimestamp100ns = long.MinValue;
        _nextTargetTimestamp100ns = long.MinValue;
        _position100ns = Math.Max(0, position100ns);
        var pv = new PropVariant { vt = VT_I8, hVal = _position100ns };
        var empty = Guid.Empty;
        _ = _reader.SetCurrentPosition(in empty, in pv);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _frame?.Dispose();
        _frame = null;
        if (_reader is not null)
        {
            try { Marshal.ReleaseComObject(_reader); } catch { }
            _reader = null;
            ReleaseMf();
        }
    }

    // ---------- Minimal Media Foundation COM Interop ----------

    [StructLayout(LayoutKind.Sequential, Size = 24)]
    struct PropVariant
    {
        public ushort vt;
        public ushort r1, r2, r3;
        public long hVal;
        public long pad;
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    static extern int MFCreateAttributes(out IMFAttributes? ppMFAttributes, uint cInitialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    static extern int MFCreateMediaType(out IMFMediaType? ppMFType);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    static extern int MFCreateSourceReaderFromURL(string pwszURL, IMFAttributes? pAttributes, out IMFSourceReader? ppSourceReader);

    [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFAttributes
    {
        [PreserveSig] int GetItem(in Guid guidKey, nint pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, nint value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int Compare(nint pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, nint pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out nint ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, nint pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out nint ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out nint ppv);
        [PreserveSig] int SetItem(in Guid guidKey, nint value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, nint pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object? pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFMediaType : IMFAttributes
    {
        [PreserveSig] new int GetItem(in Guid guidKey, nint pValue);
        [PreserveSig] new int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(in Guid guidKey, nint value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] new int Compare(nint pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, nint pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out nint ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, nint pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out nint ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, in Guid riid, out nint ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, nint value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, nint pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object? pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);

        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat([MarshalAs(UnmanagedType.Bool)] out bool pfCompressed);
        [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
        [PreserveSig] int GetRepresentation(Guid guidRepresentation, out nint ppvRepresentation);
        [PreserveSig] int FreeRepresentation(Guid guidRepresentation, nint pvRepresentation);
    }

    [ComImport, Guid("70AE66F2-C809-4E4F-8915-BDCB406B7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSourceReader
    {
        [PreserveSig] int GetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] out bool pfSelected);
        [PreserveSig] int SetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] bool fSelected);
        [PreserveSig] int GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IMFMediaType? ppMediaType);
        [PreserveSig] int GetCurrentMediaType(uint dwStreamIndex, out IMFMediaType? ppMediaType);
        [PreserveSig] int SetCurrentMediaType(uint dwStreamIndex, nint pdwReserved, IMFMediaType pMediaType);
        [PreserveSig] int SetCurrentPosition(in Guid guidTimeFormat, in PropVariant varPosition);
        [PreserveSig] int ReadSample(uint dwStreamIndex, uint dwControlFlags, out uint pdwActualStreamIndex, out uint pdwStreamFlags, out long pllTimestamp, out IMFSample? ppSample);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int GetServiceForStream(uint dwStreamIndex, in Guid guidService, in Guid riid, out nint ppvObject);
        [PreserveSig] int GetPresentationAttribute(uint dwStreamIndex, in Guid guidAttribute, nint pvarAttribute);
    }

    [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSample : IMFAttributes
    {
        [PreserveSig] new int GetItem(in Guid guidKey, nint pValue);
        [PreserveSig] new int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(in Guid guidKey, nint value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] new int Compare(nint pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] new int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(in Guid guidKey, nint pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(in Guid guidKey, out nint ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(in Guid guidKey, nint pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(in Guid guidKey, out nint ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(in Guid guidKey, in Guid riid, out nint ppv);
        [PreserveSig] new int SetItem(in Guid guidKey, nint value);
        [PreserveSig] new int DeleteItem(in Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] new int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(in Guid guidKey, nint pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(in Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object? pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);

        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer? ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer? ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out nint ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }
}
