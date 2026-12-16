using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Flow.Services;

/// <summary>Physical desktop pixels. Device is the current shell name, Id survives display renumbering.</summary>
internal sealed record Screen(string Device, string Name, Native.RECT Bounds, Native.RECT Work, bool Primary, nint Handle)
{
    public bool MissingTarget { get; init; }
    public string Id { get; init; } = Device;
    public double Scale { get; init; } = ReadScale(Handle);

    static double ReadScale(nint handle) => handle != 0 && GetDpiForMonitor(handle, 0, out var dx, out _) == 0 && dx > 0 ? dx / 96.0 : 1;
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(nint hmonitor, int type, out uint dpiX, out uint dpiY);
}

/// <summary>Monitors, taskbars, the wallpaper layer and full-screen detection.</summary>
internal static partial class Screens
{
    // Publish a complete snapshot. Failed enumerations during docking keep the last good
    // coordinates until the next retry. A cold start has no valid target for overlays yet.
    static readonly Screen Fallback = new("", "", new() { Right = 1, Bottom = 1 }, new() { Right = 1, Bottom = 1 }, true, 0);
    static IReadOnlyList<Screen> _screens = [];
    public static int Generation { get; private set; }
    public static bool Incomplete { get; private set; }
    public static bool Available { get; private set; }

    public static bool Refresh(bool force = false)
    {
        _attempted = true;
        force |= !Available;
        var next = Enumerate();
        Available = next.Count > 0;
        Incomplete = next.Any(s => s.MissingTarget);
        // During unlock GDI may enumerate before QueryDisplayConfig works.
        // Reuse identity only for the same geometry and never steal a resolved id.
        for (var i = 0; i < next.Count; i++)
        {
            var s = next[i];
            if (!s.MissingTarget) continue;
            var old = _screens.FirstOrDefault(o => o.Device == s.Device && o.Bounds.Equals(s.Bounds));
            if (old != null && old.Id != old.Device && !next.Any(o => o.Id == old.Id))
                next[i] = s with { Name = old.Name, Id = old.Id, MissingTarget = false };
        }
        if (!Available || !force && _screens.SequenceEqual(next)) return false;
        _screens = next.AsReadOnly();
        Generation++;
        return true;
    }

    public static IReadOnlyList<Screen> All()
    {
        if (!_attempted) Refresh();
        return _screens;
    }
    static bool _attempted;

    static List<Screen> Enumerate()
    {
        var names = FriendlyNames();
        var list = new List<Screen>();
        if (!EnumDisplayMonitors(0, 0, (h, _, _, _) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoEx(h, ref info) && info.rcMonitor.Width > 0 && info.rcMonitor.Height > 0)
            {
                var device = info.szDevice;
                var found = names.TryGetValue(device, out var target);
                var (name, id) = target;
                var work = info.rcWork.Width > 0 && info.rcWork.Height > 0 ? info.rcWork : info.rcMonitor;
                list.Add(new Screen(device, string.IsNullOrEmpty(name) ? device.Replace(@"\\.\", "") : name,
                    info.rcMonitor, work, (info.dwFlags & 1) != 0, h) { Id = id ?? device, MissingTarget = !found });
            }
            return true;
        }, 0)) return [];
        return list.OrderBy(s => s.Bounds.Left).ThenBy(s => s.Bounds.Top).ToList();
    }

    public static Screen Primary() => All().FirstOrDefault(s => s.Primary) ?? All().FirstOrDefault() ?? Fallback;
    public static Screen? ByDevice(string device) => string.IsNullOrEmpty(device) ? null : All().FirstOrDefault(s => s.Id == device || s.Device == device);

    public static Screen At(int x, int y)
    {
        Screen? nearest = null;
        var best = double.PositiveInfinity;
        foreach (var s in All())
        {
            var b = s.Bounds;
            double dx = (double)x - Math.Clamp(x, b.Left, b.Right - 1);
            double dy = (double)y - Math.Clamp(y, b.Top, b.Bottom - 1);
            var distance = dx * dx + dy * dy;
            if (distance == 0) return s;
            if (distance < best) { best = distance; nearest = s; }
        }
        return nearest ?? Fallback;
    }

    public static Screen Of(nint hwnd)
    {
        var h = Native.MonitorFromWindow(hwnd, 2);
        return All().FirstOrDefault(s => s.Handle == h) ?? Primary();
    }

    /// <summary>Monitor models ("TFG27Q32PM") by GDI device name, from the display configuration.</summary>
    static Dictionary<string, (string Name, string? Id)> FriendlyNames()
    {
        var map = new Dictionary<string, (string Name, string? Id)>();
        try
        {
            if (GetDisplayConfigBufferSizes(2 /* QDC_ONLY_ACTIVE_PATHS */, out var nPath, out var nMode) != 0) return map;
            var pathSize = 72; var modeSize = 64;
            var paths = Marshal.AllocHGlobal((int)nPath * pathSize);
            var modes = Marshal.AllocHGlobal((int)nMode * modeSize);
            try
            {
                if (QueryDisplayConfig(2, ref nPath, paths, ref nMode, modes, 0) != 0) return map;
                for (var i = 0; i < nPath; i++)
                {
                    var p = paths + i * pathSize;
                    var srcAdapter = Marshal.ReadInt64(p + 0);
                    var srcId = Marshal.ReadInt32(p + 8);
                    var tgtAdapter = Marshal.ReadInt64(p + 20);
                    var tgtId = Marshal.ReadInt32(p + 28);

                    var src = Marshal.AllocHGlobal(84);
                    var tgt = Marshal.AllocHGlobal(420);
                    try
                    {
                        WriteHeader(src, 1 /* GET_SOURCE_NAME */, 84, srcAdapter, srcId);
                        WriteHeader(tgt, 2 /* GET_TARGET_NAME */, 420, tgtAdapter, tgtId);
                        if (DisplayConfigGetDeviceInfo(src) != 0 || DisplayConfigGetDeviceInfo(tgt) != 0) continue;
                        var gdi = Marshal.PtrToStringUni(src + 20) ?? "";
                        var friendly = Marshal.PtrToStringUni(tgt + 36) ?? "";
                        // Cloned targets share a desktop. Only use a target id for a unique mapping.
                        var path = Marshal.PtrToStringUni(tgt + 164) ?? "";
                        var id = path.Length == 0 || map.ContainsKey(gdi) ? null :
                            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..24];
                        if (gdi.Length > 0) map[gdi] = (friendly, id);
                    }
                    finally { Marshal.FreeHGlobal(src); Marshal.FreeHGlobal(tgt); }
                }
            }
            finally { Marshal.FreeHGlobal(paths); Marshal.FreeHGlobal(modes); }
        }
        catch (Exception ex) { Log.Write($"monitor names failed: {ex.Message}"); }
        return map;
    }

    static void WriteHeader(nint p, int type, int size, long adapter, int id)
    {
        for (var o = 0; o < size; o += 4) Marshal.WriteInt32(p + o, 0);
        Marshal.WriteInt32(p + 0, type);
        Marshal.WriteInt32(p + 4, size);
        Marshal.WriteInt64(p + 8, adapter);
        Marshal.WriteInt32(p + 16, id);
    }

    /// <summary>Work and game monitors from the settings, falling back to sensible picks.</summary>
    public static (Screen Work, Screen Game) Roles()
    {
        var all = All();
        var s = FlowSettings.Current;
        var game = ByDevice(s.GameMonitor);
        var work = ByDevice(s.WorkMonitor) ?? all.FirstOrDefault(x => x.Primary && x != game)
            ?? all.FirstOrDefault(x => x != game) ?? Primary();
        if (game == null || game.Device == work.Device) game = all.FirstOrDefault(x => x.Device != work.Device) ?? work;
        return (work, game);
    }

    // ---------------------------------------------------------------- taskbars

    /// <summary>Taskbar windows (primary and the ones on other monitors) with their rectangles.</summary>
    public static List<(nint Hwnd, Native.RECT Rect, Screen Screen)> Taskbars()
    {
        var list = new List<(nint, Native.RECT, Screen)>();
        void Add(nint h)
        {
            if (h == 0 || !IsWindowVisible(h) || !Native.GetWindowRect(h, out var r) || r.Width <= 0 || r.Height <= 0) return;
            list.Add((h, r, Of(h)));
        }
        Add(FindWindow("Shell_TrayWnd", null));
        nint child = 0;
        while ((child = FindWindowEx(0, child, "Shell_SecondaryTrayWnd", null)) != 0) Add(child);
        return list;
    }

    /// <summary>True when the taskbar icons are centered (Windows 11 default).</summary>
    public static bool TaskbarCentered()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            return k?.GetValue("TaskbarAl") is not int v || v != 0;
        }
        catch (Exception) { return true; }
    }

    // ---------------------------------------------------------------- full screen

    static readonly string[] ShellClasses = ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland"];

    public static bool OwnWindowInFront()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    public static Screen? FullscreenScreen() => Fullscreen().FirstOrDefault();

    // Prefer the monitor Windows assigns to a spanning foreground window for the caption.
    public static Screen[] Fullscreen()
    {
        var hwnd = GetForegroundWindow();
        if (!AppBounds(hwnd, out var r)) return [];
        var covered = Covered(r, Native.MonitorFromWindow(hwnd, 2));
        var settings = FlowSettings.Current;
        if (covered.Length == 0 || covered.Length == All().Count || settings.GameCompanion == "off" ||
            !(settings.Mode == "C" || (settings.AutoMode && settings.AutoGame))) return covered;

        // Another monitor can have its own fullscreen app. Probe the unobstructed
        // upper left area, away from the usual widget, island and strip locations.
        // Keep the foreground game's monitor first and avoid a desktop-wide scan.
        foreach (var screen in All())
        {
            if (covered.Contains(screen)) continue;
            var b = screen.Bounds;
            var child = WindowFromPoint(new() { X = b.Left + b.Width / 4, Y = b.Top + b.Height / 4 });
            if (child != 0 && AppBounds(GetAncestor(child, 2 /* GA_ROOT */), out var other) && Covers(other, b))
                covered = [.. covered, screen];
        }
        return covered;
    }

    static bool AppBounds(nint hwnd, out Native.RECT bounds)
    {
        bounds = default;
        if (hwnd == 0 || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == (uint)Environment.ProcessId) return false;
        var name = new StringBuilder(256);
        GetClassName(hwnd, name, name.Capacity);
        return !ShellClasses.Contains(name.ToString()) && Native.GetWindowRect(hwnd, out bounds);
    }

    static bool Covers(Native.RECT r, Native.RECT b) =>
        r.Left <= b.Left && r.Top <= b.Top && r.Right >= b.Right && r.Bottom >= b.Bottom;

    internal static Screen[] Covered(Native.RECT r, nint preferred) => All().Where(s => Covers(r, s.Bounds))
        .OrderByDescending(s => s.Handle == preferred).ToArray();

    // ---------------------------------------------------------------- wallpaper layer

    /// <summary>The window behind the desktop icons that wallpaper-like windows live in (WorkerW).</summary>
    public static nint WallpaperHost()
    {
        var progman = FindWindow("Progman", null);
        if (progman == 0) return 0;
        SendMessageTimeout(progman, 0x052C, 0xD, 0x1, 0, 1000, out _);
        SendMessageTimeout(progman, 0x052C, 0, 0, 0, 1000, out _);
        // Windows 11 24H2+: the WorkerW is a child of Progman, behind the icons.
        var inner = FindWindowEx(progman, 0, "WorkerW", null);
        if (inner != 0) return inner;
        // Older Windows: the WorkerW that comes right after the one holding the icons.
        nint found = 0;
        EnumWindows((top, _) =>
        {
            if (FindWindowEx(top, 0, "SHELLDLL_DefView", null) != 0)
                found = FindWindowEx(0, top, "WorkerW", null);
            return found == 0;
        }, 0);
        return found;
    }

    // ---------------------------------------------------------------- Win32

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public Native.RECT rcMonitor;
        public Native.RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    delegate bool MonitorEnumProc(nint hMonitor, nint hdc, nint rect, nint data);
    delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc proc, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")] static extern bool GetMonitorInfoEx(nint hMonitor, ref MONITORINFOEX info);
    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPath, out uint numMode);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint numPath, nint paths, ref uint numMode, nint modes, nint topology);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(nint packet);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern nint FindWindow(string cls, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern nint FindWindowEx(nint parent, nint after, string cls, string? title);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc proc, nint lParam);
    [DllImport("user32.dll")] static extern nint SendMessageTimeout(nint hwnd, uint msg, nint wParam, nint lParam, uint flags, uint timeout, out nint result);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Native.POINT point);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint hwnd, StringBuilder name, int max);
}
