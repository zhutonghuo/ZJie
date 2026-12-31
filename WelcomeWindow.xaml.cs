using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ZJie.Models;
using ZJie.Services;

namespace ZJie;

public partial class WelcomeWindow : Window
{
    private readonly Action _onCapture;
    private readonly Action _onHideToTray;
    private readonly Func<uint, uint, bool> _applyHotkey;
    private readonly Func<bool, string?> _applyAutoStart;
    private readonly Func<bool, string?> _applyAutoSave;
    private readonly Func<IReadOnlyList<MemoryShot>> _getMemoryShots;
    private readonly Action<BitmapSource?> _openMemoryShot;
    private readonly Action<Guid> _removeMemoryShot;
    private uint _hotkeyMods = HotkeyUtil.DefaultModifiers;
    private uint _hotkeyVk = HotkeyUtil.DefaultKey;
    private bool _capturingHotkey;
    private bool _hotkeyOk;

    public bool AllowClose { get; set; }

    public string HotkeyText => HotkeyUtil.Format(_hotkeyMods, _hotkeyVk);

    public bool HotkeyOk
    {
        get => _hotkeyOk;
        set
        {
            _hotkeyOk = value;
            HotkeyWarning.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            if (!value)
            {
                HotkeyWarning.Text = $"{HotkeyText} 已被其他程序占用：仍可点击「立即截图」，在下方换一个快捷键，或关闭冲突程序后重启 Z截。";
            }
        }
    }

    public WelcomeWindow(Action onCapture, Action onHideToTray, Func<uint, uint, bool> applyHotkey, Func<bool, string?> applyAutoStart, Func<bool, string?> applyAutoSave, Func<IReadOnlyList<MemoryShot>> getMemoryShots, Action<BitmapSource?> openMemoryShot, Action<Guid> removeMemoryShot)
    {
        InitializeComponent();
        _onCapture = onCapture;
        _onHideToTray = onHideToTray;
        _applyHotkey = applyHotkey;
        _applyAutoStart = applyAutoStart;
        _applyAutoSave = applyAutoSave;
        _getMemoryShots = getMemoryShots;
        _openMemoryShot = openMemoryShot;
        _removeMemoryShot = removeMemoryShot;
    }

    public void SyncSettings(uint modifiers, uint key, bool autoStart, bool hotkeyOk, bool autoSave)
    {
        _capturingHotkey = false;
        _hotkeyMods = modifiers;
        _hotkeyVk = key;
        AutoStartToggle.IsChecked = autoStart;
        AutoSaveToggle.IsChecked = autoSave;
        HotkeyOk = hotkeyOk;
        SettingsMsg.Visibility = Visibility.Collapsed;
        SettingsMsg.Text = "";
        RenderHotkeyUi();
        RefreshMemory();
    }

    public void RefreshMemory()
    {
        var shots = _getMemoryShots();
        MemoryStrip.Children.Clear();
        MemoryCount.Text = shots.Count + " 张";
        MemoryPanel.Visibility = shots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var shot in shots)
        {
            var img = shot.Image;
            var delIcon = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 0,0 L 10,10 M 10,0 L 0,10"),
                Stroke = Brushes.White,
                StrokeThickness = 1.7,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Width = 10,
                Height = 10,
                Stretch = Stretch.None,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var del = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x0F, 0x17, 0x2A)),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 4, 0),
                Cursor = Cursors.Hand,
                ToolTip = "从内存删除这张",
                Child = delIcon
            };
            del.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                _removeMemoryShot(shot.Id);
                RefreshMemory();
            };
            del.MouseEnter += (_, _) => del.Background = new SolidColorBrush(Color.FromArgb(0xEE, 0xDC, 0x26, 0x26));
            del.MouseLeave += (_, _) => del.Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x0F, 0x17, 0x2A));
            var overlay = new Grid();
            overlay.Children.Add(del);
            var thumb = new Border
            {
                Width = 96,
                Height = 60,
                CornerRadius = new CornerRadius(8),
                Margin = new Thickness(0, 0, 8, 0),
                Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill },
                Cursor = Cursors.Hand,
                ToolTip = $"{shot.Time:HH:mm:ss} · {shot.PixelWidth} × {shot.PixelHeight} · 点击打开图片编辑",
                Child = overlay
            };
            thumb.MouseLeftButtonUp += (_, _) => _openMemoryShot(img);
            MemoryStrip.Children.Add(thumb);
        }
        ApplyWindowHeight(shots.Count > 0);
    }

    private void ApplyWindowHeight(bool withMemory)
    {
        double target = withMemory ? 860 : 760;
        if (Math.Abs(Height - target) < 0.5) return;
        if (IsLoaded)
        {
            double delta = target - Height;
            Top = Math.Max(0, Top - delta / 2);
        }
        Height = target;
    }

    private void RenderHotkeyUi()
    {
        MainHotkeyPanel.Children.Clear();
        var tokens = HotkeyUtil.Tokens(_hotkeyMods, _hotkeyVk);
        for (int i = 0; i < tokens.Count; i++)
        {
            if (i > 0)
            {
                MainHotkeyPanel.Children.Add(new TextBlock
                {
                    Text = "+",
                    FontFamily = new FontFamily("Segoe UI"),
                    FontSize = 17,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)),
                    Margin = new Thickness(7, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            MainHotkeyPanel.Children.Add(new Border
            {
                Style = (Style)FindResource("KeyCap"),
                Child = new TextBlock
                {
                    Style = (Style)FindResource("KeyText"),
                    Text = tokens[i]
                }
            });
        }
        if (!_capturingHotkey)
        {
            BtnHotkey.Content = HotkeyText;
            BtnHotkey.Foreground = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8));
        }
        CaptureHotkeyText.Text = HotkeyText;
        CaptureHotkeyText.Visibility = HotkeyText.Length <= 14 ? Visibility.Visible : Visibility.Collapsed;
        if (!_hotkeyOk)
        {
            HotkeyWarning.Text = $"{HotkeyText} 已被其他程序占用：仍可点击「立即截图」，在下方换一个快捷键，或关闭冲突程序后重启 Z截。";
        }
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

    private void HotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_capturingHotkey)
        {
            CancelCapture();
            return;
        }
        _capturingHotkey = true;
        BtnHotkey.Content = "请按下新快捷键…";
        BtnHotkey.Foreground = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06));
        ShowSettingsMessage("请按下新的组合键（Ctrl / Alt / Shift / Win + 字母、数字或 F1–F12）· Esc 取消", 0);
        Activate();
        BtnHotkey.Focus();
    }

    private void CancelCapture()
    {
        if (!_capturingHotkey) return;
        _capturingHotkey = false;
        RenderHotkeyUi();
        ShowSettingsMessage("已取消修改快捷键", 0);
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (_capturingHotkey) CancelCapture();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_capturingHotkey) return;
        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (IsModifierKey(key)) return;
        if (key == Key.Escape)
        {
            CancelCapture();
            return;
        }
        uint mods = CurrentModifiers();
        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (mods == 0)
        {
            ShowSettingsMessage("快捷键至少需要 Ctrl、Alt、Shift 或 Win 中的一个修饰键", 2);
            return;
        }
        if (!HotkeyUtil.IsSupportedKey(vk))
        {
            ShowSettingsMessage("主键仅支持字母 A–Z、数字 0–9 或 F1–F12", 2);
            return;
        }
        if (mods == HotkeyUtil.ModControl && (vk == 0x43 || vk == 0x56 || vk == 0x58 || vk == 0x5A || vk == 0x41 || vk == 0x53))
        {
            ShowSettingsMessage("Ctrl+C / V / X / Z / A / S 是常用编辑快捷键，请换一个组合", 2);
            return;
        }
        if (!_applyHotkey(mods, vk))
        {
            ShowSettingsMessage($"{HotkeyUtil.Format(mods, vk)} 已被其他程序占用，请换一个组合", 2);
            return;
        }
        _hotkeyMods = mods;
        _hotkeyVk = vk;
        _capturingHotkey = false;
        HotkeyOk = true;
        RenderHotkeyUi();
        ShowSettingsMessage($"快捷键已更新为 {HotkeyText}", 1);
    }

    private static bool IsModifierKey(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System or Key.None;

    private static uint CurrentModifiers()
    {
        uint mods = 0;
        var m = Keyboard.Modifiers;
        if ((m & ModifierKeys.Control) != 0) mods |= HotkeyUtil.ModControl;
        if ((m & ModifierKeys.Alt) != 0) mods |= HotkeyUtil.ModAlt;
        if ((m & ModifierKeys.Shift) != 0) mods |= HotkeyUtil.ModShift;
        if ((m & ModifierKeys.Windows) != 0) mods |= HotkeyUtil.ModWin;
        return mods;
    }

    private void AutoStartToggle_Click(object sender, RoutedEventArgs e)
    {
        bool want = AutoStartToggle.IsChecked == true;
        string? err = _applyAutoStart(want);
        if (err != null)
        {
            AutoStartToggle.IsChecked = !want;
            ShowSettingsMessage(err, 2);
            return;
        }
        ShowSettingsMessage(want ? "已开启开机自启动：登录 Windows 后将静默驻留托盘" : "已关闭开机自启动", 1);
    }

    private void AutoSaveToggle_Click(object sender, RoutedEventArgs e)
    {
        bool want = AutoSaveToggle.IsChecked == true;
        string? err = _applyAutoSave(want);
        if (err != null)
        {
            AutoSaveToggle.IsChecked = !want;
            ShowSettingsMessage(err, 2);
            return;
        }
        ShowSettingsMessage(want ? "已开启：确认选区或框选松手后，截图自动存入内存" : "已关闭自动保存到内存（已存的截图保留到本次程序结束）", 1);
    }

    private void ShowSettingsMessage(string text, int kind)
    {
        SettingsMsg.Visibility = Visibility.Visible;
        SettingsMsg.Text = text;
        byte r = kind == 2 ? (byte)0xDC : kind == 1 ? (byte)0x05 : (byte)0x25;
        byte g = kind == 2 ? (byte)0x26 : kind == 1 ? (byte)0x96 : (byte)0x63;
        byte b = kind == 2 ? (byte)0x26 : kind == 1 ? (byte)0x69 : (byte)0xEB;
        SettingsMsg.Foreground = new SolidColorBrush(Color.FromRgb(r, g, b));
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (AllowClose) return;
        e.Cancel = true;
        Hide();
        _onHideToTray();
    }
}
