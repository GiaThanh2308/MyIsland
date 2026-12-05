using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyIsland.Core;

namespace MyIsland.Modules.Ai;

/// <summary>
/// High-resolution icon loader for .exe, .lnk, .ico, .png and shell:AppsFolder items.
/// Prioritizes SHGetImageList (SHIL_JUMBO 256x256, fallback SHIL_EXTRALARGE 48x48), IShellItemImageFactory (256x256) and PrivateExtractIcons.
/// Must run on an STA thread. Results are frozen.
/// </summary>
internal static class ShellIcons
{
    const int SIIGBF_ICONONLY = 0x4;
    const int SHIL_EXTRALARGE = 0x2; // 48x48
    const int SHIL_JUMBO = 0x4;      // 256x256
    const uint SHGFI_SYSICONINDEX = 0x00004000;
    const uint SHGFI_PIDL = 0x00000008;
    const uint ILD_TRANSPARENT = 0x00000001;

    static readonly Guid IID_IImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");

    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFO
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out nint hbitmap);
    }

    [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IImageList
    {
        [PreserveSig] int Add(nint hbmImage, nint hbmMask, ref int pi);
        [PreserveSig] int ReplaceIcon(int i, nint hicon, ref int pi);
        [PreserveSig] int SetOverlayImage(int iImage, int iOverlay);
        [PreserveSig] int Replace(int i, nint hbmImage, nint hbmMask);
        [PreserveSig] int AddMasked(nint hbmImage, int crMask, ref int pi);
        [PreserveSig] int Draw(nint pimldp);
        [PreserveSig] int Remove(int i);
        [PreserveSig] int GetIcon(int i, uint flags, out nint picon);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHCreateItemFromParsingName(string path, nint pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHParseDisplayName(string name, nint pbc, out nint ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern nint SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, int cbFileInfo, uint uFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern nint SHGetFileInfo(nint pidl, uint dwFileAttributes, ref SHFILEINFO psfi, int cbFileInfo, uint uFlags);

    [DllImport("shell32.dll")]
    static extern int SHGetImageList(int iImageList, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IImageList ppv);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint PrivateExtractIcons(string szFileName, int nIconIndex, int cxIcon, int cyIcon, [Out] nint[] phicon, [Out] uint[] piconid, uint nIcons, uint flags);

    [DllImport("user32.dll")] static extern bool DestroyIcon(nint hIcon);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("ole32.dll")] static extern void CoTaskMemFree(nint pv);

    public static ImageSource? Load(string target)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(target)) return null;

            // 1. Direct .png / .ico file
            if (File.Exists(target))
            {
                if (target.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    if (LoadDirectImage(target) is { } png) return TrimTransparentPadding(png);
                }
                else if (target.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
                {
                    if (LoadLargestIcoFrame(target) is { } ico) return TrimTransparentPadding(ico);
                }
            }

            // 2. Shell Image List SHIL_JUMBO (256x256)
            var sysIndex = GetSystemIconIndex(target);
            if (sysIndex >= 0 && LoadFromImageList(sysIndex, SHIL_JUMBO) is { } jumbo && !IsCornerPaddedSmallIcon(jumbo))
                return TrimTransparentPadding(jumbo);

            // 3. IShellItemImageFactory at 256x256 (crisp AppX/Store tile & modern exe/lnk icons)
            if (LoadFromShellItemFactory(target, 256) is { } shell256 && !IsCornerPaddedSmallIcon(shell256))
                return TrimTransparentPadding(shell256);

            // 4. Direct PE icon extraction at 256 / 128 / 64 for .exe/.dll/.ico
            if (File.Exists(target) && (target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || target.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var sz in new[] { 256, 128, 64 })
                {
                    if (ExtractLargestPeIcon(target, sz) is { } pe) return TrimTransparentPadding(pe);
                }
            }

            // 5. Fallback: SHIL_EXTRALARGE (48x48)
            if (sysIndex >= 0 && LoadFromImageList(sysIndex, SHIL_EXTRALARGE) is { } extraLarge)
                return TrimTransparentPadding(extraLarge);

            // 6. Final fallback: IShellItemImageFactory at 64x64
            return LoadFromShellItemFactory(target, 64) is { } s64 ? TrimTransparentPadding(s64) : null;
        }
        catch (Exception ex)
        {
            Log.Warn($"Icon for '{target}' failed", ex);
            return null;
        }
    }

    static BitmapSource? LoadDirectImage(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return null;
            var frame = decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
            frame.Freeze();
            return frame;
        }
        catch { return null; }
    }

    static BitmapSource? LoadLargestIcoFrame(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var decoder = new IconBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) return null;
            var best = decoder.Frames.OrderByDescending(f => f.PixelWidth * f.PixelHeight).First();
            best.Freeze();
            return best;
        }
        catch { return null; }
    }

    static int GetSystemIconIndex(string target)
    {
        nint pidl = 0;
        try
        {
            var shfi = new SHFILEINFO();
            if (SHParseDisplayName(target, 0, out pidl, 0, out _) == 0 && pidl != 0)
            {
                if (SHGetFileInfo(pidl, 0, ref shfi, Marshal.SizeOf<SHFILEINFO>(), SHGFI_PIDL | SHGFI_SYSICONINDEX) != 0)
                    return shfi.iIcon;
            }
            if (SHGetFileInfo(target, 0, ref shfi, Marshal.SizeOf<SHFILEINFO>(), SHGFI_SYSICONINDEX) != 0)
                return shfi.iIcon;
            return -1;
        }
        catch { return -1; }
        finally
        {
            if (pidl != 0) CoTaskMemFree(pidl);
        }
    }

    static BitmapSource? LoadFromImageList(int iconIndex, int imageListKind)
    {
        IImageList? imgList = null;
        nint hIcon = 0;
        try
        {
            var iid = IID_IImageList;
            if (SHGetImageList(imageListKind, ref iid, out imgList) != 0 || imgList is null) return null;
            if (imgList.GetIcon(iconIndex, ILD_TRANSPARENT, out hIcon) != 0 || hIcon == 0) return null;
            var src = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch { return null; }
        finally
        {
            if (hIcon != 0) DestroyIcon(hIcon);
            if (imgList is not null) Marshal.ReleaseComObject(imgList);
        }
    }

    static BitmapSource? LoadFromShellItemFactory(string target, int size)
    {
        nint hbm = 0;
        IShellItemImageFactory? f = null;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(target, 0, ref iid, out f) != 0) return null;
            if (f.GetImage(new SIZE { cx = size, cy = size }, SIIGBF_ICONONLY, out hbm) != 0 || hbm == 0) return null;
            var src = Imaging.CreateBitmapSourceFromHBitmap(hbm, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch { return null; }
        finally
        {
            if (hbm != 0) DeleteObject(hbm);
            if (f is not null) Marshal.ReleaseComObject(f);
        }
    }

    static BitmapSource? ExtractLargestPeIcon(string filePath, int size)
    {
        var icons = new nint[1];
        var ids = new uint[1];
        try
        {
            var count = PrivateExtractIcons(filePath, 0, size, size, icons, ids, 1, 0);
            if (count == 0 || icons[0] == 0) return null;
            var src = Imaging.CreateBitmapSourceFromHIcon(icons[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch { return null; }
        finally
        {
            if (icons[0] != 0) DestroyIcon(icons[0]);
        }
    }

    /// <summary>
    /// Detects the Windows SHIL_JUMBO artifact where a 32x32/48x48 icon is placed in the top-left corner of a 256x256 canvas
    /// with the rest of the frame completely transparent.
    /// </summary>
    static bool IsCornerPaddedSmallIcon(BitmapSource src)
    {
        var w = src.PixelWidth;
        var h = src.PixelHeight;
        if (w < 128 || h < 128 || src.Format.BitsPerPixel != 32) return false;
        try
        {
            var stride = w * 4;
            var pixels = new byte[stride * h];
            src.CopyPixels(pixels, stride, 0);
            var startY = h / 2;
            var startX = w / 2;
            for (var y = startY; y < h; y += 2)
            {
                var rowOffset = y * stride;
                for (var x = startX; x < w; x += 2)
                {
                    if (pixels[rowOffset + x * 4 + 3] != 0) return false;
                }
            }
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Trims uniform transparent outer borders so icons of different sources share consistent visual scale inside 48x48 rounded tiles.
    /// </summary>
    static BitmapSource TrimTransparentPadding(BitmapSource src)
    {
        try
        {
            if (src.PixelWidth < 24 || src.PixelHeight < 24 || src.Format.BitsPerPixel != 32) return src;
            int w = src.PixelWidth, h = src.PixelHeight, stride = w * 4;
            var pixels = new byte[stride * h];
            src.CopyPixels(pixels, stride, 0);

            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    if (pixels[row + x * 4 + 3] > 12)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
            if (maxX <= minX || maxY <= minY) return src;
            int cw = maxX - minX + 1, ch = maxY - minY + 1;
            if (cw >= w * 0.90 && ch >= h * 0.90) return src;
            int side = Math.Max(cw, ch);
            int pad = Math.Max(1, side / 18);
            int box = Math.Min(Math.Max(w, h), side + pad * 2);
            int cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
            int x0 = Math.Clamp(cx - box / 2, 0, Math.Max(0, w - box));
            int y0 = Math.Clamp(cy - box / 2, 0, Math.Max(0, h - box));
            int rw = Math.Min(box, w - x0), rh = Math.Min(box, h - y0);
            if (rw <= 0 || rh <= 0) return src;
            var cropped = new CroppedBitmap(src, new Int32Rect(x0, y0, rw, rh));
            cropped.Freeze();
            return cropped;
        }
        catch { return src; }
    }

    /// <summary>Runs <see cref="Load"/> on a short-lived STA thread.</summary>
    public static Task<ImageSource?> LoadAsync(string target)
    {
        var tcs = new TaskCompletionSource<ImageSource?>();
        var t = new Thread(() => tcs.SetResult(Load(target))) { IsBackground = true, Name = "AiIcon" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return tcs.Task;
    }
}
