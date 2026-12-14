using System;
using System.Runtime.InteropServices;

namespace BetterLyrics.WinUI3.Helpers;

/// <summary>Display scale (1.0 = 100%) of the monitor at a screen point, for sizing windows before they exist.</summary>
public static class MonitorDpi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    public static double ScaleAt(double x, double y)
    {
        try
        {
            var monitor = MonitorFromPoint(new POINT { X = (int)x, Y = (int)y }, MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi > 0) return dpi / 96.0;
        }
        catch (Exception)
        {
        }
        return 1.0;
    }
}
