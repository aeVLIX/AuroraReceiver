using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using AuroraReceiver.Services;

namespace AuroraReceiver.Views;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _minuteTimer;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Native.StyleWindow(this);

        // "Connected for 12 min" only needs to tick while the window is visible.
        _minuteTimer = new DispatcherTimer(TimeSpan.FromMinutes(1), DispatcherPriority.Background, (_, _) => App.VM.RefreshTimes(), Dispatcher);
        _minuteTimer.Start();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) _minuteTimer.Stop();
            else { App.VM.RefreshTimes(); _minuteTimer.Start(); }
        };
        Closed += (_, _) => _minuteTimer.Stop();
    }

    public void SelectTab(string tab)
    {
        (tab switch { "devices" => TabDevices, "settings" => TabSettings, _ => TabHome }).IsChecked = true;
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (HomeView is null) return; // during InitializeComponent
        HomeView.Visibility = sender == TabHome ? Visibility.Visible : Visibility.Collapsed;
        DevicesView.Visibility = sender == TabDevices ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = sender == TabSettings ? Visibility.Visible : Visibility.Collapsed;
        if (sender == TabSettings) App.VM.RefreshMemory();
    }

    private void GoDevices_Click(object sender, RoutedEventArgs e) => TabDevices.IsChecked = true;
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Quit_Click(object sender, RoutedEventArgs e) => App.Current.Quit();

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!App.Current.IsQuitting) App.Current.OnMainClosing();
    }
}
