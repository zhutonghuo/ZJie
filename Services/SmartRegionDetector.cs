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
        public string Source { get; init; } = "";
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
        uint pid = 0;
        if (root != IntPtr.Zero) GetWindowThreadProcessId(root, out pid);
        uint self = (uint)Environment.ProcessId;
        string source = "point";
        if (root == IntPtr.Zero || pid == self)
        {
            root = FindWindowUnder(cursor, self, out pid);
            source = "enum";
        }
        string className = GetClass(root);
        bool shell = root == IntPtr.Zero || pid == 0 || ShellClasses.Contains(className);
        Rect bounds = Rect.Empty;
        if (!shell)
        {
            if (!TryGetWindowBounds(root, out bounds))
            {
                shell = true;
            }
            else
            {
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
            ProcessId = pid,
            Source = source
        };
        Diag.Log($"smart fast class={className} shell={shell} src={source} dpi={snapshot.DpiScale:F2} rect={Fmt(snapshot.WindowRect)}");
        return snapshot;
    }

    private static IntPtr FindWindowUnder(POINT cursor, uint selfPid, out uint pid)
    {
        IntPtr found = IntPtr.Zero;
        uint foundPid = 0;
        EnumWindows((h, _) =>
        {
            if (found != IntPtr.Zero) return false;
            if (!IsWindowVisible(h) || IsIconic(h)) return true;
            GetWindowThreadProcessId(h, out uint p);
            if (p == 0 || p == selfPid) return true;
            int ex = (int)(long)GetWindowLongPtr(h, GWL_EXSTYLE);
            if ((ex & WS_EX_TRANSPARENT) != 0) return true;
            if ((ex & WS_EX_TOOLWINDOW) != 0 && (ex & WS_EX_APPWINDOW) == 0) return true;
            if (IsCloaked(h)) return true;
            if (!GetWindowRect(h, out RECT wr)) return true;
            if (cursor.X < wr.Left || cursor.X >= wr.Right || cursor.Y < wr.Top || cursor.Y >= wr.Bottom) return true;
            string cls = GetClass(h);
            if (ShellClasses.Contains(cls))
            {
                found = h;
                foundPid = p;
                return false;
            }
            if (!TryGetWindowBounds(h, out Rect b)) return true;
            if (b.Width < 48 || b.Height < 48) return true;
            if (cursor.X < b.Left || cursor.X >= b.Right || cursor.Y < b.Top || cursor.Y >= b.Bottom) return true;
            found = h;
            foundPid = p;
            return false;
        }, IntPtr.Zero);
        pid = foundPid;
        return found;
    }

    private static bool TryGetWindowBounds(IntPtr hwnd, out Rect bounds)
    {
        bounds = Rect.Empty;
        if (hwnd == IntPtr.Zero) return false;
        RECT wr;
        int hr = DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out wr, Marshal.SizeOf<RECT>());
        if (hr != 0 || wr.Right <= wr.Left || wr.Bottom <= wr.Top)
        {
            if (!GetWindowRect(hwnd, out wr) || wr.Right <= wr.Left || wr.Bottom <= wr.Top) return false;
        }
        bounds = new Rect(wr.Left, wr.Top, wr.Right - wr.Left, wr.Bottom - wr.Top);
        return true;
    }

    private static bool IsCloaked(IntPtr hwnd)
    {
        try
        {
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
        }
        catch
        {
        }
        return false;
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
        if (smart.RootHwnd == IntPtr.Zero) return null;
        var virtualRect = new Rect(vx, vy, vw, vh);
        var windowRect = smart.WindowRect;
        windowRect.Intersect(virtualRect);
        if (windowRect.Width < 8 || windowRect.Height < 8) return null;
        double dpi = Math.Max(0.5, smart.DpiScale);
        double windowArea = windowRect.Width * windowRect.Height;

        var starts = new List<AutomationElement>();
        try
        {
            var rootEl = AutomationElement.FromHandle(smart.RootHwnd);
            if (rootEl != null) starts.Add(rootEl);
        }
        catch (Exception ex)
        {
            Diag.Log("uia fromhandle error: " + ex.Message);
        }
        var childHwnds = new List<IntPtr>();
        try
        {
            EnumChildWindows(smart.RootHwnd, (h, _) =>
            {
                if (IsWindowVisible(h)) childHwnds.Add(h);
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
        }
        foreach (var ch in childHwnds)
        {
            if (!GetWindowRect(ch, out RECT cr)) continue;
            if (cursor.X < cr.Left || cursor.X >= cr.Right || cursor.Y < cr.Top || cursor.Y >= cr.Bottom) continue;
            if (cr.Right - cr.Left < 16 || cr.Bottom - cr.Top < 16) continue;
            try
            {
                var el = AutomationElement.FromHandle(ch);
                if (el != null) starts.Add(el);
            }
            catch (Exception ex)
            {
                Diag.Log("uia child fromhandle error: " + ex.Message);
            }
        }

        foreach (var start in starts)
        {
            var chain = DescendUia(start, cursor, windowRect, virtualRect);
            if (chain.Count == 0) continue;
            if (Diag.Enabled)
            {
                var preview = string.Join(" | ", Enumerable.Reverse(chain).Take(12).Select(c => $"{c.TypeName.Replace("ControlType.", "")}[{Fmt(c.Rect)}]"));
                Diag.Log("uia chain: " + preview);
            }
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                var c = chain[i];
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
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                var c = chain[i];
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
        }
        Diag.Log($"smart no uia candidate class={smart.ClassName} rect={Fmt(windowRect)}");
        return null;
    }

    private static List<Candidate> DescendUia(AutomationElement start, POINT cursor, Rect windowRect, Rect virtualRect)
    {
        var chain = new List<Candidate>();
        var walkerPair = new[] { TreeWalker.ControlViewWalker, TreeWalker.RawViewWalker };
        AutomationElement? node = start;
        for (int depth = 0; depth < 26 && node != null; depth++)
        {
            AutomationElement? best = null;
            Rect bestRect = Rect.Empty;
            double bestArea = double.MaxValue;
            int typeId = 0;
            string typeName = "";
            string name = "";
            int seen = 0;
            var sample = Diag.Enabled ? new StringBuilder() : null;
            for (int pass = 0; pass < walkerPair.Length; pass++)
            {
                var walker = walkerPair[pass];
                AutomationElement? child = null;
                try
                {
                    child = walker.GetFirstChild(node);
                }
                catch
                {
                    child = null;
                }
                int scanned = 0;
                while (child != null && scanned < 160)
                {
                    scanned++;
                    try
                    {
                        var cur = child.Current;
                        var raw = cur.BoundingRectangle;
                        if (sample != null && pass == 0 && scanned <= 10)
                        {
                            sample.Append(cur.ControlType?.ProgrammaticName?.Replace("ControlType.", "")).Append('[').Append((int)raw.X).Append(',').Append((int)raw.Y).Append(' ').Append((int)raw.Width).Append('x').Append((int)raw.Height).Append("] ");
                        }
                        if (!raw.IsEmpty && raw.Width >= 1 && raw.Height >= 1 && !double.IsInfinity(raw.X) && !double.IsInfinity(raw.Y))
                        {
                            if (cursor.X >= raw.Left - 1 && cursor.X <= raw.Right + 1 && cursor.Y >= raw.Top - 1 && cursor.Y <= raw.Bottom + 1)
                            {
                                double area = raw.Width * raw.Height;
                                if (area < bestArea - 0.5)
                                {
                                    var r = Rect.Intersect(raw, windowRect);
                                    r.Intersect(virtualRect);
                                    if (r.Width >= 1 && r.Height >= 1)
                                    {
                                        best = child;
                                        bestRect = r;
                                        bestArea = area;
                                        var ct = cur.ControlType;
                                        typeId = ct?.Id ?? 0;
                                        typeName = ct?.ProgrammaticName ?? "";
                                        name = cur.Name ?? "";
                                    }
                                }
                            }
                        }
                        child = walker.GetNextSibling(child);
                    }
                    catch
                    {
                        break;
                    }
                }
                seen = Math.Max(seen, scanned);
                if (scanned > 0) break;
            }
            if (Diag.Enabled) Diag.Log($"uia depth={depth} seen={seen} hit={(best != null ? typeName + " '" + name + "'" : "none")} sample={sample}");
            if (best == null) break;
            chain.Add(new Candidate { TypeId = typeId, TypeName = typeName, Rect = bestRect, Name = name });
            node = best;
        }
        return chain;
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
