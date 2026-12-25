using System.Collections.ObjectModel;
using System.Windows.Threading;
using Windows.Devices.Enumeration;
using Windows.Media.Audio;

namespace AuroraReceiver.Services;

/// <summary>
/// Turns this PC into a Bluetooth speaker (A2DP sink) using AudioPlaybackConnection.
/// Fully event-driven: no polling, no timers. Every device gets its own connection,
/// so several phones can stream at the same time (Windows mixes them).
/// </summary>
public sealed class ReceiverService : IDisposable
{
    private readonly Dispatcher _ui;
    private readonly AppSettings _settings;
    private DeviceWatcher? _watcher;

    public ReceiverService(Dispatcher ui, AppSettings settings)
    {
        _ui = ui;
        _settings = settings;
    }

    public ObservableCollection<DeviceItem> Devices { get; } = new();

    /// <summary>Raised on the UI thread whenever any device state changes.</summary>
    public event Action? Changed;

    /// <summary>Raised when a device connects (true) or drops on its own (false).</summary>
    public event Action<DeviceItem, bool>? ConnectionChanged;

    public bool EnumerationDone { get; private set; }

    /// <summary>Raised when a player can't reach Windows audio at all (see AudioHealth).</summary>
    public event Action? AudioStuck;

    public void Start()
    {
        Audio.ListenSessions.UnmuteAll(); // in case Aurora was ended while playing
        _watcher = DeviceInformation.CreateWatcher(AudioPlaybackConnection.GetDeviceSelector(), new[] { ContainerIdKey });
        _watcher.Added += (_, info) => _ui.InvokeAsync(() => OnAdded(info));
        _watcher.Removed += (_, upd) => _ui.InvokeAsync(() => OnRemoved(upd.Id));
        _watcher.Updated += (_, _) => { }; // must be subscribed for the watcher to complete enumeration
        _watcher.EnumerationCompleted += (_, _) => _ui.InvokeAsync(() => { EnumerationDone = true; Changed?.Invoke(); });
        _watcher.Start();
    }

    private void OnAdded(DeviceInformation info)
    {
        if (Devices.Any(d => d.Id == info.Id)) return;

        var device = new DeviceItem(info.Id, info.Name, _settings.AutoConnectIds.Contains(info.Id));
        if (info.Properties.TryGetValue(ContainerIdKey, out var container) && container is Guid g) device.ContainerId = g;
        device.ToggleCommand = new RelayCommand(() => _ = ToggleAsync(device));
        device.AutoConnectChanged += OnAutoConnectChanged;

        // Keep the list alphabetical.
        int i = 0;
        while (i < Devices.Count && string.Compare(Devices[i].Name, device.Name, StringComparison.OrdinalIgnoreCase) < 0) i++;
        Devices.Insert(i, device);
        Changed?.Invoke();

        if (_settings.AutoReconnect && device.AutoConnect)
            _ = ConnectAsync(device, silent: true);
    }

    private void OnRemoved(string id)
    {
        var device = Devices.FirstOrDefault(d => d.Id == id);
        if (device is null) return;
        Release(device);
        Devices.Remove(device);
        Changed?.Invoke();
    }

    private void OnAutoConnectChanged(DeviceItem device)
    {
        if (device.AutoConnect) { if (!_settings.AutoConnectIds.Contains(device.Id)) _settings.AutoConnectIds.Add(device.Id); }
        else _settings.AutoConnectIds.Remove(device.Id);
        _settings.Save();
    }

    private const string ContainerIdKey = "System.Devices.ContainerId";

    /// <summary>Switch the jitter-buffered player on or off for every connected device.</summary>
    public void ApplySmoothPlayback()
    {
        foreach (var d in Devices)
        {
            StopPlayer(d);
            if (d.State == LinkState.Connected) StartPlayer(d);
        }
    }

    private void StartPlayer(DeviceItem device)
    {
        if (!_settings.SmoothPlayback || device.Player != null) return;
        var player = new Audio.StreamPlayer(device.ContainerId, device.Name);
        device.Player = player;
        player.Start();

        // Watchdog: a healthy player reaches Windows audio within milliseconds.
        var check = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = TimeSpan.FromSeconds(15) };
        check.Tick += (_, _) =>
        {
            check.Stop();
            if (device.Player == player && !player.Ready) AudioStuck?.Invoke();
        };
        check.Start();
    }

    private static void StopPlayer(DeviceItem device)
    {
        var p = device.Player;
        device.Player = null;
        p?.Dispose();
    }

    public Task ToggleAsync(DeviceItem device)
    {
        switch (device.State)
        {
            case LinkState.Disconnected: return ConnectAsync(device);
            default: Disconnect(device); return Task.CompletedTask;
        }
    }

    public async Task ConnectAsync(DeviceItem device, bool silent = false)
    {
        if (device.State != LinkState.Disconnected) return;

        device.Error = null;
        device.UserDisconnected = false;
        if (!silent) CancelRetry(device);
        device.State = LinkState.Connecting;
        Changed?.Invoke();

        try
        {
            var connection = device.Connection;
            if (connection is null)
            {
                connection = AudioPlaybackConnection.TryCreateFromId(device.Id);
                if (connection is null) { Fail(device, "This device can't send audio to this PC."); return; }
                connection.StateChanged += (sender, _) => _ui.InvokeAsync(() => OnStateChanged(device, sender));
                device.Connection = connection;
            }

            // Once started, the phone itself may also connect at any time (e.g. when it comes back in range).
            if (!device.Started)
            {
                await connection.StartAsync();
                device.Started = true;
            }

            var result = await connection.OpenAsync();
            if (device.Connection != connection) return; // cancelled while waiting

            switch (result.Status)
            {
                case AudioPlaybackConnectionOpenResultStatus.Success:
                    MarkConnected(device);
                    break;
                case AudioPlaybackConnectionOpenResultStatus.RequestTimedOut:
                    Fail(device, silent ? null : NotReachable);
                    break;
                case AudioPlaybackConnectionOpenResultStatus.DeniedBySystem:
                    Fail(device, "Windows blocked the connection.");
                    break;
                default:
                    Fail(device, silent ? null : Describe(result.ExtendedError));
                    break;
            }
        }
        catch (Exception ex)
        {
            Fail(device, silent ? null : Describe(ex));
        }
    }

    private const string NotReachable = "Not reachable. Is it nearby, with Bluetooth on?";

    private static string Describe(Exception? e) => e?.HResult switch
    {
        null => "Couldn't connect",
        unchecked((int)0x8007001F) or unchecked((int)0x80070079) or unchecked((int)0x8007048F) => NotReachable,
        unchecked((int)0x80070005) => "Windows blocked the connection.",
        int h => $"Couldn't connect (0x{h:X8})",
    };

    // After an unexpected drop, try to get the device back: 5 s, 15 s, 30 s, then every minute for 10 minutes.
    private static readonly int[] RetryDelays = { 5, 15, 30, 60, 60, 60, 60, 60, 60, 60, 60, 60, 60 };

    private void ScheduleRetry(DeviceItem device)
    {
        if (!_settings.AutoReconnect || !device.AutoConnect || device.UserDisconnected) return;
        if (device.RetryCount >= RetryDelays.Length) return;
        var timer = device.RetryTimer ??= new DispatcherTimer(DispatcherPriority.Background, _ui);
        timer.Stop();
        timer.Interval = TimeSpan.FromSeconds(RetryDelays[device.RetryCount++]);
        timer.Tick -= OnRetryTick;
        timer.Tick += OnRetryTick;
        timer.Tag = device;
        timer.Start();
    }

    private async void OnRetryTick(object? sender, EventArgs e)
    {
        if (sender is not DispatcherTimer { Tag: DeviceItem device } timer) return;
        timer.Stop();
        if (device.State != LinkState.Disconnected || device.UserDisconnected || !Devices.Contains(device)) return;
        await ConnectAsync(device, silent: true);
        if (device.State == LinkState.Disconnected) ScheduleRetry(device);
    }

    private static void CancelRetry(DeviceItem device)
    {
        device.RetryTimer?.Stop();
        device.RetryCount = 0;
    }

    public void Disconnect(DeviceItem device)
    {
        device.UserDisconnected = true;
        CancelRetry(device);
        Release(device);
        Changed?.Invoke();
    }

    public void DisconnectAll()
    {
        foreach (var d in Devices.Where(d => d.State != LinkState.Disconnected).ToList()) Disconnect(d);
    }

    /// <summary>Connect every remembered device that isn't connected (used when auto-reconnect is switched on).</summary>
    public void ReconnectRemembered()
    {
        foreach (var d in Devices.Where(d => d.AutoConnect && !d.UserDisconnected && d.State == LinkState.Disconnected).ToList())
            _ = ConnectAsync(d, silent: true);
    }

    private void OnStateChanged(DeviceItem device, AudioPlaybackConnection sender)
    {
        if (device.Connection != sender) return;

        if (sender.State == AudioPlaybackConnectionState.Opened && device.State != LinkState.Connected)
        {
            MarkConnected(device); // the phone connected on its own
        }
        else if (sender.State == AudioPlaybackConnectionState.Closed && device.State == LinkState.Connected)
        {
            StopPlayer(device);
            device.State = LinkState.Disconnected;
            device.ConnectedSince = null;
            Changed?.Invoke();
            if (!device.UserDisconnected)
            {
                ConnectionChanged?.Invoke(device, false);
                ScheduleRetry(device);
            }
        }
    }

    private void MarkConnected(DeviceItem device)
    {
        device.Error = null;
        device.ConnectedSince = DateTime.Now;
        device.State = LinkState.Connected;
        CancelRetry(device);
        StartPlayer(device);
        if (!device.AutoConnect) device.AutoConnect = true; // remember it for next time
        Changed?.Invoke();
        ConnectionChanged?.Invoke(device, true);
    }

    private void Fail(DeviceItem device, string? message)
    {
        device.State = LinkState.Disconnected;
        device.ConnectedSince = null;
        device.Error = message;
        Changed?.Invoke();
    }

    private static void Release(DeviceItem device)
    {
        StopPlayer(device);
        var c = device.Connection;
        device.Connection = null;
        device.Started = false;
        device.State = LinkState.Disconnected;
        device.ConnectedSince = null;
        try { c?.Dispose(); } catch { /* already gone */ }
    }

    public void Dispose()
    {
        try { _watcher?.Stop(); } catch { }
        foreach (var d in Devices) { CancelRetry(d); Release(d); }
        Audio.ListenSessions.UnmuteAll();
    }
}
