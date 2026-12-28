using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ZJie;

public sealed class ImageToastWindow : Window
{
    private readonly DispatcherTimer _timer;

    public ImageToastWindow(BitmapSource image, string title, string text, Action onClick)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 440;
        Height = 136;
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - Width - 16;
        Top = workArea.Bottom - Height - 16;
        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF4, 0x16, 0x1A, 0x22)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14)
        };
        border.Effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            BlurRadius = 24,
            ShadowDepth = 4,
            Opacity = 0.4,
            Color = Colors.Black
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var thumbnail = new Image
        {
            Source = image,
            Width = 96,
            Height = 96,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 12, 0)
        };
        Grid.SetColumn(thumbnail, 0);
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(panel, 1);
        panel.Children.Add(new TextBlock
        {
            Text = title,
            Foreground = Brushes.White,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = text,
            Foreground = new SolidColorBrush(Color.FromRgb(190, 200, 216)),
            FontSize = 12,
            Margin = new Thickness(0, 7, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = "点击继续编辑图片",
            Foreground = new SolidColorBrush(Color.FromRgb(110, 170, 255)),
            FontSize = 12,
            Margin = new Thickness(0, 7, 0, 0)
        });
        grid.Children.Add(thumbnail);
        grid.Children.Add(panel);
        border.Child = grid;
        Content = border;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            Close();
        };
        MouseLeftButtonUp += (_, _) =>
        {
            _timer.Stop();
            Close();
            onClick();
        };
        _timer.Start();
    }
}
