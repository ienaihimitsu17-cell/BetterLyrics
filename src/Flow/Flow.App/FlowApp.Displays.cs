using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// Refresh only after the shell has settled. Ordinary lookups, including window drags,
// use one immutable monitor list for the whole generation.
internal sealed partial class FlowApp
{
    bool _refreshPending, _forceRefresh;
    int _identityRetries;
    bool _identityPending;

    async void RetryMissingTargets()
    {
        if (!Screens.Incomplete) { _identityRetries = 0; return; }
        // A remote desktop may never publish target paths. Bound the retries.
        if (_identityPending || _identityRetries >= 4) return;
        _identityPending = true;
        await Task.Delay(TimeSpan.FromSeconds(1 << _identityRetries++));
        _identityPending = false;
        if (Screens.Incomplete) QueueDisplayRefresh(force: false);
    }

    void CheckDisplayScale() => QueueDisplayRefresh(force: false);

    void QueueDisplayRefresh(bool force)
    {
        _forceRefresh |= force;
        if (_refreshPending || _quitting) return;
        _refreshPending = true;
        UiThread.After(TimeSpan.FromMilliseconds(800), RefreshDisplays);
    }

    void RefreshDisplays()
    {
        _refreshPending = false;
        if (_quitting) return;
        var changed = Screens.Refresh(_forceRefresh);
        if (!Screens.Available) return; // ModeTick retries, including a cold start without a desktop
        _forceRefresh = false;
        if (_home is { IsShown: true }) _home.EnsurePlacement();
        RetryMissingTargets();
        if (!changed)
        {
            // Taskbar alignment/visibility can change without changing any work area.
            if (_applied == "B" || _strip is { IsShown: true }) Arrange();
            return;
        }

        BindMonitors();
        _covered = _fullscreen.Remap(_covered);
        if (_picking != null) MonitorPicked(null, false);
        if (_touring) { _tour?.Close(); _tour = null; TourEnded(); }
        foreach (var s in Live.Where(s => s.IsShown).ToArray())
        {
            if (s is ContextMenuSurface or ModeMenuSurface or FixSurface or ToastSurface or CaptionEditSurface or IslandSurface { Persistent: false })
                s.HideNow();
            else if (s is WidgetSurface or StripSurface or IslandSurface) s.CancelDisplayDrag();
            else if (s is HomeSurface or FirstRunSurface or SettingsSurface or LyricsWindowSurface or PanelSurface)
                s.KeepReachable(displayChanged: true);
        }
        if (LyricsWindowShown is { } lyrics) _panel?.Follow(lyrics);
        if (_settings is { IsShown: true }) PushSettings(_settings, false);
        if (_firstRun is { IsShown: true }) PushSettings(_firstRun, false);
        Arrange();
        LogDisplays();
    }

    // Upgrade old GDI names and absolute widget coordinates only while their monitor
    // is present. Never persist a temporary primary-screen fallback.
    static void BindMonitors()
    {
        if (!Screens.Available) return;
        string Resolve(string key) => Screens.ByDevice(key)?.Id ?? key;
        S.WorkMonitor = Resolve(S.WorkMonitor);
        S.GameMonitor = Resolve(S.GameMonitor);
        S.IslandMonitor = Resolve(S.IslandMonitor);
        foreach (var mode in S.ModeMonitors.Keys.ToArray()) S.ModeMonitors[mode] = Resolve(S.ModeMonitors[mode]);
        if (S.WidgetAnchor is { } anchor && Screens.ByDevice(anchor.Monitor) is { } target && target.Id != anchor.Monitor)
        {
            S.WidgetAnchor = anchor with { Monitor = target.Id };
            FlowSettings.Save();
        }
        if (S.WidgetAnchor == null && S.WidgetRight is int r && S.WidgetBottom is int b &&
            Screens.All().FirstOrDefault(x => r > x.Bounds.Left && r <= x.Bounds.Right && b > x.Bounds.Top && b <= x.Bounds.Bottom) is { } screen)
            S.SaveAnchor(screen, r, b);
    }

    static void LogDisplays()
    {
        static string Rect(Native.RECT r) => $"({r.Left},{r.Top}) {r.Width}x{r.Height}";
        try
        {
            var screens = Screens.All();
            var bars = Screens.Taskbars();
            foreach (var s in screens)
            {
                var taskbars = bars.Where(b => b.Screen.Device == s.Device).Select(b => Rect(b.Rect));
                Log.Trace($"display: {s.Device} primary={s.Primary} scale={s.Scale:P0} bounds={Rect(s.Bounds)} work={Rect(s.Work)} taskbars=[{string.Join(", ", taskbars)}]");
            }
        }
        catch (Exception ex) { Log.Trace($"display: unavailable ({ex.GetType().Name})"); }
    }
}
