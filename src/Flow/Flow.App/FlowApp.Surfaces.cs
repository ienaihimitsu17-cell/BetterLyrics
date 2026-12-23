using System.Text.Json;
using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// Window creation, recovery, idle release, opening and panel docking.
internal sealed partial class FlowApp
{
    ContextMenuSurface? _ctx;
    readonly HashSet<Type> _waiting = [];

    IEnumerable<WebSurface> Live => new WebSurface?[] { _widget, _strip, _toast, _stage, _caption, _panel, _home, _menu, _fix, _settings, _tour, _firstRun, _lyricsWindow, _island, _ctx, _capEdit }
        .Concat(_pickers).Concat(_islandCopies)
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
            lost is WidgetSurface or StripSurface or StageSurface or IslandSurface { Copy: false } or CaptionSurface or HomeSurface)
            _ = RetryStartAsync(lost.GetType(), () => ReplaceLost(lost));
        else ReplaceLost(lost);
    }

    // Re-evaluate mode and fullscreen placement after a loss. Popups and transient
    // notifications are recreated on demand so stale actions cannot reopen.
    void ReplaceLost(WebSurface lost)
    {
        if (_quitting) return;
        try
        {
            if (lost == _stage || lost == _widget || lost == _strip || lost == _island || lost == _caption)
            {
                if (lost == _stage) StopStageBeat();
                if (lost == _widget && lost.IntroPending) _introPending = true;
                if (lost == _island) _island = null;
                if (lost == _caption) _caption = null;
                Arrange();
            }
            else if (lost == _toast) _toast = null;
            else if (lost == _menu) _menu = null;
            else if (lost == _ctx) _ctx = null;
            else if (lost == _capEdit) { _capEdit = null; ArrangeCaption(); }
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
            else if (lost is IslandSurface copy && _islandCopies.Remove(copy))
            {
                if (!copy.Initialized) _islandCopyFailures++;
                Arrange();
            }
            else if (lost is PickerSurface picker && _pickers.Remove(picker) && _picking != null)
                MonitorPicked(null, false);

        }
        catch (Exception ex) { Log.Write($"could not restore {_applied}: {ex.Message}"); }
    }

    void ReleaseIdleScreens()
    {
        if (_quitting) return;
        var now = DateTime.UtcNow;
        var light = _budget.Constrained;
        bool Idle(WebSurface? s, double minutes) => s is { IsReady: true, IsShown: false, HiddenSince: { } h } &&
            (now - h).TotalMinutes >= minutes;
        void Release<T>(ref T? slot, double minutes) where T : WebSurface
        {
            if (!Idle(slot, minutes)) return;
            var old = slot!;
            slot = null;
            Log.Trace($"memory: closed the hidden {typeof(T).Name}");
            old.Close();
        }

        Release(ref _settings, light ? 1 : 5);
        Release(ref _fix, light ? 1 : 5);
        Release(ref _firstRun, 1);
        Release(ref _lyricsWindow, light ? 2 : 10);
        Release(ref _panel, light ? 2 : 10);
        Release(ref _caption, light ? 1 : 5);
        Release(ref _stage, light ? .25 : 1);
        Release(ref _home, 1);
        Release(ref _menu, light ? 1 : 5);
        Release(ref _toast, light ? 1 : 5);
        Release(ref _widget, light ? 2 : 10);
        Release(ref _strip, light ? 2 : 10);
        Release(ref _ctx, 1);
        Release(ref _capEdit, 1);
        if (!S.IslandOn) Release(ref _island, 1);
        ReleaseIslandCopies(s => Idle(s, 1));
        if (_picking == null)
        {
            for (var i = _pickers.Count - 1; i >= 0; i--)
                if (Idle(_pickers[i], .25)) { _pickers[i].Close(); _pickers.RemoveAt(i); }
        }
        foreach (var s in Live)
            if (Idle(s, .5)) s.SuspendHidden();
        Log.Trace($"memory: idle sweep, {WebSurface.ControllerCount} controllers, {Live.Count(s => s.IsShown)} shown, {Live.Count(s => s.Rendering)} rendering");
    }

    bool _prewarmScheduled;
    async Task PrewarmAsync()
    {
        bool CanWarm() => !_gameActive && !_quitting && !_budget.Constrained && Live.Any(s => s.Presented);
        if (!CanWarm()) return;
        if (S.IslandOn) await ReadyAsync(Island);
        if (CanWarm()) await ReadyAsync(ContextMenu);
    }

    public void ShowHome() => OpenHome(false);

    void OpenHome(bool intro)
    {
        if (_quitting) return;
        var home = Surface(ref _home, () => new HomeSurface(this), () => OpenHome(intro));
        home?.ClaimLaunch();
        if (intro) home?.Show(new { type = "intro" });
        else home?.BringToFront();
    }

    public async void ShowModeMenu(Native.RECT? anchor)
    {
        var generation = Screens.Generation;
        var menu = await ReadyAsync(() => _menu is { IsClosed: false } ? _menu : _menu = new ModeMenuSurface(this));
        if (Screens.All().Count != 0) menu?.Open(generation == Screens.Generation ? anchor : null);
    }

    public async void ShowLyricsFix(Native.RECT? anchor, JsonElement request = default)
    {
        var generation = Screens.Generation;
        var revision = _lyricsRevision;
        int? line = request.ValueKind == JsonValueKind.Object && request.TryGetProperty("revision", out var rev) &&
            rev.GetInt32() == revision && request.TryGetProperty("line", out var index) ? index.GetInt32() : null;
        var fix = await ReadyAsync(Fix);
        if (fix == null || Screens.All().Count == 0) return;
        fix.Selection = revision == _lyricsRevision ? line : null;
        if (fix.IsShown) _ = LoadCandidatesAsync(fix);
        fix.Open(generation == Screens.Generation ? anchor : null);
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
        var hidden = S.HiddenAll;
        if (await ReadyAsync(LyricsWindow) is not { } lyrics) return;
        if (!hidden && S.HiddenAll) { _restoreLyrics = true; return; }
        lyrics.BringToFront();
        // an open music panel joins it
        if (_panel is { IsShown: true, IsDocked: false } p && S.PanelDocked) p.DockTo(lyrics);
        lyrics.PanelShown(_panel is { IsShown: true });
    }

    public void WidgetLayoutChanged(WidgetSurface widget) => _panel?.Follow(widget);

    // An explicit source takes priority over both old floating coordinates and another monitor's lyrics.
    public async void TogglePanel(string? tab = null, bool fromLyrics = false, WebSurface? from = null)
    {
        try
        {
            if (await ReadyAsync(Panel) is not { } panel || from is { IsClosed: true }) return;
            var lyrics = from == null ? LyricsWindowShown : null;
            var rejoin = from != null ? !panel.AttachedTo(from)
                : lyrics != null && !panel.AttachedTo(lyrics) && !panel.WaitingForRoom;
            if (panel.IsShown && tab == null && !rejoin && !panel.Minimized) { panel.Hide(); return; }
            // Dragging away is a choice for this open panel. An explicit reopen
            // beside visible lyrics must also recover older saved detached layouts.
            if (lyrics != null && (fromLyrics || !panel.IsShown || rejoin) && !S.PanelDocked)
            {
                S.PanelDocked = true;
                FlowSettings.Save();
            }
            if (lyrics is { Minimized: true }) lyrics.BringToFront();
            if (panel.Minimized) panel.BringToFront();
            panel.Open(tab, lyrics, from);
            LyricsWindowShown?.PanelShown(panel.IsShown);
        }
        catch (Exception ex) { Log.Write($"panel failed: {ex.Message}"); }
    }

    /// <summary>A's desktop controls: open the panel on that monitor, or close it if it is already there.</summary>
    public async void TogglePanelOn(Screen screen)
    {
        try
        {
            if (await ReadyAsync(Panel) is not { } panel) return;
            if (panel.IsShown && !panel.Minimized && Screens.Of(panel.Hwnd).Id == screen.Id) { panel.Hide(); return; }
            if (panel.Minimized) panel.BringToFront();
            panel.OpenOn(screen, "now");
            LyricsWindowShown?.PanelShown(panel.IsShown);
        }
        catch (Exception ex) { Log.Write($"panel failed: {ex.Message}"); }
    }

    public LyricsWindowSurface? LyricsWindowShown => _lyricsWindow is { IsShown: true, IsClosed: false } lw ? lw : null;

    public void LyricsWindowMoved(LyricsWindowSurface lw) => _panel?.Follow(lw);

    public void LyricsWindowHidden(LyricsWindowSurface lw) => _panel?.LyricsClosed(lw);

    public void PanelHidden() => _lyricsWindow?.PanelShown(false);
}
