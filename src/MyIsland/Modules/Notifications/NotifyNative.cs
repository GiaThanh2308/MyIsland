using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyIsland.Core;

namespace MyIsland.Modules.Notifications;

/// <summary>Finds the window a "focus" action should bring forward and activates it.</summary>
internal static class WindowFinder
{
    const int GWL_EXSTYLE = -20, GW_OWNER = 4, SW_RESTORE = 9;
    const long WS_EX_TOOLWINDOW = 0x80;
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    delegate bool EnumProc(nint hwnd, nint lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, nint lParam);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern nint GetWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] static extern int GetWindowTextLengthW(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("kernel32.dll")] static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(nint process, int infoClass, ref PROCESS_BASIC_INFORMATION info, int size, out int returned);

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_BASIC_INFORMATION { public nint ExitStatus, PebBase, AffinityMask, BasePriority, Pid, ParentPid; }

    /// <summary>
    /// The topmost main window of <paramref name="pid"/> or of its nearest ancestor that has one. A hook or script usually runs in a
    /// windowless shell, so the walk ends at its terminal or editor. Returns 0 when nothing is found.
    /// </summary>
    public static nint Find(int pid)
    {
        var id = (uint)pid;
        for (var hop = 0; hop < 8 && id > 4; hop++)
        {
            var h = MainWindow(id);
            if (h != 0) return h;
            id = Parent(id);
        }
        return 0;
    }

    static nint MainWindow(uint pid)
    {
        nint found = 0;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var owner);
            if (owner != pid || !IsWindowVisible(h) || GetWindow(h, GW_OWNER) != 0 || GetWindowTextLengthW(h) == 0) return true;
            if ((GetWindowLongPtr(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            found = h;
            return false;
        }, 0);
        return found;
    }

    static uint Parent(uint pid)
    {
        var p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (p == 0) return 0;
        try
        {
            var info = new PROCESS_BASIC_INFORMATION();
            return NtQueryInformationProcess(p, 0, ref info, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) == 0 ? (uint)info.ParentPid : 0;
        }
        finally { CloseHandle(p); }
    }

    /// <summary>Call from a click handler: Windows lets the process that received the last input set the foreground window.</summary>
    public static bool Focus(nint hwnd)
    {
        if (!IsWindow(hwnd)) return false;
        ShowWindow(hwnd, IsIconic(hwnd) ? SW_RESTORE : 5 /* SW_SHOW */);
        return SetForegroundWindow(hwnd);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowTextW(nint hwnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")]
    static extern uint GetDpiForWindow(nint hwnd);

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    /// <summary>
    /// Finds a visible or minimized top-level window belonging to the specified chat app (by process name or window title)
    /// and brings it forward using ShowWindow + SetForegroundWindow.
    /// </summary>
    public static bool FocusChatApp(string chatAppId, string appName, IReadOnlyList<string>? extraTerms = null)
    {
        var selfPid = (uint)Environment.ProcessId;
        var procHints = ProcessHints(chatAppId, appName, extraTerms);
        var titleHints = TitleHints(chatAppId, appName, extraTerms);
        nint bestHwnd = 0;
        var bestScore = 0;

        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || GetWindow(h, GW_OWNER) != 0) return true;
            var titleLen = GetWindowTextLengthW(h);
            if (titleLen <= 0) return true;
            GetWindowThreadProcessId(h, out var pid);
            if (pid == 0 || pid == selfPid) return true;
            if ((GetWindowLongPtr(h, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;

            var procName = ProcessName(pid);
            if (procName.Length == 0) return true;

            // Avoid picking a small Electron notification popup window instead of the main chat window.
            if (GetWindowRect(h, out var rect))
            {
                uint dpi = 96;
                try { dpi = Math.Max(96, GetDpiForWindow(h)); } catch { }
                var wDip = (rect.Right - rect.Left) * 96.0 / dpi;
                var hDip = (rect.Bottom - rect.Top) * 96.0 / dpi;
                if (wDip is >= 200 and <= 580 && hDip is >= 48 and <= 240) return true;
            }

            var title = WindowTitle(h, titleLen);
            var score = 0;
            if (procHints.Any(p => procName.Equals(p, StringComparison.OrdinalIgnoreCase))) score = 100;
            else if (procHints.Any(p => procName.Contains(p, StringComparison.OrdinalIgnoreCase))) score = 80;
            else if (procName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) &&
                     titleHints.Any(t => title.Contains(t, StringComparison.OrdinalIgnoreCase))) score = 70;
            else if ((procName is "msedge" or "chrome" or "brave" or "firefox" or "opera" or "coccoc") &&
                     titleHints.Any(t => title.Contains(t, StringComparison.OrdinalIgnoreCase))) score = 50;
            else if (titleHints.Any(t => title.Equals(t, StringComparison.OrdinalIgnoreCase))) score = 40;

            if (score > bestScore)
            {
                bestScore = score;
                bestHwnd = h;
                if (score == 100) return false;
            }
            return true;
        }, 0);

        if (bestHwnd != 0 && Focus(bestHwnd)) return true;

        // If the app (e.g. Zalo) is minimized to tray with no visible main window, launching its exe brings it forward.
        var exe = FindRunningAppExe(chatAppId, appName, extraTerms);
        if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
        {
            try
            {
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
                return true;
            }
            catch { }
        }
        return false;
    }

    /// <summary>Returns the running executable path for a chat app if currently open, so we can reuse its shell icon.</summary>
    public static string? FindRunningAppExe(string chatAppId, string appName, IReadOnlyList<string>? extraTerms = null)
    {
        var procHints = ProcessHints(chatAppId, appName, extraTerms);
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            try
            {
                if (!procHints.Any(h => p.ProcessName.Equals(h, StringComparison.OrdinalIgnoreCase) || p.ProcessName.Contains(h, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)p.Id);
                if (hProc == 0) continue;
                try
                {
                    var sb = new StringBuilder(512);
                    var len = sb.Capacity;
                    if (QueryFullProcessImageNameW(hProc, 0, sb, ref len) && len > 0) return sb.ToString();
                }
                finally { CloseHandle(hProc); }
            }
            catch { }
            finally { p.Dispose(); }
        }
        return null;
    }

    static string ProcessName(uint pid)
    {
        var p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (p == 0) return "";
        try
        {
            var sb = new StringBuilder(260);
            var len = sb.Capacity;
            if (!QueryFullProcessImageNameW(p, 0, sb, ref len) || len <= 0) return "";
            return Path.GetFileNameWithoutExtension(sb.ToString());
        }
        finally { CloseHandle(p); }
    }

    static string WindowTitle(nint hwnd, int len)
    {
        var sb = new StringBuilder(Math.Min(len + 1, 256));
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    static string[] ProcessHints(string id, string appName, IReadOnlyList<string>? extra)
    {
        var list = new List<string>();
        switch (id.ToLowerInvariant())
        {
            case "zalo": list.Add("Zalo"); break;
            case "messenger": list.Add("Messenger"); break;
            case "telegram": list.AddRange(["Telegram", "Unigram", "AyuGram"]); break;
            case "discord": list.AddRange(["Discord", "DiscordPTB", "DiscordCanary"]); break;
            case "teams": list.AddRange(["ms-teams", "Teams"]); break;
            case "whatsapp": list.AddRange(["WhatsApp", "WhatsApp.Root"]); break;
        }
        if (!string.IsNullOrWhiteSpace(appName)) list.Add(appName.Replace(" ", "", StringComparison.Ordinal));
        if (extra is not null) list.AddRange(extra.Where(x => !string.IsNullOrWhiteSpace(x)));
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    static string[] TitleHints(string id, string appName, IReadOnlyList<string>? extra)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(appName)) list.Add(appName);
        if (!string.IsNullOrWhiteSpace(id)) list.Add(id);
        if (extra is not null) list.AddRange(extra.Where(x => !string.IsNullOrWhiteSpace(x)));
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

/// <summary>Resolves the <c>icon</c> field: a glyph name, an image file, an AUMID (FOLDERID_AppsFolder), or an exe/shortcut whose high-res shell icon is used. Results are frozen and cached.</summary>
internal static class NotifyIcons
{
    public const string Bell = "", Dismiss = "";
    const int Size = 64, SIIGBF_ICONONLY = 0x4, SIIGBF_RESIZETOFIT = 0x0;
    const uint SHGFI_SYSICONINDEX = 0x4000;
    const int SHIL_EXTRALARGE = 2, SHIL_JUMBO = 4, ILD_TRANSPARENT = 0x1;
    const long MaxImageBytes = 4 << 20;
    static readonly Guid FOLDERID_AppsFolder = new("1e87508d-89c2-42f0-8a7e-645a0f50ca58");
    static readonly Guid IID_IShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    static readonly Guid IID_IShellItemImageFactory = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");
    static readonly Guid IID_IImageList = new("46eb5926-582e-4017-9fdf-e8998daa0950");

    public static readonly IReadOnlyDictionary<string, string> Glyphs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["bell"] = Bell, ["info"] = "", ["success"] = "", ["check"] = "", ["warning"] = "", ["error"] = "",
        ["chat"] = "", ["code"] = "", ["link"] = "", ["clock"] = "", ["download"] = "", ["bolt"] = "",
        ["person"] = "", ["folder"] = "", ["globe"] = "", ["mail"] = "", ["play"] = "", ["build"] = "",
    };

    static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".ico", ".webp"];
    static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, ImageSource?> AppIconCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, string?> AppNameCache = new(StringComparer.OrdinalIgnoreCase);

    public static string LevelGlyph(NoteLevel level) => Glyphs[level switch { NoteLevel.Success => "success", NoteLevel.Warning => "warning", NoteLevel.Error => "error", _ => "bell" }];

    public static bool IsImageFileSpec(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec) || Glyphs.ContainsKey(spec)) return false;
        var ext = Path.GetExtension(spec);
        return ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)
            || ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase)
            || ext.Length == 0;
    }

    /// <summary>Any thread. Null for a glyph name, a missing file or anything unreadable. Only local drive paths: a UNC path would make Windows sign in to a remote server.</summary>
    public static async Task<ImageSource?> LoadAsync(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec) || Glyphs.ContainsKey(spec)) return null;
        if (Cache.TryGetValue(spec, out var hit)) return hit;
        ImageSource? img = null;
        try
        {
            if (spec.Length > 3 && spec[1] == ':' && Path.IsPathFullyQualified(spec) && File.Exists(spec))
            {
                var ext = Path.GetExtension(spec);
                if (ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    img = LoadImage(spec);
                else if (ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase) || ext.Length == 0)
                    img = LoadImage(spec); // Chrome Notification Resources stores PNG/JPEG payloads as .tmp
                else
                    img = await ShellExeIconAsync(spec) ?? await ShellIconAsync(spec);
            }
        }
        catch (Exception ex) { Log.Warn($"Notification icon '{spec}' unreadable", ex); }
        if (Cache.Count > 128) Cache.Clear();
        Cache[spec] = img;
        return img;
    }

    /// <summary>
    /// Resolves a high-resolution app icon in priority order:
    /// 1) Valid local image in toast XML payload (including .tmp),
    /// 2) Windows Shell FOLDERID_AppsFolder icon by AppUserModelId,
    /// 3) High-res Win32 exe icon (SHGetImageList SHIL_JUMBO/SHIL_EXTRALARGE).
    /// Cached in RAM by AUMID / exe path.
    /// </summary>
    public static async Task<ImageSource?> ResolveChatIconAsync(
        string? iconSpec,
        string? rawAppId,
        string? appId,
        string? appName,
        string? exePath,
        IReadOnlyList<string>? terms)
    {
        if (!string.IsNullOrWhiteSpace(iconSpec))
        {
            var payloadImg = await LoadAsync(iconSpec);
            if (payloadImg is not null) return payloadImg;
        }

        foreach (var candidateAumid in CandidateAumids(rawAppId, appId))
        {
            var cacheKey = $"aumid:{candidateAumid}";
            if (AppIconCache.TryGetValue(cacheKey, out var cachedAumid))
            {
                if (cachedAumid is not null) return cachedAumid;
                continue;
            }
            var icon = await AppsFolderIconAsync(candidateAumid);
            if (AppIconCache.Count > 128) AppIconCache.Clear();
            AppIconCache[cacheKey] = icon;
            if (icon is not null) return icon;
        }

        var resolvedExe = !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath)
            ? exePath
            : WindowFinder.FindRunningAppExe(appId ?? "", appName ?? "", terms);
        if (!string.IsNullOrWhiteSpace(resolvedExe) && File.Exists(resolvedExe))
        {
            var cacheKey = $"exe:{resolvedExe}";
            if (AppIconCache.TryGetValue(cacheKey, out var cachedExe))
                return cachedExe;
            var icon = await ShellExeIconAsync(resolvedExe) ?? await ShellIconAsync(resolvedExe);
            if (AppIconCache.Count > 128) AppIconCache.Clear();
            AppIconCache[cacheKey] = icon;
            if (icon is not null) return icon;
        }

        return null;
    }

    /// <summary>
    /// Resolves a clean human-friendly display name using IShellItem.GetDisplayName(SIGDN_NORMALDISPLAY)
    /// from FOLDERID_AppsFolder or FileVersionInfo.ProductName on the exe, cached in RAM.
    /// </summary>
    public static string? ResolveFriendlyAppName(string? aumid, string? exePath = null)
    {
        var key = !string.IsNullOrWhiteSpace(aumid) ? $"aumid:{aumid.Trim()}"
            : !string.IsNullOrWhiteSpace(exePath) ? $"exe:{exePath.Trim()}"
            : null;
        if (key is null) return null;
        if (AppNameCache.TryGetValue(key, out var hit)) return hit;

        string? resolved = null;
        if (!string.IsNullOrWhiteSpace(aumid))
            resolved = GetAppsFolderDisplayName(aumid.Trim());

        if (string.IsNullOrWhiteSpace(resolved) && !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            resolved = GetExeProductName(exePath);

        if (AppNameCache.Count > 128) AppNameCache.Clear();
        AppNameCache[key] = resolved;
        return resolved;
    }

    static IEnumerable<string> CandidateAumids(string? rawAppId, string? appId)
    {
        if (!string.IsNullOrWhiteSpace(rawAppId)) yield return rawAppId.Trim();
        if (!string.IsNullOrWhiteSpace(appId))
        {
            var id = appId.Trim();
            if (!string.Equals(id, rawAppId?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                if (id.Equals("zalo", StringComparison.OrdinalIgnoreCase))
                    yield return "com.vng.zalo";
                else if (id.Equals("discord", StringComparison.OrdinalIgnoreCase))
                    yield return "com.squirrel.Discord.Discord";
                else if (id.Contains('!') || id.Contains('.'))
                    yield return id;
            }
        }
    }

    static string? GetExeProductName(string exePath)
    {
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(exePath);
            if (!string.IsNullOrWhiteSpace(vi.ProductName)) return vi.ProductName.Trim();
            if (!string.IsNullOrWhiteSpace(vi.FileDescription)) return vi.FileDescription.Trim();
            return Path.GetFileNameWithoutExtension(exePath);
        }
        catch { return null; }
    }

    static string? GetAppsFolderDisplayName(string aumid)
    {
        try
        {
            var appsFolder = FOLDERID_AppsFolder;
            var iid = IID_IShellItem;
            if (SHCreateItemInKnownFolder(ref appsFolder, 0, aumid, ref iid, out var obj) != 0 || obj is null)
                return null;
            try
            {
                var item = (IShellItem)obj;
                if (item.GetDisplayName(0 /* SIGDN_NORMALDISPLAY */, out var psz) == 0 && psz != 0)
                {
                    try { return Marshal.PtrToStringUni(psz)?.Trim(); }
                    finally { Marshal.FreeCoTaskMem(psz); }
                }
            }
            finally { Marshal.ReleaseComObject(obj); }
        }
        catch { }
        return null;
    }

    static ImageSource? LoadImage(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= 0 || fi.Length > MaxImageBytes) return null;
            byte[] bytes;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                bytes = new byte[fs.Length];
                var read = 0;
                while (read < bytes.Length)
                {
                    var n = fs.Read(bytes, read, bytes.Length - read);
                    if (n == 0) break;
                    read += n;
                }
                if (read == 0) return null;
                if (read != bytes.Length) bytes = bytes[..read];
            }
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.DecodePixelWidth = Size;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public ushort bmPlanes, bmBitsPixel; public nint bmBits; }
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFOW
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint pbc, ref Guid bhid, ref Guid riid, out nint ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out nint ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out nint hbitmap);
    }

    [ComImport, Guid("46eb5926-582e-4017-9fdf-e8998daa0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IImageList
    {
        [PreserveSig] int Add(nint hbmImage, nint hbmMask, out int pi);
        [PreserveSig] int ReplaceIcon(int i, nint hicon, out int pi);
        [PreserveSig] int SetOverlayImage(int iImage, int iOverlay);
        [PreserveSig] int Replace(int i, nint hbmImage, nint hbmMask);
        [PreserveSig] int AddMasked(nint hbmImage, uint crMask, out int pi);
        [PreserveSig] int Draw(nint pimldp);
        [PreserveSig] int Remove(int i);
        [PreserveSig] int GetIcon(int i, int flags, out nint picon);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHCreateItemFromParsingName(string path, nint pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHCreateItemInKnownFolder(ref Guid kfid, uint dwKFFlags, string? pszItem, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern nint SHGetFileInfoW(string pszPath, uint dwFileAttributes, ref SHFILEINFOW psfi, uint cbFileInfo, uint uFlags);
    [DllImport("shell32.dll")]
    static extern int SHGetImageList(int iImageList, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IImageList ppv);
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint hIcon);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")] static extern int GetObject(nint hgdiobj, int cbBuffer, out BITMAP lpvObject);
    [DllImport("user32.dll")] static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("gdi32.dll")] static extern int GetDIBits(nint hdc, nint hbm, uint start, uint lines, byte[] lpvBits, ref BITMAPINFOHEADER lpbmi, uint usage);

    static Task<ImageSource?> RunStaAsync(Func<ImageSource?> work)
    {
        var tcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            try { tcs.SetResult(work()); }
            catch (Exception ex) { Log.Warn("Shell icon extraction failed", ex); tcs.TrySetResult(null); }
        }) { IsBackground = true, Name = "MyIsland.NotifyIcon" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return tcs.Task;
    }

    static Task<ImageSource?> AppsFolderIconAsync(string aumid) => RunStaAsync(() =>
    {
        nint hbm = 0;
        object? obj = null;
        try
        {
            var appsFolder = FOLDERID_AppsFolder;
            var iid = IID_IShellItemImageFactory;
            if (SHCreateItemInKnownFolder(ref appsFolder, 0, aumid, ref iid, out obj) != 0 || obj is not IShellItemImageFactory f)
                return null;
            var sz = new SIZE { cx = Size, cy = Size };
            if ((f.GetImage(sz, SIIGBF_ICONONLY, out hbm) != 0 || hbm == 0)
                && (f.GetImage(sz, SIIGBF_RESIZETOFIT, out hbm) != 0 || hbm == 0))
                return null;
            return HBitmapToBitmapSource(hbm);
        }
        finally
        {
            if (hbm != 0) DeleteObject(hbm);
            if (obj is not null) Marshal.ReleaseComObject(obj);
        }
    });

    static Task<ImageSource?> ShellExeIconAsync(string exePath) => RunStaAsync(() =>
    {
        var shfi = new SHFILEINFOW();
        if (SHGetFileInfoW(exePath, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFOW>(), SHGFI_SYSICONINDEX) == 0)
            return null;

        var jumbo = TryGetImageListIcon(shfi.iIcon, SHIL_JUMBO, checkCornerQuirk: true);
        if (jumbo is not null) return jumbo;
        return TryGetImageListIcon(shfi.iIcon, SHIL_EXTRALARGE, checkCornerQuirk: false);
    });

    static ImageSource? TryGetImageListIcon(int iconIndex, int shil, bool checkCornerQuirk)
    {
        var iid = IID_IImageList;
        if (SHGetImageList(shil, ref iid, out var list) != 0 || list is null) return null;
        nint hIcon = 0;
        try
        {
            if (list.GetIcon(iconIndex, ILD_TRANSPARENT, out hIcon) != 0 || hIcon == 0) return null;
            var raw = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            if (checkCornerQuirk && raw.PixelWidth >= 128 && IsTopLeftCornerOnly(raw))
                return null;

            BitmapSource result = raw;
            if (raw.PixelWidth > Size || raw.PixelHeight > Size)
            {
                var scale = Math.Min((double)Size / raw.PixelWidth, (double)Size / raw.PixelHeight);
                var tb = new TransformedBitmap(raw, new ScaleTransform(scale, scale));
                tb.Freeze();
                result = tb;
            }
            else
            {
                result.Freeze();
            }
            return result;
        }
        finally
        {
            if (hIcon != 0) DestroyIcon(hIcon);
            Marshal.ReleaseComObject(list);
        }
    }

    static bool IsTopLeftCornerOnly(BitmapSource bmp)
    {
        try
        {
            var src = bmp.Format == PixelFormats.Pbgra32 || bmp.Format == PixelFormats.Bgra32
                ? bmp
                : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
            int w = src.PixelWidth, h = src.PixelHeight;
            var stride = w * 4;
            var pixels = new byte[stride * h];
            src.CopyPixels(pixels, stride, 0);
            for (var y = 0; y < h; y += 8)
            {
                for (var x = 0; x < w; x += 8)
                {
                    if (x < 64 && y < 64) continue;
                    if (pixels[y * stride + x * 4 + 3] > 8) return false;
                }
            }
            return true;
        }
        catch { return false; }
    }

    /// <summary>IShellItemImageFactory needs an STA thread: a short-lived one per uncached icon.</summary>
    static Task<ImageSource?> ShellIconAsync(string path) => RunStaAsync(() =>
    {
        nint hbm = 0;
        IShellItemImageFactory? f = null;
        try
        {
            var iid = IID_IShellItemImageFactory;
            if (SHCreateItemFromParsingName(path, 0, ref iid, out f) != 0 || f.GetImage(new SIZE { cx = Size, cy = Size }, SIIGBF_ICONONLY, out hbm) != 0 || hbm == 0)
                return null;
            return HBitmapToBitmapSource(hbm);
        }
        finally
        {
            if (hbm != 0) DeleteObject(hbm);
            if (f is not null) Marshal.ReleaseComObject(f);
        }
    });

    static BitmapSource? HBitmapToBitmapSource(nint hbm)
    {
        if (GetObject(hbm, Marshal.SizeOf<BITMAP>(), out var bm) != 0 && bm.bmWidth > 0 && bm.bmHeight > 0 && bm.bmBitsPixel == 32)
        {
            var w = bm.bmWidth;
            var h = bm.bmHeight;
            var pixels = new byte[w * h * 4];
            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h, // top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0, // BI_RGB
            };
            var hdc = GetDC(0);
            try
            {
                if (GetDIBits(hdc, hbm, 0, (uint)h, pixels, ref bmi, 0) > 0)
                {
                    var hasAlpha = false;
                    for (var i = 3; i < pixels.Length; i += 4)
                    {
                        if (pixels[i] != 0) { hasAlpha = true; break; }
                    }
                    var fmt = hasAlpha ? PixelFormats.Pbgra32 : PixelFormats.Bgr32;
                    var bs = BitmapSource.Create(w, h, 96, 96, fmt, null, pixels, w * 4);
                    bs.Freeze();
                    return bs;
                }
            }
            finally { ReleaseDC(0, hdc); }
        }
        var fallback = Imaging.CreateBitmapSourceFromHBitmap(hbm, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        fallback.Freeze();
        return fallback;
    }
}

/// <summary>The HTTP bearer token in Windows Credential Manager (generic credential "MyIsland/Notify"). Secrets never go in JSON.</summary>
internal static partial class NotifyToken
{
    const string Target = "MyIsland/Notify";
    const uint Generic = 1, PersistLocalMachine = 2;

    [StructLayout(LayoutKind.Sequential)]
    struct CREDENTIAL
    {
        public uint Flags, Type;
        public nint TargetName, Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist, AttributeCount;
        public nint Attributes, TargetAlias, UserName;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredRead(string target, uint type, uint flags, out nint credential);

    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWrite(ref CREDENTIAL credential, uint flags);

    [LibraryImport("advapi32.dll")]
    private static partial void CredFree(nint buffer);

    /// <summary>The stored token; a new one is generated and stored when none exists or <paramref name="renew"/> is set.</summary>
    public static string Get(bool renew = false)
    {
        if (!renew && Read() is { Length: > 0 } t) return t;
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        if (!Write(token)) Log.Warn("Notification token could not be stored; it changes on every start");
        return token;
    }

    public static bool Matches(string expected, string given) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given));

    static string? Read()
    {
        if (!CredRead(Target, Generic, 0, out var p)) return null;
        try
        {
            var c = Marshal.PtrToStructure<CREDENTIAL>(p);
            return c.CredentialBlobSize == 0 ? null : Marshal.PtrToStringUni(c.CredentialBlob, (int)c.CredentialBlobSize / 2);
        }
        finally { CredFree(p); }
    }

    static bool Write(string token)
    {
        nint blob = Marshal.StringToHGlobalUni(token), name = Marshal.StringToHGlobalUni(Target), user = Marshal.StringToHGlobalUni("MyIsland");
        try
        {
            var c = new CREDENTIAL { Type = Generic, TargetName = name, CredentialBlob = blob, CredentialBlobSize = (uint)(token.Length * 2), Persist = PersistLocalMachine, UserName = user };
            return CredWrite(ref c, 0);
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(blob);
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(user);
        }
    }
}
