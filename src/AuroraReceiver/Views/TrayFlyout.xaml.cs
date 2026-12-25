using System.Windows;
using AuroraReceiver.Services;

namespace AuroraReceiver.Views;

public partial class TrayFlyout : Window
{
    private bool _closing;

    public TrayFlyout()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Native.StyleWindow(this);
        Loaded += (_, _) => PlaceNearTray();
        SizeChanged += (_, _) => PlaceNearTray();
        Deactivated += (_, _) => SafeClose();
        Closing += (_, _) => _closing = true;
    }

    private void PlaceNearTray()
    {
        var area = SystemParameters.WorkArea; // excludes the taskbar
        Left = area.Right - ActualWidth - 12;
        Top = area.Bottom - ActualHeight - 12;
    }

    private void SafeClose()
    {
        if (!_closing) Close();
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        SafeClose();
        App.Current.ShowMain();
    }

    private void Quit_Click(object sender, RoutedEventArgs e) => App.Current.Quit();
}
