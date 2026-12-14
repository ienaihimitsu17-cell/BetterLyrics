using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Flow.Services;

/// <summary>One monitor: its device name (stable id), friendly model name, and areas in physical pixels.</summary>
internal sealed record Screen(string Device, string Name, Native.RECT Bounds, Native.RECT Work, bool Primary, nint Handle)
{
    public double Scale
    {
        get
        {
            GetDpiForMonitor(Handle, 0, out var dx, out _);
            return dx > 0 ? dx / 96.0 : 1;
        }
    }

    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(nint hmonitor, int type, out uint dpiX, out uint dpiY);
}

/// <summary>Monitors, taskbars, the wallpaper layer and full-screen detection.</summary>
internal static partial class Screens
{
    // ---------------------------------------------------------------- monitors

    public static List<Screen> All()
    {
        var names = FriendlyNames();
        var list = new List<Screen>();
        EnumDisplayMonitors(0, 0, (h, _, _, _) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoEx(h, ref info))
            {
                var device = info.szDevice;
                list.Add(new Screen(device, names.TryGetValue(device, out var n) && n.Length > 0 ? n : device.Replace(@"\\.\", ""),
                    info.rcMonitor, info.rcWork, (info.dwFlags & 1) != 0, h));
            }
            return true;
        }, 0);
        return list.OrderBy(s => s.Bounds.Left).ThenBy(s => s.Bounds.Top).ToList();
    }

    public static Screen Primary() => All().FirstOrDefault(s => s.Primary) ?? All().First();

    public static Screen? ByDevice(string device) => string.IsNullOrEmpty(device) ? null : All().FirstOrDefault(s => s.Device == device);

    public static Screen At(int x, int y)
    {
        var all = All();
        return all.FirstOrDefault(s => x >= s.Bounds.Left && x < s.Bounds.Right && y >= s.Bounds.Top && y < s.Bounds.Bottom) ?? all.First(s => s.Primary);
    }

    public static Screen Of(nint hwnd)
    {
        var h = Native.MonitorFromWindow(hwnd, 2);
        return All().FirstOrDefault(s => s.Handle == h) ?? Primary();
    }

    /// <summary>Monitor models ("TFG27Q32PM") by GDI device name, from the display configuration.</summary>
    static Dictionary<string, string> FriendlyNames()
    {
        var map = new Dictionary<string, string>();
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
                        if (gdi.Length > 0) map[gdi] = friendly;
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
        var work = ByDevice(s.WorkMonitor) ?? all.FirstOrDefault(x => x.Primary) ?? all[0];
        var game = ByDevice(s.GameMonitor);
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
        var child = 0;
        while ((child = (int)FindWindowEx(0, child, "Shell_SecondaryTrayWnd", null)) != 0) Add(child);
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

    /// <summary>The monitor whose whole area is covered by the foreground window (a game, a full-screen video), or null.</summary>
    public static Screen? FullscreenScreen()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0 || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return null;
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == (uint)Environment.ProcessId) return null;
        var name = new StringBuilder(256);
        GetClassName(hwnd, name, name.Capacity);
        if (Array.IndexOf(ShellClasses, name.ToString()) >= 0) return null;
        if (!Native.GetWindowRect(hwnd, out var r)) return null;
        var s = Of(hwnd);
        var m = s.Bounds;
        return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom ? s : null;
    }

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

    /// <summary>Top-left of the virtual screen (WorkerW's client origin).</summary>
    public static (int X, int Y) VirtualOrigin() => (Native.GetSystemMetrics(76 /* SM_XVIRTUALSCREEN */), Native.GetSystemMetrics(77));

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
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint hwnd, StringBuilder name, int max);
}
