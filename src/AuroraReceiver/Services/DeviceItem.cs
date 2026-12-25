using System.Windows.Input;
using Windows.Media.Audio;

namespace AuroraReceiver.Services;

public enum LinkState { Disconnected, Connecting, Connected }

/// <summary>One paired device that can stream audio to this PC.</summary>
public sealed class DeviceItem : ObservableObject
{
    public DeviceItem(string id, string name, bool autoConnect)
    {
        Id = id;
        _name = string.IsNullOrWhiteSpace(name) ? "Unknown device" : name;
        _autoConnect = autoConnect;
    }

    public string Id { get; }

    private string _name;
    public string Name
    {
        get => _name;
        set { if (Set(ref _name, value)) OnPropertyChanged(nameof(Glyph)); }
    }

    private LinkState _state;
    public LinkState State
    {
        get => _state;
        set
        {
            if (!Set(ref _state, value)) return;
            OnPropertyChanged(nameof(IsConnected));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(ActionText));
        }
    }

    private DateTime? _connectedSince;
    public DateTime? ConnectedSince
    {
        get => _connectedSince;
        set { if (Set(ref _connectedSince, value)) OnPropertyChanged(nameof(StatusText)); }
    }

    private string? _error;
    public string? Error
    {
        get => _error;
        set { if (Set(ref _error, value)) OnPropertyChanged(nameof(StatusText)); }
    }

    private bool _autoConnect;
    public bool AutoConnect
    {
        get => _autoConnect;
        set
        {
            if (!Set(ref _autoConnect, value)) return;
            OnPropertyChanged(nameof(StatusText));
            AutoConnectChanged?.Invoke(this);
        }
    }

    public event Action<DeviceItem>? AutoConnectChanged;

    public ICommand ToggleCommand { get; internal set; } = new RelayCommand(() => { });

    // Connection plumbing, owned by ReceiverService.
    internal AudioPlaybackConnection? Connection;
    internal Guid ContainerId;
    internal Audio.StreamPlayer? Player;
    internal int RetryCount;
    internal System.Windows.Threading.DispatcherTimer? RetryTimer;

    public override string ToString() => Name; // what screen readers announce for the row
    internal bool Started;
    internal bool UserDisconnected;

    public bool IsConnected => State == LinkState.Connected;
    public string Glyph => DeviceGlyphs.For(Name);

    public string StatusText => State switch
    {
        LinkState.Connected => ConnectedSince is { } t ? $"Connected · {Duration.Since(t)}" : "Connected",
        LinkState.Connecting => "Connecting…",
        _ => Error ?? (AutoConnect ? "Paired · auto-connect on" : "Paired"),
    };

    public string ActionText => State switch
    {
        LinkState.Connected => "Disconnect",
        LinkState.Connecting => "Cancel",
        _ => "Connect",
    };

    public void RefreshTime() => OnPropertyChanged(nameof(StatusText));
}

public static class Duration
{
    public static string Since(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} min";
        return $"{(int)d.TotalHours} h {d.Minutes} min";
    }
}

public static class DeviceGlyphs
{
    public const string Phone = "\uE8EA";
    public const string Tablet = "\uE70A";
    public const string Laptop = "\uE7F8";
    public const string Headphones = "\uE7F6";

    public static string For(string name)
    {
        var n = name.ToLowerInvariant();
        if (n.Contains("ipad") || n.Contains("tab") || n.Contains("pad")) return Tablet;
        if (n.Contains("laptop") || n.Contains("book") || n.Contains("pc") || n.Contains("desktop")) return Laptop;
        return Phone;
    }
}
