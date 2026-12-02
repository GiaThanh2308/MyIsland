using System.Runtime.InteropServices;
using MyIsland.Core;

namespace MyIsland.Modules.Capture;

/// <summary>
/// Captures desktop frames using DXGI Desktop Duplication (IDXGIOutputDuplication) when the region maps cleanly to a single
/// DXGI output, with automatic transparent fallback to GDI BitBlt (DIBSection) for RDP, multi-GPU, or cross-monitor regions.
/// </summary>
internal sealed unsafe partial class DxgiScreenSource : IDisposable
{
    const uint D3D_DRIVER_TYPE_UNKNOWN = 0;
    const uint D3D_DRIVER_TYPE_HARDWARE = 1;
    const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    const uint D3D11_SDK_VERSION = 7;
    const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    const uint D3D11_USAGE_STAGING = 3;
    const uint D3D11_CPU_ACCESS_READ = 0x20000;
    const uint D3D11_MAP_READ = 1;
    const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
    const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);

    static readonly Guid IID_IDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    static readonly Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    [StructLayout(LayoutKind.Sequential)]
    struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public uint SampleCount, SampleQuality;
        public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct D3D11_BOX { public uint left, top, front, right, bottom, back; }

    [StructLayout(LayoutKind.Sequential)]
    struct D3D11_MAPPED_SUBRESOURCE { public nint pData; public uint RowPitch, DepthPitch; }

    [StructLayout(LayoutKind.Sequential)]
    struct DXGI_OUTPUT_DESC
    {
        public fixed char DeviceName[32];
        public CaptureNative.RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public nint Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DXGI_OUTDUPL_FRAME_INFO
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public long PointerPositionPointX;
        public long PointerPositionPointY;
        public int PointerPositionVisible;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }

    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(ref Guid riid, out nint ppFactory);

    [LibraryImport("d3d11.dll")]
    private static partial int D3D11CreateDevice(
        nint pAdapter, uint DriverType, nint Software, uint Flags,
        nint pFeatureLevels, uint FeatureLevels, uint SDKVersion,
        out nint ppDevice, out uint pFeatureLevel, out nint ppImmediateContext);

    readonly PixelRect _region;
    readonly bool _includeCursor;

    // Reusable GDI DIBSection (both GDI fallback and cursor compositing)
    nint _screenDc, _memDc, _dib, _oldBmp, _dibBits;
    byte[]? _cleanDesktopBgra;
    bool _hasCleanFrame;

    // DXGI state
    nint _d3dDevice, _d3dContext, _dupl, _stagingTex;
    PixelRect _outputBounds;
    bool _useDxgi;
    bool _dxgiRetried;
    bool _disposed;

    public DxgiScreenSource(PixelRect region, bool includeCursor)
    {
        _region = region;
        _includeCursor = includeCursor;

        InitDib();
        if (!TryInitDxgi())
        {
            ReleaseDxgi();
            _useDxgi = false;
            Log.Info("Capture recorder using GDI BitBlt screen source");
        }
        else
        {
            Log.Info("Capture recorder using DXGI Desktop Duplication");
        }
    }

    public bool UsingDxgi => _useDxgi;
    public int Width => _region.Width;
    public int Height => _region.Height;
    public int Stride => _region.Width * 4;

    void InitDib()
    {
        _screenDc = CaptureNative.GetDC(0);
        _memDc = CaptureNative.CreateCompatibleDC(_screenDc);
        var bmi = new CaptureNative.BITMAPINFO
        {
            bmiHeader = new CaptureNative.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<CaptureNative.BITMAPINFOHEADER>(),
                biWidth = _region.Width,
                biHeight = -_region.Height, // top-down BGRA
                biPlanes = 1,
                biBitCount = 32,
                biCompression = CaptureNative.BI_RGB,
            }
        };
        _dib = CaptureNative.CreateDIBSection(_screenDc, ref bmi, CaptureNative.DIB_RGB_COLORS, out _dibBits, 0, 0);
        _oldBmp = CaptureNative.SelectObject(_memDc, _dib);
        if (_includeCursor)
            _cleanDesktopBgra = new byte[_region.Width * _region.Height * 4];
    }

    bool TryInitDxgi()
    {
        var iidFactory = IID_IDXGIFactory1;
        if (CreateDXGIFactory1(ref iidFactory, out nint factory) != 0 || factory == 0) return false;
        try
        {
            for (uint a = 0; ; a++)
            {
                int hrA = CallEnumAdapters1(factory, a, out nint adapter);
                if (hrA != 0 || adapter == 0) break;
                try
                {
                    for (uint o = 0; ; o++)
                    {
                        int hrO = CallEnumOutputs(adapter, o, out nint output);
                        if (hrO != 0 || output == 0) break;
                        try
                        {
                            if (CallGetOutputDesc(output, out var desc) != 0 || desc.AttachedToDesktop == 0) continue;
                            var ob = new PixelRect(
                                desc.DesktopCoordinates.Left,
                                desc.DesktopCoordinates.Top,
                                desc.DesktopCoordinates.Right - desc.DesktopCoordinates.Left,
                                desc.DesktopCoordinates.Bottom - desc.DesktopCoordinates.Top);

                            // Only use single-output DXGI when the entire target region is contained in this output
                            if (_region.X < ob.X || _region.Y < ob.Y || _region.Right > ob.Right || _region.Bottom > ob.Bottom)
                                continue;

                            int hrDev = D3D11CreateDevice(
                                adapter, D3D_DRIVER_TYPE_UNKNOWN, 0, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                                0, 0, D3D11_SDK_VERSION, out nint dev, out _, out nint ctx);
                            if (hrDev != 0 || dev == 0 || ctx == 0)
                            {
                                ComRelease(ctx);
                                ComRelease(dev);
                                continue;
                            }

                            var iidOut1 = IID_IDXGIOutput1;
                            int hrQi = ComQueryInterface(output, ref iidOut1, out nint out1);
                            if (hrQi != 0 || out1 == 0)
                            {
                                ComRelease(ctx);
                                ComRelease(dev);
                                continue;
                            }
                            try
                            {
                                int hrDupl = CallDuplicateOutput(out1, dev, out nint dupl);
                                if (hrDupl != 0 || dupl == 0)
                                {
                                    ComRelease(ctx);
                                    ComRelease(dev);
                                    continue;
                                }

                                var texDesc = new D3D11_TEXTURE2D_DESC
                                {
                                    Width = (uint)_region.Width,
                                    Height = (uint)_region.Height,
                                    MipLevels = 1,
                                    ArraySize = 1,
                                    Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                                    SampleCount = 1,
                                    Usage = D3D11_USAGE_STAGING,
                                    CPUAccessFlags = D3D11_CPU_ACCESS_READ,
                                };
                                int hrTex = CallCreateTexture2D(dev, ref texDesc, out nint staging);
                                if (hrTex != 0 || staging == 0)
                                {
                                    ComRelease(dupl);
                                    ComRelease(ctx);
                                    ComRelease(dev);
                                    continue;
                                }

                                _d3dDevice = dev;
                                _d3dContext = ctx;
                                _dupl = dupl;
                                _stagingTex = staging;
                                _outputBounds = ob;
                                _useDxgi = true;
                                return true;
                            }
                            finally
                            {
                                ComRelease(out1);
                            }
                        }
                        finally
                        {
                            ComRelease(output);
                        }
                    }
                }
                finally
                {
                    ComRelease(adapter);
                }
            }
        }
        finally
        {
            ComRelease(factory);
        }
        return false;
    }

    /// <summary>Captures one frame into <paramref name="dstBgra"/> (size Width * Height * 4, top-down BGRA).</summary>
    public bool CaptureFrame(byte[] dstBgra)
    {
        if (_disposed || _dibBits == 0 || dstBgra.Length < Stride * _region.Height) return false;

        if (_useDxgi)
        {
            if (TryCaptureDxgiFrame())
            {
                if (_includeCursor)
                {
                    if (_cleanDesktopBgra is not null && _hasCleanFrame)
                        Marshal.Copy(_cleanDesktopBgra, 0, _dibBits, _cleanDesktopBgra.Length);
                    CaptureNative.DrawCursorOnDc(_memDc, _region.X, _region.Y);
                }
                Marshal.Copy(_dibBits, dstBgra, 0, Stride * _region.Height);
                return true;
            }
        }

        // GDI BitBlt fallback (or DXGI lost)
        CaptureNative.BitBlt(_memDc, 0, 0, _region.Width, _region.Height, _screenDc, _region.X, _region.Y, CaptureNative.SRCCOPY | CaptureNative.CAPTUREBLT);
        if (_includeCursor)
            CaptureNative.DrawCursorOnDc(_memDc, _region.X, _region.Y);
        Marshal.Copy(_dibBits, dstBgra, 0, Stride * _region.Height);
        return true;
    }

    bool TryCaptureDxgiFrame()
    {
        int hr = CallAcquireNextFrame(_dupl, 0, out _, out nint resource);
        if (hr == DXGI_ERROR_WAIT_TIMEOUT)
        {
            // Screen has not changed since the last frame; if we already captured at least one frame, reuse it cleanly!
            if (_hasCleanFrame)
            {
                if (!_includeCursor && _cleanDesktopBgra is not null)
                    Marshal.Copy(_cleanDesktopBgra, 0, _dibBits, _cleanDesktopBgra.Length);
                return true;
            }
            // First frame: try a short wait once
            hr = CallAcquireNextFrame(_dupl, 50, out _, out resource);
            if (hr == DXGI_ERROR_WAIT_TIMEOUT) return false;
        }

        if (hr == DXGI_ERROR_ACCESS_LOST && !_dxgiRetried)
        {
            _dxgiRetried = true;
            ReleaseDxgi();
            if (TryInitDxgi()) return TryCaptureDxgiFrame();
            _useDxgi = false;
            return false;
        }

        if (hr != 0 || resource == 0)
        {
            if (hr != 0) _useDxgi = false;
            return false;
        }

        try
        {
            var iidTex = IID_ID3D11Texture2D;
            if (ComQueryInterface(resource, ref iidTex, out nint srcTex) != 0 || srcTex == 0) return false;
            try
            {
                var box = new D3D11_BOX
                {
                    left = (uint)(_region.X - _outputBounds.X),
                    top = (uint)(_region.Y - _outputBounds.Y),
                    front = 0,
                    right = (uint)(_region.Right - _outputBounds.X),
                    bottom = (uint)(_region.Bottom - _outputBounds.Y),
                    back = 1,
                };
                CallCopySubresourceRegion(_d3dContext, _stagingTex, 0, 0, 0, 0, srcTex, 0, ref box);
            }
            finally
            {
                ComRelease(srcTex);
            }
        }
        finally
        {
            CallReleaseFrame(_dupl);
            ComRelease(resource);
        }

        if (CallMap(_d3dContext, _stagingTex, 0, D3D11_MAP_READ, 0, out var mapped) != 0 || mapped.pData == 0)
            return false;

        try
        {
            int rowBytes = _region.Width * 4;
            byte* src = (byte*)mapped.pData;
            byte* dst = (byte*)_dibBits;
            for (int y = 0; y < _region.Height; y++)
            {
                Buffer.MemoryCopy(src + y * (long)mapped.RowPitch, dst + y * (long)rowBytes, rowBytes, rowBytes);
            }
            if (_cleanDesktopBgra is not null)
                Marshal.Copy(_dibBits, _cleanDesktopBgra, 0, _cleanDesktopBgra.Length);
            _hasCleanFrame = true;
            return true;
        }
        finally
        {
            CallUnmap(_d3dContext, _stagingTex, 0);
        }
    }

    void ReleaseDxgi()
    {
        ComRelease(_stagingTex); _stagingTex = 0;
        ComRelease(_dupl); _dupl = 0;
        ComRelease(_d3dContext); _d3dContext = 0;
        ComRelease(_d3dDevice); _d3dDevice = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseDxgi();
        if (_memDc != 0)
        {
            if (_oldBmp != 0) CaptureNative.SelectObject(_memDc, _oldBmp);
            if (_dib != 0) CaptureNative.DeleteObject(_dib);
            CaptureNative.DeleteDC(_memDc);
        }
        if (_screenDc != 0) CaptureNative.ReleaseDC(0, _screenDc);
        _dib = _dibBits = _oldBmp = _memDc = _screenDc = 0;
    }

    // ---------- COM vtable helpers ----------

    static int ComQueryInterface(nint unk, ref Guid iid, out nint ppv)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)unk)[0];
        fixed (Guid* pIid = &iid)
        fixed (nint* pOut = &ppv)
            return fn(unk, pIid, pOut);
    }

    static void ComRelease(nint unk)
    {
        if (unk == 0) return;
        var fn = (delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)unk)[2];
        fn(unk);
    }

    static int CallEnumAdapters1(nint factory1, uint index, out nint adapter)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)factory1)[12];
        fixed (nint* p = &adapter) return fn(factory1, index, p);
    }

    static int CallEnumOutputs(nint adapter, uint index, out nint output)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)(*(nint**)adapter)[7];
        fixed (nint* p = &output) return fn(adapter, index, p);
    }

    static int CallGetOutputDesc(nint output, out DXGI_OUTPUT_DESC desc)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, DXGI_OUTPUT_DESC*, int>)(*(nint**)output)[7];
        fixed (DXGI_OUTPUT_DESC* p = &desc) return fn(output, p);
    }

    static int CallDuplicateOutput(nint output1, nint device, out nint dupl)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(nint**)output1)[22];
        fixed (nint* p = &dupl) return fn(output1, device, p);
    }

    static int CallAcquireNextFrame(nint dupl, uint timeoutMs, out DXGI_OUTDUPL_FRAME_INFO info, out nint resource)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint, DXGI_OUTDUPL_FRAME_INFO*, nint*, int>)(*(nint**)dupl)[8];
        fixed (DXGI_OUTDUPL_FRAME_INFO* pInfo = &info)
        fixed (nint* pRes = &resource)
            return fn(dupl, timeoutMs, pInfo, pRes);
    }

    static int CallReleaseFrame(nint dupl)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)dupl)[14];
        return fn(dupl);
    }

    static int CallCreateTexture2D(nint dev, ref D3D11_TEXTURE2D_DESC desc, out nint tex)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, D3D11_TEXTURE2D_DESC*, nint, nint*, int>)(*(nint**)dev)[5];
        fixed (D3D11_TEXTURE2D_DESC* pDesc = &desc)
        fixed (nint* pTex = &tex)
            return fn(dev, pDesc, 0, pTex);
    }

    static void CallCopySubresourceRegion(nint ctx, nint dst, uint dstSub, uint dstX, uint dstY, uint dstZ, nint src, uint srcSub, ref D3D11_BOX box)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, D3D11_BOX*, void>)(*(nint**)ctx)[46];
        fixed (D3D11_BOX* pBox = &box)
            fn(ctx, dst, dstSub, dstX, dstY, dstZ, src, srcSub, pBox);
    }

    static int CallMap(nint ctx, nint res, uint sub, uint mapType, uint flags, out D3D11_MAPPED_SUBRESOURCE mapped)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)(*(nint**)ctx)[14];
        fixed (D3D11_MAPPED_SUBRESOURCE* p = &mapped) return fn(ctx, res, sub, mapType, flags, p);
    }

    static void CallUnmap(nint ctx, nint res, uint sub)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, uint, void>)(*(nint**)ctx)[15];
        fn(ctx, res, sub);
    }
}
