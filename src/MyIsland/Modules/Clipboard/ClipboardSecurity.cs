using System.Runtime.InteropServices;
using System.Windows.Automation;
using MyIsland.Core;
using MyIsland.Interop;

namespace MyIsland.Modules.Clipboard;

/// <summary>
/// Filters sensitive clipboard formats pushed by password managers:
/// <c>ExcludeClipboardContentFromMonitorProcessing</c>, <c>Clipboard Viewer Ignore</c>, and <c>CanIncludeInClipboardHistory == 0</c>.
/// </summary>
public static class ClipboardSensitivityFilter
{
    public const string ExcludeMonitorFormat = "ExcludeClipboardContentFromMonitorProcessing";
    public const string ViewerIgnoreFormat = "Clipboard Viewer Ignore";
    public const string CanIncludeHistoryFormat = "CanIncludeInClipboardHistory";

    public static bool ShouldIgnore(bool hasExcludeMonitor, bool hasViewerIgnore, int? canIncludeInHistory) =>
        hasExcludeMonitor || hasViewerIgnore || canIncludeInHistory == 0;
}

/// <summary>
/// Checks whether the currently focused input control is a password field using both Win32 (<c>ES_PASSWORD</c> / <c>EM_GETPASSWORDCHAR</c>)
/// and lightweight UI Automation (<see cref="AutomationElement.IsPasswordProperty"/>) with a short non-blocking timeout.
/// </summary>
public static class PasswordFieldDetector
{
    public const long ES_PASSWORD = 0x0020;
    const uint EM_GETPASSWORDCHAR = 0x00D2;
    const uint SMTO_ABORTIFHUNG = 0x0002;
    const int UiaTimeoutMs = 90;

    public static bool IsPasswordWin32Style(string? className, long style, int passwordChar)
    {
        if (string.IsNullOrWhiteSpace(className)) return false;
        var isEditControl = className.Equals("Edit", StringComparison.OrdinalIgnoreCase)
            || className.Contains("RichEdit", StringComparison.OrdinalIgnoreCase)
            || className.Contains("Edit", StringComparison.OrdinalIgnoreCase);
        if (!isEditControl) return false;
        return (style & ES_PASSWORD) != 0 || passwordChar != 0;
    }

    /// <summary>Fast synchronous Win32 check on the current foreground focus handle.</summary>
    public static bool IsFocusedWindowPasswordWin32()
    {
        try
        {
            var fg = Native.GetForegroundWindow();
            if (fg == 0) return false;
            var tid = Native.GetWindowThreadProcessId(fg, out _);
            if (tid == 0) return false;
            var info = new ClipboardNative.GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<ClipboardNative.GUITHREADINFO>() };
            if (!ClipboardNative.GetGUIThreadInfo(tid, ref info)) return false;
            var focus = info.hwndFocus != 0 ? info.hwndFocus : fg;
            var cls = Native.ClassNameOf(focus);
            var style = (long)Native.GetWindowLongPtr(focus, Native.GWL_STYLE);
            int pwdChar = 0;
            if (cls.Contains("Edit", StringComparison.OrdinalIgnoreCase) && ClipboardNative.SendMessageTimeout(focus, EM_GETPASSWORDCHAR, 0, 0, SMTO_ABORTIFHUNG, 35, out var res) != 0)
                pwdChar = (int)res;
            return IsPasswordWin32Style(cls, style, pwdChar);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Non-blocking async check combining Win32 <c>ES_PASSWORD</c> and a lightweight cached UIA <c>IsPasswordProperty</c> query.
    /// </summary>
    public static async Task<bool> IsFocusedElementPasswordAsync(CancellationToken ct = default)
    {
        if (IsFocusedWindowPasswordWin32()) return true;

        try
        {
            var uiaTask = Task.Run(CheckFocusedElementViaUia, ct);
            var done = await Task.WhenAny(uiaTask, Task.Delay(UiaTimeoutMs, ct));
            if (done == uiaTask) return await uiaTask;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn("Password UIA probe failed", ex); }
        return false;
    }

    static bool CheckFocusedElementViaUia()
    {
        try
        {
            var cache = new CacheRequest
            {
                TreeScope = TreeScope.Element,
                AutomationElementMode = AutomationElementMode.None,
            };
            cache.Add(AutomationElement.IsPasswordProperty);
            using (cache.Activate())
            {
                var focused = AutomationElement.FocusedElement;
                if (focused is null) return false;
                var val = focused.GetCachedPropertyValue(AutomationElement.IsPasswordProperty, true);
                return val is bool b && b;
            }
        }
        catch
        {
            return false;
        }
    }
}
