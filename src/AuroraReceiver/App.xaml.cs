using System.Threading;
using System.Windows;
using System.Windows.Threading;
using AuroraReceiver.Services;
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
        _mutex = new Mutex(true, InstanceName, out bool first);
        if (!first)
        {
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
            Shutdown();
            return;
        }
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) => Dispatcher.InvokeAsync(() => ShowMain()), null, -1, false);

        base.OnStartup(e);

        DispatcherUnhandledException += (_, ex) =>
        {
            LogError(ex.Exception);
            ex.Handled = true; // keep receiving audio even if a UI glitch happens
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => LogError(ex.ExceptionObject as Exception);
        // Sign-out, shutdown, or an installer asking us to close: quit cleanly (restores Windows' audio settings).
        SessionEnding += (_, _) => Quit();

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
        VM.Receiver.Start();

        if (e.Args.Contains("--tray")) ScheduleTrim();
        else ShowMain();

        if (!settings.AiNoticeShown)
        {
            // One-time notice, so people who run the portable version (no installer) see it too.
            Dispatcher.InvokeAsync(() =>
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
