using System.Runtime.InteropServices;

namespace Flow.Services;

/// <summary>
/// Notices the keyboard's media and volume keys (it only looks: the keys still do what they always do),
/// so Flow can show its media flyout. Must be started on the UI thread, which pumps messages.
/// </summary>
internal static class MediaKeys
{
    public enum Key { VolumeMute, VolumeDown, VolumeUp, Next, Previous, Stop, PlayPause }

    /// <summary>Raised on the UI thread, a moment after the key, so its effect can already be read.</summary>
    public static event Action<Key>? Pressed;

    static nint _hook;
    static HookProc? _proc; // kept alive while the hook is set

    public static void Start()
    {
        if (_hook != 0) return;
        _proc = Callback;
        _hook = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, _proc, GetModuleHandle(null), 0);
        if (_hook == 0) Log.Write($"media keys: hook failed ({Marshal.GetLastWin32Error()})");
    }

    public static void Stop()
    {
        if (_hook == 0) return;
        UnhookWindowsHookEx(_hook);
        _hook = 0;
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

    [DllImport("user32.dll", SetLastError = true)] static extern nint SetWindowsHookEx(int idHook, HookProc proc, nint hMod, uint threadId);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandle(string? name);
}
