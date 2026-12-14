using BetterLyrics.Core.Interfaces.Services;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.UI.Dispatching;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Graphics;

namespace BetterLyrics.WinUI3.Services;

/// <summary>
/// The automatic mode switcher of the approved structure board:
/// a fullscreen game (or any fullscreen app) → C 게임형, away from the PC → A 감상형, otherwise B 작업형.
/// D only by hand. Picking any mode by hand stops it ("직접 고르면 자동이 멈춤") until it is turned back on.
/// </summary>
public sealed class AutoModeService
{
    private static AutoModeService? _instance;
    public static AutoModeService Instance => _instance ??= new AutoModeService();

    private readonly IDesktopModeService _modes = Ioc.Default.GetRequiredService<IDesktopModeService>();
    private readonly ISettingsService _settings = Ioc.Default.GetRequiredService<ISettingsService>();
    private DispatcherQueueTimer? _timer;
    private string _pending = string.Empty;
    private int _stableTicks;
    private string? _applied;
    private bool _first = true;

    /// <summary>Auto on/off or what it would pick changed.</summary>
    public event EventHandler? Changed;

    public bool Enabled => _settings.AppSettings.AutoModeEnabled;

    /// <summary>What the switcher would pick right now: "A", "B" or "C".</summary>
    public string Desired { get; private set; } = "B";

    /// <summary>Screen rectangle (physical pixels) of the monitor with a fullscreen app, or null.</summary>
    public RectInt32? FullscreenMonitor { get; private set; }

    private AutoModeService()
    {
        _settings.AppSettings.PropertyChanged += OnSettingsChanged;
    }

    public void Start()
    {
        if (_timer != null) return;
        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(2);
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Tick();
    }

    /// <summary>"자동" / "자동으로 돌아가기": turns switching back on and applies its pick right away.</summary>
    public void Resume()
    {
        _settings.AppSettings.AutoModeEnabled = true;
        _applied = null;
        Evaluate();
        Apply(Desired);
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(_settings.AppSettings.AutoModeEnabled))
        {
            if (!Enabled) _applied = null;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Tick()
    {
        var before = Desired;
        Evaluate();
        if (Desired != before) Changed?.Invoke(this, EventArgs.Empty);

        if (Desired == _pending) _stableTicks++;
        else
        {
            _pending = Desired;
            _stableTicks = 1;
        }

        if (_first)
        {
            // At start-up the current mode is left alone; switching starts with the next change.
            _first = false;
            _applied = _modes.ActiveMode?.Code ?? Desired;
            return;
        }

        if (!Enabled || _stableTicks < 2 || string.Equals(Desired, _applied, StringComparison.OrdinalIgnoreCase)) return;
        Apply(Desired);
    }

    private void Apply(string code)
    {
        _applied = code;
        try
        {
            _modes.ApplyModeAutomatically(code);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Auto mode {code} failed: {ex}");
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Evaluate()
    {
        // While one of our own windows is in front (clicking the widget mid-game), keep the last state.
        if (!IsOwnWindowInFront()) FullscreenMonitor = FindFullscreenMonitor();
        var idleMinutes = Math.Max(1, _settings.AppSettings.AutoModeIdleMinutes);
        Desired = FullscreenMonitor != null ? "C" : IdleMilliseconds() >= idleMinutes * 60_000L ? "A" : "B";
    }

    // ---- Win32 ---------------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    private static readonly string[] ShellClasses = ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow"];

    private static bool IsOwnWindowInFront()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    /// <summary>The monitor whose whole area (not just the work area) is covered by the foreground window.</summary>
    private static RectInt32? FindFullscreenMonitor()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd)) return null;

        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == (uint)Environment.ProcessId) return null; // our own wallpaper/fullscreen lyrics

        var name = new StringBuilder(256);
        GetClassName(hwnd, name, name.Capacity);
        if (Array.IndexOf(ShellClasses, name.ToString()) >= 0) return null;

        if (!GetWindowRect(hwnd, out var rect)) return null;
        var monitor = MonitorFromWindow(hwnd, 2);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return null;
        var m = info.rcMonitor;
        var covers = rect.Left <= m.Left && rect.Top <= m.Top && rect.Right >= m.Right && rect.Bottom >= m.Bottom;
        return covers ? new RectInt32(m.Left, m.Top, m.Right - m.Left, m.Bottom - m.Top) : null;
    }

    private static long IdleMilliseconds()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return 0;
        return unchecked((uint)Environment.TickCount - info.dwTime);
    }
}
