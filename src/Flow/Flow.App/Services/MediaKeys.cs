using System.Runtime.InteropServices;

namespace Flow.Services;

/// <summary>
/// Notices the keyboard's media and volume keys (it only looks: the keys still do what they always do),
/// so Flow can show its media flyout. The hook lives on its own small thread with its own message loop, so a
/// busy Flow window can never make Windows drop it (Windows removes keyboard hooks that answer slowly).
/// </summary>
internal static class MediaKeys
{
    public enum Key { VolumeMute, VolumeDown, VolumeUp, Next, Previous, Stop, PlayPause }

    /// <summary>Raised on the UI thread, a moment after the key, so its effect can already be read.</summary>
    public static event Action<Key>? Pressed;

    static nint _hook;
    static HookProc? _proc; // kept alive while the hook is set
    static uint _threadId;

    public static void Start()
    {
        if (_threadId != 0) return;
        var ready = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            _proc = Callback;
            _hook = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, _proc, GetModuleHandle(null), 0);
            if (_hook == 0) Log.Write($"media keys: hook failed ({Marshal.GetLastWin32Error()})");
            ready.Set();
            while (GetMessage(out var msg, 0, 0, 0) > 0) { } // the hook is called from inside this loop
            if (_hook != 0) UnhookWindowsHookEx(_hook);
            _hook = 0;
        }) { IsBackground = true, Name = "Flow media keys" };
        t.Start();
        ready.Wait(2000);
    }

    public static void Stop()
    {
        if (_threadId == 0) return;
        PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, 0, 0);
        _threadId = 0;
    }

    static nint Callback(int code, nint wParam, nint lParam)
    {
        if (code >= 0 && wParam is 0x0100 or 0x0104) // WM_KEYDOWN / WM_SYSKEYDOWN
        {
            var vk = Marshal.ReadInt32(lParam);
            Key? key = vk switch
            {
                0xAD => Key.VolumeMute,
                0xAE => Key.VolumeDown,
                0xAF => Key.VolumeUp,
                0xB0 => Key.Next,
                0xB1 => Key.Previous,
                0xB2 => Key.Stop,
                0xB3 => Key.PlayPause,
                _ => null,
            };
            // never work inside the hook (Windows drops slow hooks): just note it for later
            if (key is { } k) UiThread.After(TimeSpan.FromMilliseconds(120), () => Pressed?.Invoke(k));
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    delegate nint HookProc(int code, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public int x, y; }

    [DllImport("user32.dll")] static extern int GetMessage(out MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint threadId, uint msg, nint wParam, nint lParam);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)] static extern nint SetWindowsHookEx(int idHook, HookProc proc, nint hMod, uint threadId);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandle(string? name);
}
