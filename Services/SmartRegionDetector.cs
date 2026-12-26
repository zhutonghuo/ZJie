using System.Diagnostics;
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

public sealed class SmartHit
{
    public Rect Rect { get; init; }
    public string TypeName { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Atomic { get; init; }
}

public readonly record struct SmartQueryResult(bool Ready, Rect Rect, SmartHit? Hit);

public static class SmartRegionDetector
{
    private sealed class MapElement
    {
        public Rect Rect;
        public int TypeId;
        public string TypeName = "";
        public string Name = "";
        public bool Atomic;
    }

    private sealed class ControlMap
    {
        public IntPtr RootHwnd;
        public Rect WindowRect;
        public double DpiScale = 1.0;
        public long Stamp;
        public bool Completed;
        public int Count;
        public List<MapElement> Elements = new();
    }

    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "tooltips_class32",
        "SysShadow", "ForegroundStaging", "MultitaskingViewFrame", "Windows.UI.Core.CoreWindow",
        "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland"
    };

    private static readonly object _lock = new();
    private static readonly Dictionary<IntPtr, ControlMap> _maps = new();
    private static readonly Dictionary<IntPtr, Task> _builds = new();
    private static Task _chain = Task.CompletedTask;

    private const int MaxNodes = 3600;
    private const int MaxDepth = 24;
    private const int BudgetMs = 1200;
    private const int FreshMs = 4000;
    private const int PartialFreshMs = 2500;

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

    public static SmartQueryResult Query(SmartSnapshot smart, POINT cursor, int vx, int vy, int vw, int vh)
    {
        lock (_lock)
        {
            if (smart.IsShell || smart.RootHwnd == IntPtr.Zero)
                return new SmartQueryResult(false, smart.WindowRect, null);
            if (!_maps.TryGetValue(smart.RootHwnd, out var map))
                return new SmartQueryResult(false, smart.WindowRect, null);
            if (!MapMatches(map, smart))
                return new SmartQueryResult(false, smart.WindowRect, null);
            var hit = HitMap(map, cursor, vx, vy, vw, vh);
            return new SmartQueryResult(true, hit?.Rect ?? smart.WindowRect, hit);
        }
    }

    public static bool NeedsRefresh(SmartSnapshot smart)
    {
        lock (_lock)
        {
            if (smart.IsShell || smart.RootHwnd == IntPtr.Zero) return false;
            if (_builds.ContainsKey(smart.RootHwnd)) return false;
            if (!_maps.TryGetValue(smart.RootHwnd, out var map)) return false;
            if (!MapMatches(map, smart)) return false;
            long ttl = map.Completed ? FreshMs : PartialFreshMs;
            return Environment.TickCount64 - map.Stamp > ttl;
        }
    }

    public static bool IsBuilding(SmartSnapshot smart)
    {
        lock (_lock)
        {
            return smart.RootHwnd != IntPtr.Zero && _builds.ContainsKey(smart.RootHwnd);
        }
    }

    public static Task RequestMapAsync(SmartSnapshot smart, int vx, int vy, int vw, int vh)
    {
        if (smart.IsShell || smart.RootHwnd == IntPtr.Zero) return Task.CompletedTask;
        lock (_lock)
        {
            if (_maps.TryGetValue(smart.RootHwnd, out var existing) && MapMatches(existing, smart))
            {
                long ttl = existing.Completed ? FreshMs : PartialFreshMs;
                if (existing.Completed && Environment.TickCount64 - existing.Stamp <= ttl) return Task.CompletedTask;
            }
            if (_builds.TryGetValue(smart.RootHwnd, out var running)) return running;
            IntPtr hwnd = smart.RootHwnd;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _builds[hwnd] = tcs.Task;
            _chain = _chain.ContinueWith(_ =>
            {
                try
                {
                    var map = BuildMap(smart, vx, vy, vw, vh, partial =>
                    {
                        lock (_lock)
                        {
                            _maps[hwnd] = partial;
                        }
                    });
                    if (map != null)
                    {
                        lock (_lock)
                        {
                            _maps[hwnd] = map;
                            if (_maps.Count > 16)
                            {
                                var oldest = _maps.OrderBy(kv => kv.Value.Stamp).First().Key;
                                if (oldest != hwnd) _maps.Remove(oldest);
                            }
                        }
                        Diag.Log($"smart map built hwnd=0x{hwnd.ToInt64():X} class={smart.ClassName} nodes={map.Count} elements={map.Elements.Count} complete={map.Completed}");
                    }
                }
                catch (Exception ex)
                {
                    Diag.Log("map build error: " + ex.Message);
                }
                finally
                {
                    lock (_lock) { _builds.Remove(hwnd); }
                    tcs.TrySetResult(true);
                }
            }, TaskScheduler.Default);
            return tcs.Task;
        }
    }

    public static async Task<Rect?> RefineAsync(SmartSnapshot smart, POINT cursor, int vx, int vy, int vw, int vh)
    {
        if (smart.WindowRect.Width < 8 || smart.WindowRect.Height < 8) return null;
        await RequestMapAsync(smart, vx, vy, vw, vh);
        var q = Query(smart, cursor, vx, vy, vw, vh);
        return q.Hit?.Rect;
    }

    private static bool MapMatches(ControlMap map, SmartSnapshot smart)
    {
        if (map.RootHwnd != smart.RootHwnd) return false;
        var a = map.WindowRect;
        var b = smart.WindowRect;
        return Math.Abs(a.X - b.X) <= 2 && Math.Abs(a.Y - b.Y) <= 2 && Math.Abs(a.Width - b.Width) <= 2 && Math.Abs(a.Height - b.Height) <= 2;
    }

    private static SmartHit? HitMap(ControlMap map, POINT cursor, int vx, int vy, int vw, int vh)
    {
        double dpi = Math.Max(0.5, map.DpiScale);
        double winArea = Math.Max(1, map.WindowRect.Width * map.WindowRect.Height);
        MapElement? bestAtomic = null;
        double bestAtomicArea = double.MaxValue;
        MapElement? bestContainer = null;
        double bestContainerArea = double.MaxValue;
        var list = map.Elements;
        for (int i = 0; i < list.Count; i++)
        {
            var e = list[i];
            var r = e.Rect;
            if (cursor.X < r.Left || cursor.X >= r.Right || cursor.Y < r.Top || cursor.Y >= r.Bottom) continue;
            double area = r.Width * r.Height;
            double ratio = area / winArea;
            if (e.Atomic)
            {
                double minSideDip = Math.Min(r.Width, r.Height) / dpi;
                if (minSideDip >= 18 && r.Width >= 24 && r.Height >= 18 && ratio >= 0.00012 && ratio <= 0.60 && area < bestAtomicArea)
                {
                    bestAtomic = e;
                    bestAtomicArea = area;
                }
            }
            else
            {
                double wDip = r.Width / dpi;
                double hDip = r.Height / dpi;
                if (ratio >= 0.008 && ratio <= 0.50 && wDip >= 90 && hDip >= 44 && area < bestContainerArea)
                {
                    bestContainer = e;
                    bestContainerArea = area;
                }
            }
        }
        var best = bestAtomic ?? bestContainer;
        if (best == null) return null;
        var snapped = SnapRect(best.Rect, vx, vy, vw, vh);
        if (snapped.Width < 2 || snapped.Height < 2) return null;
        return new SmartHit { Rect = snapped, TypeName = best.TypeName, Name = best.Name, Atomic = best.Atomic };
    }

    private static ControlMap? BuildMap(SmartSnapshot smart, int vx, int vy, int vw, int vh, Action<ControlMap> publish)
    {
        ControlMap? result = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = BuildOnSta(smart, vx, vy, vw, vh, publish);
            }
            catch (Exception ex)
            {
                Diag.Log("uia build error: " + ex.Message);
            }
        })
        {
            IsBackground = true,
            Name = "ZJieUiaMap"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(BudgetMs + 600);
        return result;
    }

    private static ControlMap BuildOnSta(SmartSnapshot smart, int vx, int vy, int vw, int vh, Action<ControlMap> publish)
    {
        var map = new ControlMap { RootHwnd = smart.RootHwnd, WindowRect = smart.WindowRect, DpiScale = smart.DpiScale, Stamp = Environment.TickCount64 };
        if (smart.RootHwnd == IntPtr.Zero) return map;
        var virtualRect = new Rect(vx, vy, vw, vh);
        var windowRect = smart.WindowRect;
        windowRect.Intersect(virtualRect);
        if (windowRect.Width < 8 || windowRect.Height < 8) return map;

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
        var children = new List<(IntPtr Hwnd, long Area)>();
        try
        {
            EnumChildWindows(smart.RootHwnd, (h, _) =>
            {
                if (!IsWindowVisible(h)) return true;
                if (!GetWindowRect(h, out RECT cr)) return true;
                long w = cr.Right - cr.Left;
                long hh = cr.Bottom - cr.Top;
                if (w < 48 || hh < 48) return true;
                if (cr.Right <= windowRect.Left || cr.Left >= windowRect.Right || cr.Bottom <= windowRect.Top || cr.Top >= windowRect.Bottom) return true;
                children.Add((h, w * hh));
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
        }
        foreach (var ch in children.OrderByDescending(c => c.Area).Take(4))
        {
            try
            {
                var el = AutomationElement.FromHandle(ch.Hwnd);
                if (el != null) starts.Add(el);
            }
            catch (Exception ex)
            {
                Diag.Log("uia child fromhandle error: " + ex.Message);
            }
        }

        var sw = Stopwatch.StartNew();
        int visited = 0;
        int added = 0;
        bool completed = true;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long lastPublishMs = 0;
        var stack = new Stack<(AutomationElement El, int Depth)>();
        for (int i = starts.Count - 1; i >= 0; i--) stack.Push((starts[i], 0));

        while (stack.Count > 0)
        {
            if (sw.ElapsedMilliseconds - lastPublishMs >= 110 && added > 0)
            {
                lastPublishMs = sw.ElapsedMilliseconds;
                publish(new ControlMap
                {
                    RootHwnd = smart.RootHwnd,
                    WindowRect = smart.WindowRect,
                    DpiScale = smart.DpiScale,
                    Stamp = Environment.TickCount64,
                    Completed = false,
                    Count = visited,
                    Elements = new List<MapElement>(map.Elements)
                });
            }
            if (visited >= MaxNodes || sw.ElapsedMilliseconds > BudgetMs)
            {
                completed = false;
                break;
            }
            var (parent, depth) = stack.Pop();
            if (depth >= MaxDepth) continue;
            AutomationElement? child = null;
            try { child = TreeWalker.ControlViewWalker.GetFirstChild(parent); } catch { }
            if (child == null)
            {
                try { child = TreeWalker.RawViewWalker.GetFirstChild(parent); } catch { }
            }
            if (child == null) continue;
            int guard = 0;
            while (child != null && guard++ < 320)
            {
                if (visited >= MaxNodes || sw.ElapsedMilliseconds > BudgetMs)
                {
                    completed = false;
                    break;
                }
                visited++;
                AutomationElement? next = null;
                try { next = TreeWalker.ControlViewWalker.GetNextSibling(child); } catch { }
                if (next == null)
                {
                    try { next = TreeWalker.RawViewWalker.GetNextSibling(child); } catch { }
                }
                int typeId = 0;
                try
                {
                    var cur = child.Current;
                    var ct = cur.ControlType;
                    typeId = ct?.Id ?? 0;
                    var raw = cur.BoundingRectangle;
                    if (!raw.IsEmpty && raw.Width >= 2 && raw.Height >= 2 && !double.IsInfinity(raw.X) && !double.IsInfinity(raw.Y))
                    {
                        var r = Rect.Intersect(raw, windowRect);
                        r.Intersect(virtualRect);
                        if (r.Width >= 2 && r.Height >= 2)
                        {
                            bool atomic = IsAtomic(typeId);
                            bool container = !atomic && IsContainer(typeId);
                            if (atomic || container)
                            {
                                string key = typeId + ":" + (int)Math.Round(r.X) + "," + (int)Math.Round(r.Y) + "," + (int)Math.Round(r.Width) + "," + (int)Math.Round(r.Height);
                                if (seen.Add(key))
                                {
                                    added++;
                                    map.Elements.Add(new MapElement
                                    {
                                        Rect = r,
                                        TypeId = typeId,
                                        TypeName = ct?.ProgrammaticName?.Replace("ControlType.", "") ?? "",
                                        Atomic = atomic
                                    });
                                }
                            }
                        }
                    }
                }
                catch
                {
                }
                if (depth + 1 < MaxDepth && !IsLeaf(typeId))
                {
                    stack.Push((child, depth + 1));
                }
                child = next;
            }
        }
        map.Completed = completed;
        map.Count = visited;
        map.Stamp = Environment.TickCount64;
        return map;
    }

    private static bool IsAtomic(int id) => id is 50000 or 50002 or 50003 or 50004 or 50005 or 50007 or 50011 or 50013 or 50015 or 50016 or 50019 or 50024 or 50029 or 50031 or 50035;

    private static bool IsContainer(int id) => id is 50008 or 50009 or 50018 or 50021 or 50023 or 50025 or 50026 or 50028 or 50030 or 50033 or 50034 or 50036;

    private static bool IsLeaf(int id) => id is 50020 or 50006 or 50038 or 50012 or 50014 or 50037 or 50022 or 50027 or 50000 or 50002 or 50004 or 50005 or 50011 or 50013 or 50015 or 50016 or 50035 or 50019 or 50007 or 50029 or 50024;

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
}
