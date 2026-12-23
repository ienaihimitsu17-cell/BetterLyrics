using System.Runtime.InteropServices;

namespace Flow.Services;

/// <summary>
/// Lets the wallpaper lyrics (A 감상형) be used with the mouse. That page lives in the wallpaper layer behind the
/// desktop icons, so Windows never sends it mouse input. While it is on screen, a low-level mouse hook watches
/// the pointer, and only when the desktop itself is under the cursor (no app window in the way):
/// <list type="bullet">
/// <item>moves inside the page's control area are passed on (to show the buttons), never held back;</item>
/// <item>a press on one of the visible controls, and its release, are taken (the desktop doesn't see them)
/// and passed on, with the moves in between, so a bar can be dragged;</item>
/// <item>the wheel over the control area changes the volume.</item>
/// </list>
/// Everything else goes on untouched. The hook runs on its own thread with its own message loop and does
/// almost nothing per event, so the pointer never lags (Windows drops slow low-level hooks).
/// </summary>
internal static class DesktopPointer
{
    public enum Kind { Move, Leave, Down, Drag, Up, Wheel, Cancel }

    /// <summary>Raised on the UI thread: kind, x and y in the page's CSS px, wheel delta (120 = one notch).</summary>
    public static event Action<Kind, double, double, int>? Pointer;

    /// <summary>Where the page is and which parts of it respond (screen px).</summary>
    sealed record Target(nint Hwnd, nint Root, Native.RECT Bounds, double Scale, Native.RECT[] Zones, Native.RECT[] Hot, Native.RECT[] Icons);

    static volatile Target? _target;
    static readonly object Gate = new();
    static Thread? _worker;
    static uint _threadId;

    /// <summary>State of one hook thread (a quick Clear and SetTarget can briefly overlap two of them).</summary>
    sealed class State { public bool Pressed, Inside; public long LastMove, PressedAt; public Target? PressTarget; }

    /// <summary>Tells the hook where the page is. <paramref name="zones"/>: where moving the pointer shows the
    /// controls; <paramref name="hot"/>: the controls a press goes to (empty while they are hidden). CSS px.
    /// <paramref name="icons"/>: desktop icons (screen px); a press on an icon always stays the icon's.</summary>
    public static void SetTarget(nint hwnd, Native.RECT bounds, double scale, IEnumerable<double[]> zones, IEnumerable<double[]> hot, Native.RECT[]? icons = null)
    {
        Native.RECT ToScreen(double[] r) => new()
        {
            Left = bounds.Left + (int)Math.Floor(r[0] * scale),
            Top = bounds.Top + (int)Math.Floor(r[1] * scale),
            Right = bounds.Left + (int)Math.Ceiling((r[0] + r[2]) * scale),
            Bottom = bounds.Top + (int)Math.Ceiling((r[1] + r[3]) * scale),
        };
        var z = zones.Where(r => r.Length == 4 && r[2] > 0 && r[3] > 0).Select(ToScreen).ToArray();
        var h = hot.Where(r => r.Length == 4 && r[2] > 0 && r[3] > 0).Select(ToScreen).ToArray();
        // what the hook watches, when it changes (for the log; no pointer positions are logged)
        var summary = z.Length == 0 ? "off" : $"zone ({z[0].Left},{z[0].Top})-({z[0].Right},{z[0].Bottom}) buttons={h.Length} icons={(icons ?? []).Length} scale={scale:0.##}";
        if (summary != _lastSummary) { _lastSummary = summary; Log.Write($"desktop pointer: {summary}"); }
        _target = z.Length == 0 ? null : new Target(hwnd, GetAncestor(hwnd, 2 /* GA_ROOT */), bounds, scale, z, h, icons ?? []);
        if (_target != null) Start();
    }

    /// <summary>The page is gone or must not be used now (hidden, covered by a game): nothing is watched.</summary>
    public static void Clear()
    {
        if (_target != null) { _lastSummary = "off"; Log.Write("desktop pointer: off"); }
        _target = null;
        Stop();
    }

    static string? _lastSummary;
    static long _lastMissLog;

    static void Start()
    {
        lock (Gate)
        {
            if (_worker != null) return;
            _worker = new Thread(Listen) { IsBackground = true, Name = "Flow desktop pointer" };
            _worker.Start();
        }
    }

    static void Stop()
    {
        lock (Gate)
        {
            if (_threadId != 0) PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, 0, 0);
            _threadId = 0;
            _worker = null;
        }
    }

    static void Listen()
    {
        var owner = Thread.CurrentThread;
        PeekMessage(out _, 0, 0, 0, 0); // the queue exists before Stop can post WM_QUIT
        lock (Gate)
        {
            if (_worker != owner) return;
            _threadId = GetCurrentThreadId();
        }
        var state = new State();
        HookProc proc = (code, wParam, lParam) => Callback(state, code, wParam, lParam);
        var hook = SetWindowsHookEx(14 /* WH_MOUSE_LL */, proc, GetModuleHandle(null), 0);
        if (hook == 0) Log.Write($"desktop pointer: hook failed ({Marshal.GetLastWin32Error()})");
        else
        {
            Log.Write("desktop pointer: hook on");
            while (GetMessage(out _, 0, 0, 0) > 0) { }
            UnhookWindowsHookEx(hook);
            GC.KeepAlive(proc);
        }
        lock (Gate) if (_worker == owner) { _worker = null; _threadId = 0; }
    }

    static unsafe nint Callback(State st, int code, nint wParam, nint lParam)
    {
        if (code < 0) return CallNextHookEx(0, code, wParam, lParam);
        var t = _target;
        var info = *(MSLLHOOKSTRUCT*)lParam; // no allocation: this runs for every mouse event on the PC
        var pt = info.pt;
        var msg = (uint)wParam;

        // A press we took: follow it to its release (moves still move the pointer as usual). If the page went
        // away meanwhile, the release is still ours (its press was), but it only cancels.
        if (st.Pressed)
        {
            // The release never came (Win+L, a UAC prompt, Ctrl+Alt+Del took it): the next press ends ours, so a
            // release meant for another app is never eaten. (The button state can't be asked: a press this hook
            // swallowed never reaches Windows' key state.)
            if (msg == 0x0201 || Environment.TickCount64 - st.PressedAt > 120_000) // nobody drags a bar for 2 minutes
            {
                st.Pressed = false;
                Raise(Kind.Cancel, pt, st.PressTarget, 0);
                // the new press is handled below like any other
            }
        }
        if (st.Pressed)
        {
            if (t == null || t.Hwnd != st.PressTarget?.Hwnd)
            {
                if (msg == 0x0202) { st.Pressed = false; Raise(Kind.Cancel, pt, st.PressTarget, 0); return 1; }
                return CallNextHookEx(0, code, wParam, lParam);
            }
            if (msg == 0x0200) { Throttled(st, Kind.Drag, pt, t, 8); return CallNextHookEx(0, code, wParam, lParam); }
            if (msg == 0x0202) { st.Pressed = false; Raise(Kind.Up, pt, t, 0); return 1; }
            return CallNextHookEx(0, code, wParam, lParam);
        }
        if (t == null) { st.Inside = false; return CallNextHookEx(0, code, wParam, lParam); }

        switch (msg)
        {
            case 0x0200: // WM_MOUSEMOVE
            {
                var inZone = Contains(t.Zones, pt);
                if (!inZone && !st.Inside) break;
                var now = Environment.TickCount64;
                if (inZone && st.Inside && now - st.LastMove < 16) break;
                st.LastMove = now;
                if (inZone && !st.Inside && !DesktopUnder(pt, t)) LogMiss(pt);
                if (inZone && DesktopUnder(pt, t)) { if (!st.Inside) UiThread.Run(() => Log.Write("desktop pointer: pointer over the controls area")); st.Inside = true; Raise(Kind.Move, pt, t, 0); }
                else if (st.Inside) { st.Inside = false; Raise(Kind.Leave, pt, t, 0); }
                break;
            }
            case 0x0201: // WM_LBUTTONDOWN
                // an icon under the pointer keeps its click (select, open, drag), even over a button
                if (Contains(t.Hot, pt) && !Contains(t.Icons, pt) && DesktopUnder(pt, t))
                {
                    st.Pressed = true;
                    st.PressedAt = Environment.TickCount64;
                    st.PressTarget = t;
                    st.Inside = true;
                    Raise(Kind.Down, pt, t, 0);
                    return 1; // the desktop must not start a selection or open an icon
                }
                break;
            case 0x020A: // WM_MOUSEWHEEL
                if (t.Hot.Length > 0 && Contains(t.Zones, pt) && DesktopUnder(pt, t))
                {
                    Raise(Kind.Wheel, pt, t, (short)((info.mouseData >> 16) & 0xFFFF));
                    return 1;
                }
                break;
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    /// <summary>The pointer is in the controls area but something else is under it: say what (at most every 10 s;
    /// the app's name is looked up on the UI thread, never in the hook).</summary>
    static unsafe void LogMiss(Native.POINT pt)
    {
        var now = Environment.TickCount64;
        if (now - _lastMissLog < 10_000) return;
        _lastMissLog = now;
        var hwnd = WindowFromPoint(pt);
        var root = GetAncestor(hwnd, 2);
        var b = stackalloc char[64];
        var nb = GetClassName(root, b, 64);
        var rootCls = new string(b, 0, Math.Max(0, nb));
        var ex = GetWindowLongPtr(root, -20);
        GetWindowThreadProcessId(root, out var pid);
        UiThread.Run(() =>
        {
            string app;
            try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); app = p.ProcessName; }
            catch (Exception) { app = "?"; }
            Log.Write($"desktop pointer: not the desktop under the pointer ({rootCls} of {app}, exstyle 0x{ex:X})");
        });
    }

    static void Throttled(State st, Kind kind, Native.POINT pt, Target t, int ms)
    {
        var now = Environment.TickCount64;
        if (now - st.LastMove < ms) return;
        st.LastMove = now;
        Raise(kind, pt, t, 0);
    }

    static void Raise(Kind kind, Native.POINT pt, Target? t, int delta)
    {
        double x = 0, y = 0;
        if (t != null) { x = (pt.X - t.Bounds.Left) / t.Scale; y = (pt.Y - t.Bounds.Top) / t.Scale; }
        // never work inside the hook: just hand it to the UI thread
        UiThread.Run(() => Pointer?.Invoke(kind, x, y, delta));
    }

    // ---- desktop icons (read through accessibility, the way screen readers do: nothing is written into Explorer) ----

    /// <summary>Screen rectangles of the desktop icons (empty if they can't be read). Not for the hook thread:
    /// it asks Explorer, which takes a few milliseconds.</summary>
    public static unsafe Native.RECT[] IconRects()
    {
        var list = DesktopListView();
        if (list == 0 || !IsWindowVisible(list)) return [];
        var hr = CoInitializeEx(0, 0 /* COINIT_MULTITHREADED */);
        var uninit = hr >= 0;
        nint acc = 0;
        try
        {
            var iid = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71"); // IAccessible
            if (AccessibleObjectFromWindow(list, unchecked((uint)-4) /* OBJID_CLIENT */, ref iid, out acc) < 0 || acc == 0) return [];
            var vt = *(nint**)acc;
            int count = 0;
            if (((delegate* unmanaged[Stdcall]<nint, int*, int>)vt[8])(acc, &count) < 0) return []; // get_accChildCount
            var rects = new List<Native.RECT>();
            for (var i = 1; i <= Math.Min(count, 400); i++)
            {
                int l, top, w, h;
                var child = new VARIANT { vt = 3 /* VT_I4 */, lVal = i };
                if (((delegate* unmanaged[Stdcall]<nint, int*, int*, int*, int*, VARIANT, int>)vt[22])(acc, &l, &top, &w, &h, child) < 0) continue; // accLocation
                if (w > 0 && h > 0) rects.Add(new Native.RECT { Left = l, Top = top, Right = l + w, Bottom = top + h });
            }
            return rects.ToArray();
        }
        catch (Exception) { return []; }
        finally
        {
            if (acc != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)acc)[2])(acc);
            if (uninit) CoUninitialize();
        }
    }

    /// <summary>The desktop's icon list: Progman › SHELLDLL_DefView › SysListView32, or under a WorkerW once a
    /// wallpaper app (or Flow) has split the desktop.</summary>
    static nint DesktopListView()
    {
        var view = FindWindowEx(FindWindow("Progman", null), 0, "SHELLDLL_DefView", null);
        for (nint w = 0; view == 0 && (w = FindWindowEx(0, w, "WorkerW", null)) != 0;)
            view = FindWindowEx(w, 0, "SHELLDLL_DefView", null);
        return view == 0 ? 0 : FindWindowEx(view, 0, "SysListView32", null);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct VARIANT { public ushort vt, r1, r2, r3; public int lVal; public int pad; public nint extra; }

    [DllImport("oleacc.dll")] static extern int AccessibleObjectFromWindow(nint hwnd, uint objectId, ref Guid iid, out nint obj);
    [DllImport("ole32.dll")] static extern int CoInitializeEx(nint reserved, uint coInit);
    [DllImport("ole32.dll")] static extern void CoUninitialize();
    [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode, ExactSpelling = true)] static extern nint FindWindow(string? cls, string? name);
    [DllImport("user32.dll", EntryPoint = "FindWindowExW", CharSet = CharSet.Unicode, ExactSpelling = true)] static extern nint FindWindowEx(nint parent, nint after, string? cls, string? name);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);

    static bool Contains(Native.RECT[] rects, Native.POINT pt)
    {
        foreach (var r in rects)
            if (pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom) return true;
        return false;
    }

    /// <summary>The desktop (icons and wallpaper) is what the pointer is over, not an app window. Windows that
    /// let clicks pass through (overlays of games, Discord and the like often cover a whole screen invisibly)
    /// or that can't be seen don't count: the window below them decides.</summary>
    static bool DesktopUnder(Native.POINT pt, Target t)
    {
        var hwnd = WindowFromPoint(pt);
        if (hwnd == 0) return false;
        var root = GetAncestor(hwnd, 2 /* GA_ROOT */);
        if (IsDesktop(root, t)) return true;
        if (!PassesClicks(root)) return false;
        // Look under it, top to bottom, for the first window that would really take the click.
        for (var w = GetWindow(root, 2 /* GW_HWNDNEXT */); w != 0; w = GetWindow(w, 2))
        {
            if (IsDesktop(w, t)) return true;
            if (!IsWindowVisible(w) || IsIconic(w) || PassesClicks(w)) continue;
            if (GetWindowRect(w, out var r) && pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom) return false;
        }
        return false;
    }

    static unsafe bool IsDesktop(nint w, Target t)
    {
        if (w == t.Root || w == t.Hwnd) return true;
        var name = stackalloc char[16];
        var n = GetClassName(w, name, 16);
        return new ReadOnlySpan<char>(name, Math.Max(0, n)) is "Progman" or "WorkerW";
    }

    /// <summary>Clicks go through it: click-through (WS_EX_TRANSPARENT), hidden by the system (cloaked), or a
    /// layered window drawn fully transparent.</summary>
    static unsafe bool PassesClicks(nint w)
    {
        var ex = GetWindowLongPtr(w, -20 /* GWL_EXSTYLE */);
        if ((ex & 0x20 /* WS_EX_TRANSPARENT */) != 0) return true;
        int cloaked = 0;
        if (DwmGetWindowAttribute(w, 14 /* DWMWA_CLOAKED */, &cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
        if ((ex & 0x80000 /* WS_EX_LAYERED */) != 0 && GetLayeredWindowAttributes(w, out _, out var alpha, out var flags) && (flags & 2 /* LWA_ALPHA */) != 0 && alpha == 0) return true;
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSLLHOOKSTRUCT { public Native.POINT pt; public uint mouseData, flags, time; public nint dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public int x, y; public uint reserved; }

    delegate nint HookProc(int code, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "SetWindowsHookExW", ExactSpelling = true)] static extern nint SetWindowsHookEx(int idHook, HookProc proc, nint hMod, uint threadId);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)] static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", EntryPoint = "PeekMessageW", ExactSpelling = true)] static extern bool PeekMessage(out MSG msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll", EntryPoint = "GetMessageW", ExactSpelling = true)] static extern int GetMessage(out MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW", ExactSpelling = true)] static extern bool PostThreadMessage(uint threadId, uint msg, nint wParam, nint lParam);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Native.POINT pt);
    [DllImport("user32.dll")] static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out Native.RECT rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll")] static extern bool GetLayeredWindowAttributes(nint hwnd, out uint key, out byte alpha, out uint flags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("dwmapi.dll")] static extern unsafe int DwmGetWindowAttribute(nint hwnd, int attr, void* value, int size);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", ExactSpelling = true)] static extern unsafe int GetClassName(nint hwnd, char* name, int max);
}
