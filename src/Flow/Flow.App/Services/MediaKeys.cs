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

    static readonly object Gate = new();
    static Thread? _worker;
    static uint _threadId;

    public static void Start()
    {
        lock (Gate)
        {
            if (_worker != null) return;
            _worker = new Thread(Listen) { IsBackground = true, Name = "Flow media keys" };
            _worker.Start();
        }
    }

    static void Listen()
    {
        var owner = Thread.CurrentThread;
        // Create the queue before Stop can post WM_QUIT. A retiring thread owns only its own hook.
        PeekMessage(out _, 0, 0, 0, 0);
        lock (Gate)
        {
            if (_worker != owner) return;
            _threadId = GetCurrentThreadId();
        }
        HookProc proc = Callback;
        var hook = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, proc, GetModuleHandle(null), 0);
        if (hook == 0) Log.Write($"media keys: hook failed ({Marshal.GetLastWin32Error()})");
        else
        {
            while (GetMessage(out _, 0, 0, 0) > 0) { }
            UnhookWindowsHookEx(hook);
            GC.KeepAlive(proc);
        }
        lock (Gate) if (_worker == owner) { _worker = null; _threadId = 0; }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            if (_threadId != 0 && !PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, 0, 0))
            {
                Log.Write("media keys: stop post failed, retrying");
                var owner = _worker;
                var id = _threadId;
                _ = Task.Run(async () =>
                {
                    for (int retry = 0; retry < 3 && owner?.IsAlive == true; retry++)
                    {
                        await Task.Delay(100);
                        if (!owner.IsAlive || PostThreadMessage(id, 0x0012, 0, 0)) return;
                    }
                });
            }
            _threadId = 0;
            _worker = null;
        }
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
            var owner = Thread.CurrentThread;
            if (key is { } k) UiThread.After(TimeSpan.FromMilliseconds(120), () =>
            {
                if (owner == _worker) Pressed?.Invoke(k);
            });
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    delegate nint HookProc(int code, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public int x, y; public uint reserved; }

    [DllImport("user32.dll", EntryPoint = "PeekMessageW", ExactSpelling = true)] static extern bool PeekMessage(out MSG msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll", EntryPoint = "GetMessageW", ExactSpelling = true)] static extern int GetMessage(out MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW", ExactSpelling = true)] static extern bool PostThreadMessage(uint threadId, uint msg, nint wParam, nint lParam);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "SetWindowsHookExW", ExactSpelling = true)] static extern nint SetWindowsHookEx(int idHook, HookProc proc, nint hMod, uint threadId);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandle(string? name);
}
