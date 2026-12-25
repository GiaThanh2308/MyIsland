using System.Runtime.InteropServices;
using System.Windows.Interop;
using Microsoft.Win32;

namespace MyIsland.Shell;

/// <summary>
/// Event-driven watcher for Windows Battery Saver, session lock/unlock, and suspend/resume.
/// Zero polling: uses <c>RegisterPowerSettingNotification</c>, <c>GetSystemPowerStatus</c>, and <c>SystemEvents</c>.
/// </summary>
internal sealed class PowerAndSessionWatcher : IDisposable
{
    const int WM_POWERBROADCAST = 0x0218;
    const int PBT_POWERSETTINGCHANGE = 0x8013;
    const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0;

    static readonly Guid GUID_POWER_SAVING_STATUS = new("E00958C0-C213-4ACE-AC77-FECCED2EEEA5");

    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag; // 1 = Battery saver is on
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    [DllImport("user32.dll", ExactSpelling = true)]
    static extern nint RegisterPowerSettingNotification(nint hRecipient, in Guid powerSettingGuid, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool UnregisterPowerSettingNotification(nint handle);

    readonly HwndSource _source;
    nint _powerNotifyHandle;
    bool _disposed;

    public bool IsBatterySaver { get; private set; }
    public bool IsSessionLocked { get; private set; }
    public bool IsSuspended { get; private set; }

    public event Action? Changed;

    public PowerAndSessionWatcher(HwndSource source)
    {
        _source = source;
        IsBatterySaver = QueryBatterySaver();

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _source.AddHook(WndProc);

        if (_source.Handle != 0)
            _powerNotifyHandle = RegisterPowerSettingNotification(_source.Handle, in GUID_POWER_SAVING_STATUS, DEVICE_NOTIFY_WINDOW_HANDLE);
    }

    static bool QueryBatterySaver()
    {
        try { return GetSystemPowerStatus(out var s) && (s.SystemStatusFlag & 1) != 0; }
        catch { return false; }
    }

    nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_POWERBROADCAST && wParam.ToInt64() == PBT_POWERSETTINGCHANGE && lParam != 0)
        {
            var setting = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
            if (setting.PowerSetting == GUID_POWER_SAVING_STATUS && setting.DataLength >= 1)
            {
                var saver = setting.Data != 0;
                if (saver != IsBatterySaver)
                {
                    IsBatterySaver = saver;
                    Changed?.Invoke();
                }
            }
        }
        return 0;
    }

    void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        bool? locked = e.Reason switch
        {
            SessionSwitchReason.SessionLock => true,
            SessionSwitchReason.SessionUnlock => false,
            _ => null,
        };
        if (locked is { } v && v != IsSessionLocked)
        {
            IsSessionLocked = v;
            Changed?.Invoke();
        }
    }

    void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case PowerModes.Suspend:
                if (!IsSuspended) { IsSuspended = true; Changed?.Invoke(); }
                break;
            case PowerModes.Resume:
                var changed = IsSuspended;
                IsSuspended = false;
                var saver = QueryBatterySaver();
                if (saver != IsBatterySaver) { IsBatterySaver = saver; changed = true; }
                if (changed) Changed?.Invoke();
                break;
            case PowerModes.StatusChange:
                var nowSaver = QueryBatterySaver();
                if (nowSaver != IsBatterySaver) { IsBatterySaver = nowSaver; Changed?.Invoke(); }
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _source.RemoveHook(WndProc);
        if (_powerNotifyHandle != 0)
        {
            _ = UnregisterPowerSettingNotification(_powerNotifyHandle);
            _powerNotifyHandle = 0;
        }
    }
}
