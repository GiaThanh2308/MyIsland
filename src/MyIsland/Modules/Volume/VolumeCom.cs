using System.Runtime.InteropServices;
using MyIsland.Core;

namespace MyIsland.Modules.Volume;

/// <summary>Master volume of the default playback device (Core Audio). Changes made elsewhere arrive through <see cref="Changed"/> on an audio thread.</summary>
internal sealed class VolumeCom : VolumeCom.IAudioEndpointVolumeCallback
{
    static Guid _self = Guid.NewGuid(); // tags our own changes so their echo is ignored
    readonly object _gate = new();
    IAudioEndpointVolume? _vol;

    /// <summary>Level 0..1 and mute, changed by another app or the keyboard.</summary>
    public event Action<float, bool>? Changed;

    /// <summary>(Re)opens the default device, which may have changed, and reads it. Null without a playback device. Thread pool.</summary>
    public (float Level, bool Muted, string DeviceName)? Open()
    {
        lock (_gate)
        {
            try
            {
                _vol?.UnregisterControlChangeNotify(this);
                _vol = null;
                var en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                if (en.GetDefaultAudioEndpoint(0 /* render */, 1 /* multimedia */, out var dev) != 0) return null;
                var deviceName = ReadDeviceName(dev);
                var iid = typeof(IAudioEndpointVolume).GUID;
                if (dev.Activate(ref iid, 23 /* CLSCTX_ALL */, 0, out var o) != 0) return null;
                var vol = (IAudioEndpointVolume)o;
                vol.GetMasterVolumeLevelScalar(out var level);
                vol.GetMute(out var muted);
                vol.RegisterControlChangeNotify(this);
                _vol = vol;
                return (level, muted, deviceName);
            }
            catch (Exception ex) { Log.Warn("Volume endpoint unavailable", ex); return null; }
        }
    }

    static string ReadDeviceName(IMMDevice dev)
    {
        try
        {
            if (dev.OpenPropertyStore(0 /* STGM_READ */, out var store) != 0 || store is null) return "";
            var key = new PROPERTYKEY(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14); // PKEY_Device_FriendlyName
            if (store.GetValue(ref key, out var pv) != 0) return "";
            try
            {
                return pv.vt == 31 && pv.ptr1 != 0 ? Marshal.PtrToStringUni(pv.ptr1) ?? "" : "";
            }
            finally { PropVariantClear(ref pv); }
        }
        catch { return ""; }
    }

    public void SetLevel(float level) => Try(v => v.SetMasterVolumeLevelScalar(Math.Clamp(level, 0, 1), ref _self));
    public void SetMute(bool mute) => Try(v => v.SetMute(mute, ref _self));

    void Try(Action<IAudioEndpointVolume> f)
    {
        try { if (_vol is { } v) f(v); }
        catch (Exception ex) { Log.Warn("Volume change failed", ex); }
    }

    unsafe int IAudioEndpointVolumeCallback.OnNotify(nint data)
    {
        var d = (Notification*)data;
        if (d->Context != _self) Changed?.Invoke(d->Level, d->Muted != 0);
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Notification { public Guid Context; public int Muted; public float Level; }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out nint devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    }

    [DllImport("ole32.dll")]
    static extern int PropVariantClear(ref PropVariant pvar);

    [StructLayout(LayoutKind.Sequential)]
    struct PROPERTYKEY(Guid fmtid, uint pid) { public Guid fmtid = fmtid; public uint pid = pid; }

    [StructLayout(LayoutKind.Sequential)]
    struct PropVariant { public ushort vt, r1, r2, r3; public nint ptr1, ptr2; }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PropVariant pv);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, nint activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IPropertyStore? properties);
    }

    // Vtable order matters: the unused slots stay as placeholders.
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IAudioEndpointVolumeCallback cb);
        [PreserveSig] int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback cb);
        void GetChannelCount(out int count);
        void SetMasterVolumeLevel(float db, ref Guid context);
        void SetMasterVolumeLevelScalar(float level, ref Guid context);
        void GetMasterVolumeLevel(out float db);
        void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel(int channel, float db, ref Guid context);
        void SetChannelVolumeLevelScalar(int channel, float level, ref Guid context);
        void GetChannelVolumeLevel(int channel, out float db);
        void GetChannelVolumeLevelScalar(int channel, out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolumeCallback
    {
        [PreserveSig] int OnNotify(nint data);
    }
}
