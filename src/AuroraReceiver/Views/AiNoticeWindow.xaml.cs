using System.Windows;
using AuroraReceiver.Services;

namespace AuroraReceiver.Views;

/// <summary>One-time notice that the app was made by AI.</summary>
public partial class AiNoticeWindow : Window
{
    public AiNoticeWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => Native.StyleWindow(this);
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => Close();
}
