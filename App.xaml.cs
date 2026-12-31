using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;
using ZJie.Models;
using ZJie.Services;
using static ZJie.Services.NativeMethods;

namespace ZJie;

public partial class App : Application
{
    private const string HotkeyWindowTitle = "ZJie.Hidden.Hotkey.7F3A";
    private const int HotkeyId = 1;
    private const int MaxMemoryShots = 12;

    private Mutex? _mutex;
    private HwndSource? _hotkeySource;
    private WinForms.NotifyIcon? _tray;
    private WinForms.ContextMenuStrip? _trayMenu;
    private WelcomeWindow? _welcome;
    private OverlayWindow? _overlay;
    private readonly List<OverlayWindow> _editors = new();
    private readonly List<MemoryShot> _memoryShots = new();
    private BitmapSource? _lastCopiedImage;
    private ImageToastWindow? _imageToast;
    private bool _hotkeyOk;
    private bool _exiting;
    private bool _trayTipShown;
    private bool _captureBusy;
    private AppSettings _settings = new();
    private uint _hotkeyMods = HotkeyUtil.DefaultModifiers;
    private uint _hotkeyVk = HotkeyUtil.DefaultKey;
    private WinForms.ToolStripMenuItem? _trayShotItem;

    private string HotkeyText => HotkeyUtil.Format(_hotkeyMods, _hotkeyVk);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Diag.Log("app startup");
        _settings = AppSettings.Load();
        _hotkeyMods = _settings.HotkeyModifiers;
        _hotkeyVk = _settings.HotkeyKey;
        try
        {
            bool regAuto = AutoStartService.IsEnabled();
            if (regAuto) AutoStartService.Set(true);
            if (_settings.AutoStart != regAuto)
            {
                _settings.AutoStart = regAuto;
                _settings.Save();
            }
        }
        catch (Exception ex)
        {
            Diag.Log("autostart sync failed: " + ex.Message);
        }
        DispatcherUnhandledException += (_, args) =>
        {
            Diag.Log("dispatcher unhandled: " + args.Exception);
            args.Handled = true;
            if (!_exiting)
            {
                try
                {
                    MessageBox.Show("Z截遇到一个小问题：" + args.Exception.Message, "Z截", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                catch
                {
                }
            }
        };

        bool createdNew;
        _mutex = new Mutex(true, @"Local\ZJie.Screenshot.Singleton", out createdNew);
        if (!createdNew)
        {
            var existing = FindWindow(null, HotkeyWindowTitle);
            if (existing != IntPtr.Zero) PostMessage(existing, WM_APP_SHOW, IntPtr.Zero, IntPtr.Zero);
            else MessageBox.Show($"Z截已在后台运行，按 {HotkeyText} 即可截图。", "Z截", MessageBoxButton.OK, MessageBoxImage.Information);
            _mutex.Dispose();
            _mutex = null;
            Shutdown(0);
            return;
        }

        WinForms.Application.EnableVisualStyles();
        SetupHotkey();
        SetupTray();
        var args = Environment.GetCommandLineArgs();
        if (args.Contains("--capture"))
        {
            Dispatcher.BeginInvoke(new Action(StartCapture), DispatcherPriority.ApplicationIdle);
        }
        else if (!args.Contains("--silent"))
        {
            ShowWelcome();
        }
    }

    private void SetupHotkey()
    {
        var parameters = new HwndSourceParameters(HotkeyWindowTitle)
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = 0
        };
        _hotkeySource = new HwndSource(parameters);
        _hotkeySource.AddHook(WndProc);
        _hotkeyOk = RegisterHotKey(_hotkeySource.Handle, HotkeyId, _hotkeyMods | MOD_NOREPEAT, _hotkeyVk);
        Diag.Log($"hotkey {HotkeyText} ok={_hotkeyOk} hwnd=0x{_hotkeySource.Handle.ToInt64():X}");
    }

    private bool TryApplyHotkey(uint modifiers, uint vk)
    {
        if (_hotkeySource == null) return false;
        modifiers &= HotkeyUtil.ModifierMask;
        if (modifiers == _hotkeyMods && vk == _hotkeyVk && _hotkeyOk) return true;
        UnregisterHotKey(_hotkeySource.Handle, HotkeyId);
        bool ok = RegisterHotKey(_hotkeySource.Handle, HotkeyId, modifiers | MOD_NOREPEAT, vk);
        if (!ok)
        {
            _hotkeyOk = RegisterHotKey(_hotkeySource.Handle, HotkeyId, _hotkeyMods | MOD_NOREPEAT, _hotkeyVk);
            Diag.Log($"hotkey change failed {HotkeyUtil.Format(modifiers, vk)} restore={_hotkeyOk}");
            return false;
        }
        _hotkeyMods = modifiers;
        _hotkeyVk = vk;
        _hotkeyOk = true;
        _settings.HotkeyModifiers = modifiers;
        _settings.HotkeyKey = vk;
        _settings.Save();
        UpdateHotkeyUi();
        Diag.Log("hotkey changed " + HotkeyText);
        return true;
    }

    private string? SetAutoStart(bool enabled)
    {
        try
        {
            AutoStartService.Set(enabled);
            _settings.AutoStart = enabled;
            _settings.Save();
            Diag.Log("autostart " + enabled);
            return null;
        }
        catch (Exception ex)
        {
            Diag.Log("autostart failed: " + ex.Message);
            return "设置失败：" + ex.Message;
        }
    }

    private string? SetAutoSaveMemory(bool enabled)
    {
        _settings.AutoSaveMemory = enabled;
        _settings.Save();
        Diag.Log("autosave memory " + enabled);
        return null;
    }

    public bool AutoSaveMemory => _settings.AutoSaveMemory;

    public void AddMemoryShot(BitmapSource image)
    {
        if (image == null) return;
        try
        {
            if (image.CanFreeze && !image.IsFrozen) image.Freeze();
            while (_memoryShots.Count >= MaxMemoryShots) _memoryShots.RemoveAt(_memoryShots.Count - 1);
            _memoryShots.Insert(0, new MemoryShot { Image = image, Time = DateTime.Now });
            Diag.Log($"memory shot saved {image.PixelWidth}x{image.PixelHeight} total={_memoryShots.Count}");
            if (_welcome != null && _welcome.IsVisible) _welcome.RefreshMemory();
        }
        catch (Exception ex)
        {
            Diag.Log("memory shot failed: " + ex.Message);
        }
    }

    public void RemoveMemoryShot(Guid id)
    {
        try
        {
            int removed = _memoryShots.RemoveAll(s => s.Id == id);
            if (removed > 0) Diag.Log($"memory shot removed {id.ToString().Substring(0, 8)} remain={_memoryShots.Count}");
        }
        catch (Exception ex)
        {
            Diag.Log("memory shot remove failed: " + ex.Message);
        }
    }

    private void UpdateHotkeyUi()
    {
        if (_trayShotItem != null) _trayShotItem.ShortcutKeyDisplayString = HotkeyText;
        if (_tray != null) _tray.Text = "Z截 · " + HotkeyText + " 截图";
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            Dispatcher.BeginInvoke(new Action(StartCapture), DispatcherPriority.Normal);
        }
        else if (msg == WM_APP_SHOW)
        {
            handled = true;
            Dispatcher.BeginInvoke(new Action(ShowWelcome), DispatcherPriority.Normal);
        }
        else if (msg == WM_APP_CAPTURE)
        {
            handled = true;
            Dispatcher.BeginInvoke(new Action(StartCapture), DispatcherPriority.Normal);
        }
        return IntPtr.Zero;
    }

    private void SetupTray()
    {
        _trayMenu = new WinForms.ContextMenuStrip
        {
            ShowImageMargin = false,
            Font = new Drawing.Font("Microsoft YaHei UI", 9.5f)
        };
        _trayShotItem = new WinForms.ToolStripMenuItem("截图") { ShortcutKeyDisplayString = HotkeyText };
        _trayShotItem.Font = new Drawing.Font(_trayShotItem.Font, Drawing.FontStyle.Bold);
        _trayShotItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(StartCapture), DispatcherPriority.Normal);
        var show = new WinForms.ToolStripMenuItem("显示主界面");
        show.Click += (_, _) => Dispatcher.BeginInvoke(new Action(ShowWelcome), DispatcherPriority.Normal);
        var exit = new WinForms.ToolStripMenuItem("退出 Z截");
        exit.Click += (_, _) => Dispatcher.BeginInvoke(new Action(ExitApp), DispatcherPriority.Normal);
        _trayMenu.Items.Add(_trayShotItem);
        _trayMenu.Items.Add(show);
        _trayMenu.Items.Add(new WinForms.ToolStripSeparator());
        _trayMenu.Items.Add(exit);

        Drawing.Icon? icon = null;
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path)) icon = Drawing.Icon.ExtractAssociatedIcon(path);
        }
        catch
        {
        }
        _tray = new WinForms.NotifyIcon
        {
            Icon = icon ?? Drawing.SystemIcons.Application,
            Text = "Z截 · " + HotkeyText + " 截图",
            ContextMenuStrip = _trayMenu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => Dispatcher.BeginInvoke(new Action(StartCapture), DispatcherPriority.Normal);
        _tray.BalloonTipClicked += (_, _) => Dispatcher.BeginInvoke(new Action(OpenLastImageEditor), DispatcherPriority.Normal);
    }

    private void ShowWelcome()
    {
        if (_exiting || _overlay != null) return;
        if (_welcome == null)
        {
            _welcome = new WelcomeWindow(StartCapture, OnWelcomeHiddenToTray, TryApplyHotkey, SetAutoStart, SetAutoSaveMemory, () => _memoryShots, OpenImageEditor, RemoveMemoryShot);
        }
        _welcome.SyncSettings(_hotkeyMods, _hotkeyVk, AutoStartService.IsEnabled(), _hotkeyOk, _settings.AutoSaveMemory);
        if (_welcome.WindowState == WindowState.Minimized) _welcome.WindowState = WindowState.Normal;
        if (!_welcome.IsVisible) _welcome.Show();
        _welcome.Activate();
        _welcome.Topmost = true;
        _welcome.Topmost = false;
        _welcome.Focus();
    }

    private void OnWelcomeHiddenToTray()
    {
        if (_trayTipShown) return;
        _trayTipShown = true;
        ShowBalloon("Z截已在后台待命", $"按 {HotkeyText} 随时截图，按 G 取消智能锁定。");
    }

    private void StartCapture()
    {
        if (_exiting) return;
        if (_overlay != null)
        {
            _overlay.Activate();
            return;
        }
        if (_welcome != null && _welcome.IsVisible) _welcome.Hide();
        if (_captureBusy) return;
        _captureBusy = true;
        try
        {
            var snapshot = ScreenCapture.CaptureVirtualScreen(out int vx, out int vy, out int vw, out int vh);
            if (!GetCursorPos(out POINT cursor))
            {
                cursor = new POINT { X = vx + vw / 2, Y = vy + vh / 2 };
            }
            Diag.Log($"capture screen vx={vx} vy={vy} {vw}x{vh} cursor={cursor.X},{cursor.Y}");
            var smart = SmartRegionDetector.GetFastSnapshot(cursor, vx, vy, vw, vh);
            _ = SmartRegionDetector.RequestMapAsync(smart, vx, vy, vw, vh);
            var overlay = new OverlayWindow(snapshot, vx, vy, cursor, smart.WindowRect, smart);
            _overlay = overlay;
            overlay.Closed += (_, _) =>
            {
                if (ReferenceEquals(_overlay, overlay)) _overlay = null;
                Diag.Log("overlay closed");
            };
            overlay.Show();
            _ = RefineSmartAsync(overlay, smart, cursor, vx, vy, vw, vh);
        }
        catch (Exception ex)
        {
            Diag.Log("capture failed: " + ex);
            _overlay = null;
            MessageBox.Show("截图失败：" + ex.Message, "Z截", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _captureBusy = false;
        }
    }

    private async Task RefineSmartAsync(OverlayWindow overlay, SmartSnapshot smart, POINT cursor, int vx, int vy, int vw, int vh)
    {
        int version = overlay.InteractionVersion;
        try
        {
            var refined = await SmartRegionDetector.RefineAsync(smart, cursor, vx, vy, vw, vh);
            if (refined is Rect r && ReferenceEquals(_overlay, overlay) && overlay.InteractionVersion == version)
            {
                overlay.ApplyRefinedSmartRect(r);
            }
        }
        catch (Exception ex)
        {
            Diag.Log("refine failed: " + ex.Message);
        }
    }

    public void ShowBalloon(string title, string text)
    {
        if (_tray == null) return;
        try
        {
            _tray.ShowBalloonTip(3000, title, text, WinForms.ToolTipIcon.Info);
        }
        catch
        {
        }
    }

    public void NotifyImageReady(BitmapSource image, string title, string text)
    {
        _lastCopiedImage = image;
        try
        {
            _imageToast?.Close();
            _imageToast = new ImageToastWindow(image, title, text, OpenLastImageEditor);
            _imageToast.Show();
            _imageToast.Activate();
        }
        catch (Exception ex)
        {
            Diag.Log("image toast failed: " + ex.Message);
            ShowBalloon(title, text + " · 点击继续编辑");
        }
    }

    public void OpenLastImageEditor()
    {
        if (_lastCopiedImage != null) OpenImageEditor(_lastCopiedImage);
    }

    public async void OpenImageEditor(BitmapSource? image)
    {
        if (_exiting || image == null) return;
        try
        {
            var editor = new OverlayWindow(image, 0, 0,
                new POINT { X = image.PixelWidth / 2, Y = image.PixelHeight / 2 },
                new Rect(0, 0, image.PixelWidth, image.PixelHeight), null, true);
            _editors.Add(editor);
            editor.Closed += (_, _) => _editors.Remove(editor);
            editor.Show();
            await Task.Delay(550);
            if (!editor.IsVisible) return;
            SwitchToThisWindow(new WindowInteropHelper(editor).Handle, true);
            editor.Activate();
            editor.Focus();
        }
        catch (Exception ex)
        {
            Diag.Log("open image editor failed: " + ex.Message);
        }
    }

    private void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        try
        {
            if (_hotkeySource != null)
            {
                UnregisterHotKey(_hotkeySource.Handle, HotkeyId);
                _hotkeySource.Dispose();
                _hotkeySource = null;
            }
        }
        catch
        {
        }
        try
        {
            if (_overlay != null)
            {
                _overlay.Close();
                _overlay = null;
            }
        }
        catch
        {
        }
        try
        {
            _imageToast?.Close();
            _imageToast = null;
        }
        catch
        {
        }
        try
        {
            foreach (var editor in _editors.ToArray()) editor.Close();
            _editors.Clear();
        }
        catch
        {
        }
        try
        {
            if (_welcome != null)
            {
                _welcome.AllowClose = true;
                _welcome.Close();
                _welcome = null;
            }
        }
        catch
        {
        }
        try
        {
            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
                _tray = null;
            }
            _trayMenu?.Dispose();
            _trayMenu = null;
        }
        catch
        {
        }
        try
        {
            _mutex?.ReleaseMutex();
        }
        catch
        {
        }
        _mutex?.Dispose();
        _mutex = null;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
                _tray = null;
            }
            _trayMenu?.Dispose();
            _trayMenu = null;
            _hotkeySource?.Dispose();
            _hotkeySource = null;
        }
        catch
        {
        }
        base.OnExit(e);
    }
}
