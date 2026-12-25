using System.Threading;
using System.Windows;
using System.Windows.Threading;
using AuroraReceiver.Services;
using AuroraReceiver.Services.Audio;
using AuroraReceiver.Views;

namespace AuroraReceiver;

public partial class App : Application
{
    private const string InstanceName = "AuroraReceiver.Instance";
    private const string ShowEventName = "AuroraReceiver.Show";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showWait;
    private MainWindow? _main;
    private TrayFlyout? _flyout;
    private DateTime _flyoutClosedAt;
    private DispatcherTimer? _trimTimer;

    public static MainViewModel VM { get; private set; } = null!;
    public static TrayIcon Tray { get; private set; } = null!;
    public static new App Current => (App)Application.Current;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Single instance: a second launch just brings the running one forward.
        // After a self-restart (--recovered) the old process may still be closing: wait for it.
        bool recovered = e.Args.Contains("--recovered");
        bool first;
        if (recovered)
        {
            _mutex = new Mutex(false, InstanceName);
            try { first = _mutex.WaitOne(15000); } catch (AbandonedMutexException) { first = true; }
        }
        else _mutex = new Mutex(true, InstanceName, out first);
        if (!first)
        {
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
            Shutdown();
            return;
        }
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) => Dispatcher.InvokeAsync(() => { if (VM != null) ShowMain(); }), null, -1, false);

        base.OnStartup(e);

        DispatcherUnhandledException += (_, ex) =>
        {
            LogError(ex.Exception);
            ex.Handled = true; // keep receiving audio even if a UI glitch happens
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => LogError(ex.ExceptionObject as Exception);
        // Sign-out, shutdown, or an installer asking us to close: quit cleanly (restores Windows' audio settings).
        SessionEnding += (_, _) => Quit();

        StartAsync(e, recovered);
    }

    private async void StartAsync(StartupEventArgs e, bool recovered)
    {
        // Don't touch Windows audio before it is ready (e.g. right after a restart for updates).
        await AudioHealth.WaitUntilReadyAsync();
        if (IsQuitting) return;
        _recovered = recovered;

        var settings = AppSettings.Load();
        ThemeManager.Apply(settings.Theme);
        VM = new MainViewModel(settings, Dispatcher);

        Tray = new TrayIcon("Aurora Receiver");
        Tray.Click += ToggleFlyout;
        Tray.OpenRequested += () => ShowMain();
        Tray.QuitRequested += Quit;
        Tray.SystemThemeChanged += () => ThemeManager.Apply(VM.ThemeMode);
        VM.TooltipChanged += () => Tray.SetTooltip(VM.TrayTooltip);
        VM.Receiver.ConnectionChanged += (device, connected) =>
        {
            if (!VM.Notifications) return;
            if (connected) Tray.Notify($"{device.Name} connected", "Its audio now plays on this PC.");
            else Tray.Notify($"{device.Name} disconnected", VM.AutoReconnect ? "It can reconnect by itself when it's back in range." : "Open Aurora Receiver to connect again.");
        };
        VM.Receiver.AudioStuck += OnAudioStuck;
        VM.Receiver.Start();

        if (e.Args.Contains("--tray")) ScheduleTrim();
        else ShowMain();

        if (!settings.AiNoticeShown)
        {
            // One-time notice, so people who run the portable version (no installer) see it too.
            _ = Dispatcher.InvokeAsync(() =>
            {
                var notice = new AiNoticeWindow();
                if (_main is { IsVisible: true }) notice.Owner = _main;
                notice.ShowDialog();
                settings.AiNoticeShown = true;
                settings.Save();
            }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
    }

    public void ShowMain(string? tab = null)
    {
        _flyout?.Close();
        if (_main is null)
        {
            VM.Audio.Refresh();
            _main = new MainWindow { DataContext = VM };
            _main.Closed += (_, _) => { _main = null; ScheduleTrim(); };
            _main.Show();
        }
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        if (tab != null) _main.SelectTab(tab);
        _main.Activate();
    }

    /// <summary>Called by the main window when the user closes it.</summary>
    public void OnMainClosing()
    {
        if (!VM.CloseToTray) { Dispatcher.InvokeAsync(Quit); return; } // can't Close() again while closing
        if (!VM.Settings.TrayHintShown)
        {
            VM.Settings.TrayHintShown = true;
            VM.Settings.Save();
            Tray.Notify("Still running in the background", "Aurora Receiver keeps receiving audio. Click the tray icon to open it.");
        }
    }

    private void ToggleFlyout()
    {
        if (_flyout != null) { _flyout.Close(); return; }
        // A click on the tray icon first deactivates (closes) the flyout; don't reopen it straight away.
        if ((DateTime.Now - _flyoutClosedAt).TotalMilliseconds < 300) return;

        VM.Audio.Refresh();
        _flyout = new TrayFlyout { DataContext = VM };
        _flyout.Closed += (_, _) => { _flyout = null; _flyoutClosedAt = DateTime.Now; ScheduleTrim(); };
        _flyout.Show();
        _flyout.Activate();
    }

    /// <summary>Once no window is open, release memory so the app idles at a tiny footprint.</summary>
    private void ScheduleTrim()
    {
        _trimTimer?.Stop();
        _trimTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) =>
        {
            _trimTimer?.Stop();
            _trimTimer = null;
            if (_main is null && _flyout is null) Native.TrimMemory();
        }, Dispatcher);
        _trimTimer.Start();
    }

    private static void LogError(Exception? ex)
    {
        try
        {
            var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuroraReceiver");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "error.log"), $"[{DateTime.Now:u}] {ex}\n\n");
        }
        catch { }
    }

    public bool IsQuitting { get; private set; }
    private bool _recovered;

    /// <summary>
    /// A player couldn't reach Windows audio (this process's connection to it is broken, which a
    /// restart of Aurora fixes). Restart quietly, once; if it happens again, tell the user.
    /// </summary>
    private void OnAudioStuck()
    {
        if (IsQuitting) return;
        if (_recovered)
        {
            Services.Audio.StreamPlayer.Log("audio still not responding after a restart");
            Tray.Notify("Windows audio isn't responding", "If there's no sound or it crackles, restart Aurora Receiver or your PC.");
            return;
        }
        Services.Audio.StreamPlayer.Log("audio not responding: restarting Aurora");
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, "--tray --recovered") { UseShellExecute = false });
        }
        catch (Exception ex) { LogError(ex); return; }
        // Quit normally, but never hang here if a Windows audio call is stuck.
        new Thread(() => { Thread.Sleep(6000); Environment.Exit(0); }) { IsBackground = true }.Start();
        Quit();
    }

    public void Quit()
    {
        if (IsQuitting) return;
        IsQuitting = true;
        _flyout?.Close();
        _main?.Close();
        VM?.Dispose();
        Tray?.Dispose();
        _showWait?.Unregister(null);
        _showEvent?.Dispose();
        _mutex?.ReleaseMutex();
        Shutdown();
    }
}
