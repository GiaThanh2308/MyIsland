using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Media.Control;

namespace MyIsland.Modules.Stats;

internal enum FpsTargetMode { Idle, Game, Video }

internal readonly record struct FpsTarget(nint Window, uint ForegroundPid, uint RenderPid, FpsTargetMode Mode, bool Browser);

/// <summary>Resolves the foreground window only when its identity changes.</summary>
internal static partial class FpsTargetResolver
{
    static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
        { "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "coccoc" };
    static readonly HashSet<string> Players = new(StringComparer.OrdinalIgnoreCase)
        { "vlc", "mpv", "potplayermini64", "mpc-hc64", "mpc-be64", "microsoft.media.player", "video.ui", "wmplayer" };
    static readonly HashSet<string> Shell = new(StringComparer.OrdinalIgnoreCase)
        { "explorer", "shellexperiencehost", "searchhost", "searchapp", "dwm", "startmenuexperiencehost", "myisland" };
    static readonly HashSet<string> Office = new(StringComparer.OrdinalIgnoreCase)
        { "winword", "excel", "powerpnt", "outlook", "notepad", "write", "mspaint", "code" };

    [LibraryImport("user32.dll")] internal static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")] private static partial uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static unsafe partial bool EnumChildWindows(nint hwnd, delegate* unmanaged[Stdcall]<nint, nint, int> callback, nint data);

    internal static (nint Window, uint Pid) Foreground()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0) return default;
        GetWindowThreadProcessId(hwnd, out var pid);
        return (hwnd, pid);
    }

    internal static unsafe FpsTarget Resolve(nint hwnd, uint pid)
    {
        if (hwnd == 0 || pid == 0 || pid == Environment.ProcessId) return new(hwnd, pid, 0, FpsTargetMode.Idle, false);
        var name = ProcessName(pid);
        if (name.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            uint* child = stackalloc uint[2] { 0, pid };
            EnumChildWindows(hwnd, &FindChild, (nint)child);
            if (child[0] != 0) { pid = child[0]; name = ProcessName(pid); }
        }
        if (name.Length == 0 || Shell.Contains(name)) return new(hwnd, pid, 0, FpsTargetMode.Idle, false);
        if (Browsers.Contains(name))
            return new(hwnd, pid, name.Equals("firefox", StringComparison.OrdinalIgnoreCase) ? pid : FindGpuChild(pid, name), FpsTargetMode.Idle, true);
        var mode = Players.Contains(name) ? FpsTargetMode.Video : Office.Contains(name) ? FpsTargetMode.Idle : FpsTargetMode.Game;
        return new(hwnd, pid, pid, mode, false);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    static unsafe int FindChild(nint hwnd, nint data)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        unsafe
        {
            var pair = (uint*)data;
            if (pid != 0 && pid != pair[1] && pid != Environment.ProcessId) { pair[0] = pid; return 0; }
        }
        return 1;
    }

    static string ProcessName(uint pid)
    {
        try { using var p = Process.GetProcessById((int)pid); return p.ProcessName; }
        catch (Exception) { return ""; }
    }

    internal static string NameFor(uint pid) => ProcessName(pid);

    // Enumerate the browser's descendants using the documented process snapshot API.
    // Query only the process command line through a limited-information handle.
    static unsafe uint FindGpuChild(uint parent, string name)
    {
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == -1) return parent;
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            var descendants = new HashSet<uint> { parent };
            var entries = new List<(uint Pid, uint Parent, string Name)>();
            if (Process32FirstW(snapshot, ref entry)) do
            {
                char* exe = entry.Exe;
                entries.Add((entry.Pid, entry.ParentPid, new string(exe).Replace(".exe", "", StringComparison.OrdinalIgnoreCase)));
            } while (Process32NextW(snapshot, ref entry));
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var e in entries)
                    if (descendants.Contains(e.Parent) && descendants.Add(e.Pid)) changed = true;
            }
            foreach (var e in entries)
                if (e.Pid != parent && descendants.Contains(e.Pid) && name.Equals(e.Name, StringComparison.OrdinalIgnoreCase)
                    && HasGpuType(e.Pid)) return e.Pid;
        }
        finally { CloseHandle(snapshot); }
        return parent;
    }

    static unsafe bool HasGpuType(uint pid)
    {
        var handle = OpenProcess(0x1000, false, pid);
        if (handle == 0) return false;
        try
        {
            NtQueryInformationProcess(handle, 60, 0, 0, out var length);
            if (length < 16 || length > 65536) return false;
            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (NtQueryInformationProcess(handle, 60, buffer, length, out _) != 0) return false;
                var str = (UnicodeString*)buffer;
                if (str->Buffer < buffer || (long)str->Buffer + str->Length > (long)buffer + length) return false;
                return (Marshal.PtrToStringUni(str->Buffer, str->Length / 2) ?? "").Contains("--type=gpu-process", StringComparison.OrdinalIgnoreCase);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { CloseHandle(handle); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    unsafe struct ProcessEntry
    {
        public uint Size, Usage, Pid;
        public nuint DefaultHeap;
        public uint ModuleId, Threads, ParentPid;
        public int Priority;
        public uint Flags;
        public fixed char Exe[260];
    }
    [StructLayout(LayoutKind.Sequential)] struct UnicodeString { public ushort Length, MaximumLength; public nint Buffer; }
    [LibraryImport("kernel32.dll")] private static partial nint CreateToolhelp32Snapshot(uint flags, uint pid);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool Process32FirstW(nint snapshot, ref ProcessEntry entry);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool Process32NextW(nint snapshot, ref ProcessEntry entry);
    [LibraryImport("kernel32.dll")] private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseHandle(nint handle);
    [LibraryImport("ntdll.dll")] private static partial int NtQueryInformationProcess(nint process, int infoClass, nint buffer, int size, out int length);

    internal static async Task<bool> BrowserPlaying(string process)
    {
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            return manager.GetSessions().Any(s => s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                && s.SourceAppUserModelId.Contains(process, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception) { return false; }
    }

    internal static FpsTargetMode Classify(FpsTargetMode initial, bool browser, bool playing, bool mpo, bool hasPresent) =>
        browser ? (playing || mpo ? FpsTargetMode.Video : FpsTargetMode.Idle)
        : initial == FpsTargetMode.Game && !hasPresent ? FpsTargetMode.Idle : initial;
}
