using System.Runtime.InteropServices;

namespace Flow.Services;

/// <summary>
/// An invisible plain Win32 window that owns the tray icon, the global shortcuts and popup menus.
/// It lives on the UI thread, so its messages arrive through the normal WinUI message loop.
/// </summary>
internal sealed partial class MessageWindow : IDisposable
{
    delegate nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint DefWindowProc(nint hWnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint hWnd);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandle(string? name);

    [DllImport("wtsapi32.dll")] static extern bool WTSRegisterSessionNotification(nint hwnd, uint flags);
    [DllImport("wtsapi32.dll")] static extern bool WTSUnRegisterSessionNotification(nint hwnd);
    readonly bool _sessions;
    readonly WndProc _proc; // kept alive for as long as the window exists
    public nint Handle { get; }

    /// <summary>Return true when handled.</summary>
    public event Func<uint, nint, nint, bool>? Message;

    public MessageWindow()
    {
        _proc = Proc;
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = GetModuleHandle(null),
            lpszClassName = "FlowHost",
        };
        RegisterClassEx(ref wc);
        // A real (never shown) top-level window, not HWND_MESSAGE: it must hear "TaskbarCreated"
        // so the tray icon comes back after Explorer restarts.
        Handle = CreateWindowEx((uint)Native.WS_EX_TOOLWINDOW,"FlowHost", "Flow", 0, 0, 0, 0, 0, 0, 0, wc.hInstance, 0);
        _sessions = OperatingSystem.IsWindows() && WTSRegisterSessionNotification(Handle, 0 /* this session */);
    }

    nint Proc(nint hWnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            if (Message?.Invoke(msg, wParam, lParam) == true) return 0;
        }
        catch (Exception ex) { Log.Write($"message {msg:X} failed: {ex}"); }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_sessions) WTSUnRegisterSessionNotification(Handle);
        DestroyWindow(Handle);
    }
}
