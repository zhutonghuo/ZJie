using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using static ZJie.Services.NativeMethods;
using UIA = UIAutomationClient;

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
        "Progman", "WorkerW", "tooltips_class32",
        "SysShadow", "ForegroundStaging", "MultitaskingViewFrame"
    };

    private static readonly object _lock = new();
    private static readonly Dictionary<IntPtr, ControlMap> _maps = new();
    private static readonly Dictionary<IntPtr, Task> _builds = new();
    private static readonly Dictionary<IntPtr, long> _buildStart = new();
    private static readonly Dictionary<IntPtr, long> _coolUntil = new();
    private static IntPtr _activeHwnd;
    private static long _activeStart;

    public const int BudgetMs = 2500;
    private const int FreshMs = 5000;
    private const int CooldownMs = 60000;
    private const int MaxElements = 6000;
    private const int MaxNodes = 30000;

    private static readonly int[] ScopeTypeIds =
    {
        50000, 50002, 50003, 50004, 50005, 50007, 50011, 50013, 50015, 50016, 50019, 50024, 50029, 50031, 50035,
        50008, 50009, 50018, 50021, 50023, 50025, 50026, 50028, 50030, 50033, 50034, 50036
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
            if (IsCloaked(h)) return true;
            if (!GetWindowRect(h, out RECT wr)) return true;
            if (cursor.X < wr.Left || cursor.X >= wr.Right || cursor.Y < wr.Top || cursor.Y >= wr.Bottom) return true;
            string cls = GetClass(h);
            if (Diag.Enabled) Diag.Log($"enum hit h=0x{h.ToInt64():X} cls={cls} ex=0x{ex:X} pid={p} rect={wr.Left},{wr.Top} {wr.Right-wr.Left}x{wr.Bottom-wr.Top}");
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
            if (_coolUntil.TryGetValue(smart.RootHwnd, out var until) && Environment.TickCount64 < until) return false;
            if (!_maps.TryGetValue(smart.RootHwnd, out var map)) return false;
            if (!MapMatches(map, smart)) return false;
            return Environment.TickCount64 - map.Stamp > MapTtl(map);
        }
    }

    public static bool IsBuilding(SmartSnapshot smart)
    {
        lock (_lock)
        {
            if (smart.RootHwnd == IntPtr.Zero) return false;
            if (!_builds.ContainsKey(smart.RootHwnd)) return false;
            if (!_buildStart.TryGetValue(smart.RootHwnd, out var st)) return false;
            return Environment.TickCount64 - st <= BudgetMs;
        }
    }

    public static Task RequestMapAsync(SmartSnapshot smart, int vx, int vy, int vw, int vh)
    {
        if (smart.IsShell || smart.RootHwnd == IntPtr.Zero) return Task.CompletedTask;
        IntPtr hwnd = smart.RootHwnd;
        long now = Environment.TickCount64;
        lock (_lock)
        {
            if (_builds.TryGetValue(hwnd, out var running)) return running;
            if (_coolUntil.TryGetValue(hwnd, out var until) && now < until) return Task.CompletedTask;
            if (_maps.TryGetValue(hwnd, out var existing) && MapMatches(existing, smart) && now - existing.Stamp <= MapTtl(existing)) return Task.CompletedTask;
            if (_activeHwnd != IntPtr.Zero && now - _activeStart <= BudgetMs && _activeHwnd != hwnd) return Task.CompletedTask;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _builds[hwnd] = tcs.Task;
            _buildStart[hwnd] = now;
            _activeHwnd = hwnd;
            _activeStart = now;
            var thread = new Thread(() =>
            {
                long t0 = Environment.TickCount64;
                ControlMap? map = null;
                var buildSw = Stopwatch.StartNew();
                try
                {
                    map = BuildWithCom(smart, vx, vy, vw, vh);
                }
                catch (Exception ex)
                {
                    Diag.Log("uia com error: " + ex.Message);
                }
                buildSw.Stop();
                bool timedOut = buildSw.ElapsedMilliseconds > BudgetMs;
                lock (_lock)
                {
                    if (_activeHwnd == hwnd && _activeStart == t0) _activeHwnd = IntPtr.Zero;
                    if (map != null && !timedOut)
                    {
                        if (_maps.TryGetValue(hwnd, out var prev) && prev.Elements.Count >= 12 && map.Elements.Count < prev.Elements.Count / 4)
                        {
                            prev.Stamp = Environment.TickCount64;
                            Diag.Log($"smart map kept previous hwnd=0x{hwnd.ToInt64():X} prev={prev.Elements.Count} new={map.Elements.Count} (occluded)");
                        }
                        else
                        {
                            _maps[hwnd] = map;
                            Diag.Log($"smart map built hwnd=0x{hwnd.ToInt64():X} class={smart.ClassName} nodes={map.Count} elements={map.Elements.Count} complete={map.Completed} ms={buildSw.ElapsedMilliseconds}");
                            if (_maps.Count > 16)
                            {
                                var oldest = _maps.OrderBy(kv => kv.Value.Stamp).First().Key;
                                if (oldest != hwnd) _maps.Remove(oldest);
                            }
                        }
                    }
                    else
                    {
                        _coolUntil[hwnd] = Environment.TickCount64 + CooldownMs;
                        Diag.Log($"uia com timeout {buildSw.ElapsedMilliseconds}ms hwnd=0x{hwnd.ToInt64():X} class={smart.ClassName} cooldown={CooldownMs}ms (drop result)");
                    }
                    _builds.Remove(hwnd);
                    _buildStart.Remove(hwnd);
                }
                tcs.TrySetResult(map != null && !timedOut);
            })
            {
                IsBackground = true,
                Name = "ZJieUiaMap"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return tcs.Task;
        }
    }

    public static async Task<Rect?> RefineAsync(SmartSnapshot smart, POINT cursor, int vx, int vy, int vw, int vh)
    {
        if (smart.WindowRect.Width < 8 || smart.WindowRect.Height < 8) return null;
        var task = RequestMapAsync(smart, vx, vy, vw, vh);
        if (!task.IsCompleted) await Task.WhenAny(task, Task.Delay(BudgetMs + 600));
        var q = Query(smart, cursor, vx, vy, vw, vh);
        return q.Hit?.Rect;
    }

    private static long MapTtl(ControlMap map) => map.Count > 8 ? FreshMs : map.Count == 0 ? 4000 : 1000;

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
                if (minSideDip >= 9 && r.Width >= 16 && r.Height >= 16 && ratio >= 0.00002 && ratio <= 0.75 && area < bestAtomicArea)
                {
                    bestAtomic = e;
                    bestAtomicArea = area;
                }
            }
            else
            {
                double wDip = r.Width / dpi;
                double hDip = r.Height / dpi;
                if (ratio >= 0.001 && ratio <= 0.60 && wDip >= 48 && hDip >= 24 && area < bestContainerArea)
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

    private static ControlMap BuildWithCom(SmartSnapshot smart, int vx, int vy, int vw, int vh)
    {
        var map = new ControlMap { RootHwnd = smart.RootHwnd, WindowRect = smart.WindowRect, DpiScale = smart.DpiScale, Stamp = Environment.TickCount64 };
        if (smart.RootHwnd == IntPtr.Zero) return map;
        var virtualRect = new Rect(vx, vy, vw, vh);
        var windowRect = smart.WindowRect;
        windowRect.Intersect(virtualRect);
        if (windowRect.Width < 8 || windowRect.Height < 8) return map;

        var sw = Stopwatch.StartNew();
        var uia = new UIA.CUIAutomation();
        var roots = new List<UIA.IUIAutomationElement>();
        var root = uia.ElementFromHandle(smart.RootHwnd);
        if (root != null) roots.Add(root);
        var childHwnds = new List<(IntPtr Hwnd, long Area)>();
        try
        {
            EnumChildWindows(smart.RootHwnd, (h, _) =>
            {
                if (!IsWindowVisible(h)) return true;
                uint cpid = 0;
                GetWindowThreadProcessId(h, out cpid);
                if (cpid != smart.ProcessId) return true;
                if (IsEmbeddedExternalUi(GetClass(h))) return true;
                if (!GetWindowRect(h, out RECT cr)) return true;
                long w = cr.Right - cr.Left;
                long hh = cr.Bottom - cr.Top;
                if (w < 16 || hh < 16) return true;
                if (cr.Right <= windowRect.Left || cr.Left >= windowRect.Right || cr.Bottom <= windowRect.Top || cr.Top >= windowRect.Bottom) return true;
                childHwnds.Add((h, w * hh));
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
        }
        var childRoots = new List<UIA.IUIAutomationElement>();
        foreach (var ch in childHwnds.OrderByDescending(c => c.Area).Take(4))
        {
            try
            {
                var el = uia.ElementFromHandle(ch.Hwnd);
                if (el != null) childRoots.Add(el);
            }
            catch (Exception ex)
            {
                Diag.Log("uia child fromhandle error: " + ex.Message);
            }
        }
        if (roots.Count == 0)
        {
            map.Completed = true;
            return map;
        }
        var cache = uia.CreateCacheRequest();
        cache.AddProperty(30001);
        cache.AddProperty(30003);
        cache.AddProperty(30005);
        cache.AddProperty(30022);
        cache.TreeScope = UIA.TreeScope.TreeScope_Element;
        var conds = new UIA.IUIAutomationCondition[ScopeTypeIds.Length];
        for (int i = 0; i < ScopeTypeIds.Length; i++)
            conds[i] = uia.CreatePropertyCondition(30003, ScopeTypeIds[i]);
        var condition = uia.CreateOrConditionFromArray(conds);
        int total = 0;
        int added = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool stopped = false;
        for (int pass = 0; pass <= childRoots.Count && !stopped; pass++)
        {
            if (pass > 0 && added >= 8) break;
            var start = pass == 0 ? roots[0] : childRoots[pass - 1];
            UIA.IUIAutomationElementArray? all = null;
            try
            {
                all = start.FindAllBuildCache(UIA.TreeScope.TreeScope_Subtree, condition, cache);
            }
            catch (Exception ex)
            {
                Diag.Log("uia FindAllBuildCache error: " + ex.Message);
                continue;
            }
            if (all == null) continue;
            total += all.Length;
            for (int i = 0; i < all.Length; i++)
            {
                if (added >= MaxElements || total > MaxNodes)
                {
                    stopped = true;
                    break;
                }
                try
                {
                    var el = all.GetElement(i);
                    if (el == null) continue;
                    int typeId = el.CachedControlType;
                    bool isOff = false;
                    try { isOff = el.CachedIsOffscreen != 0; } catch { }
                    if (isOff) continue;
                    UIA.tagRECT br = el.CachedBoundingRectangle;
                    int w = br.right - br.left;
                    int h = br.bottom - br.top;
                    if (w < 2 || h < 2) continue;
                    var r = new Rect(br.left, br.top, w, h);
                    r.Intersect(windowRect);
                    r.Intersect(virtualRect);
                    if (r.Width < 2 || r.Height < 2) continue;
                    bool atomic = IsAtomic(typeId);
                    bool container = !atomic && IsContainer(typeId);
                    if (!atomic && !container) continue;
                    string key = typeId + ":" + (int)Math.Round(r.X) + "," + (int)Math.Round(r.Y) + "," + (int)Math.Round(r.Width) + "," + (int)Math.Round(r.Height);
                    if (!seen.Add(key)) continue;
                    added++;
                    map.Elements.Add(new MapElement
                    {
                        Rect = r,
                        TypeId = typeId,
                        TypeName = TypeName(typeId),
                        Name = el.CachedName ?? "",
                        Atomic = atomic
                    });
                }
                catch (Exception ex)
                {
                    if (Diag.Enabled && added < 3) Diag.Log("uia element read error: " + ex.Message);
                }
            }
        }
        map.Completed = true;
        map.Count = total;
        map.Stamp = Environment.TickCount64;
        if (Diag.Enabled)
        {
            var sample = string.Join(" | ", map.Elements.Take(10).Select(e => $"{e.TypeName}[{(int)e.Rect.X},{(int)e.Rect.Y} {(int)e.Rect.Width}x{(int)e.Rect.Height}]"));
            Diag.Log($"uia com ok {sw.ElapsedMilliseconds}ms total={total} added={added} sample={sample}");
        }
        return map;
    }

    private static bool IsEmbeddedExternalUi(string cls)
    {
        if (string.IsNullOrEmpty(cls)) return false;
        if (cls.StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase)) return true;
        if (cls.StartsWith("Chrome_RenderWidgetHost", StringComparison.OrdinalIgnoreCase)) return true;
        if (cls.IndexOf("WebView", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (cls.StartsWith("Cef", StringComparison.OrdinalIgnoreCase)) return true;
        if (cls.Equals("Internet Explorer_Server", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsAtomic(int id) => id is 50000 or 50002 or 50003 or 50004 or 50005 or 50007 or 50011 or 50013 or 50015 or 50016 or 50019 or 50024 or 50029 or 50031 or 50035;

    private static bool IsContainer(int id) => id is 50008 or 50009 or 50018 or 50021 or 50023 or 50025 or 50026 or 50028 or 50030 or 50033 or 50034 or 50036;

    private static string TypeName(int id) => id switch
    {
        50000 => "Button",
        50002 => "CheckBox",
        50003 => "ComboBox",
        50004 => "Edit",
        50005 => "Hyperlink",
        50007 => "ListItem",
        50008 => "List",
        50009 => "Menu",
        50011 => "MenuItem",
        50013 => "RadioButton",
        50015 => "Slider",
        50016 => "Spinner",
        50018 => "Tab",
        50019 => "TabItem",
        50021 => "ToolBar",
        50023 => "Tree",
        50024 => "TreeItem",
        50025 => "Custom",
        50026 => "Group",
        50028 => "DataGrid",
        50029 => "DataItem",
        50030 => "Document",
        50031 => "SplitButton",
        50033 => "Pane",
        50034 => "Header",
        50035 => "HeaderItem",
        50036 => "Table",
        _ => id.ToString()
    };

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
