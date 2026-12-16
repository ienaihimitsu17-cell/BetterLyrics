using System.Diagnostics;
using System.Runtime.InteropServices;
using Flow.Services;

namespace Flow.Surfaces;

internal abstract partial class WebSurface
{
    // Both ends of a dock share the same clock and cancellation. A new grab
    // invalidates even a frame that is already waiting in the UI queue.
    sealed class Motion { public volatile bool Stopped; }
    Motion? _motion;
    Native.RECT _goal;
    internal bool Gliding => _motion is { Stopped: false };
    protected Native.RECT Destination => Gliding ? _goal : WindowRect();

    void StopMotion()
    {
        if (_motion != null) _motion.Stopped = true;
        _motion = null;
    }

    internal static Native.RECT Frame(Native.RECT a, Native.RECT b, double t)
    {
        var u = 1 - Math.Clamp(t, 0, 1);
        int Mix(int x, int y) => (int)Math.Round(y + (x - y) * u * u * u);
        int x = Mix(a.Left, b.Left), y = Mix(a.Top, b.Top);
        return new() { Left = x, Top = y, Right = x + Mix(a.Width, b.Width), Bottom = y + Mix(a.Height, b.Height) };
    }

    protected void GlideTo(Native.RECT target, WebSurface? partner = null, Native.RECT other = default)
    {
        if (IsClosed || MovingWindow) return;
        if (Gliding && target.Equals(_goal) && (partner == null || partner._motion == _motion && partner._goal.Equals(other))) return;
        StopMotion();
        var start = WindowRect();
        var second = partner?.WindowRect() ?? default;
        if (partner != null && second.Equals(other)) partner = null;
        if (partner == null && start.Equals(target)) return;
        partner?.StopMotion();
        if (!Presented || partner is { Presented: false })
        {
            partner?.SetBounds(other);
            SetBounds(target);
            return;
        }

        var motion = _motion = new Motion();
        _goal = target;
        if (partner != null) { partner._motion = motion; partner._goal = other; }
        var distance = Math.Max(Math.Abs(target.Left - start.Left), Math.Abs(target.Top - start.Top)) / CssScale;
        var duration = Math.Min(220, 160 + distance * .4);
        var clock = Stopwatch.StartNew();
        var last = start;
        var previous = second;
        int pending = 0;
        void Tick()
        {
            try
            {
                if (motion.Stopped) return;
                var t = clock.Elapsed.TotalMilliseconds / duration;
                var r = Frame(start, target, t);
                var p = Frame(second, other, t);
                if (!r.Equals(last) || !p.Equals(previous))
                {
                    if (partner != null) MovePair(r, partner, p);
                    else ApplyBounds(r.Left, r.Top, r.Width, r.Height);
                    last = r;
                    previous = p;
                }
                if (t >= 1)
                {
                    motion.Stopped = true;
                    // Followers track the moving edge until the leader has settled.
                    // Recheck available space even if rounding skipped the last frame.
                    if (partner == null) OnBoundsChanged();
                }
            }
            finally { Volatile.Write(ref pending, 0); }
        }
        new Thread(() =>
        {
            while (!motion.Stopped)
            {
                if (!OperatingSystem.IsWindows() || DwmFlush() != 0) Thread.Sleep(8);
                if (!motion.Stopped && Interlocked.Exchange(ref pending, 1) == 0) UiThread.Run(Tick);
            }
        }) { IsBackground = true, Name = "Flow glide" }.Start();
    }

    // During a native drag Windows owns the leading HWND. When settling a pair
    // ourselves both windows can be committed together.
    void MovePair(Native.RECT a, WebSurface other, Native.RECT b)
    {
        nint Add(nint batch, nint window, Native.RECT r) => batch == 0 ? 0 :
            DeferWindowPos(batch, window, 0, r.Left, r.Top, r.Width, r.Height, 4 | Native.SWP_NOACTIVATE);
        _settingBounds = other._settingBounds = true;
        try
        {
            var batch = OperatingSystem.IsWindows() ? Add(Add(BeginDeferWindowPos(2), Hwnd, a), other.Hwnd, b) : 0;
            if (batch == 0 || !EndDeferWindowPos(batch))
            {
                Native.SetWindowPos(Hwnd, 0, a.Left, a.Top, a.Width, a.Height, 4 | Native.SWP_NOACTIVATE);
                Native.SetWindowPos(other.Hwnd, 0, b.Left, b.Top, b.Width, b.Height, 4 | Native.SWP_NOACTIVATE);
            }
        }
        finally { _settingBounds = other._settingBounds = false; }
        ResizeBrowser();
        other.ResizeBrowser();
    }

    [DllImport("dwmapi.dll")] static extern int DwmFlush();
    [DllImport("user32.dll")] static extern nint BeginDeferWindowPos(int count);
    [DllImport("user32.dll")] static extern nint DeferWindowPos(nint batch, nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] static extern bool EndDeferWindowPos(nint batch);
}
