using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using MyIsland.Interop;

namespace MyIsland.Modules.Clipboard;

internal enum ReadResult { Ok, Busy, Skip }

/// <summary>
/// Raw Win32 clipboard access, foreground/focus tracking, SendInput Ctrl+V pasting, and WH_MOUSE_LL hook plumbing.
/// </summary>
internal static unsafe partial class ClipboardNative
{
    public const int WM_CLIPBOARDUPDATE = 0x031D;
    const uint CF_UNICODETEXT = 13, CF_DIB = 8, CF_HDROP = 15, GMEM_MOVEABLE = 2;
    public const int MaxChars = 200_000;
    const long MaxDibBytes = 34 << 20;

    static readonly uint FmtExclude = RegisterClipboardFormat(ClipboardSensitivityFilter.ExcludeMonitorFormat);
    static readonly uint FmtViewerIgnore = RegisterClipboardFormat(ClipboardSensitivityFilter.ViewerIgnoreFormat);
    static readonly uint FmtHistory = RegisterClipboardFormat(ClipboardSensitivityFilter.CanIncludeHistoryFormat);

    [StructLayout(LayoutKind.Sequential)]
    public struct GUITHREADINFO
    {
        public uint cbSize;
        public uint flags;
        public nint hwndActive;
        public nint hwndFocus;
        public nint hwndCapture;
        public nint hwndMenuOwner;
        public nint hwndMoveSize;
        public nint hwndCaret;
        public RECT rcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL, wParamH;
    }

    const uint INPUT_KEYBOARD = 1;
    const uint KEYEVENTF_KEYUP = 0x0002;
    const ushort VK_CONTROL = 0x11;
    const ushort VK_V = 0x56;

    [LibraryImport("user32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] public static partial bool AddClipboardFormatListener(nint hwnd);
    [LibraryImport("user32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] public static partial bool RemoveClipboardFormatListener(nint hwnd);
    [LibraryImport("user32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static partial bool OpenClipboard(nint hwnd);
    [LibraryImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseClipboard();
    [LibraryImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool EmptyClipboard();
    [LibraryImport("user32.dll")] private static partial nint GetClipboardData(uint format);
    [LibraryImport("user32.dll")] private static partial nint SetClipboardData(uint format, nint mem);
    [LibraryImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsClipboardFormatAvailable(uint format);
    [LibraryImport("user32.dll")] public static partial uint GetClipboardSequenceNumber();
    [LibraryImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)] private static partial uint RegisterClipboardFormat(string name);
    [LibraryImport("kernel32.dll")] private static partial nint GlobalAlloc(uint flags, nuint bytes);
    [LibraryImport("kernel32.dll")] private static partial nint GlobalFree(nint mem);
    [LibraryImport("kernel32.dll")] private static partial nint GlobalLock(nint mem);
    [LibraryImport("kernel32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool GlobalUnlock(nint mem);
    [LibraryImport("kernel32.dll")] private static partial nuint GlobalSize(nint mem);

    [LibraryImport("shell32.dll", EntryPoint = "DragQueryFileW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint DragQueryFile(nint hDrop, uint iFile, char* lpszFile, uint cch);

    [LibraryImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    public static partial nint SendMessageTimeout(nint hwnd, uint msg, nuint wParam, nint lParam, uint fuFlags, uint uTimeout, out nuint lpdwResult);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial uint SendInput(uint nInputs, INPUT* pInputs, int cbSize);

    [LibraryImport("user32.dll")]
    public static partial nint WindowFromPoint(POINT point);

    [LibraryImport("user32.dll")]
    public static partial nint GetAncestor(nint hwnd, uint gaFlags);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static partial nint SetWindowsHookEx(int idHook, delegate* unmanaged[Stdcall]<int, nint, nint, nint> lpfn, nint hmod, uint dwThreadId);

    [LibraryImport("user32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWindowsHookEx(nint hhk);

    [LibraryImport("user32.dll")]
    private static partial nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandle(string? lpModuleName);

    public static ReadResult Read(nint hwnd, out string? text, out byte[]? dib, out string[]? files)
    {
        text = null; dib = null; files = null;
        bool hasExclude = IsClipboardFormatAvailable(FmtExclude);
        bool hasViewerIgnore = IsClipboardFormatAvailable(FmtViewerIgnore);
        if (ClipboardSensitivityFilter.ShouldIgnore(hasExclude, hasViewerIgnore, null)) return ReadResult.Skip;

        bool hasText = IsClipboardFormatAvailable(CF_UNICODETEXT);
        bool hasDib = IsClipboardFormatAvailable(CF_DIB);
        bool hasDrop = IsClipboardFormatAvailable(CF_HDROP);
        if (!hasText && !hasDib && !hasDrop) return ReadResult.Skip;

        if (!OpenClipboard(hwnd)) return ReadResult.Busy;
        try
        {
            int? canInclude = ReadHistoryFlag();
            if (ClipboardSensitivityFilter.ShouldIgnore(hasExclude, hasViewerIgnore, canInclude)) return ReadResult.Skip;
            if (hasText) text = ReadText();
            else if (hasDrop) files = ReadDropFiles();
            else dib = ReadDib();
            return text is null && dib is null && (files is null || files.Length == 0) ? ReadResult.Skip : ReadResult.Ok;
        }
        finally { CloseClipboard(); }
    }

    static int? ReadHistoryFlag()
    {
        if (!IsClipboardFormatAvailable(FmtHistory)) return null;
        var h = GetClipboardData(FmtHistory);
        if (h == 0 || GlobalSize(h) < 4) return null;
        var p = GlobalLock(h);
        if (p == 0) return null;
        try { return *(int*)p; } finally { GlobalUnlock(h); }
    }

    static string? ReadText()
    {
        var h = GetClipboardData(CF_UNICODETEXT);
        if (h == 0) return null;
        int max = (int)Math.Min(GlobalSize(h) / 2, MaxChars + 1);
        var p = GlobalLock(h);
        if (p == 0) return null;
        try
        {
            var span = new ReadOnlySpan<char>((void*)p, max);
            int len = span.IndexOf('\0');
            if (len < 0) len = max;
            return len > MaxChars ? null : new string(span[..len]);
        }
        finally { GlobalUnlock(h); }
    }

    static string[]? ReadDropFiles()
    {
        var h = GetClipboardData(CF_HDROP);
        if (h == 0) return null;
        var p = GlobalLock(h);
        if (p == 0) return null;
        try
        {
            uint count = DragQueryFile(p, 0xFFFFFFFF, null, 0);
            if (count == 0 || count > 32) return null;
            var list = new List<string>((int)count);
            var buf = stackalloc char[1024];
            for (uint i = 0; i < count; i++)
            {
                uint len = DragQueryFile(p, i, buf, 1024);
                if (len > 0 && len < 1024) list.Add(new string(buf, 0, (int)len));
            }
            return list.Count > 0 ? list.ToArray() : null;
        }
        finally { GlobalUnlock(h); }
    }

    static byte[]? ReadDib()
    {
        var h = GetClipboardData(CF_DIB);
        if (h == 0) return null;
        long size = (long)GlobalSize(h);
        if (size < 40 || size > MaxDibBytes) return null;
        var p = GlobalLock(h);
        if (p == 0) return null;
        try { return new ReadOnlySpan<byte>((void*)p, (int)size).ToArray(); } finally { GlobalUnlock(h); }
    }

    public static bool WriteText(nint hwnd, string text) =>
        Write(hwnd, CF_UNICODETEXT, (text.Length + 1) * 2, p =>
        {
            text.AsSpan().CopyTo(new Span<char>((void*)p, text.Length));
            ((char*)p)[text.Length] = '\0';
        });

    public static bool WriteDib(nint hwnd, byte[] dib) =>
        Write(hwnd, CF_DIB, dib.Length, p => dib.CopyTo(new Span<byte>((void*)p, dib.Length)));

    static bool Write(nint hwnd, uint format, int bytes, Action<nint> fill)
    {
        bool opened = false;
        for (int i = 0; i < 6 && !(opened = OpenClipboard(hwnd)); i++) Thread.Sleep(10);
        if (!opened) return false;
        try
        {
            EmptyClipboard();
            var mem = GlobalAlloc(GMEM_MOVEABLE, (nuint)bytes);
            if (mem == 0) return false;
            var p = GlobalLock(mem);
            if (p == 0) { GlobalFree(mem); return false; }
            fill(p);
            GlobalUnlock(mem);
            if (SetClipboardData(format, mem) != 0) return true;
            GlobalFree(mem);
            return false;
        }
        finally { CloseClipboard(); }
    }

    /// <summary>Sends synthetic Ctrl+V via Win32 SendInput.</summary>
    public static bool SendCtrlV()
    {
        var inputs = stackalloc INPUT[4];
        inputs[0] = KeyInput(VK_CONTROL, 0);
        inputs[1] = KeyInput(VK_V, 0);
        inputs[2] = KeyInput(VK_V, KEYEVENTF_KEYUP);
        inputs[3] = KeyInput(VK_CONTROL, KEYEVENTF_KEYUP);
        return SendInput(4, inputs, sizeof(INPUT)) == 4;
    }

    static INPUT KeyInput(ushort vk, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        u = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, dwFlags = flags } },
    };

    public static bool IsPointInCurrentProcessWindow(int x, int y)
    {
        var hwnd = WindowFromPoint(new POINT { X = x, Y = y });
        if (hwnd == 0) return false;
        var root = GetAncestor(hwnd, 2); // GA_ROOT
        if (root != 0) hwnd = root;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    public static bool IsFullscreenAppActive()
    {
        if (Native.SHQueryUserNotificationState(out var state) == 0
            && state is Native.QUNS_RUNNING_D3D_FULL_SCREEN or Native.QUNS_PRESENTATION_MODE or Native.QUNS_BUSY)
            return true;

        var fg = Native.GetForegroundWindow();
        if (fg == 0 || !Native.IsWindowVisible(fg)) return false;
        Native.GetWindowThreadProcessId(fg, out var pid);
        if (pid == (uint)Environment.ProcessId) return false;
        var cls = Native.ClassNameOf(fg);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
        if (!Native.GetWindowRect(fg, out var r)) return false;
        var mon = Native.MonitorFromWindow(fg, 2); // MONITOR_DEFAULTTONEAREST
        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!Native.GetMonitorInfo(mon, ref mi)) return false;
        return r.Left <= mi.rcMonitor.Left && r.Top <= mi.rcMonitor.Top && r.Right >= mi.rcMonitor.Right && r.Bottom >= mi.rcMonitor.Bottom;
    }

    // ---------- WH_MOUSE_LL ----------

    public const int WH_MOUSE_LL = 14;
    public const int WM_MOUSEMOVE = 0x0200;
    public const int WM_LBUTTONDOWN = 0x0201;
    public const int WM_RBUTTONDOWN = 0x0204;
    public const int WM_RBUTTONUP = 0x0205;
    public const int WM_MBUTTONDOWN = 0x0207;
    public const int WM_MBUTTONUP = 0x0208;
    public const uint LLMHF_INJECTED = 0x00000001;

    internal sealed class LowLevelMouseHook : IDisposable
    {
        static LowLevelMouseHook? _active;
        readonly Func<int, POINT, uint, bool> _handler;
        nint _hook;

        public LowLevelMouseHook(Func<int, POINT, uint, bool> handler)
        {
            _handler = handler;
        }

        public bool IsInstalled => _hook != 0;

        public void Install()
        {
            if (_hook != 0) return;
            _active = this;
            using var cur = Process.GetCurrentProcess();
            using var mod = cur.MainModule;
            nint hMod = mod is not null ? GetModuleHandle(mod.ModuleName) : 0;
            _hook = SetWindowsHookEx(WH_MOUSE_LL, &HookProc, hMod, 0);
        }

        public void Uninstall()
        {
            if (_hook == 0) return;
            UnhookWindowsHookEx(_hook);
            _hook = 0;
            if (_active == this) _active = null;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        static nint HookProc(int nCode, nint wParam, nint lParam)
        {
            var inst = _active;
            if (nCode >= 0 && inst is not null && lParam != 0)
            {
                try
                {
                    var s = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    if ((s.flags & LLMHF_INJECTED) == 0 && inst._handler((int)wParam, s.pt, s.flags))
                        return 1; // swallow only when explicitly requested (e.g. trailing WM_RBUTTONUP after Quick Paste opened)
                }
                catch { }
            }
            return CallNextHookEx(inst?._hook ?? 0, nCode, wParam, lParam);
        }

        public void Dispose() => Uninstall();
    }
}
