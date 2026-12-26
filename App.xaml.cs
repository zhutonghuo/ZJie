using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;
using ZJie.Services;
using static ZJie.Services.NativeMethods;

namespace ZJie;

public partial class App : Application
{
    private const string HotkeyWindowTitle = "ZJie.Hidden.Hotkey.7F3A";
    private const int HotkeyId = 1;

    private Mutex? _mutex;
    private HwndSource? _hotkeySource;
    private WinForms.NotifyIcon? _tray;
    private WinForms.ContextMenuStrip? _trayMenu;
    private WelcomeWindow? _welcome;
    private OverlayWindow? _overlay;
    private bool _hotkeyOk;
    private bool _exiting;
    private bool _trayTipShown;
    private bool _captureBusy;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Diag.Log("app startup");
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
            else MessageBox.Show("Z截已在后台运行，按 Ctrl+1 即可截图。", "Z截", MessageBoxButton.OK, MessageBoxImage.Information);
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
        _hotkeyOk = RegisterHotKey(_hotkeySource.Handle, HotkeyId, MOD_CONTROL | MOD_NOREPEAT, VK_1);
        Diag.Log($"hotkey ok={_hotkeyOk} hwnd=0x{_hotkeySource.Handle.ToInt64():X}");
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
        var shot = new WinForms.ToolStripMenuItem("截图") { ShortcutKeyDisplayString = "Ctrl+1" };
        shot.Font = new Drawing.Font(shot.Font, Drawing.FontStyle.Bold);
        shot.Click += (_, _) => Dispatcher.BeginInvoke(new Action(StartCapture), DispatcherPriority.Normal);
        var show = new WinForms.ToolStripMenuItem("显示主界面");
        show.Click += (_, _) => Dispatcher.BeginInvoke(new Action(ShowWelcome), DispatcherPriority.Normal);
        var exit = new WinForms.ToolStripMenuItem("退出 Z截");
        exit.Click += (_, _) => Dispatcher.BeginInvoke(new Action(ExitApp), DispatcherPriority.Normal);
        _trayMenu.Items.Add(shot);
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
            Text = "Z截 · Ctrl+1 截图",
            ContextMenuStrip = _trayMenu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => Dispatcher.BeginInvoke(new Action(StartCapture), DispatcherPriority.Normal);
    }

    private void ShowWelcome()
    {
        if (_exiting || _overlay != null) return;
        if (_welcome == null)
        {
            _welcome = new WelcomeWindow(StartCapture, OnWelcomeHiddenToTray);
        }
        _welcome.HotkeyOk = _hotkeyOk;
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
        ShowBalloon("Z截已在后台待命", "按 Ctrl+1 随时截图，按 G 取消智能锁定。");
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
            var overlay = new OverlayWindow(snapshot, vx, vy, cursor, smart.WindowRect);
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
