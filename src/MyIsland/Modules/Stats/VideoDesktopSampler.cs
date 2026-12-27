using System.Runtime.InteropServices;
using MyIsland.Core;

namespace MyIsland.Modules.Stats;

/// <summary>Counts desktop updates intersecting the video center without reading pixel data.</summary>
internal sealed unsafe partial class VideoDesktopSampler : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] internal struct Rect
    {
        public int Left, Top, Right, Bottom;
    }
    [StructLayout(LayoutKind.Sequential)] struct FrameInfo
    {
        public long LastPresentTime, LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced, ProtectedContentMaskedOut, PointerX, PointerY, PointerVisible;
        public uint TotalMetadataBufferSize, PointerShapeBufferSize;
    }
    [StructLayout(LayoutKind.Sequential)] struct OutputDesc
    {
        public fixed char DeviceName[32];
        public Rect Desktop;
        public int Attached, Rotation;
        public nint Monitor;
    }
    static readonly Guid FactoryId = new("770aae78-f26f-4dba-a829-253c83d1b387");
    static readonly Guid Output1Id = new("00cddea8-939b-4b83-a340-a685226666cc");
    const int Timeout = unchecked((int)0x887A0027), AccessLost = unchecked((int)0x887A0026);
    readonly nint _window;
    readonly CancellationTokenSource _cancel = new();
    readonly Thread _worker;
    int _frames;

    public VideoDesktopSampler(nint window)
    {
        _window = window;
        _worker = new Thread(Run) { IsBackground = true, Name = "MyIsland.VideoDesktop", Priority = ThreadPriority.BelowNormal };
        _worker.Start();
    }

    public int TakeFrames() => Interlocked.Exchange(ref _frames, 0);

    internal static Rect Center(Rect window)
    {
        var width = Math.Max(0, window.Right - window.Left);
        var height = Math.Max(0, window.Bottom - window.Top);
        return new Rect { Left = window.Left + width / 10, Right = window.Right - width / 10,
            Top = window.Top + height * 15 / 100, Bottom = window.Bottom - height * 22 / 100 };
    }

    internal static bool Intersects(Rect a, Rect b) => a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top
        && a.Left < a.Right && a.Top < a.Bottom && b.Left < b.Right && b.Top < b.Bottom;

    void Run()
    {
        try
        {
            while (!_cancel.IsCancellationRequested)
            {
                var result = Capture();
                if (result != AccessLost) break;
                if (_cancel.Token.WaitHandle.WaitOne(500)) break;
            }
        }
        catch (Exception ex) { Log.Warn("Video desktop sampling failed", ex); }
    }

    int Capture()
    {
        nint factory = 0, adapter = 0, output = 0, output1 = 0, device = 0, context = 0, duplication = 0;
        try
        {
            var iid = FactoryId;
            if (CreateDXGIFactory1(ref iid, out factory) < 0) return -1;
            var monitor = MonitorFromWindow(_window, 2);
            OutputDesc desc = default;
            for (uint a = 0; ; a++)
            {
                if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(factory, 12))(factory, a, &adapter) < 0) return -1;
                for (uint o = 0; ; o++)
                {
                    if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(adapter, 7))(adapter, o, &output) < 0) break;
                    if (((delegate* unmanaged[Stdcall]<nint, OutputDesc*, int>)Slot(output, 7))(output, &desc) >= 0
                        && desc.Attached != 0 && desc.Monitor == monitor) goto Found;
                    Release(ref output);
                }
                Release(ref adapter);
            }
        Found:
            // Desktop duplication returns an unrotated surface. Avoid miscounting on rotated displays.
            if (desc.Rotation != 1 && desc.Rotation != 0) return -1;
            iid = Output1Id;
            if (Marshal.QueryInterface(output, in iid, out output1) < 0) return -1;
            if (D3D11CreateDevice(adapter, 0, 0, 0, 0, 0, 7, out device, 0, out context) < 0) return -1;
            if (((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Slot(output1, 22))(output1, device, &duplication) < 0) return -1;
            var rects = new Rect[256];
            Rect window = default;
            long nextRect = 0;
            while (!_cancel.IsCancellationRequested)
            {
                FrameInfo info = default;
                nint resource = 0;
                var hr = ((delegate* unmanaged[Stdcall]<nint, uint, FrameInfo*, nint*, int>)Slot(duplication, 8))(duplication, 200, &info, &resource);
                if (hr == Timeout) continue;
                if (hr < 0) return hr;
                try
                {
                    if (info.LastPresentTime == 0 || info.TotalMetadataBufferSize == 0) continue;
                    var now = Environment.TickCount64;
                    if (now >= nextRect)
                    {
                        if (!GetWindowRect(_window, out window)) window = default;
                        nextRect = now + 250;
                    }
                    var roi = Center(window);
                    roi.Left -= desc.Desktop.Left; roi.Right -= desc.Desktop.Left;
                    roi.Top -= desc.Desktop.Top; roi.Bottom -= desc.Desktop.Top;
                    uint required = 0;
                    fixed (Rect* p = rects)
                    {
                        hr = ((delegate* unmanaged[Stdcall]<nint, uint, Rect*, uint*, int>)Slot(duplication, 9))
                            (duplication, (uint)(rects.Length * sizeof(Rect)), p, &required);
                    }
                    if (hr < 0 || required > rects.Length * sizeof(Rect)) continue;
                    for (int i = 0; i < required / sizeof(Rect); i++)
                        if (Intersects(roi, rects[i])) { Interlocked.Increment(ref _frames); break; }
                }
                finally
                {
                    Release(ref resource);
                    ((delegate* unmanaged[Stdcall]<nint, int>)Slot(duplication, 14))(duplication);
                }
            }
            return 0;
        }
        finally
        {
            Release(ref duplication); Release(ref context); Release(ref device); Release(ref output1);
            Release(ref output); Release(ref adapter); Release(ref factory);
        }
    }

    static void* Slot(nint obj, int index) => (*(void***)obj)[index];
    static void Release(ref nint obj)
    {
        if (obj == 0) return;
        ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(obj, 2))(obj);
        obj = 0;
    }

    public void Dispose()
    {
        _cancel.Cancel();
        if (_worker.Join(1000)) _cancel.Dispose();
    }

    [LibraryImport("dxgi.dll")] private static partial int CreateDXGIFactory1(ref Guid iid, out nint factory);
    [LibraryImport("d3d11.dll")] private static partial int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags,
        nint levels, uint levelCount, uint sdkVersion, out nint device, nint featureLevel, out nint context);
    [LibraryImport("user32.dll")] private static partial nint MonitorFromWindow(nint hwnd, uint flags);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetWindowRect(nint hwnd, out Rect rect);
}
