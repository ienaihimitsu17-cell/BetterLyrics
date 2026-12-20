using System.Runtime.InteropServices;
using Flow.Services;

namespace Flow;

internal static partial class Program
{
    /// <summary>Sent to an already running Flow when Flow.exe is started again: "show the main menu".</summary>
    public const uint WM_SHOW_HOME = Native.WM_APP + 7;

    public const uint WM_EXIT_FLOW = Native.WM_APP + 8;

    [STAThread]
    static void Main(string[] args)
    {
        // A short-lived helper for the music's output device; never a second Flow.
        if (args.Length > 0 && args[0] == "--audio-route")
        {
            Environment.ExitCode = AudioRouteHelper.Run(args);
            Console.Out.Flush();
            return;
        }
        var single = new Mutex(true, @"Local\Flow.SingleInstance", out var first);
        var quit = args.Contains("--quit");
        // A downloaded update installs before Flow starts (only from the first Flow, never while another one
        // runs); the installer starts Flow again, also when the install fails.
        if (first && !quit && Updater.TryApplyPending(open: !args.Contains("--autostart")))
        {
            single.ReleaseMutex();
            single.Dispose();
            return;
        }
        using var _single = single;
        if (first && quit) return;
        if (!first)
        {
            var other = FindWindow("FlowHost", "Flow");
            if (other != 0)
            {
                GetWindowThreadProcessId(other, out var pid);
                if (quit)
                {
                    try
                    {
                        using var target = System.Diagnostics.Process.GetProcessById((int)pid);
                        if (string.Equals(target.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                            Native.PostMessage(other, WM_EXIT_FLOW, 0, 0);
                    }
                    catch (Exception) { } // already exited or inaccessible
                    return;
                }
                if (pid != 0) AllowSetForegroundWindow(pid);
                Native.PostMessage(other, WM_SHOW_HOME, 0, 0);
            }
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) => { Log.Write($"crash: {e.ExceptionObject}"); Log.Flush(); };
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write($"task: {e.Exception}"); e.SetObserved(); };

        var host = new MessageWindow();
        var ui = new UiThread(host);
        SynchronizationContext.SetSynchronizationContext(ui);

        var app = new FlowApp(host, autostart: args.Contains("--autostart"));
        UiThread.Run(app.Start);

        while (GetMessage(out var msg, 0, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
        Log.Write("bye");
        Log.Flush();
        // End now: nothing left (browser engine, timers, COM) may keep an invisible Flow running.
        Environment.Exit(0);
    }

    public static void Quit() => PostQuitMessage(0);

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public Native.POINT pt; public uint lPrivate; }

    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(uint pid);
    [DllImport("user32.dll", EntryPoint = "GetMessageW", ExactSpelling = true)] static extern int GetMessage(out MSG msg, nint hWnd, uint min, uint max);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW", ExactSpelling = true)] static extern nint DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int code);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint FindWindow(string cls, string? title);
}
