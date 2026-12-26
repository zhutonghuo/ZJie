using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using static ZJie.Services.NativeMethods;

namespace ZJie.Services;

public sealed class SmartSnapshot
{
    public IntPtr RootHwnd { get; init; }
    public string ClassName { get; init; } = "";
    public bool IsShell { get; init; }
    public Rect WindowRect { get; init; }
    public double DpiScale { get; init; } = 1.0;
    public uint ProcessId { get; init; }
}

public static class SmartRegionDetector
{
    private sealed class Candidate
    {
        public int TypeId { get; init; }
        public string TypeName { get; init; } = "";
        public Rect Rect { get; init; }
        public string Name { get; init; } = "";
    }

    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "tooltips_class32",
        "SysShadow", "ForegroundStaging", "MultitaskingViewFrame", "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland"
    };

    public static SmartSnapshot GetFastSnapshot(POINT cursor, int vx, int vy, int vw, int vh)
    {
        IntPtr child = WindowFromPoint(cursor);
        IntPtr root = child != IntPtr.Zero ? GetAncestor(child, GA_ROOT) : IntPtr.Zero;
        string className = GetClass(root);
        uint pid = 0;
        if (root != IntPtr.Zero) GetWindowThreadProcessId(root, out pid);
        bool shell = root == IntPtr.Zero || pid == 0 || pid == (uint)Environment.ProcessId || ShellClasses.Contains(className);
        Rect bounds = Rect.Empty;
        if (!shell)
        {
            RECT wr;
            int hr = DwmGetWindowAttribute(root, DWMWA_EXTENDED_FRAME_BOUNDS, out wr, Marshal.SizeOf<RECT>());
            if (hr != 0 || wr.Right <= wr.Left || wr.Bottom <= wr.Top)
            {
                if (!GetWindowRect(root, out wr) || wr.Right <= wr.Left || wr.Bottom <= wr.Top) shell = true;
            }
            if (!shell)
            {
                bounds = new Rect(wr.Left, wr.Top, wr.Right - wr.Left, wr.Bottom - wr.Top);
                bounds.Intersect(new Rect(vx, vy, vw, vh));
                if (bounds.Width < 48 || bounds.Height < 48) shell = true;
            }
        }

        if (shell)
        {
            bounds = GetMonitorWorkArea(cursor);
            bounds.Intersect(new Rect(vx, vy, vw, vh));
        }

        uint dpi = root != IntPtr.Zero ? GetDpiForWindow(root) : 96;
        if (dpi == 0) dpi = 96;
        var snapshot = new SmartSnapshot
        {
            RootHwnd = shell ? IntPtr.Zero : root,
            ClassName = className,
            IsShell = shell,
            WindowRect = SnapRect(bounds, vx, vy, vw, vh),
            DpiScale = dpi / 96.0,
            ProcessId = pid
        };
        Diag.Log($"smart fast class={className} shell={shell} dpi={snapshot.DpiScale:F2} rect={Fmt(snapshot.WindowRect)}");
        return snapshot;
    }

    public static async Task<Rect?> RefineAsync(SmartSnapshot smart, POINT cursor, int vx, int vy, int vw, int vh)
    {
        if (smart.WindowRect.Width < 8 || smart.WindowRect.Height < 8) return null;
        var tcs = new TaskCompletionSource<Rect?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.TrySetResult(DetectUia(smart, cursor, vx, vy, vw, vh));
            }
            catch (Exception ex)
            {
                Diag.Log("uia error: " + ex.Message);
                tcs.TrySetResult(null);
            }
        })
        {
            IsBackground = true,
            Name = "ZJieUiaProbe"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var completed = await Task.WhenAny(tcs.Task, Task.Delay(480));
        if (completed != tcs.Task)
        {
            Diag.Log("uia timeout");
            return null;
        }
        return await tcs.Task;
    }

    private static Rect? DetectUia(SmartSnapshot smart, POINT cursor, int vx, int vy, int vw, int vh)
    {
        AutomationElement? element;
        try
        {
            element = AutomationElement.FromPoint(new System.Windows.Point(cursor.X, cursor.Y));
        }
        catch (Exception ex)
        {
            Diag.Log("uia frompoint error: " + ex.Message);
            return null;
        }
        if (element == null) return null;

        var virtualRect = new Rect(vx, vy, vw, vh);
        var windowRect = smart.WindowRect;
        windowRect.Intersect(virtualRect);
        if (windowRect.Width < 8 || windowRect.Height < 8) return null;
        double dpi = Math.Max(0.5, smart.DpiScale);
        double windowArea = windowRect.Width * windowRect.Height;
        var chain = new List<Candidate>();
        var walker = TreeWalker.ControlViewWalker ?? TreeWalker.RawViewWalker;
        int depth = 0;
        while (element != null && depth < 28)
        {
            try
            {
                var current = element.Current;
                var type = current.ControlType;
                var raw = current.BoundingRectangle;
                if (!raw.IsEmpty && raw.Width >= 1 && raw.Height >= 1 && !double.IsInfinity(raw.X) && !double.IsInfinity(raw.Y))
                {
                    var r = Rect.Intersect(raw, windowRect);
                    r.Intersect(virtualRect);
                    if (r.Width >= 1 && r.Height >= 1)
                    {
                        bool nearCursor = cursor.X >= r.Left - 2 && cursor.X <= r.Right + 2 && cursor.Y >= r.Top - 2 && cursor.Y <= r.Bottom + 2;
                        if (nearCursor)
                        {
                            chain.Add(new Candidate
                            {
                                TypeId = type.Id,
                                TypeName = type.ProgrammaticName ?? "",
                                Rect = r,
                                Name = current.Name ?? ""
                            });
                        }
                    }
                }
                element = walker.GetParent(element);
            }
            catch
            {
                break;
            }
            depth++;
        }

        if (chain.Count == 0) return null;
        if (Diag.Enabled)
        {
            var preview = string.Join(" | ", chain.Take(12).Select(c => $"{c.TypeName.Replace("ControlType.", "")}[{Fmt(c.Rect)}]"));
            Diag.Log("uia chain: " + preview);
        }

        foreach (var c in chain)
        {
            if (!IsAtomic(c.TypeId)) continue;
            double minSideDip = Math.Min(c.Rect.Width, c.Rect.Height) / dpi;
            double areaRatio = c.Rect.Width * c.Rect.Height / windowArea;
            if (minSideDip >= 22 && c.Rect.Width >= 30 && c.Rect.Height >= 20 && areaRatio >= 0.0009 && areaRatio <= 0.48)
            {
                var result = SnapRect(c.Rect, vx, vy, vw, vh);
                Diag.Log($"smart atomic {c.TypeName} name='{c.Name}' ratio={areaRatio:F4} minDip={minSideDip:F1} => {Fmt(result)}");
                return result;
            }
        }

        foreach (var c in chain)
        {
            if (!IsContainer(c.TypeId)) continue;
            double areaRatio = c.Rect.Width * c.Rect.Height / windowArea;
            double widthDip = c.Rect.Width / dpi;
            double heightDip = c.Rect.Height / dpi;
            if (areaRatio >= 0.015 && areaRatio <= 0.42 && widthDip >= 140 && heightDip >= 64)
            {
                var result = SnapRect(c.Rect, vx, vy, vw, vh);
                Diag.Log($"smart container {c.TypeName} name='{c.Name}' ratio={areaRatio:F4} sizeDip={widthDip:F0}x{heightDip:F0} => {Fmt(result)}");
                return result;
            }
        }

        double fullRatio = windowRect.Width * windowRect.Height / windowArea;
        Diag.Log($"smart no uia candidate, keep fast rect fullRatio={fullRatio:F3}");
        return null;
    }

    private static bool IsAtomic(int id) => id is 50000 or 50002 or 50003 or 50004 or 50007 or 50011 or 50013 or 50015 or 50016 or 50019 or 50024 or 50029 or 50031;

    private static bool IsContainer(int id) => id is 50026 or 50033 or 50025 or 50008 or 50036 or 50028 or 50018 or 50030;

    private static Rect GetMonitorWorkArea(POINT cursor)
    {
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        IntPtr monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref mi))
        {
            var r = mi.rcWork;
            return new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }
        return new Rect(GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN),
            Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN)), Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN)));
    }

    private static Rect SnapRect(Rect rect, int vx, int vy, int vw, int vh)
    {
        var bounds = new Rect(vx, vy, vw, vh);
        rect.Intersect(bounds);
        int left = (int)Math.Round(rect.Left);
        int top = (int)Math.Round(rect.Top);
        int right = (int)Math.Round(rect.Right);
        int bottom = (int)Math.Round(rect.Bottom);
        left = Math.Clamp(left, vx, vx + vw);
        top = Math.Clamp(top, vy, vy + vh);
        right = Math.Clamp(right, vx, vx + vw);
        bottom = Math.Clamp(bottom, vy, vy + vh);
        if (right <= left || bottom <= top) return Rect.Empty;
        return new Rect(left, top, right - left, bottom - top);
    }

    private static string GetClass(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        var sb = new StringBuilder(256);
        int n = GetClassName(hwnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString(0, n) : "";
    }

    private static string Fmt(Rect r) => $"{(int)r.X},{(int)r.Y} {(int)r.Width}x{(int)r.Height}";
}
