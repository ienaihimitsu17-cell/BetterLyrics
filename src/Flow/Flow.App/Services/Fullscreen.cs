using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Flow.Services;

internal static partial class Screens
{
    // Only the 1 Hz mode tick advances these counts. A display change, menu
    // command or extra Arrange must not count as another second of evidence.
    internal sealed class FullscreenState(Func<long>? clock = null)
    {
        // The shell reports a system-wide Direct3D state, not the swap-chain
        // mode of an HWND. Never infer exclusivity from a borderless style.
        [DllImport("shell32.dll", ExactSpelling = true)]
        static extern int SHQueryUserNotificationState(out int state);

        public static int Notification() => OperatingSystem.IsWindows() && SHQueryUserNotificationState(out var state) == 0 ? state : 0;

        public bool Exclusive { get; private set; }
        long? _clearSince;

        void Inspect(nint front, long now)
        {
            var state = Notification();
            if (state == 3) { Exclusive = true; _clearSince = null; }
            else if (!Exclusive || state is not (2 or 5)) _clearSince = null;
            else if (now - (_clearSince ??= now) >= 4900) Exclusive = false;

            var style = (uint)Native.GetWindowLongPtr(front, -16);
            if (_game == front && _style == style && _reported == Exclusive) return;
            _style = style;
            _reported = Exclusive;
            Remember(front);
            Log.Write($"game window: {_lastGame} style=0x{style:X8} borderless={(style & 0x00C40000) == 0} shell={state} exclusive={(state == 0 ? "unknown" : Exclusive)}");
        }

        uint _style;
        bool _reported;
        Screen[] _pending = [];
        int _samples;
        long _since;
        nint _game;
        uint _pid;
        string _lastGame = "none";
        public string Reason { get; private set; } = "desktop";

        public Screen[] Remap(Screen[] current)
        {
            _samples = 0;
            return current.Select(s => ByDevice(s.Id)).OfType<Screen>().ToArray();
        }

        public Screen[] Sample(Screen[] current)
        {
            var front = GetForegroundWindow();
            if (front != _game) _clearSince = null;
            if (front != 0)
            {
                GetWindowThreadProcessId(front, out var pid);
                // Our windows are never evidence of entering or leaving a game.
                // A game that actually exited while Home was open can still expire.
                if (pid == Environment.ProcessId && (current.Length == 0 || StillCovers(current[0])))
                    return Hold(current);
            }

            var seen = Fullscreen();
            if (GetForegroundWindow() != front) return Hold(current);
            if (seen.Length == 0 && current.Length != 0 && front != 0 &&
                Native.MonitorFromWindow(front, 2) != current[0].Handle && StillCovers(current[0]))
                return Hold(current);

            var now = clock?.Invoke() ?? Environment.TickCount64;
            if (seen.Length > 0 && current.Length > 0 && seen[0] == current[0])
                Inspect(front, now);
            if (seen.SequenceEqual(current))
                return Hold(current);

            // A noisy secondary monitor cannot prevent the primary game from
            // being detected. Confirm secondary changes independently afterwards.
            if (_samples == 0 || _pending.FirstOrDefault() != seen.FirstOrDefault() ||
                (current.FirstOrDefault() == seen.FirstOrDefault() && !_pending.SequenceEqual(seen)))
            {
                _samples = 0;
                _since = now;
                _pending = seen;
            }
            // Three consecutive observations span two seconds, six span five.
            var leaving = seen.Length == 0 || (seen.FirstOrDefault() == current.FirstOrDefault() && seen.Length < current.Length);
            // A busy UI can drain several queued ticks together. Require elapsed
            // time too, with 100 ms tolerance for normal timer jitter.
            if (++_samples < (leaving ? 6 : 3) || now - _since < (leaving ? 4900 : 1900)) return current;
            _samples = 0;
            if (seen.Length > 0)
            {
                Inspect(front, now);
                Reason = $"fullscreen {_lastGame} displays={seen.Length}";
            }
            else
            {
                Reason = $"fullscreen ended {_lastGame} foreground={Describe(front)}";
                _game = 0;
                Exclusive = false;
                _clearSince = null;
            }
            return seen;
        }

        Screen[] Hold(Screen[] current)
        {
            _samples = 0;
            return current;
        }

        void Remember(nint hwnd)
        {
            _game = hwnd;
            GetWindowThreadProcessId(hwnd, out _pid);
            _lastGame = Describe(hwnd);
        }

        bool StillCovers(Screen screen)
        {
            if (_game == 0 || !IsWindowVisible(_game) || IsIconic(_game)) return false;
            GetWindowThreadProcessId(_game, out var pid);
            if (pid != _pid || !Native.GetWindowRect(_game, out var r)) return false;
            var b = screen.Bounds;
            if (r.Left > b.Left || r.Top > b.Top || r.Right < b.Right || r.Bottom < b.Bottom) return false;
            // IsWindowVisible is also true on another virtual desktop.
            return !OperatingSystem.IsWindows() || DwmGetWindowAttribute(_game, 14, out var cloaked, 4) != 0 || cloaked == 0;
        }

        static string Describe(nint hwnd)
        {
            if (hwnd == 0) return "none";
            GetWindowThreadProcessId(hwnd, out var pid);
            Native.GetWindowRect(hwnd, out var r);
            string name = "?";
            try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; }
            catch { } // The foreground process may have already exited.
            return $"{name} pid={pid} {r.Width}x{r.Height}";
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
    }
}
