using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using System.Windows.Threading;

namespace AuroraReceiver.Services;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private const string PhoneLinkFamily = "Microsoft.YourPhone_8wekyb3d8bbwe";

    public MainViewModel(AppSettings settings, Dispatcher ui)
    {
        Settings = settings;
        Receiver = new ReceiverService(ui, settings);
        Audio = new VolumeService(ui);

        Receiver.Changed += Recompute;
        Receiver.Devices.CollectionChanged += (_, _) => Recompute();
        Audio.Changed += () =>
        {
            OnPropertyChanged(nameof(Volume));
            OnPropertyChanged(nameof(VolumeText));
            OnPropertyChanged(nameof(IsMuted));
            OnPropertyChanged(nameof(VolumeGlyph));
            OnPropertyChanged(nameof(OutputName));
            OnPropertyChanged(nameof(HeroSubtitle));
        };

        DisconnectAllCommand = new RelayCommand(Receiver.DisconnectAll);
        ToggleMuteCommand = new RelayCommand(() => { Audio.IsMuted = !Audio.IsMuted; OnPropertyChanged(nameof(IsMuted)); OnPropertyChanged(nameof(VolumeGlyph)); });
        OpenBluetoothSettingsCommand = new RelayCommand(() => Launch("ms-settings:bluetooth"));
        OpenPhoneLinkCommand = new RelayCommand(OpenPhoneLink);
        Recompute();
    }

    public AppSettings Settings { get; }
    public ReceiverService Receiver { get; }
    public VolumeService Audio { get; }

    public event Action? TooltipChanged;

    // ---------- Devices ----------
    public ObservableCollection<DeviceItem> Devices => Receiver.Devices;
    public ObservableCollection<DeviceItem> ConnectedDevices { get; } = new();

    public bool HasConnection => ConnectedDevices.Count > 0;
    public bool MultipleConnected => ConnectedDevices.Count > 1;
    public bool NoDevices => Receiver.EnumerationDone && Devices.Count == 0;
    public double HeroRingOpacity => HasConnection ? 1.0 : 0.35;

    public string HeroTitle => ConnectedDevices.Count switch
    {
        0 => "Waiting for a device",
        1 => ConnectedDevices[0].Name,
        var n => $"{n} devices",
    };

    public string HeroSubtitle => ConnectedDevices.Count switch
    {
        0 when Devices.Count == 0 => "Pair your phone with this PC in Windows Bluetooth settings first.",
        0 => $"Press Connect on a paired device, or pick “{Environment.MachineName}” as the audio output on your phone.",
        1 => $"Connected · {Duration.Since(ConnectedDevices[0].ConnectedSince ?? DateTime.Now)} · {OutputName}",
        _ => $"Playing all of them together through {OutputName}",
    };

    public string HeroGlyph => ConnectedDevices.Count == 1 ? ConnectedDevices[0].Glyph : DeviceGlyphs.Headphones;
    public string HeroPrimaryText => HasConnection ? "Add device" : "Connect a device";
    public string DisconnectText => MultipleConnected ? "Disconnect all" : "Disconnect";

    public string TraySubtitle => ConnectedDevices.Count switch
    {
        0 => "Ready to receive audio",
        1 => "Receiving audio",
        var n => $"Receiving audio from {n} devices",
    };

    public string TrayTooltip => ConnectedDevices.Count switch
    {
        0 => "Aurora Receiver · ready",
        1 => $"Aurora Receiver · {ConnectedDevices[0].Name}",
        var n => $"Aurora Receiver · {n} devices connected",
    };

    private void Recompute()
    {
        var connected = Devices.Where(d => d.IsConnected).ToList();
        if (!connected.SequenceEqual(ConnectedDevices))
        {
            ConnectedDevices.Clear();
            foreach (var d in connected) ConnectedDevices.Add(d);
        }
        foreach (var name in new[] { nameof(HasConnection), nameof(MultipleConnected), nameof(NoDevices), nameof(HeroRingOpacity),
                                     nameof(HeroTitle), nameof(HeroSubtitle), nameof(HeroGlyph), nameof(HeroPrimaryText),
                                     nameof(DisconnectText), nameof(TraySubtitle), nameof(TrayTooltip) })
            OnPropertyChanged(name);
        TooltipChanged?.Invoke();
    }

    /// <summary>Updates "connected for …" texts. Called once a minute only while a window is open.</summary>
    public void RefreshTimes()
    {
        foreach (var d in ConnectedDevices) d.RefreshTime();
        OnPropertyChanged(nameof(HeroSubtitle));
    }

    // ---------- Sound ----------
    public double Volume
    {
        get => Audio.Volume;
        set { Audio.Volume = value; OnPropertyChanged(); OnPropertyChanged(nameof(VolumeText)); }
    }
    public string VolumeText => ((int)Math.Round(Audio.Volume)).ToString();
    public bool IsMuted => Audio.IsMuted;
    public string VolumeGlyph => Audio.IsMuted ? "\uE74F" : Audio.Volume < 34 ? "\uE993" : Audio.Volume < 67 ? "\uE994" : "\uE995";
    public string OutputName => Audio.OutputName;

    // ---------- Settings ----------
    public bool CloseToTray
    {
        get => Settings.CloseToTray;
        set { Settings.CloseToTray = value; Settings.Save(); OnPropertyChanged(); }
    }

    public bool StartWithWindows
    {
        get => AutoStart.IsEnabled;
        set { try { AutoStart.Set(value); } catch { } OnPropertyChanged(); }
    }

    public bool AutoReconnect
    {
        get => Settings.AutoReconnect;
        set
        {
            Settings.AutoReconnect = value; Settings.Save(); OnPropertyChanged();
            if (value) Receiver.ReconnectRemembered();
        }
    }

    public bool SmoothPlayback
    {
        get => Settings.SmoothPlayback;
        set { Settings.SmoothPlayback = value; Settings.Save(); OnPropertyChanged(); Receiver.ApplySmoothPlayback(); }
    }

    public bool Notifications
    {
        get => Settings.Notifications;
        set { Settings.Notifications = value; Settings.Save(); OnPropertyChanged(); }
    }

    public string ThemeMode
    {
        get => Settings.Theme;
        set
        {
            if (Settings.Theme == value) return;
            Settings.Theme = value; Settings.Save();
            ThemeManager.Apply(value);
            OnPropertyChanged(); OnPropertyChanged(nameof(IsThemeSystem)); OnPropertyChanged(nameof(IsThemeLight)); OnPropertyChanged(nameof(IsThemeDark));
        }
    }
    public bool IsThemeSystem { get => ThemeMode == "System"; set { if (value) ThemeMode = "System"; } }
    public bool IsThemeLight { get => ThemeMode == "Light"; set { if (value) ThemeMode = "Light"; } }
    public bool IsThemeDark { get => ThemeMode == "Dark"; set { if (value) ThemeMode = "Dark"; } }

    // ---------- Calls (Phone Link) ----------
    private bool? _phoneLinkInstalled;
    public bool PhoneLinkInstalled => _phoneLinkInstalled ??= DetectPhoneLink();
    public string PhoneLinkButtonText => PhoneLinkInstalled ? "Open Phone Link" : "Get Phone Link";

    private static bool DetectPhoneLink()
    {
        try { return new Windows.Management.Deployment.PackageManager().FindPackagesForUser(string.Empty, PhoneLinkFamily).Any(); }
        catch { return false; }
    }

    private void OpenPhoneLink()
    {
        if (PhoneLinkInstalled) Launch("explorer.exe", $@"shell:AppsFolder\{PhoneLinkFamily}!App");
        else Launch("ms-windows-store://pdp/?productid=9NMPJ99VJBWV");
    }

    // ---------- About ----------
    public string MemoryText => $"Using {Native.PrivateMemoryMb():0} MB of memory · 0% CPU while idle";
    public void RefreshMemory() => OnPropertyChanged(nameof(MemoryText));
    public string VersionText => $"Aurora Receiver {typeof(MainViewModel).Assembly.GetName().Version?.ToString(3)}";

    // ---------- Commands ----------
    public ICommand DisconnectAllCommand { get; }
    public ICommand ToggleMuteCommand { get; }
    public ICommand OpenBluetoothSettingsCommand { get; }
    public ICommand OpenPhoneLinkCommand { get; }

    private static void Launch(string target, string? args = null)
    {
        try
        {
            Process.Start(args is null
                ? new ProcessStartInfo(target) { UseShellExecute = true }
                : new ProcessStartInfo(target, args) { UseShellExecute = true });
        }
        catch { }
    }

    public void Dispose()
    {
        Receiver.Dispose();
        Audio.Dispose();
    }
}
