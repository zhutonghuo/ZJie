using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace ZJie;

public partial class WelcomeWindow : Window
{
    private readonly Action _onCapture;
    private readonly Action _onHideToTray;

    public bool AllowClose { get; set; }

    public bool HotkeyOk
    {
        set => HotkeyWarning.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
    }

    public WelcomeWindow(Action onCapture, Action onHideToTray)
    {
        InitializeComponent();
        _onCapture = onCapture;
        _onHideToTray = onHideToTray;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Activate();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        try
        {
            DragMove();
        }
        catch
        {
        }
    }

    private void CaptureButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        Dispatcher.BeginInvoke(new Action(_onCapture), DispatcherPriority.Input);
    }

    private void TrayButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _onHideToTray();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        _onHideToTray();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (AllowClose) return;
        e.Cancel = true;
        Hide();
        _onHideToTray();
    }
}
