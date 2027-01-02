using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using ZJie.Models;
using ZJie.Rendering;
using ZJie.Services;
using static ZJie.Services.NativeMethods;

namespace ZJie;

public partial class OverlayWindow : Window
{
    private enum DragMode
    {
        None,
        Creating,
        Moving,
        Resizing,
        Drawing,
        Ocr
    }

    private static readonly double[] ThicknessDip = { 3.0, 5.0, 8.0 };

    private readonly BitmapSource _snapshot;
    private readonly int _vx;
    private readonly int _vy;
    private readonly double _pxW;
    private readonly double _pxH;
    private readonly List<Annotation> _anns = new();
    private readonly List<OcrWordInfo> _ocrWords = new();
    private readonly HashSet<int> _ocrSelected = new();
    private readonly DispatcherTimer _toastTimer;
    private readonly Typeface _editorTypeface = new(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private double _dipX = 1.0;
    private double _dipY = 1.0;
    private double _pxPerDip = 1.0;
    private bool _closed;
    private bool _isEditorMode;

    private bool _hasSelection;
    private Rect _sel;
    private bool _autoLocked;
    private bool _justUnlocked;
    private DispatcherTimer? _probeTimer;
    private long _lastSmartMs;
    private Point _smartPt;
    private bool _hasSmartPt;
    private IntPtr _smartWaitHwnd;
    private IntPtr _smartTriedHwnd;
    private long _smartTriedMs;
    private DispatcherTimer? _smartPoll;
    private SmartSnapshot? _lastSmartSnapshot;
    private Rect _selView;
    private Rect _selAnimFrom;
    private Rect _selAnimTo;
    private long _selAnimStart;
    private DispatcherTimer? _selAnimTimer;

    private ToolKind _tool = ToolKind.Select;
    private int _thicknessLevel = 1;
    private Color _currentColor = Color.FromRgb(0xFF, 0x4D, 0x4F);

    private DragMode _drag = DragMode.None;
    private Point _dragStartPx;
    private Point _lastMousePx;
    private Rect _dragOrigSel;
    private int _dragHandle = -1;
    private bool _dragMoved;
    private Annotation? _draft;
    private List<Annotation> _beforeAnnotations = new();
    private bool _beforeHasSelection;
    private bool _beforeAutoLocked;

    private bool _ocrMode;
    private bool _ocrBusy;
    private bool _ocrNewline = true;
    private int _ocrRequest;
    private Rect _ocrRect = Rect.Empty;
    private int _ocrHover = -1;
    private int _ocrAnchor = -1;
    private Point _ocrDragStartPx;
    private bool _ocrDragMoved;
    private bool _suppressOcrMouseUp;
    private Rect? _ocrMarquee;

    private bool _textEditing;
    private Point _textOriginPx;
    private Color _textColor;
    private double _textFontPx;
    private int _interactionVersion;

    public int InteractionVersion => _interactionVersion;

    public OverlayWindow(BitmapSource snapshot, int virtualLeft, int virtualTop, POINT cursor, Rect fastScreenRect, SmartSnapshot? initialSmart = null, bool editorMode = false)
    {
        InitializeComponent();
        _isEditorMode = editorMode;
        _lastSmartSnapshot = initialSmart;
        InputMethod.SetIsInputMethodEnabled(Surface, false);
        _snapshot = snapshot;
        _vx = virtualLeft;
        _vy = virtualTop;
        _pxW = snapshot.PixelWidth;
        _pxH = snapshot.PixelHeight;
        if (editorMode)
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            ShowInTaskbar = true;
            Topmost = true;
            AllowsTransparency = false;
            Background = new SolidColorBrush(Color.FromRgb(16, 20, 28));
            Title = "Z截 · 图片编辑";
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            double scale = Math.Min(1440.0 / _pxW, 900.0 / _pxH);
            scale = Math.Min(1.0, scale);
            if (scale <= 0 || double.IsNaN(scale) || double.IsInfinity(scale)) scale = 1.0;
            ToolbarHost.Visibility = Visibility.Visible;
            ToolbarHost.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double toolbarW = ToolbarHost.DesiredSize.Width;
            ToolbarHost.Visibility = Visibility.Collapsed;
            double minW = Math.Max(560, toolbarW + 24);
            Width = Math.Max(minW, _pxW * scale);
            Height = Math.Max(470, _pxH * scale + 84);
            MinWidth = minW;
            MinHeight = 470;
        }
        else
        {
            Left = SystemParameters.VirtualScreenLeft;
            Top = SystemParameters.VirtualScreenTop;
            Width = SystemParameters.VirtualScreenWidth;
            Height = SystemParameters.VirtualScreenHeight;
        }

        Surface.Snapshot = snapshot;
        Surface.Annotations = _anns;
        Surface.OcrWords = _ocrWords;
        Surface.OcrSelected = _ocrSelected;
        _ocrNewline = AppSettings.Load().OcrNewline;

        var local = new Rect(fastScreenRect.X - _vx, fastScreenRect.Y - _vy, fastScreenRect.Width, fastScreenRect.Height);
        local.Intersect(new Rect(0, 0, _pxW, _pxH));
        if (local.Width < 8 || local.Height < 8) local = new Rect(0, 0, _pxW, _pxH);
        _sel = SnapRect(local);
        _selView = _sel;
        _hasSelection = true;
        _autoLocked = !editorMode;
        _lastMousePx = new Point(Math.Clamp(cursor.X - _vx, 0, _pxW), Math.Clamp(cursor.Y - _vy, 0, _pxH));

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1750) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            Toast.Visibility = Visibility.Collapsed;
        };
        SyncSurface();
    }

    public void ApplyRefinedSmartRect(Rect screenRect)
    {
        ApplySmartCandidate(screenRect);
    }

    private bool ApplySmartCandidate(Rect screenRect)
    {
        if (_closed || !_hasSelection || !_autoLocked) return false;
        if (_drag != DragMode.None || _ocrMode || _ocrBusy || _textEditing || _anns.Count > 0) return false;
        var local = new Rect(screenRect.X - _vx, screenRect.Y - _vy, screenRect.Width, screenRect.Height);
        local.Intersect(new Rect(0, 0, _pxW, _pxH));
        if (local.Width < 8 || local.Height < 8) return false;
        var snapped = SnapRect(local);
        if (snapped == _sel) return false;
        _sel = snapped;
        _hasSelection = true;
        Diag.Log($"smart preview => {Dims()}");
        if (_selView.IsEmpty || _selView.Width < 1) _selView = snapped;
        else StartSelAnim(snapped);
        SyncSurface();
        UpdateChrome();
        UpdateCursor(_lastMousePx);
        return true;
    }

    private void StartSelAnim(Rect to)
    {
        _selAnimFrom = _selView;
        _selAnimTo = to;
        _selAnimStart = Environment.TickCount64;
        if (_selAnimTimer == null)
        {
            _selAnimTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(15) };
            _selAnimTimer.Tick += (_, _) => SelAnimTick();
        }
        _selAnimTimer.Stop();
        _selAnimTimer.Start();
    }

    private void StopSelAnim()
    {
        _selAnimTimer?.Stop();
        _selView = _sel;
    }

    private void SelAnimTick()
    {
        if (_closed || _drag != DragMode.None || !_autoLocked || !_hasSelection)
        {
            StopSelAnim();
            return;
        }
        double u = (Environment.TickCount64 - _selAnimStart) / 170.0;
        if (u >= 1.0)
        {
            _selAnimTimer?.Stop();
            _selView = _sel;
        }
        else
        {
            double e = 1.0 - Math.Pow(1.0 - u, 3.0);
            _selView = new Rect(
                _selAnimFrom.X + (_selAnimTo.X - _selAnimFrom.X) * e,
                _selAnimFrom.Y + (_selAnimTo.Y - _selAnimFrom.Y) * e,
                _selAnimFrom.Width + (_selAnimTo.Width - _selAnimFrom.Width) * e,
                _selAnimFrom.Height + (_selAnimTo.Height - _selAnimFrom.Height) * e);
        }
        SyncSurface();
        UpdateChrome();
    }

    private bool CanSmartProbe()
    {
        return !_closed && _autoLocked && !_justUnlocked && _hasSelection && _drag == DragMode.None && _tool == ToolKind.Select
            && !_ocrMode && !_ocrBusy && !_textEditing && _anns.Count == 0;
    }

    private void CancelSmartProbe()
    {
        _probeTimer?.Stop();
        _smartPoll?.Stop();
        _lastSmartSnapshot = null;
        _hasSmartPt = false;
        _smartWaitHwnd = IntPtr.Zero;
    }

    private void KickSmartProbe()
    {
        if (!CanSmartProbe()) return;
        Point p = _lastMousePx;
        if (_hasSmartPt)
        {
            double dx = p.X - _smartPt.X, dy = p.Y - _smartPt.Y;
            if (dx * dx + dy * dy < 4) return;
        }
        _smartPt = p;
        _hasSmartPt = true;
        long now = Environment.TickCount64;
        if (now - _lastSmartMs >= 26)
        {
            _lastSmartMs = now;
            SmartStep();
            return;
        }
        if (_probeTimer == null)
        {
            _probeTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(20) };
            _probeTimer.Tick += ProbeTimer_Tick;
        }
        if (!_probeTimer.IsEnabled) _probeTimer.Start();
    }

    private void ProbeTimer_Tick(object? sender, EventArgs e)
    {
        _probeTimer?.Stop();
        if (!CanSmartProbe()) return;
        _lastSmartMs = Environment.TickCount64;
        SmartStep();
    }

    private void SmartStep()
    {
        if (!CanSmartProbe()) return;
        Point p = _lastMousePx;
        POINT pt = new POINT { X = (int)Math.Round(_vx + p.X), Y = (int)Math.Round(_vy + p.Y) };
        SmartSnapshot? smart = null;
        if (_lastSmartSnapshot != null && _lastSmartSnapshot.RootHwnd != IntPtr.Zero
            && _sel.Width * _sel.Height <= 1200000 && _sel.Contains(p))
        {
            smart = _lastSmartSnapshot;
        }
        if (smart == null)
        {
            try
            {
                smart = SmartRegionDetector.GetFastSnapshot(pt, _vx, _vy, (int)_pxW, (int)_pxH);
                _lastSmartSnapshot = smart;
            }
            catch (Exception ex)
            {
                Diag.Log("smart snapshot error: " + ex.Message);
                return;
            }
        }
        if (!CanSmartProbe()) return;
        var q = SmartRegionDetector.Query(smart, pt, _vx, _vy, (int)_pxW, (int)_pxH);
        if (Diag.Enabled) Diag.Log($"probe class={smart.ClassName} hwnd=0x{smart.RootHwnd.ToInt64():X} shell={smart.IsShell} wr={(int)smart.WindowRect.X},{(int)smart.WindowRect.Y} {(int)smart.WindowRect.Width}x{(int)smart.WindowRect.Height} ready={q.Ready} hit={(q.Hit != null ? q.Hit.TypeName : "null")} rect={(int)q.Rect.X},{(int)q.Rect.Y} {(int)q.Rect.Width}x{(int)q.Rect.Height}");
        if (q.Ready)
        {
            ApplySmartCandidate(q.Rect);
            if (SmartRegionDetector.NeedsRefresh(smart)) TriggerSmartMap(smart);
        }
        else
        {
            ApplySmartCandidate(smart.WindowRect);
            if (!smart.IsShell && smart.RootHwnd != IntPtr.Zero) TriggerSmartMap(smart);
        }
        if (SmartRegionDetector.IsBuilding(smart))
        {
            if (_smartPoll == null)
            {
                _smartPoll = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(130) };
                _smartPoll.Tick += (_, _) =>
                {
                    if (!CanSmartProbe())
                    {
                        _smartPoll?.Stop();
                        return;
                    }
                    SmartStep();
                };
            }
            if (!_smartPoll.IsEnabled) _smartPoll.Start();
        }
        else
        {
            _smartPoll?.Stop();
        }
    }

    private void TriggerSmartMap(SmartSnapshot smart)
    {
        if (smart.IsShell || smart.RootHwnd == IntPtr.Zero) return;
        IntPtr hwnd = smart.RootHwnd;
        long now = Environment.TickCount64;
        if (_smartWaitHwnd == hwnd) return;
        if (_smartTriedHwnd == hwnd && now - _smartTriedMs < 1500) return;
        _smartTriedHwnd = hwnd;
        _smartTriedMs = now;
        var task = SmartRegionDetector.RequestMapAsync(smart, _vx, _vy, (int)_pxW, (int)_pxH);
        if (task.IsCompleted)
        {
            _smartWaitHwnd = IntPtr.Zero;
            return;
        }
        _smartWaitHwnd = hwnd;
        _ = AfterSmartMapAsync(task, hwnd);
    }

    private async Task AfterSmartMapAsync(Task task, IntPtr hwnd)
    {
        try { await Task.WhenAny(task, Task.Delay(SmartRegionDetector.BudgetMs + 700)); }
        catch { }
        if (_smartWaitHwnd == hwnd) _smartWaitHwnd = IntPtr.Zero;
        if (_closed || !CanSmartProbe()) return;
        SmartStep();
    }

    private void ConfirmSmartCandidate(Point p)
    {
        CancelSmartProbe();
        StopSelAnim();
        _autoLocked = false;
        _justUnlocked = false;
        _interactionVersion++;
        _drag = DragMode.None;
        _dragHandle = -1;
        SyncSurface();
        UpdateChrome();
        UpdateCursor(p);
        bool saved = AutoSaveSelectionToMemory();
        ShowToast(saved ? "已确认选区 · 已自动存入内存 · 拖动边角可微调" : "已确认选区 · 拖动边角可微调，选工具即可批注", false);
        Diag.Log($"smart confirm => {Dims()} memory={saved}");
    }

    private bool AutoSaveSelectionToMemory()
    {
        if (_isEditorMode || _closed || !_hasSelection) return false;
        if (_sel.Width < 2 || _sel.Height < 2) return false;
        if (Application.Current is not App app || !app.AutoSaveMemory) return false;
        try
        {
            var bmp = ExportBitmap(false);
            app.AddMemoryShot(bmp);
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log("auto save memory failed: " + ex.Message);
            return false;
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _dipX = Surface.ActualWidth / _pxW;
        _dipY = Surface.ActualHeight / _pxH;
        _pxPerDip = 1.0 / Math.Max(0.0001, _dipX);
        Surface.SizeChanged += Surface_SizeChanged;
        SyncSurface();
        UpdateChrome();
        UpdateCursor(_lastMousePx);
        Activate();
        SetForegroundWindow(new WindowInteropHelper(this).Handle);
        FocusCanvas();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        _ocrRequest++;
        CancelSmartProbe();
        CloseOcrMenu();
        _selAnimTimer?.Stop();
        _toastTimer.Stop();
        if (Surface.IsMouseCaptured) Surface.ReleaseMouseCapture();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_textEditing) return;
        Key key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (key == Key.Escape)
        {
            if (_drag == DragMode.Drawing)
            {
                CancelDraft();
                e.Handled = true;
                return;
            }
            if (_ocrMode || _ocrBusy)
            {
                ExitOcrMode(true);
                SyncSurface();
                UpdateChrome();
                FocusCanvas();
                e.Handled = true;
                return;
            }
            CloseOverlay();
            e.Handled = true;
            return;
        }

        if (ctrl)
        {
            if (key == Key.C)
            {
                if (_ocrMode || _ocrBusy)
                {
                    if (!_ocrBusy) CopySelectedOcrText(true);
                }
                else
                {
                    CopyImageAndClose();
                }
                e.Handled = true;
                return;
            }
            if (key == Key.S)
            {
                SaveImage();
                e.Handled = true;
                return;
            }
            if (key == Key.Z)
            {
                Undo();
                e.Handled = true;
                return;
            }
            if (key == Key.A && _ocrMode && !_ocrBusy)
            {
                SelectAllOcr();
                e.Handled = true;
                return;
            }
            return;
        }

        if (alt) return;

        if (key == Key.G)
        {
            UnlockToManual();
            e.Handled = true;
            return;
        }

        if (key == Key.Enter)
        {
            if (_ocrMode || _ocrBusy)
            {
                if (!_ocrBusy) CopySelectedOcrText(true);
            }
            else
            {
                CopyImageAndClose();
            }
            e.Handled = true;
            return;
        }

        if (_hasSelection && _tool == ToolKind.Select && !_ocrMode && key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            int step = shift ? 10 : 1;
            double dx = key == Key.Left ? -step : key == Key.Right ? step : 0;
            double dy = key == Key.Up ? -step : key == Key.Down ? step : 0;
            NudgeSelection(dx, dy);
            e.Handled = true;
            return;
        }

        switch (key)
        {
            case Key.V:
                SetTool(ToolKind.Select);
                e.Handled = true;
                break;
            case Key.R:
                SetTool(ToolKind.Rect);
                e.Handled = true;
                break;
            case Key.O:
                SetTool(ToolKind.Ellipse);
                e.Handled = true;
                break;
            case Key.A:
                SetTool(ToolKind.Arrow);
                e.Handled = true;
                break;
            case Key.P:
                SetTool(ToolKind.Pen);
                e.Handled = true;
                break;
            case Key.M:
                SetTool(ToolKind.Marker);
                e.Handled = true;
                break;
            case Key.T:
                SetTool(ToolKind.Text);
                e.Handled = true;
                break;
            case Key.F:
                _ = ToggleOcrAsync();
                e.Handled = true;
                break;
            case Key.N when _ocrMode && !_ocrBusy:
                SetOcrNewline(!_ocrNewline);
                e.Handled = true;
                break;
        }
    }

    private void Surface_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_closed) return;
        if (e.ChangedButton == MouseButton.Right)
        {
            if (_ocrMode && !_ocrBusy) HandleOcrRightClick(e);
            return;
        }
        if (e.ChangedButton != MouseButton.Left) return;
        if (_textEditing) CommitText(false);
        FocusCanvas();
        Point p = GetPx(e);
        _lastMousePx = p;
        _interactionVersion++;

        if (_ocrMode)
        {
            if (!_ocrBusy) HandleOcrMouseDown(e, p);
            e.Handled = true;
            return;
        }

        if (_tool == ToolKind.Select || !_hasSelection)
        {
            if (_tool != ToolKind.Select) SetTool(ToolKind.Select, false);
            HandleSelectMouseDown(p);
            e.Handled = true;
            return;
        }

        if (!_sel.Contains(p)) return;
        if (_tool == ToolKind.Text)
        {
            BeginText(p);
            e.Handled = true;
            return;
        }
        StartDrawing(p);
        e.Handled = true;
    }

    private void Surface_MouseMove(object sender, MouseEventArgs e)
    {
        if (_closed) return;
        Point p = GetPx(e);
        _lastMousePx = p;
        if (_drag == DragMode.None)
        {
            if (_ocrMode && !_ocrBusy && _ocrWords.Count > 0)
            {
                int hover = _sel.Contains(p) ? WordAt(p) : -1;
                if (hover != _ocrHover)
                {
                    _ocrHover = hover;
                    SyncSurface();
                }
            }
            if (CanSmartProbe() && !IsOverChrome(p)) KickSmartProbe();
            UpdateCursor(p);
            return;
        }

        switch (_drag)
        {
            case DragMode.Creating:
                UpdateCreating(p);
                break;
            case DragMode.Moving:
                UpdateMoving(p);
                break;
            case DragMode.Resizing:
                UpdateResizing(p);
                break;
            case DragMode.Drawing:
                UpdateDrawing(p);
                break;
            case DragMode.Ocr:
                UpdateOcrDrag(p);
                break;
        }
    }

    private void Surface_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_closed || e.ChangedButton != MouseButton.Left || _drag == DragMode.None) return;
        Point p = GetPx(e);
        var mode = _drag;
        _drag = DragMode.None;
        if (Surface.IsMouseCaptured) Surface.ReleaseMouseCapture();

        if (mode == DragMode.Creating)
        {
            FinishCreating();
        }
        else if (mode == DragMode.Drawing)
        {
            FinishDrawing();
        }
        else if (mode == DragMode.Ocr)
        {
            FinishOcrDrag();
        }
        else
        {
            UpdateChrome();
            UpdateCursor(p);
        }
        e.Handled = true;
    }

    private void Surface_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_drag == DragMode.None && _ocrHover != -1)
        {
            _ocrHover = -1;
            SyncSurface();
        }
    }

    private void HandleSelectMouseDown(Point p)
    {
        Point q = RoundClamp(p);
        bool wasSelection = _hasSelection;
        if (_autoLocked && wasSelection && _tool == ToolKind.Select && !_ocrMode && !_ocrBusy && _sel.Contains(q))
        {
            ConfirmSmartCandidate(p);
            return;
        }
        CancelSmartProbe();
        int handle = wasSelection ? HitHandle(p) : -1;
        if (handle >= 0)
        {
            ResetOcrData();
            _drag = DragMode.Resizing;
            _dragHandle = handle;
            _dragOrigSel = _sel;
            _dragStartPx = q;
            _dragMoved = false;
            _autoLocked = false;
            _beforeHasSelection = _hasSelection;
            _beforeAutoLocked = _autoLocked;
            _beforeAnnotations = new List<Annotation>(_anns);
            Surface.CaptureMouse();
            SyncSurface();
            UpdateChrome();
            UpdateCursor(p);
            return;
        }

        if (wasSelection && _sel.Contains(p))
        {
            ResetOcrData();
            _drag = DragMode.Moving;
            _dragOrigSel = _sel;
            _dragStartPx = q;
            _dragMoved = false;
            _autoLocked = false;
            _beforeHasSelection = _hasSelection;
            _beforeAutoLocked = _autoLocked;
            _beforeAnnotations = new List<Annotation>(_anns);
            Surface.CaptureMouse();
            SyncSurface();
            UpdateChrome();
            UpdateCursor(p);
            return;
        }

        _beforeHasSelection = _hasSelection;
        _beforeAutoLocked = _autoLocked;
        _beforeAnnotations = new List<Annotation>(_anns);
        _dragOrigSel = _sel;
        ResetOcrData();
        _anns.Clear();
        _drag = DragMode.Creating;
        _dragStartPx = q;
        _dragMoved = false;
        _hasSelection = false;
        _sel = Rect.Empty;
        _autoLocked = false;
        _tool = ToolKind.Select;
        _draft = null;
        Surface.CaptureMouse();
        SyncSurface();
        UpdateChrome();
        UpdateCursor(p);
    }

    private void UpdateCreating(Point p)
    {
        Point q = RoundClamp(p);
        double dx = Math.Abs(q.X - _dragStartPx.X);
        double dy = Math.Abs(q.Y - _dragStartPx.Y);
        if (!_dragMoved && dx < 2 && dy < 2) return;
        _dragMoved = true;
        var rect = SnapRect(RectFromPoints(_dragStartPx, q));
        if (rect.Width < 2 || rect.Height < 2) return;
        bool changed = false;
        if (!_hasSelection)
        {
            _hasSelection = true;
            _justUnlocked = false;
            changed = true;
        }
        Rect old = _sel;
        _sel = rect;
        _autoLocked = false;
        SyncSurface();
        if (changed || old != rect) UpdateChrome();
        UpdateCursor(p);
    }

    private void FinishCreating()
    {
        if (_dragMoved && _hasSelection && _sel.Width >= 2 && _sel.Height >= 2)
        {
            _autoLocked = false;
            _tool = ToolKind.Select;
            _anns.Clear();
            SyncSurface();
            UpdateChrome();
            UpdateCursor(_lastMousePx);
            if (AutoSaveSelectionToMemory()) ShowToast("已框选完成 · 已自动存入内存", false);
            return;
        }

        _anns.Clear();
        _anns.AddRange(_beforeAnnotations);
        _hasSelection = _beforeHasSelection;
        _sel = _beforeHasSelection ? _dragOrigSel : Rect.Empty;
        _autoLocked = _beforeAutoLocked;
        _tool = ToolKind.Select;
        SyncSurface();
        UpdateChrome();
        UpdateCursor(_lastMousePx);
    }

    private void UpdateMoving(Point p)
    {
        double dx = p.X - _dragStartPx.X;
        double dy = p.Y - _dragStartPx.Y;
        if (!_dragMoved && Math.Abs(dx) < 1 && Math.Abs(dy) < 1) return;
        _dragMoved = true;
        double nx = Math.Clamp(Math.Round(_dragOrigSel.X + dx), 0, Math.Max(0, _pxW - _dragOrigSel.Width));
        double ny = Math.Clamp(Math.Round(_dragOrigSel.Y + dy), 0, Math.Max(0, _pxH - _dragOrigSel.Height));
        _sel = new Rect(nx, ny, _dragOrigSel.Width, _dragOrigSel.Height);
        _autoLocked = false;
        SyncSurface();
        UpdateChrome();
    }

    private void UpdateResizing(Point p)
    {
        Point q = RoundClamp(p);
        double l = _dragOrigSel.Left;
        double t = _dragOrigSel.Top;
        double r = _dragOrigSel.Right;
        double b = _dragOrigSel.Bottom;
        bool left = _dragHandle is 0 or 6 or 7;
        bool right = _dragHandle is 2 or 3 or 4;
        bool top = _dragHandle is 0 or 1 or 2;
        bool bottom = _dragHandle is 4 or 5 or 6;
        if (left) l = q.X;
        if (right) r = q.X;
        if (top) t = q.Y;
        if (bottom) b = q.Y;
        if (left) l = Math.Clamp(l, 0, Math.Max(0, r - 2));
        if (right) r = Math.Clamp(r, Math.Min(_pxW, l + 2), _pxW);
        if (top) t = Math.Clamp(t, 0, Math.Max(0, b - 2));
        if (bottom) b = Math.Clamp(b, Math.Min(_pxH, t + 2), _pxH);
        _sel = SnapRect(new Rect(l, t, Math.Max(2, r - l), Math.Max(2, b - t)));
        _autoLocked = false;
        _dragMoved = true;
        SyncSurface();
        UpdateChrome();
    }

    private void NudgeSelection(double dx, double dy)
    {
        if (_drag != DragMode.None) return;
        ResetOcrData();
        double nx = Math.Clamp(_sel.X + dx, 0, Math.Max(0, _pxW - _sel.Width));
        double ny = Math.Clamp(_sel.Y + dy, 0, Math.Max(0, _pxH - _sel.Height));
        if (Math.Abs(nx - _sel.X) < 0.01 && Math.Abs(ny - _sel.Y) < 0.01) return;
        _sel = new Rect(nx, ny, _sel.Width, _sel.Height);
        _autoLocked = false;
        _interactionVersion++;
        SyncSurface();
        UpdateChrome();
    }

    private void StartDrawing(Point p)
    {
        if (_ocrMode || _ocrBusy) ExitOcrMode(true);
        double thickness = ThicknessDip[_thicknessLevel] * _pxPerDip;
        if (_tool == ToolKind.Marker) thickness *= 3.4;
        var a = new Annotation
        {
            Kind = _tool,
            Color = _currentColor,
            Thickness = thickness,
            Start = p,
            End = p
        };
        if (_tool is ToolKind.Pen or ToolKind.Marker) a.Points.Add(p);
        _draft = a;
        _drag = DragMode.Drawing;
        _dragStartPx = p;
        _autoLocked = false;
        Surface.CaptureMouse();
        SyncSurface();
        UpdateChrome();
    }

    private void UpdateDrawing(Point p)
    {
        if (_draft == null) return;
        double maxX = _sel.Right;
        double maxY = _sel.Bottom;
        var q = new Point(Math.Clamp(p.X, _sel.Left, maxX), Math.Clamp(p.Y, _sel.Top, maxY));
        if (_draft.Kind is ToolKind.Pen or ToolKind.Marker)
        {
            var last = _draft.Points[^1];
            double dx = q.X - last.X;
            double dy = q.Y - last.Y;
            if (dx * dx + dy * dy >= Math.Pow(Math.Max(1.0, 0.8 * _pxPerDip), 2))
            {
                _draft.Points.Add(q);
            }
        }
        else if (_draft.Kind == ToolKind.Arrow)
        {
            var end = q;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                double dx = q.X - _dragStartPx.X;
                double dy = q.Y - _dragStartPx.Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len > 0.01)
                {
                    double angle = Math.Atan2(dy, dx);
                    double step = Math.PI / 4;
                    double snapped = Math.Round(angle / step) * step;
                    end = new Point(_dragStartPx.X + Math.Cos(snapped) * len, _dragStartPx.Y + Math.Sin(snapped) * len);
                    end.X = Math.Clamp(end.X, _sel.Left, maxX);
                    end.Y = Math.Clamp(end.Y, _sel.Top, maxY);
                }
            }
            _draft.End = end;
        }
        else
        {
            var end = q;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                double dx = q.X - _dragStartPx.X;
                double dy = q.Y - _dragStartPx.Y;
                double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
                double sx = dx >= 0 ? 1 : -1;
                double sy = dy >= 0 ? 1 : -1;
                double ex = _dragStartPx.X + sx * side;
                double ey = _dragStartPx.Y + sy * side;
                if (ex < _sel.Left || ex > maxX)
                {
                    side = Math.Min(side, Math.Max(0, sx > 0 ? maxX - _dragStartPx.X : _dragStartPx.X - _sel.Left));
                    side = Math.Min(side, Math.Max(0, sy > 0 ? maxY - _dragStartPx.Y : _dragStartPx.Y - _sel.Top));
                    ex = _dragStartPx.X + sx * side;
                    ey = _dragStartPx.Y + sy * side;
                }
                end = new Point(Math.Clamp(ex, _sel.Left, maxX), Math.Clamp(ey, _sel.Top, maxY));
            }
            _draft.End = end;
            _draft.Rect = SnapRect(RectFromPoints(_dragStartPx, end));
            _draft.Start = new Point(_draft.Rect.X, _draft.Rect.Y);
        }
        _dragMoved = true;
        SyncSurface();
    }

    private void FinishDrawing()
    {
        var d = _draft;
        _draft = null;
        if (d != null)
        {
            bool valid = d.Kind switch
            {
                ToolKind.Pen or ToolKind.Marker => d.Points.Count >= 2,
                ToolKind.Rect or ToolKind.Ellipse => d.Rect.Width >= 3 && d.Rect.Height >= 3,
                ToolKind.Arrow => Distance(d.Start, d.End) >= 4 * _pxPerDip,
                _ => false
            };
            if (valid) _anns.Add(d);
        }
        _dragMoved = false;
        SyncSurface();
        UpdateChrome();
        UpdateCursor(_lastMousePx);
    }

    private void CancelDraft()
    {
        _draft = null;
        if (_drag == DragMode.Drawing)
        {
            _drag = DragMode.None;
            if (Surface.IsMouseCaptured) Surface.ReleaseMouseCapture();
        }
        SyncSurface();
    }

    private void Undo()
    {
        if (_drag == DragMode.Drawing)
        {
            CancelDraft();
            UpdateChrome();
            return;
        }
        if (_anns.Count == 0) return;
        _anns.RemoveAt(_anns.Count - 1);
        SyncSurface();
        UpdateChrome();
    }

    private void HandleOcrMouseDown(MouseButtonEventArgs e, Point p)
    {
        if (!_hasSelection || _ocrWords.Count == 0) return;
        if (!_sel.Contains(p)) return;
        _drag = DragMode.Ocr;
        if (e.ClickCount >= 2)
        {
            int idx = WordAt(p);
            if (idx < 0) idx = WordNearWithin(p, 26 * _pxPerDip);
            if (idx >= 0)
            {
                int line = _ocrWords[idx].LineIndex;
                _ocrSelected.Clear();
                for (int i = 0; i < _ocrWords.Count; i++)
                {
                    if (_ocrWords[i].LineIndex == line) _ocrSelected.Add(i);
                }
                _ocrHover = -1;
                _ocrAnchor = -1;
                _ocrMarquee = null;
                _suppressOcrMouseUp = true;
                SyncSurface();
                ShowToast($"已选中整行 {_ocrSelected.Count} 段 · Ctrl+C 或右键复制", false);
                e.Handled = true;
            }
            return;
        }

        int hit = WordAt(p);
        _ocrDragMoved = false;
        _ocrDragStartPx = p;
        _ocrMarquee = null;
        _suppressOcrMouseUp = false;
        if (hit >= 0)
        {
            _ocrAnchor = hit;
            _ocrSelected.Clear();
            _ocrSelected.Add(hit);
            _ocrHover = -1;
        }
        else
        {
            _ocrAnchor = -1;
            _ocrSelected.Clear();
            _ocrMarquee = new Rect(Math.Round(p.X), Math.Round(p.Y), 0, 0);
        }
        Surface.CaptureMouse();
        SyncSurface();
    }

    private void UpdateOcrDrag(Point p)
    {
        if (_ocrWords.Count == 0) return;
        if (_ocrAnchor >= 0)
        {
            if (Distance(p, _ocrDragStartPx) > 2.0 * _pxPerDip) _ocrDragMoved = true;
            int end = WordNearest(p);
            if (end < 0) end = _ocrAnchor;
            _ocrSelected.Clear();
            int a = Math.Min(_ocrAnchor, end);
            int b = Math.Max(_ocrAnchor, end);
            for (int i = a; i <= b; i++) _ocrSelected.Add(i);
            _ocrHover = -1;
        }
        else
        {
            Point q = RoundClamp(p);
            var r = SnapRect(RectFromPoints(_ocrDragStartPx, q));
            _ocrMarquee = r;
            _ocrDragMoved = r.Width >= 2 || r.Height >= 2;
            _ocrSelected.Clear();
            if (r.Width > 0 && r.Height > 0)
            {
                for (int i = 0; i < _ocrWords.Count; i++)
                {
                    if (_ocrWords[i].Rect.IntersectsWith(r)) _ocrSelected.Add(i);
                }
            }
        }
        SyncSurface();
    }

    private void FinishOcrDrag()
    {
        if (_suppressOcrMouseUp)
        {
            _suppressOcrMouseUp = false;
            _ocrAnchor = -1;
            _ocrMarquee = null;
            SyncSurface();
            return;
        }
        bool moved = _ocrDragMoved;
        _ocrAnchor = -1;
        _ocrMarquee = null;
        _ocrHover = -1;
        SyncSurface();
        if (_ocrSelected.Count > 0)
        {
            string what = moved ? $"已选 {_ocrSelected.Count} 段" : "已选中 1 段";
            ShowToast($"{what} · Ctrl+C 或右键复制", false);
        }
    }

    private void HandleOcrRightClick(MouseButtonEventArgs e)
    {
        if (!_hasSelection || _ocrWords.Count == 0) return;
        Point p = GetPx(e);
        _lastMousePx = p;
        if (!_sel.Contains(p)) return;
        FocusCanvas();
        int hit = WordAt(p);
        if (hit >= 0 && !_ocrSelected.Contains(hit))
        {
            _ocrSelected.Clear();
            _ocrSelected.Add(hit);
            _ocrHover = -1;
            SyncSurface();
            UpdateChrome();
        }
        ShowOcrMenu();
        e.Handled = true;
    }

    private ContextMenu? _ocrMenu;
    private MenuItem? _ocrMenuCopy;
    private MenuItem? _ocrMenuSelectAll;

    private void EnsureOcrMenu()
    {
        if (_ocrMenu != null) return;
        _ocrMenu = new ContextMenu
        {
            Style = (Style)FindResource("OcrMenuStyle"),
            Placement = PlacementMode.MousePoint,
            PlacementTarget = Surface,
            StaysOpen = false
        };
        var itemStyle = (Style)FindResource("OcrMenuItemStyle");
        _ocrMenuCopy = new MenuItem { Header = "复制", InputGestureText = "Ctrl+C", Style = itemStyle };
        _ocrMenuCopy.Click += (_, _) =>
        {
            CopySelectedOcrText(false);
            FocusCanvas();
        };
        _ocrMenuSelectAll = new MenuItem { Header = "全选", InputGestureText = "Ctrl+A", Style = itemStyle };
        _ocrMenuSelectAll.Click += (_, _) =>
        {
            SelectAllOcr();
            FocusCanvas();
        };
        _ocrMenu.Items.Add(_ocrMenuCopy);
        _ocrMenu.Items.Add(_ocrMenuSelectAll);
    }

    private void ShowOcrMenu()
    {
        EnsureOcrMenu();
        if (_ocrMenuCopy != null) _ocrMenuCopy.IsEnabled = _ocrSelected.Count > 0;
        if (_ocrMenuSelectAll != null) _ocrMenuSelectAll.IsEnabled = _ocrWords.Count > 0;
        if (_ocrMenu != null) _ocrMenu.IsOpen = true;
    }

    private void CloseOcrMenu()
    {
        if (_ocrMenu != null && _ocrMenu.IsOpen) _ocrMenu.IsOpen = false;
    }

    private int WordAt(Point p)
    {
        double pad = 2.0 * _pxPerDip;
        for (int i = 0; i < _ocrWords.Count; i++)
        {
            var r = _ocrWords[i].Rect;
            if (p.X >= r.Left - pad && p.X <= r.Right + pad && p.Y >= r.Top - pad && p.Y <= r.Bottom + pad) return i;
        }
        return -1;
    }

    private int WordNearest(Point p)
    {
        int best = -1;
        double bestScore = double.MaxValue;
        for (int i = 0; i < _ocrWords.Count; i++)
        {
            var r = _ocrWords[i].Rect;
            double dx = p.X < r.Left ? r.Left - p.X : p.X > r.Right ? p.X - r.Right : 0;
            double dy = p.Y < r.Top ? r.Top - p.Y : p.Y > r.Bottom ? p.Y - r.Bottom : 0;
            double score = dx + dy * 3.2;
            if (score < bestScore)
            {
                bestScore = score;
                best = i;
            }
        }
        return best;
    }

    private int WordNearWithin(Point p, double range)
    {
        int best = -1;
        double bestDist = double.MaxValue;
        for (int i = 0; i < _ocrWords.Count; i++)
        {
            var r = _ocrWords[i].Rect;
            double dx = p.X < r.Left ? r.Left - p.X : p.X > r.Right ? p.X - r.Right : 0;
            double dy = p.Y < r.Top ? r.Top - p.Y : p.Y > r.Bottom ? p.Y - r.Bottom : 0;
            double d = Math.Sqrt(dx * dx + dy * dy);
            if (d <= range && d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best;
    }

    private void SelectAllOcr()
    {
        if (!_ocrMode || _ocrBusy || _ocrWords.Count == 0) return;
        _ocrSelected.Clear();
        for (int i = 0; i < _ocrWords.Count; i++) _ocrSelected.Add(i);
        _ocrHover = -1;
        _ocrMarquee = null;
        SyncSurface();
        ShowToast($"已全选 {_ocrWords.Count} 段 · 按 Ctrl+C 复制", false);
    }

    private void CopySelectedOcrText(bool warnIfEmpty)
    {
        if (_ocrSelected.Count == 0)
        {
            if (warnIfEmpty) ShowToast("先用鼠标拖选要复制的文字", true);
            return;
        }
        var selected = new List<OcrWordInfo>();
        for (int i = 0; i < _ocrWords.Count; i++)
        {
            if (_ocrSelected.Contains(i)) selected.Add(_ocrWords[i]);
        }
        selected.Sort((a, b) =>
        {
            int c = a.LineIndex.CompareTo(b.LineIndex);
            return c != 0 ? c : a.WordIndex.CompareTo(b.WordIndex);
        });
        string text = BuildOcrText(selected);
        if (string.IsNullOrEmpty(text))
        {
            if (warnIfEmpty) ShowToast("没有可复制的文字", true);
            return;
        }
        try
        {
            ClipboardService.SetTextWithRetry(text);
            string suffix = text.Contains('\n') ? " · 多行" : "";
            ShowToast($"已复制 {text.Length} 个字符{suffix}", false);
        }
        catch (Exception ex)
        {
            Diag.Log("copy ocr failed: " + ex);
            ShowToast("复制失败：剪贴板正被占用", true);
        }
    }

    private string BuildOcrText(List<OcrWordInfo> selected)
    {
        var sb = new System.Text.StringBuilder();
        OcrWordInfo? prev = null;
        foreach (var w in selected)
        {
            if (prev == null)
            {
                sb.Append(w.Text);
                prev = w;
                continue;
            }
            double ph = Math.Max(1.0, Math.Max(prev.Rect.Height, w.Rect.Height));
            double pcy = prev.Rect.Top + prev.Rect.Height / 2;
            double wcy = w.Rect.Top + w.Rect.Height / 2;
            double vDiff = Math.Abs(wcy - pcy);
            bool sameLine = vDiff <= ph * 0.6;
            bool lineChanged = w.LineIndex != prev.LineIndex;
            bool breakHere = EndsSentence(prev.Text) || (lineChanged && !sameLine);
            if (_ocrNewline && breakHere)
            {
                sb.Append('\n');
                sb.Append(w.Text);
                prev = w;
                continue;
            }
            if (!sameLine)
            {
                if (NeedSpace(prev.Text, w.Text)) sb.Append(' ');
            }
            else
            {
                double gap = w.Rect.Left - prev.Rect.Right;
                if (gap > ph * 0.16 || NeedSpace(prev.Text, w.Text)) sb.Append(' ');
            }
            sb.Append(w.Text);
            prev = w;
        }
        return sb.ToString();
    }

    private static bool EndsSentence(string t)
    {
        if (t.Length == 0) return false;
        char c = t[^1];
        return c is '。' or '！' or '？' or '；' or '!' or '?' or ';' or '…' or '‼' or '⁇' or '⁈' or '⁉';
    }

    private static bool NeedSpace(string prev, string next)
    {
        if (prev.Length == 0 || next.Length == 0) return false;
        char l = prev[^1];
        char r = next[0];
        bool lw = l < 128 && char.IsLetterOrDigit(l);
        bool rw = r < 128 && char.IsLetterOrDigit(r);
        if (lw && rw) return true;
        if (lw && (r == '$' || r == '#')) return true;
        if (",.;:!?%)]}".IndexOf(l) >= 0 && rw) return true;
        return false;
    }

    private async Task ToggleOcrAsync()
    {
        if (_ocrBusy)
        {
            ExitOcrMode(true);
            SyncSurface();
            UpdateChrome();
            FocusCanvas();
            return;
        }
        if (_ocrMode)
        {
            ExitOcrMode(true);
            SyncSurface();
            UpdateChrome();
            FocusCanvas();
            return;
        }
        if (!_hasSelection) return;
        if (_textEditing) CommitText(false);
        CancelDraft();
        _interactionVersion++;
        _tool = ToolKind.Select;
        _drag = DragMode.None;
        if (_ocrWords.Count > 0 && _ocrRect == _sel)
        {
            _ocrMode = true;
            _ocrSelected.Clear();
            _ocrHover = -1;
            _ocrMarquee = null;
            SyncSurface();
            UpdateChrome();
            FocusCanvas();
            return;
        }
        await RunOcrAsync();
    }

    private async Task RunOcrAsync()
    {
        int token = ++_ocrRequest;
        var region = _sel;
        _tool = ToolKind.Select;
        _draft = null;
        _ocrMode = true;
        _ocrBusy = true;
        _ocrWords.Clear();
        _ocrRect = Rect.Empty;
        _ocrSelected.Clear();
        _ocrHover = -1;
        _ocrMarquee = null;
        _ocrAnchor = -1;
        SyncSurface();
        UpdateChrome();
        FocusCanvas();

        var crop = new CroppedBitmap(_snapshot, ToIntRect(region));
        crop.Freeze();
        List<OcrWordInfo> words;
        try
        {
            words = await Task.Run(async () => await OcrService.RecognizeAsync(crop));
        }
        catch (Exception ex)
        {
            Diag.Log("ocr failed: " + ex);
            if (token != _ocrRequest || _closed) return;
            _ocrBusy = false;
            _ocrMode = false;
            _ocrWords.Clear();
            _ocrRect = Rect.Empty;
            ShowToast(FriendlyOcrError(ex), true);
            SyncSurface();
            UpdateChrome();
            FocusCanvas();
            return;
        }
        if (token != _ocrRequest || _closed) return;
        if (!_hasSelection || _sel != region) return;
        foreach (var w in words)
        {
            w.Rect = new Rect(w.Rect.X + region.X, w.Rect.Y + region.Y, w.Rect.Width, w.Rect.Height);
        }
        _ocrWords.AddRange(words);
        if (Diag.Enabled)
        {
            Diag.Log("ocr segs: " + string.Join(" | ", words.Take(16).Select(w => $"{w.Text}@{(int)w.Rect.X},{(int)w.Rect.Y},{(int)w.Rect.Width}x{(int)w.Rect.Height}")));
        }
        _ocrRect = region;
        _ocrBusy = false;
        _ocrMode = true;
        _ocrSelected.Clear();
        _ocrHover = -1;
        SyncSurface();
        UpdateChrome();
        FocusCanvas();
    }

    private static string FriendlyOcrError(Exception ex)
    {
        string msg = ex.Message ?? "";
        if (msg.Contains("语言包")) return "系统未安装可用的 OCR 语言包";
        if (msg.Contains("language", StringComparison.OrdinalIgnoreCase) || msg.Contains("recognizer", StringComparison.OrdinalIgnoreCase))
            return "系统缺少 OCR 识别语言，请在 Windows 设置中安装中文语言包";
        return "文字识别失败，请调整区域后重试";
    }

    private void ExitOcrMode(bool clearSelection)
    {
        CloseOcrMenu();
        _ocrRequest++;
        _ocrMode = false;
        _ocrBusy = false;
        _ocrHover = -1;
        _ocrMarquee = null;
        _ocrAnchor = -1;
        _suppressOcrMouseUp = false;
        if (clearSelection) _ocrSelected.Clear();
    }

    private void ResetOcrData()
    {
        ExitOcrMode(true);
        _ocrWords.Clear();
        _ocrRect = Rect.Empty;
        _ocrSelected.Clear();
    }

    private void BeginText(Point p)
    {
        if (_textEditing) CommitText(false);
        _textOriginPx = new Point(
            Math.Clamp(p.X, _sel.Left + 2, Math.Max(_sel.Left + 2, _sel.Right - 14)),
            Math.Clamp(p.Y, _sel.Top + 2, Math.Max(_sel.Top + 2, _sel.Bottom - 16)));
        _textColor = _currentColor;
        _textFontPx = 23.0 * _pxPerDip;
        _textEditing = true;
        TextEditor.Text = "";
        TextEditor.FontSize = 23.0;
        var editorColor = Luminance(_textColor) < 0.28 ? Colors.White : _textColor;
        var editorBrush = new SolidColorBrush(editorColor);
        TextEditor.Foreground = editorBrush;
        TextEditor.CaretBrush = editorBrush;
        TextEditor.BorderBrush = new SolidColorBrush(_textColor);
        double mLeft = Math.Max(0, _textOriginPx.X * _dipX - 4);
        double mTop = Math.Max(0, _textOriginPx.Y * _dipY - 4);
        TextEditor.Margin = new Thickness(mLeft, mTop, 0, 0);
        double maxWidth = Math.Max(160, Surface.ActualWidth - mLeft - 16);
        TextEditor.MaxWidth = maxWidth;
        TextEditor.Visibility = Visibility.Visible;
        UpdateTextEditorSize();
        TextEditor.Focus();
        Keyboard.Focus(TextEditor);
    }

    private static double Luminance(Color c)
    {
        return (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
    }

    private void UpdateTextEditorSize()
    {
        if (!_textEditing) return;
        string sample = TextEditor.Text.Length == 0 ? " " : TextEditor.Text;
        var ft = new FormattedText(sample, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, _editorTypeface, TextEditor.FontSize, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        double maxWidth = Math.Max(160, Surface.ActualWidth - TextEditor.Margin.Left - 16);
        TextEditor.Width = Math.Clamp(ft.WidthIncludingTrailingWhitespace + 20, 96, maxWidth);
        TextEditor.Height = Math.Clamp(ft.Height + 14, 36, 240);
    }

    private void TextEditor_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateTextEditorSize();
    }

    private void TextEditor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CancelTextEdit();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            CommitText(false);
            e.Handled = true;
        }
    }

    private void TextEditor_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_textEditing) CommitText(true);
    }

    private void UpdateTextEditorPosition()
    {
        if (!_textEditing) return;
        double mLeft = Math.Max(0, _textOriginPx.X * _dipX - 4);
        double mTop = Math.Max(0, _textOriginPx.Y * _dipY - 4);
        TextEditor.Margin = new Thickness(mLeft, mTop, 0, 0);
    }

    private void CommitText(bool fromLostFocus)
    {
        if (!_textEditing) return;
        _textEditing = false;
        string text = TextEditor.Text.TrimEnd('\r', '\n');
        var origin = _textOriginPx;
        var color = _textColor;
        double font = _textFontPx;
        TextEditor.Visibility = Visibility.Collapsed;
        TextEditor.Text = "";
        if (!string.IsNullOrWhiteSpace(text))
        {
            _anns.Add(new Annotation
            {
                Kind = ToolKind.Text,
                Color = color,
                Text = text,
                Start = origin,
                FontSize = font,
                Thickness = Math.Max(1.0, font * 0.075)
            });
        }
        SyncSurface();
        UpdateChrome();
        if (!fromLostFocus) FocusCanvas();
    }

    private void CancelTextEdit()
    {
        if (!_textEditing) return;
        _textEditing = false;
        TextEditor.Visibility = Visibility.Collapsed;
        TextEditor.Text = "";
        FocusCanvas();
        UpdateChrome();
    }

    private void UnlockToManual()
    {
        CancelSmartProbe();
        CancelTextEdit();
        CancelDraft();
        _interactionVersion++;
        ResetOcrData();
        _anns.Clear();
        _tool = ToolKind.Select;
        _drag = DragMode.None;
        _dragHandle = -1;
        _hasSelection = false;
        _sel = Rect.Empty;
        StopSelAnim();
        _autoLocked = false;
        _justUnlocked = true;
        SyncSurface();
        UpdateChrome();
        FocusCanvas();
    }

    private void SetTool(ToolKind kind, bool focus = true)
    {
        CancelSmartProbe();
        if (_textEditing) CommitText(false);
        StopSelAnim();
        CancelDraft();
        ExitOcrMode(true);
        _tool = kind;
        _drag = DragMode.None;
        _dragHandle = -1;
        _ocrHover = -1;
        _ocrMarquee = null;
        if (focus) _interactionVersion++;
        SyncSurface();
        UpdateChrome();
        UpdateCursor(_lastMousePx);
        if (focus) FocusCanvas();
    }

    private void Tool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.Tag is string s && Enum.TryParse<ToolKind>(s, out var kind))
        {
            SetTool(kind);
        }
    }

    private async void Ocr_Click(object sender, RoutedEventArgs e)
    {
        await ToggleOcrAsync();
    }

    private void OcrWrap_Click(object sender, RoutedEventArgs e)
    {
        SetOcrNewline(BtnOcrWrap.IsChecked == true);
    }

    private void SetOcrNewline(bool value)
    {
        if (_ocrNewline == value) return;
        _ocrNewline = value;
        var settings = AppSettings.Load();
        settings.OcrNewline = value;
        settings.Save();
        UpdateChrome();
        FocusCanvas();
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (_textEditing)
        {
            CancelTextEdit();
            return;
        }
        Undo();
        FocusCanvas();
    }

    private void Thickness_Click(object sender, RoutedEventArgs e)
    {
        if (_textEditing) CommitText(false);
        if (sender is ToggleButton tb && tb.Tag is string s && int.TryParse(s, out int level))
        {
            _thicknessLevel = Math.Clamp(level, 0, ThicknessDip.Length - 1);
            UpdateChrome();
        }
        FocusCanvas();
    }

    private void Color_Click(object sender, RoutedEventArgs e)
    {
        if (_textEditing) CommitText(false);
        if (sender is ToggleButton tb && tb.Tag is string s)
        {
            try
            {
                var obj = ColorConverter.ConvertFromString(s);
                if (obj is Color c)
                {
                    _currentColor = Color.FromArgb(255, c.R, c.G, c.B);
                    UpdateChrome();
                }
            }
            catch
            {
            }
        }
        FocusCanvas();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        CopyImageAndClose();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        SaveImage();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        CloseOverlay();
    }

    private void UpdateChrome()
    {
        if (_closed) return;
        bool has = _hasSelection && _sel.Width >= 1 && _sel.Height >= 1;
        BtnSelect.IsChecked = !_ocrMode && !_ocrBusy && _tool == ToolKind.Select;
        BtnRect.IsChecked = !_ocrMode && !_ocrBusy && _tool == ToolKind.Rect;
        BtnEllipse.IsChecked = !_ocrMode && !_ocrBusy && _tool == ToolKind.Ellipse;
        BtnArrow.IsChecked = !_ocrMode && !_ocrBusy && _tool == ToolKind.Arrow;
        BtnPen.IsChecked = !_ocrMode && !_ocrBusy && _tool == ToolKind.Pen;
        BtnMarker.IsChecked = !_ocrMode && !_ocrBusy && _tool == ToolKind.Marker;
        BtnText.IsChecked = !_ocrMode && !_ocrBusy && _tool == ToolKind.Text;
        BtnOcr.IsChecked = _ocrMode || _ocrBusy;
        BtnOcrWrap.Visibility = _ocrMode || _ocrBusy ? Visibility.Visible : Visibility.Collapsed;
        BtnOcrWrap.IsChecked = _ocrNewline;
        BtnUndo.IsEnabled = _anns.Count > 0 && !_textEditing;
        BtnCopy.IsEnabled = has && !_ocrBusy;
        BtnSave.IsEnabled = has;
        ThickS.IsChecked = _thicknessLevel == 0;
        ThickM.IsChecked = _thicknessLevel == 1;
        ThickL.IsChecked = _thicknessLevel == 2;
        string hex = ColorToHex(_currentColor);
        foreach (var child in ColorPanel.Children)
        {
            if (child is ToggleButton cb && cb.Tag is string tag)
                cb.IsChecked = string.Equals(tag, hex, StringComparison.OrdinalIgnoreCase);
        }

        if (!has)
        {
            ToolbarHost.Visibility = Visibility.Collapsed;
            ModeHint.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            HintBar.Visibility = Visibility.Visible;
            HintText.Text = _justUnlocked
                ? "已取消智能锁定 · 拖动鼠标自由框选要截取的区域 · Esc 取消"
                : "拖动鼠标框选要截取的区域 · Esc 取消";
            return;
        }

        HintBar.Visibility = Visibility.Collapsed;
        bool creating = _drag == DragMode.Creating;
        Rect shown = _autoLocked && _selView.Width >= 1 ? _selView : _sel;
        int w = (int)Math.Round(shown.Width);
        int h = (int)Math.Round(shown.Height);
        bool showSmart = !creating && _autoLocked && _tool == ToolKind.Select && !_ocrMode && !_ocrBusy && _anns.Count == 0 && !_textEditing;
        bool candidate = showSmart && _drag == DragMode.None;
        ToolbarHost.Visibility = creating || candidate ? Visibility.Collapsed : Visibility.Visible;
        SizeBadge.Visibility = Visibility.Visible;
        BadgeText.Text = showSmart ? $"{w} × {h}   ·   候选选区 · 左键确认 / G 自由框选" : $"{w} × {h}";
        BadgeLock.Visibility = showSmart ? Visibility.Visible : Visibility.Collapsed;

        if (creating)
        {
            ModeHint.Visibility = Visibility.Collapsed;
        }
        else if (_ocrMode || _ocrBusy)
        {
            ModeHint.Visibility = Visibility.Visible;
            if (_ocrBusy) ModeHintText.Text = "正在识别文字，请稍候…";
            else if (_ocrWords.Count == 0) ModeHintText.Text = "没有识别到文字，可调整区域后再试 · Esc 返回";
            else ModeHintText.Text = $"拖选文字后按 Ctrl+C 或右键复制 · 双击整行 · 已识别 {_ocrWords.Count} 段 · Esc 返回";
        }
        else
        {
            ModeHint.Visibility = Visibility.Collapsed;
        }
        UpdateChromeLayout();
    }

    private void UpdateChromeLayout()
    {
        double sw = Surface.ActualWidth;
        double sh = Surface.ActualHeight;
        if (sw <= 0 || sh <= 0 || !_hasSelection) return;
        Root.UpdateLayout();
        Rect layoutSel = _autoLocked && _selView.Width >= 1 ? _selView : _sel;
        var selDip = new Rect(layoutSel.X * _dipX, layoutSel.Y * _dipY, layoutSel.Width * _dipX, layoutSel.Height * _dipY);
        bool showBar = ToolbarHost.Visibility == Visibility.Visible;
        double tbW = showBar && ToolbarHost.ActualWidth > 1 ? ToolbarHost.ActualWidth : 0;
        if (showBar && tbW < 700)
        {
            ToolbarHost.UpdateLayout();
            if (ToolbarHost.ActualWidth > 700) tbW = ToolbarHost.ActualWidth;
            else
            {
                ToolbarHost.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double measured = ToolbarHost.DesiredSize.Width;
                if (measured > 700) tbW = measured;
                else tbW = 780;
            }
        }
        double tbH = showBar && ToolbarHost.ActualHeight > 1 ? ToolbarHost.ActualHeight : 0;
        if (showBar && tbH < 20)
        {
            ToolbarHost.UpdateLayout();
            if (ToolbarHost.ActualHeight > 20) tbH = ToolbarHost.ActualHeight;
            else
            {
                ToolbarHost.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                tbH = ToolbarHost.DesiredSize.Height > 20 ? ToolbarHost.DesiredSize.Height : 46;
            }
        }
        tbW = Math.Min(tbW, Math.Max(320, sw - 16));
        bool showMode = ModeHint.Visibility == Visibility.Visible;
        double mhW = 0;
        double mhH = 0;
        if (showMode)
        {
            if (ModeHint.ActualWidth < 1)
            {
                ModeHint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                mhW = ModeHint.DesiredSize.Width > 1 ? ModeHint.DesiredSize.Width : 120;
                mhH = ModeHint.DesiredSize.Height > 1 ? ModeHint.DesiredSize.Height : 26;
            }
            else
            {
                mhW = ModeHint.ActualWidth;
                mhH = ModeHint.ActualHeight;
            }
        }
        double gap = 10;
        double blockH = tbH + (showMode ? mhH + 8 : 0);
        double top;
        if (selDip.Bottom + gap + blockH <= sh - 8) top = selDip.Bottom + gap;
        else if (selDip.Top - gap - blockH >= 8) top = selDip.Top - gap - blockH;
        else
        {
            top = selDip.Bottom - blockH - gap;
        }
        top = Math.Clamp(top, 8, Math.Max(8, sh - blockH - 8));
        double x = selDip.Left + (selDip.Width - tbW) / 2;
        x = Math.Clamp(x, 8, Math.Max(8, sw - tbW - 8));
        if (Diag.Enabled) Diag.Log($"chrome layout sw={sw:F0} sh={sh:F0} tb={tbW:F0}x{tbH:F0} sel={selDip.X:F0},{selDip.Y:F0} {selDip.Width:F0}x{selDip.Height:F0} => x={x:F0} top={top:F0}");
        ToolbarHost.Margin = new Thickness(x, top, 0, 0);
        if (showBar && BtnOcrWrap.Visibility == Visibility.Visible)
        {
            try
            {
                var rel = BtnOcr.TransformToAncestor(ToolbarHost).TransformBounds(new Rect(0, 0, BtnOcr.ActualWidth, BtnOcr.ActualHeight));
                double chipW = BtnOcrWrap.ActualWidth > 1 ? BtnOcrWrap.ActualWidth : 92;
                double chipH = BtnOcrWrap.ActualHeight > 1 ? BtnOcrWrap.ActualHeight : 32;
                double chipX = x + rel.X + rel.Width / 2 - chipW / 2;
                chipX = Math.Clamp(chipX, 8, Math.Max(8, sw - chipW - 8));
                double chipY = top - chipH - 6;
                if (chipY < 4) chipY = top + tbH + 6;
                BtnOcrWrap.Margin = new Thickness(chipX, chipY, 0, 0);
            }
            catch
            {
            }
        }

        if (showMode)
        {
            double hx = selDip.Left + (selDip.Width - mhW) / 2;
            hx = Math.Clamp(hx, 10, Math.Max(10, sw - mhW - 10));
            double hy = top + tbH + 8;
            if (hy + mhH > sh - 8) hy = Math.Max(8, top - mhH - 8);
            ModeHint.Margin = new Thickness(hx, hy, 0, 0);
        }

        double bzW = SizeBadge.ActualWidth > 1 ? SizeBadge.ActualWidth : 140;
        double bzH = SizeBadge.ActualHeight > 1 ? SizeBadge.ActualHeight : 26;
        double bx = Math.Clamp(selDip.Left, 8, Math.Max(8, sw - bzW - 8));
        double by = selDip.Top - bzH - 6;
        if (by < 8) by = selDip.Top + 8;
        var badgeRect = new Rect(bx, by, bzW, bzH);
        var tbRect = new Rect(x, top, tbW, tbH);
        if (showBar && badgeRect.IntersectsWith(tbRect))
        {
            bx = Math.Clamp(selDip.Left + 8, 8, Math.Max(8, sw - bzW - 8));
            by = selDip.Top + 8;
            if (by + bzH > sh - 8) by = Math.Max(8, selDip.Top - bzH - 6);
            badgeRect = new Rect(bx, by, bzW, bzH);
            if (badgeRect.IntersectsWith(tbRect))
            {
                by = tbRect.Bottom + 8;
                if (by + bzH > sh - 8) by = Math.Max(8, tbRect.Top - bzH - 8);
            }
        }
        SizeBadge.Margin = new Thickness(bx, by, 0, 0);
        if (showBar)
        {
            double safeTop = Math.Max(0, sh - tbH - 4);
            if (top > safeTop) top = safeTop;
            if (x < 4) x = 4;
            if (x + tbW > sw - 4) x = Math.Max(4, sw - tbW - 4);
            ToolbarHost.Margin = new Thickness(x, top, 0, 0);
        }
        UpdateCursor(_lastMousePx);
    }

    private void Surface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _dipX = Surface.ActualWidth / _pxW;
        _dipY = Surface.ActualHeight / _pxH;
        _pxPerDip = 1.0 / Math.Max(0.0001, _dipX);
        SyncSurface();
        UpdateChrome();
        UpdateCursor(_lastMousePx);
    }

    private void SyncSurface()
    {
        Rect shown = _autoLocked && _selView.Width >= 1 ? _selView : _sel;
        Surface.HasSelection = _hasSelection && shown.Width >= 1 && shown.Height >= 1;
        Surface.Selection = shown;
        Surface.ShowHandles = _tool == ToolKind.Select && !_ocrMode && !_ocrBusy && !_autoLocked && _hasSelection && _sel.Width >= 2 && _sel.Height >= 2 && !_textEditing;
        Surface.OcrMode = _ocrMode || _ocrBusy;
        Surface.Draft = _draft;
        Surface.OcrHover = _ocrHover;
        Surface.OcrMarquee = _ocrMarquee;
        Surface.PxPerDip = _pxPerDip;
        Surface.Preview = _autoLocked && _hasSelection && !_ocrMode && !_ocrBusy && !_textEditing && _anns.Count == 0;
        Surface.InvalidateVisual();
    }

    private void UpdateCursor(Point p)
    {
        Cursor cursor;
        if (!_hasSelection || _sel.Width < 1)
        {
            cursor = Cursors.Cross;
        }
        else if (_ocrMode || _ocrBusy)
        {
            if (IsOverChrome(p) || !_sel.Contains(p)) cursor = Cursors.Arrow;
            else if (!_ocrBusy && _ocrWords.Count > 0 && WordAt(p) >= 0) cursor = Cursors.IBeam;
            else cursor = Cursors.Arrow;
        }
        else if (_textEditing)
        {
            cursor = Cursors.Arrow;
        }
        else if (_tool == ToolKind.Select)
        {
            if (IsOverChrome(p))
            {
                cursor = Cursors.Arrow;
            }
            else if (_autoLocked && _hasSelection && _sel.Contains(p))
            {
                cursor = Cursors.Arrow;
            }
            else
            {
                int handle = HitHandle(p);
                if (handle >= 0)
                {
                    cursor = handle switch
                    {
                        0 or 4 => Cursors.SizeNWSE,
                        2 or 6 => Cursors.SizeNESW,
                        1 or 5 => Cursors.SizeNS,
                        3 or 7 => Cursors.SizeWE,
                        _ => Cursors.SizeAll
                    };
                }
                else
                {
                    cursor = _sel.Contains(p) ? Cursors.SizeAll : Cursors.Cross;
                }
            }
        }
        else if (_tool == ToolKind.Text)
        {
            cursor = !IsOverChrome(p) && _sel.Contains(p) ? Cursors.IBeam : Cursors.Arrow;
        }
        else
        {
            cursor = !IsOverChrome(p) && _sel.Contains(p) ? Cursors.Cross : Cursors.Arrow;
        }

        if (!ReferenceEquals(Surface.Cursor, cursor))
        {
            Surface.Cursor = cursor;
            Mouse.UpdateCursor();
            if (Diag.Enabled)
            {
                string name = cursor == Cursors.IBeam ? "ibeam"
                    : cursor == Cursors.Arrow ? "arrow"
                    : cursor == Cursors.Cross ? "cross"
                    : cursor == Cursors.SizeAll ? "sizeall" : "other";
                Diag.Log($"cursor {name} at {(int)p.X},{(int)p.Y} ocr={_ocrMode} tool={_tool} chrome={IsOverChrome(p)}");
            }
        }
    }

    private bool IsOverChrome(Point p)
    {
        var dip = new Point(p.X * _dipX, p.Y * _dipY);
        return HitChrome(ToolbarHost, dip) || HitChrome(BtnOcrWrap, dip) || HitChrome(ModeHint, dip) || HitChrome(SizeBadge, dip) || HitChrome(Toast, dip);
    }

    private bool HitChrome(FrameworkElement element, Point dipPoint)
    {
        if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
        try
        {
            var bounds = element.TransformToAncestor(Root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            return bounds.Contains(dipPoint);
        }
        catch
        {
            return false;
        }
    }

    private int HitHandle(Point p)
    {
        if (!_hasSelection || _sel.Width < 2 || _sel.Height < 2) return -1;
        double radius = 9.0 * _pxPerDip;
        double r = _sel.Right;
        double b = _sel.Bottom;
        double cx = _sel.X + _sel.Width / 2;
        double cy = _sel.Y + _sel.Height / 2;
        var handles = new[]
        {
            new Point(_sel.Left, _sel.Top), new Point(cx, _sel.Top), new Point(r, _sel.Top),
            new Point(r, cy), new Point(r, b), new Point(cx, b),
            new Point(_sel.Left, b), new Point(_sel.Left, cy)
        };
        int best = -1;
        double bestDist = radius;
        for (int i = 0; i < handles.Length; i++)
        {
            double d = Distance(p, handles[i]);
            if (d <= bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best;
    }

    private Point GetPx(MouseEventArgs e)
    {
        var pos = e.GetPosition(Surface);
        return new Point(Math.Clamp(pos.X / _dipX, 0, _pxW), Math.Clamp(pos.Y / _dipY, 0, _pxH));
    }

    private Point RoundClamp(Point p)
    {
        return new Point(Math.Clamp(Math.Round(p.X), 0, _pxW), Math.Clamp(Math.Round(p.Y), 0, _pxH));
    }

    private Rect SnapRect(Rect r)
    {
        double l = Math.Clamp(Math.Round(r.Left), 0, _pxW);
        double t = Math.Clamp(Math.Round(r.Top), 0, _pxH);
        double rr = Math.Clamp(Math.Round(r.Right), 0, _pxW);
        double bb = Math.Clamp(Math.Round(r.Bottom), 0, _pxH);
        if (rr < l) (l, rr) = (rr, l);
        if (bb < t) (t, bb) = (bb, t);
        return new Rect(l, t, rr - l, bb - t);
    }

    private static Rect RectFromPoints(Point a, Point b)
    {
        double l = Math.Min(a.X, b.X);
        double t = Math.Min(a.Y, b.Y);
        double r = Math.Max(a.X, b.X);
        double bo = Math.Max(a.Y, b.Y);
        return new Rect(l, t, r - l, bo - t);
    }

    private static double Distance(Point a, Point b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static Int32Rect ToIntRect(Rect r)
    {
        int x = (int)Math.Round(r.X);
        int y = (int)Math.Round(r.Y);
        int w = Math.Max(1, (int)Math.Round(r.Width));
        int h = Math.Max(1, (int)Math.Round(r.Height));
        return new Int32Rect(x, y, w, h);
    }

    private BitmapSource ExportBitmap(bool includeAnnotations = true)
    {
        var r = ToIntRect(_sel);
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);
        using (var dc = visual.RenderOpen())
        {
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, r.Width, r.Height)));
            dc.PushTransform(new TranslateTransform(-r.X, -r.Y));
            dc.DrawImage(_snapshot, new Rect(0, 0, _pxW, _pxH));
            if (includeAnnotations) AnnotationRenderer.Draw(dc, _anns);
            dc.Pop();
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap(r.Width, r.Height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private void CopyImageAndClose()
    {
        if (_closed || !_hasSelection || _drag == DragMode.Drawing) return;
        if (_textEditing) CommitText(false);
        try
        {
            var bmp = ExportBitmap();
            ClipboardService.SetImageWithRetry(bmp);
            CloseOverlay();
            if (Application.Current is App app) app.NotifyImageReady(bmp, "已复制选区图片", "图片已复制到剪贴板，可直接粘贴");
        }
        catch (Exception ex)
        {
            Diag.Log("copy image failed: " + ex);
            ShowToast("复制失败：剪贴板正被其他程序占用", true);
        }
    }

    private void SaveImage()
    {
        if (_closed || !_hasSelection || _drag == DragMode.Drawing) return;
        if (_textEditing) CommitText(false);
        string initialDir;
        try
        {
            initialDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Z截");
            Directory.CreateDirectory(initialDir);
        }
        catch
        {
            initialDir = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        }
        var dlg = new SaveFileDialog
        {
            Title = "保存截图 - Z截",
            Filter = "PNG 图片|*.png",
            DefaultExt = ".png",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = $"Z截_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            InitialDirectory = initialDir
        };
        bool? result;
        try
        {
            result = dlg.ShowDialog(this);
        }
        catch (Exception ex)
        {
            Diag.Log("save dialog failed: " + ex);
            ShowToast("无法打开保存窗口", true);
            return;
        }
        if (result != true)
        {
            FocusCanvas();
            return;
        }
        try
        {
            var bmp = ExportBitmap();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = new FileStream(dlg.FileName, FileMode.Create, FileAccess.Write))
            {
                encoder.Save(fs);
            }
            string savedPath = dlg.FileName;
            CloseOverlay();
            if (Application.Current is App app) app.NotifyImageReady(bmp, "截图已保存", savedPath);
        }
        catch (Exception ex)
        {
            Diag.Log("save png failed: " + ex);
            ShowToast("保存失败：" + ex.Message, true);
            FocusCanvas();
        }
    }

    private void CloseOverlay()
    {
        if (_closed) return;
        _closed = true;
        _ocrRequest++;
        _textEditing = false;
        TextEditor.Visibility = Visibility.Collapsed;
        _toastTimer.Stop();
        Close();
    }

    private void FocusCanvas()
    {
        Surface.Focus();
        Keyboard.Focus(Surface);
    }

    private void ShowToast(string text, bool error)
    {
        if (_closed) return;
        ToastText.Text = text;
        ToastDot.Fill = new SolidColorBrush(error ? Color.FromRgb(0xFF, 0x6B, 0x6B) : Color.FromRgb(0x4A, 0xDE, 0x80));
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromMilliseconds(error ? 2600 : 1750);
        _toastTimer.Start();
    }

    private string Dims() => $"{(int)Math.Round(_sel.X)},{(int)Math.Round(_sel.Y)} {(int)Math.Round(_sel.Width)}x{(int)Math.Round(_sel.Height)}";

    private static string ColorToHex(Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
}
