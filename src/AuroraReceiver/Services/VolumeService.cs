using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace AuroraReceiver.Services;

/// <summary>
/// System output volume through Core Audio. Change notifications are pushed by Windows,
/// so nothing is polled.
/// </summary>
public sealed class VolumeService : IDisposable
{
    private static Guid _context = Guid.NewGuid();
    private readonly Dispatcher _ui;
    private IAudioEndpointVolume? _endpoint;
    private VolumeCallback? _callback;

    public VolumeService(Dispatcher ui) { _ui = ui; Refresh(); }

    public event Action? Changed;

    public string OutputName { get; private set; } = "";
    public bool IsAvailable => _endpoint != null;

    private double _volume;
    public double Volume
    {
        get => _volume;
        set
        {
            value = Math.Clamp(value, 0, 100);
            if (Math.Abs(_volume - value) < 0.01) return;
            _volume = value;
            try { _endpoint?.SetMasterVolumeLevelScalar((float)(value / 100.0), ref _context); } catch { Refresh(); }
        }
    }

    private bool _muted;
    public bool IsMuted
    {
        get => _muted;
        set
        {
            _muted = value;
            try { _endpoint?.SetMute(value, ref _context); } catch { Refresh(); }
        }
    }

    /// <summary>Re-reads the default output device (call when a window opens).</summary>
    public void Refresh()
    {
        Release();
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(0 /*eRender*/, 1 /*eMultimedia*/, out var device));
            var iid = typeof(IAudioEndpointVolume).GUID;
            Marshal.ThrowExceptionForHR(device.Activate(ref iid, 1 /*CLSCTX_INPROC_SERVER*/, IntPtr.Zero, out var obj));
            _endpoint = (IAudioEndpointVolume)obj;
            _endpoint.GetMasterVolumeLevelScalar(out float level);
            _endpoint.GetMute(out bool muted);
            _volume = Math.Round(level * 100);
            _muted = muted;
            OutputName = ReadFriendlyName(device);
            _callback = new VolumeCallback(this);
            _endpoint.RegisterControlChangeNotify(_callback);
            Marshal.ReleaseComObject(device);
            Marshal.ReleaseComObject(enumerator);
        }
        catch
        {
            _endpoint = null;
            OutputName = "No speakers found";
        }
        Changed?.Invoke();
    }

    private void OnNotify(Guid context, bool muted, float level)
    {
        if (context == _context) return; // our own change
        _ui.InvokeAsync(() =>
        {
            _volume = Math.Round(level * 100);
            _muted = muted;
            Changed?.Invoke();
        });
    }

    private static string ReadFriendlyName(IMMDevice device)
    {
        try
        {
            if (device.OpenPropertyStore(0 /*STGM_READ*/, out var store) != 0) return "Speakers";
            var key = new PropertyKey { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
            store.GetValue(ref key, out var pv);
            string name = pv.vt == 31 /*VT_LPWSTR*/ ? Marshal.PtrToStringUni(pv.pointer) ?? "Speakers" : "Speakers";
            PropVariantClear(ref pv);
            Marshal.ReleaseComObject(store);
            return name;
        }
        catch { return "Speakers"; }
    }

    private void Release()
    {
        if (_endpoint != null)
        {
            try { if (_callback != null) _endpoint.UnregisterControlChangeNotify(_callback); } catch { }
            try { Marshal.ReleaseComObject(_endpoint); } catch { }
        }
        _endpoint = null;
        _callback = null;
    }

    public void Dispose() => Release();

    // ---- Core Audio interop (only the members we need, in vtable order) ----

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant pv);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid fmtid; public int pid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant { public ushort vt; public ushort r1, r2, r3; public IntPtr pointer; public IntPtr pad; }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out int count);
        void GetAt(int index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(IAudioEndpointVolumeCallback callback);
        void UnregisterControlChangeNotify(IAudioEndpointVolumeCallback callback);
        void GetChannelCount(out uint count);
        void SetMasterVolumeLevel(float levelDb, ref Guid context);
        void SetMasterVolumeLevelScalar(float level, ref Guid context);
        void GetMasterVolumeLevel(out float levelDb);
        void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel(uint channel, float levelDb, ref Guid context);
        void SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        void GetChannelVolumeLevel(uint channel, out float levelDb);
        void GetChannelVolumeLevelScalar(uint channel, out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolumeCallback
    {
        [PreserveSig] int OnNotify(IntPtr notifyData);
    }

    private sealed class VolumeCallback(VolumeService owner) : IAudioEndpointVolumeCallback
    {
        public int OnNotify(IntPtr data)
        {
            // AUDIO_VOLUME_NOTIFICATION_DATA: GUID guidEventContext; BOOL bMuted; float fMasterVolume; ...
            var context = Marshal.PtrToStructure<Guid>(data);
            bool muted = Marshal.ReadInt32(data, 16) != 0;
            float level = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(data, 20));
            owner.OnNotify(context, muted, level);
            return 0;
        }
    }
}
