using System.Text.Json;
using Flow.Services;

namespace Flow.Surfaces;

// ====================================================================== 작업표시줄 가사
/// <summary>
/// Lyrics in the taskbar (mockup "작업표시줄 가사 크기 조절"). One line inside the taskbar; drag the left/right edge to
/// show less or more, drag the top edge up for three lines and a progress bar above the taskbar. It slides along the
/// taskbar only. Kept above the taskbar, which likes to come back on top when clicked.
/// </summary>
internal sealed class StripSurface : WebSurface
{
    readonly FlowApp _app;
    IDisposable? _keepOnTop, _edgeDrag;
    (nint Hwnd, Native.RECT Rect, Screen Screen)? _bar;

    public StripSurface(FlowApp app) : base("strip.html", new SurfaceOptions { Topmost = true }) => _app = app;

    static FlowSettings S => FlowSettings.Current;

    protected override void OnPageReady()
    {
        PushLook();
        _app.Replay(this);
    }

    public void PushLook() => Post(new { type = "look", width = S.StripWidth, level = S.StripLevel, style = S.WidgetStyle });

    /// <summary>The taskbar on the game monitor (mockup: 작업표시줄 가사 · 오른쪽), else the main one.</summary>
    (nint Hwnd, Native.RECT Rect, Screen Screen)? Taskbar()
    {
        var bars = Screens.Taskbars();
        if (bars.Count == 0) return null;
        // B's monitor when one was picked, otherwise the work monitor's taskbar
        var want = Screens.ByDevice(S.ModeMonitors.GetValueOrDefault("B") ?? "") ?? Screens.Roles().Work;
        return bars.FirstOrDefault(b => b.Screen.Device == want.Device) is { Hwnd: not 0 } g ? g : bars[0];
    }

    public bool CanShow => Taskbar() != null;

    public void Place()
    {
        _bar = Taskbar();
        if (_bar is not { } bar) return;
        var sc = bar.Screen.Scale;
        var r = bar.Rect;
        var horizontal = r.Width >= r.Height;
        if (!horizontal) return; // side taskbars: not supported, stay hidden
        var w = (int)Math.Round((S.StripWidth + 16) * sc); // 8 css px of grab room each side
        var defaultLeft = Screens.TaskbarCentered() ? (int)Math.Round(12 * sc) : (int)(r.Width * .3);
        var left = Math.Clamp(S.StripLeft ?? defaultLeft, 0, Math.Max(0, r.Width - w));
        if (S.StripLevel == 0)
        {
            var h = r.Height;
            SetBounds(r.Left + left, r.Top, w, h);
        }
        else
        {
            var h = (int)Math.Round(178 * sc);
            SetBounds(r.Left + left, r.Bottom - h - (int)Math.Round(4 * sc), w, h);
        }
        Post(new { type = "geometry", taskbarHeight = r.Height / sc, level = S.StripLevel });
    }

    public new void Show(object? first = null)
    {
        Place();
        base.Show(first);
        _keepOnTop ??= UiThread.Every(TimeSpan.FromMilliseconds(500), () =>
        {
            if (IsShown) Native.SetWindowPos(Hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        });
    }

    protected override bool OnMoving(ref Native.RECT rect)
    {
        if (_bar is not { } bar) return false;
        var h = rect.Height; var w = rect.Width;
        var top = S.StripLevel == 0 ? bar.Rect.Top : bar.Rect.Bottom - h - (int)Math.Round(4 * bar.Screen.Scale);
        var left = Math.Clamp(rect.Left, bar.Rect.Left, bar.Rect.Right - w);
        rect = new Native.RECT { Left = left, Top = top, Right = left + w, Bottom = top + h };
        return true;
    }

    protected override void OnMoved()
    {
        if (_bar is not { } bar) return;
        S.StripLeft = WindowRect().Left - bar.Rect.Left;
        FlowSettings.Save();
    }

    protected override void OnDpiChanged() => Place();

    protected override void OnCaptionRightClick() => _app.ShowWidgetMenu();

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (_app.HandlePlayback(type, msg)) return;
        switch (type)
        {
            case "resizeStart": // left/right edge pressed: follow the mouse until the button is released
                StartEdgeDrag(msg.TryGetProperty("edge", out var e) && e.GetString() == "left");
                break;
            case "level": // top edge: 1 = three lines above the taskbar, 0 = back into the taskbar
                S.StripLevel = Math.Clamp(msg.GetProperty("value").GetInt32(), 0, 1);
                FlowSettings.Save();
                Place();
                PushLook();
                break;
            case "menu": _app.ShowWidgetMenu(); break;
            case "fix": _app.ShowLyricsFix(null); break;
            case "rects": TourRect = msg.TryGetProperty("strip", out var s) ? s.Clone() : null; break;
        }
    }

    public JsonElement? TourRect { get; private set; }

    /// <summary>
    /// Width drag on the left or right edge. Done here, not in the page, because the window itself moves while the
    /// left edge is dragged (page coordinates would shift under the mouse).
    /// </summary>
    void StartEdgeDrag(bool left)
    {
        if (_bar is not { } bar) return;
        _edgeDrag?.Dispose();
        Native.GetCursorPos(out var start);
        var sc = bar.Screen.Scale;
        var startWidth = S.StripWidth;
        var startLeft = WindowRect().Left - bar.Rect.Left;
        var maxWidth = (int)Math.Min(900, bar.Rect.Width / sc - 16);
        _edgeDrag = UiThread.Every(TimeSpan.FromMilliseconds(8), () =>
        {
            Native.GetCursorPos(out var p);
            var dx = (p.X - start.X) / sc;
            var width = (int)Math.Round(Math.Clamp(left ? startWidth - dx : startWidth + dx, 160, Math.Max(160, maxWidth)));
            var newLeft = left ? startLeft + (int)Math.Round((startWidth - width) * sc) : startLeft;
            newLeft = Math.Clamp(newLeft, 0, Math.Max(0, bar.Rect.Width - (int)Math.Round((width + 16) * sc)));
            if (width != S.StripWidth || newLeft != S.StripLeft)
            {
                S.StripWidth = width;
                S.StripLeft = newLeft;
                Place();
                PushLook();
            }
            if ((GetAsyncKeyState(0x01) & 0x8000) == 0)
            {
                _edgeDrag?.Dispose();
                _edgeDrag = null;
                FlowSettings.Save();
            }
        });
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
}

// ====================================================================== 곡 알림
/// <summary>A small card when the song changes (설정 → 일반 → 곡이 바뀌면 알림).</summary>
internal sealed class ToastSurface : WebSurface
{
    const double W = 360, H = 76, Pad = 24;
    readonly FlowApp _app;
    int _version;

    public ToastSurface(FlowApp app) : base("toast.html", new SurfaceOptions { Topmost = true }) => _app = app;

    protected override void OnPageReady() => _app.Replay(this);

    public async void Pop(Screen screen, ToastCorner corner)
    {
        var sc = screen.Scale;
        var w = (int)Math.Round((W + Pad * 2) * sc);
        var h = (int)Math.Round((H + Pad * 2) * sc);
        var m = (int)Math.Round(12 * sc);
        var wa = screen.Work;
        var (x, y) = corner switch
        {
            ToastCorner.BottomRight => (wa.Right - w - m, wa.Bottom - h - m),
            ToastCorner.BottomLeft => (wa.Left + m, wa.Bottom - h - m),
            _ => (wa.Right - w - m, wa.Top + m),
        };
        SetBounds(x, y, w, h);
        Post(new { type = "corner", value = corner });
        var v = ++_version;
        if (IsShown) Post(new { type = "pulse" }); else Show();
        await Task.Delay(4200);
        if (v == _version) Hide();
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (_app.HandlePlayback(type, msg)) return;
        if (type == "open") { Hide(); _app.ShowHome(); }
        if (type == "dismiss") Hide();
    }
}

// ====================================================================== music panel
/// <summary>
/// The music panel (mockup "음악 패널"): a tall flyout at the right edge with three tabs — 지금 (now playing, the
/// queue, related radio), 둘러보기 (YouTube Music home, search) and 내 음악 (liked songs, playlists, albums).
/// Opened from the widget's cover; closes when you click elsewhere.
/// </summary>
internal sealed class PanelSurface : WebSurface
{
    public const double W = 440, H = 800, Pad = 24;
    readonly FlowApp _app;
    static FlowSettings S => FlowSettings.Current;

    public PanelSurface(FlowApp app) : base("panel.html", new SurfaceOptions { Popup = true, NoActivate = false }) => _app = app;

    protected override void OnPageReady() => _app.Replay(this);

    public void Open(string? tab)
    {
        var screen = Screens.ByDevice(S.ModeMonitors.GetValueOrDefault("B") ?? "") ?? Screens.Roles().Work;
        var sc = screen.Scale;
        var work = screen.Work;
        var h = Math.Min(H, work.Height / sc - 2 * Pad - 8);
        var wpx = (int)Math.Round((W + 2 * Pad) * sc);
        var hpx = (int)Math.Round((h + 2 * Pad) * sc);
        SetBounds(work.Right - wpx, work.Bottom - hpx, wpx, hpx);
        if (tab != null) Post(new { type = "tab", value = tab });
        Show();
        _app.RefreshPanel(this);
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        string? Str(string k) => msg.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int Int(string k) => msg.TryGetProperty(k, out var v) && v.TryGetInt32(out var i) ? i : -1;
        switch (type)
        {
            case "close": Hide(); return;
            case "openList" when Str("browseId") is { Length: > 0 } bid: _ = _app.OpenListAsync(this, bid, Str("title"), Str("playlistId")); return;
            case "queue": _ = _app.SendQueueAsync(this); return;
            case "queuePlay": _ = _app.QueueActionAsync(this, () => _app.Pear.PlayQueueIndexAsync(Int("index"))); return;
            case "queueMove": _ = _app.QueueActionAsync(this, () => _app.Pear.MoveInQueueAsync(Int("from"), Int("to"))); return;
            case "queueRemove": _ = _app.QueueActionAsync(this, () => _app.Pear.RemoveFromQueueAsync(Int("index"))); return;
            case "shuffle": _ = _app.QueueActionAsync(this, () => _app.Pear.ShuffleAsync()); return;
            case "related": _ = _app.SendRelatedAsync(this); return;
            case "library": _ = _app.SendLibraryAsync(this); return;
            case "home": _app.SendShelves(this); return;
            case "refreshFeed": _ = _app.LoadFeedAsync(); return;
        }
        if (_app.HandlePlayback(type, msg)) return;
        if (_app.HandleCommon(type, msg) && type is "openHome" or "openSettings" or "openLyricsWindow" or "openFix") Hide();
    }
}

// ====================================================================== C 게임형 (subtitles)
/// <summary>
/// Lyrics like subtitles at the bottom of the game screen. Clicks go through to the game, it never takes focus,
/// and it stays above the (borderless) game window.
/// </summary>
internal sealed class CaptionSurface : WebSurface
{
    readonly FlowApp _app;
    IDisposable? _keepOnTop;

    public CaptionSurface(FlowApp app) : base("caption.html", new SurfaceOptions { Topmost = true, NoActivate = true }) => _app = app;

    protected override void OnPageReady()
    {
        SetClickThrough(true);
        _app.Replay(this);
    }

    protected override void OnMessage(string type, JsonElement msg) { }

    public void ShowOn(Screen screen)
    {
        var sc = screen.Scale;
        var b = screen.Bounds;
        var w = (int)Math.Min(b.Width * .86, 1500 * sc);
        var h = (int)Math.Round(230 * sc);
        SetBounds(b.Left + (b.Width - w) / 2, b.Bottom - h - (int)(b.Height * .06), w, h);
        if (!IsShown) Show();
        // Games that grab "topmost" now and then would cover it: put it back on top every second.
        _keepOnTop ??= UiThread.Every(TimeSpan.FromSeconds(1), () =>
        {
            if (IsShown) Native.SetWindowPos(Hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        });
    }

    public new void Hide()
    {
        _keepOnTop?.Dispose();
        _keepOnTop = null;
        base.Hide();
    }
}

// ====================================================================== which monitor?
/// <summary>One per monitor while picking where a mode goes: "이 화면에 띄우기".</summary>
internal sealed class PickerSurface : WebSurface
{
    readonly FlowApp _app;
    public string Device { get; private set; } = "";

    public PickerSurface(FlowApp app) : base("picker.html", new SurfaceOptions { Topmost = true, NoActivate = false }) => _app = app;

    protected override void OnPageReady() { }

    public void Open(Screen screen, object info)
    {
        Device = screen.Device;
        var b = screen.Bounds;
        SetBounds(b.Left, b.Top, b.Width, b.Height);
        Post(info);
        Show();
    }

    protected override void OnCloseRequested() => _app.MonitorPicked(null, false);
    protected override void OnDeactivated() { } // the other monitors' pickers take focus too

    protected override void OnMessage(string type, JsonElement msg)
    {
        var never = msg.TryGetProperty("never", out var n) && n.ValueKind == JsonValueKind.True;
        switch (type)
        {
            case "pick": _app.MonitorPicked(Device, never); break;
            case "cancel": _app.MonitorPicked(null, never); break;
        }
    }
}

// ====================================================================== A 감상형 (wallpaper)
/// <summary>Big lyrics on the desktop wallpaper, behind the icons (mockup "A 감상형", moods from "배경 무드").</summary>
internal sealed class StageSurface : WebSurface
{
    readonly FlowApp _app;

    public StageSurface(FlowApp app) : base("stage.html", new SurfaceOptions { NoActivate = true }) => _app = app;

    protected override void OnPageReady()
    {
        _app.PushLook();
        _app.Replay(this);
    }

    public void ShowOn(Screen screen)
    {
        var embedded = EmbedInWallpaper(true);
        if (!embedded) Log.Write("A: wallpaper layer missing, showing behind every window instead");
        var b = screen.Bounds;
        SetBounds(b.Left, b.Top, b.Width, b.Height);
        Show(new { type = "intro" });
        // Without the wallpaper layer it must still never cover the apps in use: keep it at the very bottom.
        if (!embedded) Native.SetWindowPos(Hwnd, 1 /* HWND_BOTTOM */, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    protected override void OnMessage(string type, JsonElement msg) => _app.HandlePlayback(type, msg);
}

// ====================================================================== 모드 메뉴
/// <summary>The A B C D menu that opens from the widget's mode button (mockup "모드 메뉴와 곡 알림").</summary>
internal sealed class ModeMenuSurface : WebSurface
{
    const double W = 300, H = 506, Pad = 20;
    readonly FlowApp _app;

    public ModeMenuSurface(FlowApp app) : base("menu.html", new SurfaceOptions { Popup = true }) => _app = app;

    protected override void OnPageReady()
    {
        _app.PushModes();
        _app.Replay(this);
    }

    /// <summary>Opens next to <paramref name="anchor"/> (screen px), or at the cursor.</summary>
    public void Open(Native.RECT? anchor)
    {
        Native.GetCursorPos(out var cur);
        var screen = anchor is { } a ? Screens.At(a.Left, a.Top) : Screens.At(cur.X, cur.Y);
        var sc = screen.Scale;
        var w = (int)Math.Round((W + Pad * 2) * sc);
        var h = (int)Math.Round((H + Pad * 2) * sc);
        int x, y;
        if (anchor is { } r)
        {
            x = r.Right - w + (int)Math.Round(Pad * sc);
            y = r.Top - h + (int)Math.Round(Pad * sc) - (int)Math.Round(6 * sc);
            if (y < screen.Work.Top) y = r.Bottom - (int)Math.Round(Pad * sc) + (int)Math.Round(6 * sc);
        }
        else { x = cur.X - w / 2; y = cur.Y - h; }
        x = Math.Clamp(x, screen.Work.Left, screen.Work.Right - w);
        y = Math.Clamp(y, screen.Work.Top, screen.Work.Bottom - h);
        SetBounds(x, y, w, h);
        _app.PushModes();
        Show();
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (_app.HandleCommon(type, msg)) { if (type is "mode" or "auto" or "openSettings" or "openLyricsWindow" or "openHome") HideNow(); return; }
        if (type == "close") Hide();
    }
}

// ====================================================================== 가사 고치기
/// <summary>"가사가 안 맞아요?" — timing offset, other lyrics to pick, or no lyrics (mockup "가사 고치기").</summary>
internal sealed class FixSurface : WebSurface
{
    const double W = 340, H = 400, Pad = 20;
    readonly FlowApp _app;

    public FixSurface(FlowApp app) : base("fix.html", new SurfaceOptions { Popup = true }) => _app = app;

    protected override void OnPageReady() => _app.Replay(this);

    public void Open(Native.RECT? anchor)
    {
        Native.GetCursorPos(out var cur);
        var screen = anchor is { } a ? Screens.At(a.Left, a.Top) : Screens.At(cur.X, cur.Y);
        var sc = screen.Scale;
        var w = (int)Math.Round((W + Pad * 2) * sc);
        var h = (int)Math.Round((H + Pad * 2) * sc);
        var x = (anchor?.Left ?? cur.X) - w / 3;
        var y = (anchor?.Top ?? cur.Y) - h;
        x = Math.Clamp(x, screen.Work.Left, screen.Work.Right - w);
        y = Math.Clamp(y, screen.Work.Top, screen.Work.Bottom - h);
        SetBounds(x, y, w, h);
        Show();
        _ = _app.LoadCandidatesAsync(this);
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        string? Str(string k) => msg.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        switch (type)
        {
            case "offset": _app.NudgeOffset(msg.GetProperty("delta").GetDouble()); break;
            case "pick": _app.PickLyrics(Str("source") ?? "", Str("id") ?? ""); Hide(); break;
            case "none": _app.PickLyrics("none", ""); Hide(); break;
            case "research": _app.ResearchLyrics(); Hide(); break;
            case "close": Hide(); break;
        }
    }
}

// ====================================================================== 설정
/// <summary>The settings window (mockup "Flow 설정", 8 pages). Opened when needed and closed afterwards.</summary>
internal sealed class SettingsSurface : WebSurface
{
    public const double Width = 1040, Height = 720, Pad = 28;
    readonly FlowApp _app;
    string _page = "general";

    public SettingsSurface(FlowApp app, string page) : base("settings.html", new SurfaceOptions { AppWindow = true, NoActivate = false })
    {
        _app = app;
        _page = page;
    }

    protected override void OnPageReady()
    {
        Center();
        _app.PushSettings(this);
        _app.Replay(this);
        Post(new { type = "page", value = _page });
    }

    public void Center() => PlaceCentered(Width + Pad * 2, Height + Pad * 2);

    public void Go(string page) { _page = page; Post(new { type = "page", value = page }); }

    // Closing only hides it: the page stays loaded so it opens instantly next time.
    protected override void OnCloseRequested() { _app.SuspendHotkeys(false); Hide(); }

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (_app.HandlePlayback(type, msg) || _app.HandleCommon(type, msg)) return;
        switch (type)
        {
            case "close": _app.SuspendHotkeys(false); Hide(); break;
            case "set": _app.ChangeSetting(msg, this); break;
            case "capture": _app.SuspendHotkeys(msg.TryGetProperty("on", out var on) && on.GetBoolean()); break;
        }
    }
}

// ====================================================================== 둘러보기
/// <summary>The 1-minute tour: dims the screen and points at the real widget, step by step (mockup "Flow 둘러보기").</summary>
internal sealed class TourSurface : WebSurface
{
    readonly FlowApp _app;
    public Screen? Screen { get; private set; }

    public TourSurface(FlowApp app) : base("tour.html", new SurfaceOptions { Topmost = true, NoActivate = false, Popup = false }) => _app = app;

    protected override void OnPageReady() => _app.Replay(this);

    public void Start(Screen screen, object targets)
    {
        Screen = screen;
        var b = screen.Bounds;
        SetBounds(b.Left, b.Top, b.Width, b.Height);
        Post(new { type = "targets", value = targets, scale = screen.Scale });
        Show(new { type = "start" });
    }

    protected override void OnCloseRequested() => Finish();

    void Finish() { Hide(); UiThread.After(TimeSpan.FromMilliseconds(300), Close); _app.TourEnded(); }

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (type is "done" or "skip") Finish();
    }
}

// ====================================================================== 첫 실행
/// <summary>First launch: checks Pear, picks the monitors and a style (mockup "Flow 첫 실행").</summary>
internal sealed class FirstRunSurface : WebSurface
{
    const double W = 460, H = 500, Pad = 28;
    readonly FlowApp _app;

    public FirstRunSurface(FlowApp app) : base("firstrun.html", new SurfaceOptions { AppWindow = true, NoActivate = false }) => _app = app;

    protected override void OnPageReady()
    {
        PlaceCentered(W + Pad * 2, H + Pad * 2, Screens.Roles().Work);
        _app.PushSettings(this);
        _ = _app.CheckSetupAsync(this);
    }

    protected override void OnCloseRequested() => Finish(false);

    void Finish(bool tour)
    {
        FlowSettings.Current.FirstRunDone = true;
        FlowSettings.Save();
        Hide();
        UiThread.After(TimeSpan.FromMilliseconds(300), Close);
        _app.FirstRunEnded(tour);
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (_app.HandleCommon(type, msg)) return;
        switch (type)
        {
            case "set": _app.ChangeSetting(msg, this); break;
            case "recheck": _ = _app.CheckSetupAsync(this); break;
            case "finish": Finish(msg.TryGetProperty("tour", out var t) && t.GetBoolean()); break;
        }
    }
}

// ====================================================================== 가사 창
/// <summary>A free lyrics window you can resize, lock and pin (mockup "가사 창").</summary>
internal sealed class LyricsWindowSurface : WebSurface
{
    readonly FlowApp _app;
    public LyricsWindowSurface(FlowApp app) : base("lyricswin.html", new SurfaceOptions { NoActivate = false, Resizable = true }) => _app = app;

    protected override void OnPageReady()
    {
        if (!_placed) { PlaceCentered(1080, 700); _placed = true; }
        _app.PushLook();
        _app.PushModes();
        _app.Replay(this);
        Post(new { type = "pin", value = false });
    }

    bool _pinned, _placed;

    protected override void OnCloseRequested() => Hide();

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (_app.HandlePlayback(type, msg) || _app.HandleCommon(type, msg)) return;
        switch (type)
        {
            case "close": Hide(); break;
            case "pin":
                _pinned = !_pinned;
                Native.SetWindowPos(Hwnd, _pinned ? Native.HWND_TOPMOST : Native.HWND_NOTOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                Post(new { type = "pin", value = _pinned });
                break;
            case "fix": _app.ShowLyricsFix(null); break;
        }
    }
}
