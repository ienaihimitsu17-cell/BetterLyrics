using System.Text.Json;
using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// Window creation, recovery, idle release, opening and panel docking.
internal sealed partial class FlowApp
{
    ContextMenuSurface? _ctx;
    readonly HashSet<Type> _waiting = [];

    IEnumerable<WebSurface> Live => new WebSurface?[] { _widget, _strip, _toast, _stage, _caption, _panel, _home, _menu, _fix, _settings, _tour, _firstRun, _lyricsWindow, _island, _ctx }
        .Concat(_pickers)
        .Where(s => s is { IsClosed: false }).Cast<WebSurface>();

    // Prewarm and user commands use the same factories. Keep the instance we
    // awaited: a loss or shutdown can retire it while the controller is starting.
    SettingsSurface Settings() => _settings is { IsClosed: false } ? _settings : _settings = new SettingsSurface(this);
    FixSurface Fix() => _fix is { IsClosed: false } ? _fix : _fix = new FixSurface(this);
    LyricsWindowSurface LyricsWindow() => _lyricsWindow is { IsClosed: false } ? _lyricsWindow : _lyricsWindow = new LyricsWindowSurface(this);
    PanelSurface Panel() => _panel is { IsClosed: false } ? _panel : _panel = new PanelSurface(this);
    IslandSurface Island() => _island is { IsClosed: false } ? _island : _island = new IslandSurface(this);
    ContextMenuSurface ContextMenu() => _ctx is { IsClosed: false } ? _ctx : _ctx = new ContextMenuSurface(this);

    async Task<T?> ReadyAsync<T>(Func<T> get) where T : WebSurface
    {
        // A transient flash or prewarm must not replace a persistent island awaiting retry.
        if (_quitting || _waiting.Contains(typeof(T))) return null;
        try
        {
            var screen = get();
            await screen.InitAsync();
            return !_quitting && screen.IsReady ? screen : null;
        }
        catch (Exception ex) { Log.Write($"{typeof(T).Name} failed: {ex.Message}"); return null; }
    }

    // Mode screens call Show before awaiting the controller. Keep HWND failures
    // local too, so one broken window can't interrupt the rest of Arrange.
    T? Surface<T>(ref T? slot, Func<T> create, Action? retry = null) where T : WebSurface
    {
        if (slot is { IsClosed: false }) return slot;
        if (_quitting || _waiting.Contains(typeof(T))) return null;
        try { return slot = create(); }
        catch (Exception ex)
        {
            Log.Write($"{typeof(T).Name} window failed: {ex.Message}");
            if (retry != null) _ = RetryStartAsync(typeof(T), retry);
            return null;
        }
    }

    async Task RetryStartAsync(Type type, Action retry)
    {
        // A shared renderer failure can schedule several Arranges. Don't let
        // one window's retry bypass another's backoff.
        var failures = _startFailures.GetValueOrDefault(type);
        if (failures >= 3 || !_waiting.Add(type)) return;
        _startFailures[type] = failures + 1;
        await Task.Delay(TimeSpan.FromSeconds(1 << failures));
        _waiting.Remove(type);
        if (_quitting) return;
        try { retry(); }
        catch (Exception ex) { Log.Write($"{type.Name} retry failed: {ex.Message}"); }
    }

    void OnSurfaceLost(WebSurface lost)
    {
        if (_quitting) return;
        if (!lost.Initialized && lost.WasShown &&
            lost is WidgetSurface or StripSurface or StageSurface or IslandSurface or CaptionSurface or HomeSurface)
            _ = RetryStartAsync(lost.GetType(), () => _ = ReplaceLostAsync(lost));
        else _ = ReplaceLostAsync(lost);
    }

    // Re-evaluate mode and fullscreen placement after a loss. Popups and transient
    // notifications are recreated on demand so stale actions cannot reopen.
    async Task ReplaceLostAsync(WebSurface lost)
    {
        if (_quitting) return;
        try
        {
            if (lost == _stage || lost == _widget || lost == _strip || lost == _island || lost == _caption)
            {
                if (lost == _stage) { _beat?.Dispose(); _beat = null; }
                if (lost == _widget && lost.IntroPending) _introPending = true;
                if (lost == _island) _island = null;
                if (lost == _caption) _caption = null;
                Arrange();
            }
            else if (lost == _toast) _toast = null;
            else if (lost == _menu) _menu = null;
            else if (lost == _ctx) _ctx = null;
            else if (lost == _fix) _fix = null;
            else if (lost == _tour) { _tour = null; TourEnded(); }
            else if (lost == _firstRun) { _firstRun = null; if (lost.WasShown) OpenFirstRun(); }
            else if (lost == _home)
            {
                _home = null;
                if (lost.WasShown) OpenHome(lost.IntroPending);
            }
            else if (lost == _settings)
            {
                var page = _settings.Page;
                _settings = null;
                if (lost.WasShown) OpenSettings(page);
            }
            else if (lost == _lyricsWindow)
            {
                _lyricsWindow = null;
                if (lost.WasShown && !S.HiddenAll) OpenLyricsWindow();
            }
            else if (lost == _panel)
            {
                var tab = _panel.Tab;
                _panel = null;
                if (lost.WasShown) TogglePanel(tab);
            }
            else if (lost is PickerSurface picker && _pickers.Remove(picker) && _picking != null)
                MonitorPicked(null, false);
            if (Live.Any(s => s.IsShown)) Meter.Attach(await WebSurface.Environment);
        }
        catch (Exception ex) { Log.Write($"could not restore {_applied}: {ex.Message}"); }
    }

    // Every screen is its own little browser page (10–60 MB each). The ones used now and then are made ready a
    // few seconds after start (so they open at once), and after sitting hidden for a while they are closed to give
    // the memory back; the next time they are opened they are simply made again (a fraction of a second).
    void ReleaseIdleScreens()
    {
        if (_quitting) return;
        var now = DateTime.UtcNow;
        bool Idle(WebSurface? s, double minutes) => s is { IsClosed: false, IsShown: false, HiddenSince: { } h } && (now - h).TotalMinutes >= minutes;
        void Release(WebSurface s, string name) { Log.Write($"memory: closed the hidden {name}"); s.Close(); }

        if (Idle(_settings, 10)) { Release(_settings!, "settings"); _settings = null; }
        if (Idle(_fix, 10)) { Release(_fix!, "lyrics fix"); _fix = null; }
        if (Idle(_firstRun, 2)) { Release(_firstRun!, "first-run"); _firstRun = null; }
        if (Idle(_lyricsWindow, 20)) { Release(_lyricsWindow!, "lyrics window"); _lyricsWindow = null; }
        if (Idle(_panel, 20)) { Release(_panel!, "music panel"); _panel = null; }
        if (Idle(_caption, 15)) { Release(_caption!, "game subtitles"); _caption = null; }
        if (_island is { Persistent: false } && Idle(_island, 30) && !S.MediaFlyout && !S.UpNext) { Release(_island, "island"); _island = null; }
        if (_picking == null)
        {
            for (var i = _pickers.Count - 1; i >= 0; i--)
                if (Idle(_pickers[i], 3)) { Release(_pickers[i], "monitor picker"); _pickers.RemoveAt(i); }
        }
        Log.Trace($"memory: idle sweep, {WebSurface.ControllerCount} controllers, {Live.Count(s => s.IsShown)} shown");
    }

    async Task PrewarmAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(4));
        await ReadyAsync(Settings);
        await ReadyAsync(Fix);
        await ReadyAsync(LyricsWindow);
        await ReadyAsync(Panel);
        if (S.MediaFlyout || S.UpNext) await ReadyAsync(Island);
        await ReadyAsync(ContextMenu);
    }

    public void ShowHome() => OpenHome(false);

    void OpenHome(bool intro)
    {
        if (_quitting) return;
        var home = Surface(ref _home, () => new HomeSurface(this), () => OpenHome(intro));
        if (intro) home?.Show(new { type = "intro" });
        else home?.BringToFront();
    }

    public async void ShowModeMenu(Native.RECT? anchor)
    {
        var generation = Screens.Generation;
        var menu = await ReadyAsync(() => _menu is { IsClosed: false } ? _menu : _menu = new ModeMenuSurface(this));
        if (generation == Screens.Generation) menu?.Open(anchor);
    }

    public async void ShowLyricsFix(Native.RECT? anchor, JsonElement request = default)
    {
        var generation = Screens.Generation;
        var revision = _lyricsRevision;
        int? line = request.ValueKind == JsonValueKind.Object && request.TryGetProperty("revision", out var rev) &&
            rev.GetInt32() == revision && request.TryGetProperty("line", out var index) ? index.GetInt32() : null;
        var fix = await ReadyAsync(Fix);
        if (fix == null || generation != Screens.Generation) return;
        fix.Selection = revision == _lyricsRevision ? line : null;
        if (fix.IsShown) _ = LoadCandidatesAsync(fix);
        fix.Open(anchor);
    }

    public async void OpenSettings(string page)
    {
        if (await ReadyAsync(Settings) is not { } settings) return;
        settings.Go(page);
        if (settings.IsShown) { settings.BringToFront(); return; }
        settings.Center();
        settings.Show();
    }

    async void OpenLyricsWindow()
    {
        if (await ReadyAsync(LyricsWindow) is not { } lyrics) return;
        lyrics.BringToFront();
        // an open music panel joins it
        if (_panel is { IsShown: true, IsDocked: false } p && S.PanelDocked) p.DockTo(lyrics);
        lyrics.PanelShown(_panel is { IsShown: true });
    }

    /// <summary>Opens the music panel (against the lyrics window when that is open); with no tab, a second press closes it.</summary>
    public async void TogglePanel(string? tab = null, bool fromLyrics = false)
    {
        try
        {
            if (await ReadyAsync(Panel) is not { } panel) return;
            if (panel.IsShown && tab == null && !(fromLyrics && !panel.IsDocked)) { panel.Hide(); return; }
            if (fromLyrics && !S.PanelDocked) { S.PanelDocked = true; FlowSettings.Save(); } // its button puts it back against it
            panel.Open(tab, LyricsWindowShown);
            LyricsWindowShown?.PanelShown(panel.IsShown);
        }
        catch (Exception ex) { Log.Write($"panel failed: {ex.Message}"); }
    }

    public LyricsWindowSurface? LyricsWindowShown => _lyricsWindow is { IsShown: true, IsClosed: false } lw ? lw : null;

    public void LyricsWindowMoved(LyricsWindowSurface lw) => _panel?.Follow(lw);

    public void LyricsWindowHidden(LyricsWindowSurface lw) => _panel?.LyricsClosed(lw);

    public void PanelHidden() => _lyricsWindow?.PanelShown(false);
}
