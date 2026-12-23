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
    Native.RECT _bar;
    int _left, _width, _level, _top, _height;
    double _scale;
    bool _moving, _placing, _down;
    string? _edge, _side;
    bool _expanded, _bars;

    public bool ExpandsDown => _down;
    public bool Vertical => _side != null;
    public bool ShowsBanner => !Vertical || _expanded;

    public StripSurface(FlowApp app) : base("strip.html", new SurfaceOptions { Topmost = true, TopmostCheckMs = 500 }) => _app = app;

    static FlowSettings S => FlowSettings.Current;

    protected override void OnShowing()
    {
        _expanded = _bars = false;
        if (_scale > 0) { Shape(); SendGeometry(); }
    }

    // Never borrow the taskbar from another monitor.
    Native.RECT Rail(Screen screen)
    {
        var b = screen.Bounds;
        var bar = Screens.Taskbars().FirstOrDefault(t => t.Screen.Device == screen.Device).Rect;
        var edge = Placement.Edge(b, bar);
        _down = edge == TaskbarEdge.Top;
        bar.Left = Math.Max(b.Left, bar.Left);
        bar.Right = Math.Min(b.Right, bar.Right);
        bar.Top = Math.Max(b.Top, bar.Top);
        bar.Bottom = Math.Min(b.Bottom, bar.Bottom);
        if (edge is TaskbarEdge.Left or TaskbarEdge.Right && bar.Width >= 24 * _scale && bar.Height >= 48 * _scale)
        {
            // Keep the cover pinned. Only the input region changes when the row opens inward.
            var right = edge == TaskbarEdge.Right;
            var inset = Math.Max(0, (bar.Width - (int)Math.Round(36 * _scale)) / 2);
            var anchor = right ? bar.Right - inset : bar.Left + inset;
            var room = right ? anchor - b.Left : b.Right - anchor;
            var width = Math.Min(S.StripWidth, (int)(room / _scale));
            if (width >= 100)
            {
                _side = right ? "right" : "left";
                _width = width;
                var pixels = (int)Math.Round(width * _scale);
                var top = Math.Max(bar.Top, bar.Bottom - (int)Math.Round(96 * _scale));
                return new Native.RECT { Left = right ? anchor - pixels : anchor, Right = right ? anchor : anchor + pixels,
                    Top = top, Bottom = top + (int)Math.Round(48 * _scale) };
            }
        }
        _side = null;
        if (edge is TaskbarEdge.Top or TaskbarEdge.Bottom && bar.Width >= 176 * _scale && bar.Height >= 32 * _scale) return bar;
        // Missing or retracted auto-hide bar: use one row inside the work area.
        var rail = screen.Work;
        var h = Math.Min(rail.Height, (int)Math.Round(48 * _scale));
        if (_down) rail.Bottom = rail.Top + h;
        else rail.Top = rail.Bottom - h;
        return rail;
    }

    // A taskbar-width reserve lets either edge grow to the limit without ever moving the
    // browser under the pointer. Only the strip and its two 8 px grab margins take clicks.
    // Sliding the reserve can put most of it on a neighbouring display for a moment.
    public override double CssScale => _scale > 0 ? _scale : base.CssScale;
    // Round down before adding the two grips, so every horizontal clamp has room for Pixels(width).
    int MaxWidth => Math.Min(900, (int)(_bar.Width / _scale) - 16);
    int Pixels(int width) => (int)Math.Round((width + 16) * _scale);

    public bool Place()
    {
        if (_placing || _moving || _edge != null) return true;
        if (!Screens.Available) return false;
        var screen = _app.StripScreen;
        _scale = screen.Scale;
        var previous = _side;
        _bar = Rail(screen);
        if (_side != previous) _expanded = _bars = false;
        if (Vertical)
        {
            // Leave the horizontal offset and raised preference intact for the next horizontal taskbar.
            _left = _level = 0;
            _top = _bar.Top;
            _height = _bar.Height;
            Position();
            return true;
        }
        if (_bar.Width < 17 * _scale || _bar.Height < 1) return false;
        _level = S.StripLevel;
        _height = _level == 0 ? _bar.Height : Math.Min(screen.Bounds.Height, (int)Math.Round(178 * _scale));
        var gap = (int)Math.Round(4 * _scale);
        var top = _down ? _bar.Top + gap : _bar.Bottom - _height - gap;
        _top = _level == 0 ? _bar.Top : Math.Clamp(top, screen.Bounds.Top, screen.Bounds.Bottom - _height);
        _width = Math.Min(S.StripWidth, MaxWidth);
        if (S.StripOffset == null && S.StripLeft is int saved)
        {
            S.SetStripOffset(saved / (S.StripScale is > 0 ? S.StripScale.Value : _scale));
            FlowSettings.Save();
        }
        var left = S.StripOffset is double offset ? (int)Math.Round(Math.Clamp(offset * _scale, 0, _bar.Width))
            : (Screens.TaskbarCentered() ? (int)Math.Round(12 * _scale) : (int)(_bar.Width * .3));
        _left = Math.Clamp(left, 0, _bar.Width - Pixels(_width));
        Position();
        return true;
    }

    void Position()
    {
        _placing = true;
        try
        {
            var r = WindowRect();
            if (r.Left != _bar.Left || r.Top != _top || r.Width != _bar.Width || r.Height != _height)
                SetBounds(_bar.Left, _top, _bar.Width, _height);
            else ResizeBrowser();
            Shape();
            if (IsShown && IsReady) SendGeometry();
        }
        finally { _placing = false; }
    }

    void SendGeometry() => Post(new
    {
        type = "geometry", side = _side, down = _down, level = _level, width = _width, left = _left / _scale, area = _bar.Width / _scale,
    });

    void Shape()
    {
        if (Vertical)
        {
            var size = _expanded ? _width : 36;
            float start = _side == "right" ? _width - size : 0;
            if (_bars) SetShape([(start, 0, size, 36, 10), (start + 11, 39, 14, 9, 2)]);
            else SetShape([(start, 0, size, 36, 10)]);
            return;
        }
        var w = _edge == null ? _width : MaxWidth;
        var x = _edge == "left" ? _left + Pixels(_width) - Pixels(w) : _left;
        x = Math.Clamp(x, 0, _bar.Width - Pixels(w));
        SetShape([((float)(x / _scale), 0f, w + 16f, (float)(_height / _scale), 0f)]);
    }

    public override Native.RECT ContentRect()
    {
        var r = WindowRect();
        if (Vertical)
        {
            r.Bottom = r.Top + (int)Math.Round((_bars ? 48 : 36) * _scale);
            if (_expanded) return r;
            var tile = (int)Math.Round(36 * _scale);
            if (_side == "right") r.Left = r.Right - tile;
            else r.Right = r.Left + tile;
            return r;
        }
        r.Left += _left;
        r.Right = r.Left + Pixels(_width);
        return r;
    }

    protected override bool CursorInside()
    {
        // No caption/client hand-off on the tile. Trust WM_MOUSELEAVE even in the rounded corners.
        if (Vertical) return false;
        var r = ContentRect();
        return Native.GetCursorPos(out var p) && p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;
    }

    protected override void OnMoveStarted() => _moving = true;

    protected override bool OnMoving(ref Native.RECT rect)
    {
        if (Vertical) { rect = _bar; return true; }
        var x = Math.Clamp(rect.Left + _left, _bar.Left, _bar.Right - Pixels(_width)) - _left;
        rect = new Native.RECT { Left = x, Top = _top, Right = x + _bar.Width, Bottom = _top + _height };
        return true;
    }

    protected override void OnMoved()
    {
        _moving = false;
        if (Vertical) { Place(); return; }
        _left = Math.Clamp(ContentRect().Left - _bar.Left, 0, _bar.Width - Pixels(_width));
        S.SetStripOffset(_left / _scale);
        FlowSettings.Save();
        Place();
    }

    protected override void OnDpiChanged()
    {
        if (_placing || _moving) return;
        if (_edge != null) CancelDrag();
        else Place();
    }

    protected override void OnCaptureLost() => CancelDrag();
    protected override void OnInputReset()
    {
        _moving = false;
        if (_edge != null) CancelDrag();
    }
    protected override void OnCaptionRightClick() => _app.ShowWidgetMenu();

    void CancelDrag(bool notifyPage = true)
    {
        _edge = null;
        // The release can race a work-area change that Place deferred during capture.
        if (notifyPage) Post(new { type = "resizeCancel" });
        if (IsShown && !_moving && _scale > 0) Place();
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (_app.HandlePlayback(type, msg)) return;
        if (Vertical && type is "resizeStart" or "resizeEnd" or "resizeCancel" or "level") return;
        switch (type)
        {
            case "stripTile":
                if (!IsShown || !Vertical || msg.GetProperty("side").GetString() != _side) break;
                var expanded = msg.GetProperty("expanded").GetBoolean();
                var bars = !expanded && msg.GetProperty("playing").GetBoolean();
                if (expanded == _expanded && bars == _bars) break;
                _expanded = expanded;
                _bars = bars;
                Shape();
                break;
            case "resizeStart":
                if (!IsShown || _scale <= 0 || LeftCaptureLost) { CancelDrag(); break; }
                _edge = msg.GetProperty("edge").GetString() == "left" ? "left" : "right";
                if (!LeftReleased) Shape();
                break;
            case "resizeEnd":
                if (_edge == null) break;
                var width = Math.Clamp(msg.GetProperty("width").GetInt32(), Math.Min(160, MaxWidth), MaxWidth);
                if (_edge == "left") _left += Pixels(_width) - Pixels(width);
                _left = Math.Clamp(_left, 0, _bar.Width - Pixels(width));
                _edge = null;
                var changed = width != _width;
                _width = width;
                if (changed)
                {
                    S.StripWidth = _width;
                    S.SetStripOffset(_left / _scale);
                    FlowSettings.Save();
                }
                Place();
                break;
            case "resizeCancel": CancelDrag(notifyPage: false); break;
            case "level":
                S.StripLevel = Math.Clamp(msg.GetProperty("value").GetInt32(), 0, 1);
                FlowSettings.Save();
                Place();
                break;
            case "menu": _app.ShowWidgetMenu(); break;
            case "fix": _app.ShowLyricsFix(null, msg); break;
        }
    }
}

// ====================================================================== 곡 알림
/// <summary>A small card when the song changes (설정 → 일반 → 곡이 바뀌면 알림).</summary>
internal sealed class ToastSurface : WebSurface
{
    const double W = 360, H = 76, Pad = 24;
    readonly FlowApp _app;
    int _version;

    public ToastSurface(FlowApp app) : base("toast.html", new SurfaceOptions { Topmost = true }) => _app = app;

    ToastCorner _corner;
    string? _notice;
    public bool GameNotice { get; private set; }

    protected override void OnShowing() => SendCorner();
    void SendCorner() => Post(new { type = "corner", value = _corner, notice = _notice, game = GameNotice });
    protected override void OnHidden() => ++_version;

    public void Pop(Screen screen, ToastCorner corner, string? notice = null, bool game = false)
    {
        _notice = notice;
        GameNotice = game;
        var sc = screen.Scale;
        var w = (int)Math.Round((W + Pad * 2) * sc);
        var h = (int)Math.Round(((game ? 112 : H) + Pad * 2) * sc);
        var m = (int)Math.Round(12 * sc);
        var wa = screen.Work;
        var (x, y) = corner switch
        {
            ToastCorner.BottomRight => (wa.Right - w - m, wa.Bottom - h - m),
            ToastCorner.BottomLeft => (wa.Left + m, wa.Bottom - h - m),
            _ => (wa.Right - w - m, wa.Top + m),
        };
        SetBounds(Placement.Fit(wa, x, y, w, h));
        _corner = corner;
        if (!IsShown) { Show(); return; }
        SendCorner();
        if (!Presented) return; // OnVisible starts the full interval after a cold open.
        Post(new { type = "pulse" });
        StartExpiry();
    }

    protected override void OnVisible() => StartExpiry();

    async void StartExpiry()
    {
        var v = ++_version;
        await Task.Delay(GameNotice ? 6500 : 4200);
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
/// The music panel (mockup "음악 패널"): 지금 (the queue, related radio), 둘러보기 (YouTube Music, search) and
/// 내 음악 (liked songs, playlists, albums). A normal window that stays until closed. When the lyrics window is open
/// it sits right against it, moves and resizes with it, and snaps back to it like a magnet when dragged close.
/// </summary>
internal sealed class PanelSurface : WebSurface
{
    public const double W = 400, H = 760, Gap = 8, Snap = 36;
    readonly FlowApp _app;
    static FlowSettings S => FlowSettings.Current;
    LyricsWindowSurface? _dockedTo, _waitingForRoom;
    WidgetSurface? _widget;
    Placement.Side? _side;
    double _height = H;
    double _width = W;
    double _freeScale = 1;
    Native.RECT? _free;      // where it was dragged to (while not against the lyrics window)
    bool? _rightSide;       // preserve the chosen edge while the pair moves
    bool _placing;           // moving it ourselves (no snapping logic then)

    public PanelSurface(FlowApp app) : base("panel.html", new SurfaceOptions { AppWindow = true, NoActivate = false, Resizable = true, MinWidth = 340, MinHeight = 420 }) => _app = app;

    public bool IsDocked => _dockedTo != null || _widget != null;
    public bool AttachedTo(WebSurface source) => source == _dockedTo || source == _widget;
    public bool WaitingForRoom => _waitingForRoom != null;

    public string? Tab { get; private set; }

    bool _restoreTab;
    protected override void OnPageReady() => _restoreTab = Tab != null;

    protected override void OnShowing()
    {
        Post(new { type = "docked", value = IsDocked });
        if (_restoreTab) Post(new { type = "tab", value = Tab });
        _restoreTab = false;
        _app.RefreshPanel(this);
    }

    protected override void OnCloseRequested() => Hide();

    protected override void OnHidden()
    {
        _waitingForRoom = null;
        Undock(); // destroying a hidden owner would destroy the panel too
        _app.PanelHidden();
    }

    public void Open(string? tab, LyricsWindowSurface? lyrics, WebSurface? from = null)
    {
        if (from != null) Beside(from);
        else if (lyrics is { IsShown: true } && S.PanelDocked) DockTo(lyrics);
        else if (!IsShown) PlaceFree();
        if (tab != null) { _restoreTab = false; Tab = tab; Post(new { type = "tab", value = tab }); }
        if (IsShown) _app.RefreshPanel(this);
        Show();
    }

    void Beside(WebSurface from, Placement.Side? preferred = null)
    {
        var widget = from as WidgetSurface;
        var card = widget?.LandingCard ?? from.ContentRect();
        var screen = widget?.AnchorScreen ?? MonitorOf(card);
        var sc = screen.Scale;
        var choices = Placement.Adjacent(screen.Work, card, sc, _width, _height, widget != null);
        var placement = choices.OrderByDescending(c => c.Side == preferred).FirstOrDefault();
        var attached = placement.Rect.Width > 0 && widget is { IsShown: true };
        if (widget == null || widget != _widget || !attached) Undock();
        _waitingForRoom = null;
        if (placement.Rect.Width > 0) Move(placement.Rect);
        else
        {
            // No adjacent minimum-size rectangle fits. Keep the panel on the same display.
            var w = (int)Math.Round(_width * sc);
            var x = card.Left - screen.Work.Left >= screen.Work.Right - card.Right ? screen.Work.Left : screen.Work.Right - w;
            Move(Placement.Fit(screen.Work, x, card.Top, w, (int)Math.Round(_height * sc)));
        }
        // An owned window would inherit the widget's topmost status and disappear from Alt+Tab.
        if (attached)
        {
            _side = placement.Side;
            // The card and panel can both be mid-glide when the next grab
            // interrupts them. Keep their intended, work-area-clipped alignment.
            _offset = (placement.Rect.Left - card.Left, placement.Rect.Top - card.Top);
            _widget = widget;
            if (IsShown) Post(new { type = "docked", value = true });
        }
    }

    (int X, int Y) _offset;

    public void Follow(WidgetSurface widget)
    {
        if (_widget != widget || !IsShown || MovingWindow) return;
        if (!widget.IsShown) Undock();
        else if (widget.MovingWindow)
        {
            var card = widget.ContentRect();
            var r = Destination;
            FollowNow(Placement.At(card.Left + _offset.X, card.Top + _offset.Y, r.Width, r.Height));
        }
        else Beside(widget, _side);
    }

    void PlaceFree()
    {
        Undock();
        if (_free is { } f)
        {
            var on = Screens.At(f.Left + f.Width / 2, f.Top + f.Height / 2);
            var ratio = on.Scale / _freeScale;
            // Present checks the title bar after restoring the user's size.
            SetBounds(Placement.At(f.Left, f.Top, (int)Math.Round(f.Width * ratio), (int)Math.Round(f.Height * ratio)));
            return;
        }
        var screen = Screens.ByDevice(S.ModeMonitors.GetValueOrDefault("B") ?? "") ?? Screens.Roles().Work;
        var sc = screen.Scale;
        var work = screen.Work;
        var w = Math.Min((int)Math.Round(W * sc), work.Width);
        var h = Math.Max(1, Math.Min((int)Math.Round(H * sc), work.Height - (int)(24 * sc)));
        var m = (int)Math.Round(16 * sc);
        SetBounds(Placement.Fit(work, work.Right - w - m, work.Bottom - h - m, w, h));
    }

    static Screen MonitorOf(Native.RECT r) => Screens.At(r.Left + r.Width / 2, r.Top + r.Height / 2);

    /// <summary>From A's desktop controls: the bottom-right corner of that monitor, at the panel's size.</summary>
    public void OpenOn(Screen screen, string? tab)
    {
        Undock();
        _waitingForRoom = null;
        if (!IsShown || MonitorOf(WindowRect()).Id != screen.Id)
        {
            var sc = screen.Scale;
            var work = screen.Work;
            var w = Math.Min((int)Math.Round(_width * sc), work.Width);
            var h = Math.Max(1, Math.Min((int)Math.Round(_height * sc), work.Height - (int)(24 * sc)));
            var m = (int)Math.Round(16 * sc);
            SetBounds(Placement.Fit(work, work.Right - w - m, work.Bottom - h - m, w, h));
        }
        if (tab != null) { _restoreTab = false; Tab = tab; Post(new { type = "tab", value = tab }); }
        if (IsShown) _app.RefreshPanel(this);
        Show();
    }

    // A deliberate drop or resize fixes the leader. Fit the follower at
    // either edge (possibly on the next display), or float until it fits.
    static (Native.RECT Lyrics, Native.RECT Panel)? DockPlacement(LyricsWindowSurface lyrics,
        Native.RECT r, Screen screen, double width, bool? right)
    {
        if (!lyrics.UserPlaced)
            return Placement.Dock(screen.Work, r, screen.Scale, width, right);

        foreach (var onRight in new[] { right ?? true, right == false })
        foreach (var display in Screens.All())
        {
            var work = display.Work;
            if (r.Right <= work.Left || r.Left >= work.Right || r.Bottom <= work.Top || r.Top >= work.Bottom) continue;
            var sc = display.Scale;
            int gap = (int)Math.Round(Gap * sc);
            int edge = onRight ? r.Right + gap : r.Left - gap;
            if (edge < work.Left || edge > work.Right) continue;
            int room = onRight ? work.Right - edge : edge - work.Left;
            if (room < Math.Round(340 * sc) || work.Height < Math.Round(420 * sc)) continue;
            int w = Math.Min(room, (int)Math.Round(Math.Max(340, width) * sc));
            var panel = Placement.Fit(work, onRight ? edge : edge - w, r.Top, w, Math.Max(r.Height, (int)Math.Round(420 * sc)));
            return (r, panel);
        }
        return null;
    }

    public void DockTo(LyricsWindowSurface lyrics)
    {
        if (_placing || IsClosed || lyrics.IsClosed) return;
        if (_widget != null) Undock();
        var lr = lyrics.WindowRect();
        var screen = MonitorOf(lr);
        _placing = true;
        try
        {
            if (DockPlacement(lyrics, lr, screen, _width, _rightSide) is not { } pair)
            {
                // A narrow display should not turn off the user's magnet preference.
                Undock();
                _waitingForRoom = lyrics;
                var work = screen.Work;
                var w = (int)Math.Round(_width * screen.Scale);
                Move(Placement.Fit(work, work.Right - w, lr.Top, w, Math.Max(lr.Height, (int)Math.Round(420 * screen.Scale))));
                return;
            }
            _waitingForRoom = null;
            if (!lyrics.MovingWindow && !lr.Equals(pair.Lyrics))
                GlideTo(pair.Panel, lyrics, pair.Lyrics);
            else Move(pair.Panel);
            _rightSide = pair.Panel.Left >= pair.Lyrics.Right;
            if (_dockedTo == lyrics) return;
            SetOwner(lyrics.Hwnd);
            _dockedTo = lyrics;
            if (IsShown) Post(new { type = "docked", value = true });
        }
        finally { _placing = false; }
    }

    void Undock()
    {
        if (!IsDocked) return;
        var owned = _dockedTo != null;
        _widget = null;
        _side = null;
        _dockedTo = null;
        if (IsClosed) return;
        if (owned) SetOwner(0);
        if (IsShown) Post(new { type = "docked", value = false });
    }

    void Move(Native.RECT r) => GlideTo(r);

    void FollowNow(Native.RECT r)
    {
        if (Gliding || !r.Equals(WindowRect())) SetBounds(r);
    }

    /// <summary>The lyrics window moved or changed size: a docked panel goes along.</summary>
    public void Follow(LyricsWindowSurface lyrics)
    {
        if (_placing || !IsShown || MovingWindow) return;
        if (lyrics.MovingWindow || lyrics.Gliding)
        {
            if (_dockedTo != lyrics) return;
            // WM_MOVE/WM_SIZE already runs inside the OS move. Don't change
            // sides or queue an animation behind the leading window.
            var lr = lyrics.WindowRect();
            var width = WindowRect().Width;
            var gap = (int)Math.Round(Gap * lyrics.Scale);
            var left = _rightSide == false ? lr.Left - gap - width : lr.Right + gap;
            FollowNow(Placement.At(left, lr.Top, width, lr.Height));
        }
        else if (_dockedTo == lyrics || _waitingForRoom == lyrics) DockTo(lyrics);
    }

    /// <summary>The lyrics window closed: a docked panel closes with it.</summary>
    public void LyricsClosed(LyricsWindowSurface lyrics)
    {
        if (_waitingForRoom == lyrics) _waitingForRoom = null;
        if (_dockedTo != lyrics || !IsShown) return;
        if (lyrics.IsClosed) Undock(); // keep the panel alive while its owner is replaced
        else Hide();
    }

    // Match either adjacent edge, even when the title bars aren't aligned yet.
    // Test the actual drop again: WM_MOVING can be skipped or followed by a DPI change.
    bool Magnet(LyricsWindowSurface lyrics, Native.RECT rect, out bool right, out Native.RECT target)
    {
        var lr = lyrics.WindowRect();
        var screen = MonitorOf(lr);
        var snap = (int)Math.Round(Snap * screen.Scale);
        right = rect.Left + rect.Width / 2 >= lr.Left + lr.Width / 2;
        target = default;
        if (Math.Min(rect.Bottom, lr.Bottom) - Math.Max(rect.Top, lr.Top) < snap) return false;
        if (DockPlacement(lyrics, lr, screen, rect.Width / Scale, right) is not { } pair) return false;
        target = pair.Panel;
        if (right != (target.Left >= pair.Lyrics.Right)) return false;
        var distance = right ? rect.Left - lr.Right : lr.Left - rect.Right;
        return Math.Abs(distance) <= snap || Math.Abs(distance - PanelSurface.Gap * screen.Scale) <= snap;
    }

    bool WidgetMagnet(Native.RECT rect, out Placement.Side side, out Native.RECT target)
    {
        side = default;
        target = default;
        if (_app.Widget is not { IsShown: true } widget) return false;
        var card = widget.ContentRect();
        var screen = widget.AnchorScreen;
        var sc = screen.Scale;
        var snap = (int)Math.Round(Snap * sc);
        foreach (var c in Placement.Adjacent(screen.Work, card, sc, rect.Width / Scale, rect.Height / Scale, true))
        {
            var horizontal = c.Side is Placement.Side.Left or Placement.Side.Right;
            var overlap = horizontal ? Math.Min(rect.Bottom, card.Bottom) - Math.Max(rect.Top, card.Top)
                : Math.Min(rect.Right, card.Right) - Math.Max(rect.Left, card.Left);
            if (overlap < snap) continue;
            var distance = c.Side switch
            {
                Placement.Side.Left => rect.Right - c.Rect.Right,
                Placement.Side.Right => rect.Left - c.Rect.Left,
                Placement.Side.Above => rect.Bottom - c.Rect.Bottom,
                _ => rect.Top - c.Rect.Top
            };
            if (Math.Abs(distance) > snap) continue;
            (side, target) = c;
            return true;
        }
        return false;
    }

    protected override bool OnMoving(ref Native.RECT rect)
    {
        if (_placing) return false;
        var dx = 0;
        var dy = 0;
        var radius = Snap * Scale;
        if (WidgetMagnet(rect, out var side, out var next))
        {
            radius = Snap * _app.Widget!.CssScale;
            switch (side)
            {
                case Placement.Side.Left: dx = next.Right - rect.Right; break;
                case Placement.Side.Right: dx = next.Left - rect.Left; break;
                case Placement.Side.Above: dy = next.Bottom - rect.Bottom; break;
                default: dy = next.Top - rect.Top; break;
            }
        }
        else if (_app.LyricsWindowShown is { } lyrics && Magnet(lyrics, rect, out var right, out _))
        {
            var lr = lyrics.WindowRect();
            var sc = MonitorOf(lr).Scale;
            var gap = (int)Math.Round(Gap * sc);
            dx = right ? lr.Right + gap - rect.Left : lr.Left - gap - rect.Right;
            radius = Snap * sc;
        }
        else return false;
        var x = (int)Math.Round(Placement.Pull(dx, radius));
        var y = (int)Math.Round(Placement.Pull(dy, radius));
        if (x == 0 && y == 0) return false;
        rect = Placement.At(rect.Left + x, rect.Top + y, rect.Width, rect.Height);
        return true;
    }

    protected override void OnMoved()
    {
        var lyrics = _app.LyricsWindowShown;
        var rect = WindowRect();
        _width = rect.Width / Scale;
        _height = rect.Height / Scale;
        if (WidgetMagnet(rect, out var side, out _) && _app.Widget is { } widget)
        {
            Beside(widget, side);
            return;
        }
        if (lyrics != null && Magnet(lyrics, rect, out var right, out _))
        {
            _rightSide = right;
            DockTo(lyrics);
            if (!S.PanelDocked) { S.PanelDocked = true; FlowSettings.Save(); }
            return;
        }
        Undock();
        _waitingForRoom = null;
        KeepReachable();
        _free = Destination;
        _freeScale = Scale;
        if (S.PanelDocked && lyrics != null) { S.PanelDocked = false; FlowSettings.Save(); }
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        string? Str(string k) => msg.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int Int(string k) => msg.TryGetProperty(k, out var v) && v.TryGetInt32(out var i) ? i : -1;
        switch (type)
        {
            case "play": _ = _app.PlayItemAsync(this, msg); return;
            case "dismissFound": _app.DismissFound(); return;
            case "panelTab": Tab = Str("value"); return;
            case "close": Hide(); return;
            case "openList" when Str("browseId") is { Length: > 0 } bid: _ = _app.OpenListAsync(this, bid, Str("title"), Str("playlistId"), Str("continuation"), Str("requestId")); return;
            case "queue": _ = _app.SendQueueAsync(this); return;
            case "queueAdd" when Str("videoId") is { Length: > 0 } id:
                _ = _app.QueueActionAsync(this, () => _app.Pear.AddToQueueAsync(id), "대기열에 추가 요청을 보냈어요");
                return;
            case "queuePlay": _ = _app.QueueActionAsync(this, () => _app.Pear.PlayQueueIndexAsync(Int("index"))); return;
            case "queueMove": _ = _app.QueueActionAsync(this, () => _app.Pear.MoveInQueueAsync(Int("from"), Int("to"))); return;
            case "queueRemove" or "queueClear" or "shuffle":
                var playback = msg.TryGetProperty("playback", out var play) && play.TryGetInt64(out var n) ? n : -1;
                if (!_app.QueueStillCurrent(this, playback, Int("request"))) return;
                if (type == "queueClear") _ = _app.QueueActionAsync(this, _app.Pear.ClearQueueAsync);
                else if (type == "shuffle") _ = _app.QueueActionAsync(this, _app.Pear.ShuffleAsync, "대기열을 섞었어요");
                else _ = _app.QueueActionAsync(this, () => _app.Pear.RemoveFromQueueAsync(Int("index")));
                return;
            case "related": _ = _app.SendRelatedAsync(this); return;
            case "library": _ = _app.SendLibraryAsync(this); return;
            case "home": _app.SendShelves(this); return;
            case "refreshFeed": _ = _app.LoadFeedAsync(this); return;
        }
        if (_app.HandlePlayback(type, msg)) return;
        _app.HandleCommon(type, msg);
    }
}

// ====================================================================== C 게임형 (subtitles)
/// <summary>
/// Lyrics like subtitles at the bottom of the game screen. Clicks go through to the game, it never takes focus,
/// and it stays above the (borderless) game window.
/// </summary>
internal sealed class CaptionSurface : WebSurface
{
    Screen? _screen;
    int _width, _height, _generation;
    bool _logged;

    public CaptionSurface(FlowApp app) : base("caption.html", new SurfaceOptions { Topmost = true, NoActivate = true }) { }

    // Keep WS_EX_LAYERED + WS_EX_TRANSPARENT for cross-process click-through.
    // The pixels still come from the existing composition controller.
    protected override void OnPageReady() => SetClickThrough(true);
    protected override void OnShowing() => Layout();

    static int BoxWidth(Screen screen) => Math.Max(1, (int)Math.Min(screen.Bounds.Width * .86, 1500 * screen.Scale));

    /// <summary>
    /// The largest caption box on a monitor, in physical px. The page wraps the lyrics in it. It grows with
    /// the line size so the next line and the translation still fit at large sizes.
    /// </summary>
    internal static (int Width, int Height) Box(Screen screen) => (BoxWidth(screen), BoxHeight(screen, Size(screen)));

    // CSS px for text up to 30 px; capgeo.js grows it the same way while the editor resizes.
    static double BaseHeight(Screen screen) => 230 + Math.Clamp((1100 - BoxWidth(screen) / screen.Scale) * .18, 0, 90);
    static int BoxHeight(Screen screen, int size) =>
        Math.Max(1, Math.Min(screen.Bounds.Height, (int)Math.Round(BaseHeight(screen) * Math.Max(1, size / 30.0) * screen.Scale)));

    /// <summary>The caption's line size in CSS px: the user's number, or 글자 크기 scaled to the monitor.</summary>
    internal static int Size(Screen screen)
    {
        if (FlowSettings.Current.CaptionSize is { } size) return size;
        var basis = FlowSettings.Current.LyricsTextSize switch { TextSize.Small => 28, TextSize.Large => 42, _ => 34 };
        var w = BoxWidth(screen) / screen.Scale;
        return Math.Clamp((int)Math.Round(basis * Math.Clamp(w / 1300, .8, 1.3)), FlowSettings.CaptionMinSize, FlowSettings.CaptionMaxSize);
    }

    /// <summary>What capgeo.js needs to place the caption on this monitor (CSS px at scale sc).</summary>
    internal static object LayoutOf(Screen screen, double sc, int generation, string type = "captionLayout")
    {
        var (w, h) = Box(screen);
        var s = FlowSettings.Current;
        return new
        {
            type, generation, sw = screen.Bounds.Width / sc, sh = screen.Bounds.Height / sc,
            maxW = w / sc, h = h / sc, h0 = BaseHeight(screen) * screen.Scale / sc, x = s.CaptionX, y = s.CaptionY, size = Size(screen),
            min = FlowSettings.CaptionMinSize, max = FlowSettings.CaptionMaxSize,
        };
    }

    void Layout()
    {
        if (_screen != null) Post(LayoutOf(_screen, CssScale, ++_generation));
    }

    /// <summary>The position or size changed in settings: place it again.</summary>
    public void Refresh()
    {
        if (!IsShown || _screen == null) return;
        (_width, _height) = Box(_screen);
        Layout();
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (type != "captionBounds" || !IsShown || _screen == null ||
            msg.GetProperty("generation").GetInt32() != _generation) return;
        var sc = CssScale;
        var b = _screen.Bounds;
        var w = Math.Clamp((int)Math.Ceiling(msg.GetProperty("w").GetDouble() * sc), 1, Math.Min(_width, b.Width));
        var h = Math.Clamp((int)Math.Ceiling(msg.GetProperty("h").GetDouble() * sc), 1, Math.Min(_height, b.Height));
        var x = Math.Clamp(b.Left + (int)Math.Round(msg.GetProperty("left").GetDouble() * sc), b.Left, b.Right - w);
        var y = Math.Clamp(b.Top + (int)Math.Floor(msg.GetProperty("top").GetDouble() * sc), b.Top, b.Bottom - h);
        var target = Placement.At(x, y, w, h);
        if (!target.Equals(WindowRect())) SetBounds(target);
        if (!_logged)
        {
            Log.Write($"caption: {_screen.Device} {w}x{h} at {x - b.Left},{y - b.Top} max={_width}x{_height} scale={sc:F2}");
            _logged = true;
        }
    }

    public void ShowOn(Screen screen)
    {
        if (_screen == screen && IsShown) return;
        _logged = false;
        _screen = screen;
        (_width, _height) = Box(screen);
        var b = screen.Bounds;
        // Establish the DPI with a tiny viewport. Browser layout is independent
        // of this crop, so tightening the host cannot trigger a reflow loop.
        SetBounds(b.Left + b.Width / 2, Math.Min(b.Bottom - 1, b.Top + (int)(b.Height * FlowSettings.Current.CaptionY)), 1, 1);
        if (IsShown) Layout(); else Show();
    }
}

/// <summary>
/// "화면에서 옮기기": the caption drawn on its monitor over a light dim, to drag where it should sit and
/// resize with the wheel or a corner. Enter / 완료 saves, Esc / 취소 leaves everything as it was.
/// </summary>
internal sealed class CaptionEditSurface : WebSurface
{
    readonly FlowApp _app;
    Screen? _screen;
    bool _done;

    public CaptionEditSurface(FlowApp app) : base("capedit.html", new SurfaceOptions { Topmost = true, NoActivate = false }) => _app = app;

    public void Open(Screen screen)
    {
        _screen = screen;
        _done = false;
        var b = screen.Bounds;
        SetBounds(b.Left, b.Top, b.Width, b.Height);
        if (IsShown) Begin(); else Show();
    }

    void Begin()
    {
        if (_screen == null) return;
        Post(CaptionSurface.LayoutOf(_screen, CssScale, 0, "captionEdit"));
    }

    protected override void OnShowing() => Begin();
    protected override void OnCloseRequested() => HideNow();
    // Clicking Flow's settings or another monitor keeps it open. Another app taking this
    // monitor (Alt+Tab into the game) cancels it so the dim never sits over the game.
    protected override void OnDeactivated() => UiThread.After(TimeSpan.FromMilliseconds(150), () =>
    {
        if (!IsShown || _screen == null) return;
        var fg = GetForegroundWindow();
        if (fg == 0 || fg == Hwnd) return;
        GetWindowThreadProcessId(fg, out var pid);
        if (pid != (uint)System.Environment.ProcessId && Screens.Of(fg).Id == _screen.Id) HideNow();
    });

    /// <summary>The position or size changed in settings meanwhile: show it here too.</summary>
    public void Refresh() { if (IsShown) Begin(); }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    protected override void OnHidden() { if (!_done) _app.CaptionEdited(null); }

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (!IsShown) return;
        switch (type)
        {
            case "captionDone":
                var place = new CaptionPlace(msg.GetProperty("x").GetDouble(), msg.GetProperty("y").GetDouble(),
                    msg.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number ? size.GetInt32() : null);
                _done = true;
                HideNow();
                _app.CaptionEdited(place);
                break;
            case "captionCancel": HideNow(); break;
        }
    }
}

internal readonly record struct CaptionPlace(double X, double Y, int? Size);

// ====================================================================== which monitor?
/// <summary>One per monitor while picking where a mode goes: "이 화면에 띄우기".</summary>
internal sealed class PickerSurface : WebSurface
{
    readonly FlowApp _app;
    public string Device { get; private set; } = "";

    public PickerSurface(FlowApp app) : base("picker.html", new SurfaceOptions { Topmost = true, NoActivate = false }) => _app = app;

    object? _info;
    protected override void OnPageReady() { if (_info != null) Post(_info); }

    public void Open(Screen screen, object info)
    {
        Device = screen.Id;
        var b = screen.Bounds;
        SetBounds(b.Left, b.Top, b.Width, b.Height);
        Post(_info = info);
        Show();
    }

    protected override void OnCloseRequested() => _app.MonitorPicked(null, false);
    protected override void OnDeactivated() { } // the other monitors' pickers take focus too

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (!IsShown) return;
        var never = msg.TryGetProperty("never", out var n) && n.ValueKind == JsonValueKind.True;
        switch (type)
        {
            case "pick": _app.MonitorPicked(Device, never); break;
            case "pickDevice": _app.MonitorPicked(msg.TryGetProperty("device", out var d) ? d.GetString() : null, never); break;
            case "cancel": _app.MonitorPicked(null, never); break;
        }
    }
}

// ====================================================================== Flow's own menus
/// <summary>
/// The ⋯ / right-click / tray menu drawn in Flow's style (instead of the plain Windows menu), with submenus
/// that fly out beside it. Closes on a pick, Esc, or a click anywhere else.
/// </summary>
internal sealed class ContextMenuSurface : WebSurface
{
    const double MenuW = 252, Gap = 8, Row = 33, Sep = 9, Pad = 12;
    Action<int>? _onPick;
    readonly FlowApp _app;

    public ContextMenuSurface(FlowApp app) : base("ctxmenu.html", new SurfaceOptions { Popup = true, NoActivate = false }) => _app = app;

    object? _menu;
    Action? _confirmed;
    int _promptId;

    public void Confirm(string title, string message, string label, Action yes)
    {
        if (IsShown) HideNow();
        _confirmed = yes;
        PlaceCentered(424, 236);
        Post(_menu = new { type = "confirm", title, message, label, id = ++_promptId });
        Show();
    }

    protected override void OnPageReady() { if (_menu != null) Post(_menu); }
    protected override void OnHidden() { _onPick = null; _confirmed = null; _menu = null; }

    static double HeightOf(IEnumerable<Services.MenuItem> items) => items.Sum(i => i.Text.Length == 0 && i.Id == 0 ? Sep : Row) + Pad;

    static object[] ItemsJson(IEnumerable<Services.MenuItem> items) => items.Select(i =>
    {
        if (i.Id == 0 && i.Text.Length == 0 && i.Children == null) return (object)new { sep = true };
        var parts = i.Text.Split('\t', 2);
        return new { id = i.Id, text = parts[0], key = parts.Length > 1 ? parts[1] : null, @checked = i.Checked, enabled = i.Enabled, children = i.Children is { } c ? ItemsJson(c) : null };
    }).ToArray();

    /// <summary>Opens the menu at the mouse pointer.</summary>
    public void Open(IReadOnlyList<Services.MenuItem> items, Action<int> onPick)
    {
        if (_confirmed != null) HideNow();
        _onPick = onPick;
        Native.GetCursorPos(out var cur);
        var screen = Screens.At(cur.X, cur.Y);
        var sc = screen.Scale;
        var work = screen.Work;
        var mainH = HeightOf(items);
        var subH = items.Where(i => i.Children != null).Select(i => HeightOf(i.Children!)).DefaultIfEmpty(0).Max();
        var winW = (MenuW * 2 + Gap * 2);
        var winH = Math.Max(mainH, subH) + Gap * 2 + mainH; // room for a submenu opened from the last row
        var wpx = (int)Math.Round(winW * sc);
        var hpx = (int)Math.Round(winH * sc);
        // the menu's corner at the pointer: to the right and down if there is room, else the other way
        var roomRight = wpx > work.Width ? cur.X < work.Left + work.Width / 2 : cur.X + wpx <= work.Right;
        var roomDown = cur.Y + (int)Math.Round((mainH + Gap) * sc) <= work.Bottom;
        var x = roomRight ? cur.X - (int)Math.Round(Gap * sc) : cur.X - wpx + (int)Math.Round(Gap * sc);
        var y = roomDown ? cur.Y - (int)Math.Round(Gap * sc) : cur.Y - (int)Math.Round((mainH + Gap) * sc);
        var bounds = Placement.Fit(work, x, y, wpx, hpx);
        SetBounds(bounds);
        // where the menu itself sits inside the window (CSS px)
        var mx = roomRight ? Gap : Math.Min(winW, bounds.Width / sc) / 2;
        var my = (cur.Y - bounds.Top) / sc + (roomDown ? 0 : -mainH);
        my = Math.Clamp(my, 0, Math.Max(0, bounds.Height / sc - mainH));
        Post(_menu = new { type = "menu", items = ItemsJson(items), x = mx, y = my });
        Show();
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        switch (type)
        {
            case "confirmation":
                if (!IsShown || _confirmed == null || msg.GetProperty("id").GetInt32() != _promptId) return;
                var yes = _confirmed;
                HideNow();
                if (msg.GetProperty("accepted").GetBoolean()) yes();
                break;
            case "pick" when _confirmed == null:
                var id = msg.TryGetProperty("id", out var v) && v.TryGetInt32(out var n) ? n : 0;
                var cb = _onPick;
                HideNow();
                if (id != 0) cb?.Invoke(id);
                break;
            case "close": Hide(); break;
        }
    }
}

// ====================================================================== 섬 (island) and the media flyout
/// <summary>
/// A small black pill at the top centre of the B monitor with the line being sung (when B's look is "섬"),
/// which grows into a little player on hover. The same window shows the media flyout (media keys, volume)
/// and "다음 곡" — then, if the island isn't on, it goes away again by itself. Never takes focus; clicks
/// outside the pill pass through.
/// </summary>
internal sealed class IslandSurface : WebSurface
{
    const double W = 620, H = 240;
    readonly FlowApp _app;
    bool _persistent;
    Screen? _on;

    public IslandSurface(FlowApp app) : base("island.html", new SurfaceOptions { Topmost = true, NoActivate = true }) => _app = app;

    double _scale;
    public override double CssScale => _scale > 0 ? _scale : base.CssScale;

    // Hidden: forget the monitor. A renderer reload while shown keeps it (copies and drags rely on it).
    protected override void OnInputReset()
    {
        if (!IsShown) _on = null;
    }

    /// <summary>One of the 모든 모니터 copies (not the main island).</summary>
    public bool Copy { get; init; }

    protected override void OnShowing()
    {
        Post(new { type = "anchor", bottom = S.IslandBottom });
        Post(new { type = "island", persistent = _persistent });
        if (_flash != null) Post(_flash);
    }

    object? _flash;
    bool _repairButton;
    protected override bool TakesKeysOnClick => _repairButton;
    protected override void OnHidden() { _flash = null; _repairButton = false; }

    static FlowSettings S => FlowSettings.Current;

    // Where it may rest. Left–right: it snaps to sixths of the monitor's width (½ is the original spot), but only
    // when dropped close to one; anywhere else it stays where it was put. Up–down: free, a little magnet to the
    // top and bottom edges. The half of the screen it is in decides whether it grows downward or upward.
    const double SnapDrop = 100; // how close (CSS px) to a spot or an edge counts as "near" when it is let go
    const int Divisions = 6;     // resting spots across the width: 1/6 … 5/6 (fewer, wider apart)

    // Reserve for the widest line and the expanded player, not the 620×240
    // transparent viewport. Fit the existing layout even on a very narrow screen.
    const int ContentWidth = 520, ContentHeight = 176 + 10;
    static double ScaleFor(Screen screen) => Math.Min(screen.Scale,
        Math.Min(screen.Work.Width / (double)ContentWidth, screen.Work.Height / (double)ContentHeight));

    static (int X, int Y, int W, int H) Spot(Screen screen, double fx, bool bottom, double offY)
    {
        var sc = ScaleFor(screen);
        var w = 2 * (int)Math.Round(W * sc / 2);
        var h = (int)Math.Round(H * sc);
        var work = screen.Work;
        var margin = (w - (int)Math.Round(ContentWidth * sc)) / 2;
        var left = work.Left - margin;
        var right = work.Right - w + margin;
        var x = left <= right ? Math.Clamp(work.Left + (int)Math.Round(fx * work.Width) - w / 2, left, right)
            : work.Left + (work.Width - w) / 2;
        var off = Math.Clamp((int)Math.Round(offY * sc), 0, Math.Max(0, work.Height - (int)Math.Ceiling(ContentHeight * sc)));
        return (x, bottom ? work.Bottom - h - off : work.Top + off, w, h);
    }

    void PlaceOn(Screen screen)
    {
        _on = screen;
        _scale = ScaleFor(screen);
        var (x, y, w, h) = Spot(screen, S.IslandX, S.IslandBottom, S.IslandY);
        SetBounds(x, y, w, h);
        if (IsShown) Post(new { type = "anchor", bottom = S.IslandBottom });
    }

    /// <summary>Where a window rectangle puts the island: its centre (share of the width), edge and distance from it.</summary>
    (Screen Screen, double Fx, bool Bottom, double OffY) Read(Native.RECT rect, double snap)
    {
        // The invisible reserve can mostly overlap a neighbour. The pointer
        // identifies the actual drop monitor even at a shared top/bottom edge.
        var screen = Native.GetCursorPos(out var p) ? Screens.At(p.X, p.Y)
            : Screens.At(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
        var sc = ScaleFor(screen);
        var work = screen.Work;
        var cx = (rect.Left + rect.Right) / 2.0;
        var fx = (cx - work.Left) / Math.Max(1, work.Width);
        var nearest = Math.Round(fx * Divisions) / Divisions;   // sixths of the width (½ is the original spot)
        nearest = Math.Clamp(nearest, 1.0 / Divisions, 1 - 1.0 / Divisions);
        if (Math.Abs((nearest - fx) * work.Width) <= snap * sc) fx = nearest;
        var bottom = (rect.Top + rect.Bottom) / 2.0 > (work.Top + work.Bottom) / 2.0;
        var offY = (bottom ? work.Bottom - rect.Bottom : rect.Top - work.Top) / sc;
        if (offY <= snap) offY = 0;                              // the edge pulls a little
        return (screen, Math.Clamp(fx, 0, 1), bottom, Math.Max(0, offY));
    }

    // ---- dragging: it follows the pointer exactly (no jumps); the magnet acts when it is let go ----

    protected override void OnMoved() // dropped: settle on the nearest spot if it is close, else stay
    {
        var rect = WindowRect();
        var (screen, fx, bottom, offY) = Read(rect, SnapDrop);
        // 모든 모니터: each island keeps its own monitor; a drop only moves the spot, for all of them.
        if (_on is { } home && (_app.Reserved(screen) || (S.IslandAll && screen.Id != home.Id)))
        {
            PlaceOn(home);
            return;
        }
        S.IslandX = fx;
        S.IslandBottom = bottom;
        S.IslandY = offY;
        if (!S.IslandAll) S.IslandMonitor = screen.Id;
        FlowSettings.Save();
        _on = screen;
        _scale = ScaleFor(screen);
        var (tx, ty, w, h) = Spot(screen, fx, bottom, offY);
        var x = rect.Left + (rect.Width - w) / 2;
        var y = bottom ? rect.Bottom - h : rect.Top;
        if (w != rect.Width || h != rect.Height) SetBounds(x, y, w, h);
        else ResizeBrowser();
        Post(new { type = "anchor", bottom });
        GlideTo(Placement.At(tx, ty, w, h));
        _app.IslandMoved(this);
    }

    /// <summary>Another island was moved: the same spot on this one's monitor.</summary>
    public void Replace()
    {
        if (IsShown && _on != null && !MovingWindow) PlaceOn(_on);
    }

    /// <summary>The island as B's look (true) or only for flyouts (false).</summary>
    public void SetPersistent(bool on, Screen screen)
    {
        _persistent = on;
        if (on) _flash = null;
        if (on && !MovingWindow && (!IsShown || _on != screen)) PlaceOn(screen);
        if (on && !IsShown) Show();
        else Post(new { type = "island", persistent = on });
    }

    public bool Persistent => _persistent;
    public Screen? Display => _on;

    /// <summary>Shows a flyout (volume, media, next song) for a moment.</summary>
    public void Flash(object message, Screen screen)
    {
        if (!MovingWindow && (!IsShown || _on != screen)) PlaceOn(screen);
        if (!_persistent) _flash = message; // the transient island needs its own dismissal timer after a reload
        if (!IsShown) Show(); else Post(message);
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        switch (type)
        {
            case "shape":
                if (!msg.TryGetProperty("rects", out var rs) || rs.ValueKind != JsonValueKind.Array) { SetShape(null); return; }
                var list = rs.EnumerateArray().Where(r => r.GetArrayLength() == 5)
                    .Select(r => (r[0].GetSingle(), r[1].GetSingle(), r[2].GetSingle(), r[3].GetSingle(), r[4].GetSingle())).ToList();
                if (list.Count == 0) list.Add((0, 0, 1, 1, 0)); // nothing to click: a 1-px corner (an empty region would mean "everything")
                SetShape(list);
                return;
            case "pearButton": _repairButton = IsShown && msg.TryGetProperty("on", out var button) && button.ValueKind == JsonValueKind.True; return;
            case "idle": if (!_persistent) HideNow(); return; // the flyout is over
            case "cover": if (Copy && _on != null) _app.TogglePanelOn(_on); else _app.TogglePanel(); return;
        }
        if (_app.HandlePlayback(type, msg)) return;
        _app.HandleCommon(type, msg);
    }
}

// ====================================================================== A 감상형 (wallpaper)
/// <summary>Big lyrics on the desktop wallpaper, behind the icons (mockup "A 감상형", moods from "배경 무드").</summary>
internal sealed class StageSurface : WebSurface
{
    readonly FlowApp _app;

    Screen? _placed;
    public Screen? Display => _placed;
    int _generation;
    public override double CssScale => _placed?.Scale ?? base.CssScale;

    public StageSurface(FlowApp app) : base("stage.html", new SurfaceOptions { NoActivate = true }) => _app = app;

    // ---- the controls under the cover (the page can't get mouse input itself: see DesktopPointer) ----
    double[][] _zones = [], _hot = [];
    bool _interactive = true;

    /// <summary>Off while the wallpaper is covered (a game, a maximized window): nothing to point at.</summary>
    public bool Interactive
    {
        get => _interactive;
        set { if (_interactive == value) return; _interactive = value; ApplyPointer(); }
    }

    void ApplyPointer()
    {
        var why = !IsShown ? "hidden" : !_interactive ? "covered" : _zones.Length == 0 ? "no area" : null;
        if (why != _pointerWhy) { _pointerWhy = why; Log.Write($"A: controls {(why == null ? "on" : $"off ({why})")}"); }
        if (why != null) { DesktopPointer.Clear(); return; }
        DesktopPointer.SetTarget(Hwnd, WindowRect(), CssScale, _zones, _hot, _hot.Length > 0 ? _icons : null);
        // Buttons just appeared: where are the desktop icons now? (a press on an icon stays the icon's)
        if (_hot.Length > 0 && System.Environment.TickCount64 - _iconsAt > 3000 && !_readingIcons) _ = ReadIconsAsync();
    }

    Native.RECT[] _icons = [];
    string? _pointerWhy = "";
    long _iconsAt = -10_000;
    bool _readingIcons;

    async Task ReadIconsAsync()
    {
        _readingIcons = true;
        try
        {
            var icons = await Task.Run(DesktopPointer.IconRects);
            _icons = icons;
            _iconsAt = System.Environment.TickCount64;
            if (IsShown && _hot.Length > 0) DesktopPointer.SetTarget(Hwnd, WindowRect(), CssScale, _zones, _hot, _icons);
        }
        catch (Exception ex) { Log.Write($"A: desktop icons unreadable: {ex.Message}"); }
        finally { _readingIcons = false; }
    }

    /// <summary>Pointer over the desktop (FlowApp forwards DesktopPointer's events to the current stage).</summary>
    public void OnPointer(DesktopPointer.Kind kind, double x, double y, int delta)
    {
        if (!IsShown) return;
        Post(new { type = "pointer", kind = kind.ToString().ToLowerInvariant(), x = Math.Round(x, 1), y = Math.Round(y, 1), d = delta });
    }

    static double[][] Rects(JsonElement msg, string name)
    {
        if (!msg.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array) return [];
        var rects = new List<double[]>();
        foreach (var r in list.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Array || r.GetArrayLength() != 4) continue;
            var v = r.EnumerateArray().Select(e => e.TryGetDouble(out var d) && double.IsFinite(d) ? d : double.NaN).ToArray();
            if (v.All(double.IsFinite)) rects.Add(v);
            if (rects.Count >= 32) break;
        }
        return rects.ToArray();
    }

    protected override void OnBoundsChanged() => ApplyPointer();
    protected override void OnHidden() => DesktopPointer.Clear();

    public void ShowOn(Screen screen)
    {
        if (IsShown && _placed == screen && _generation == Screens.Generation &&
            WallpaperAttached && WindowRect().Equals(screen.Bounds)) return;
        _generation = Screens.Generation;
        _placed = screen;
        var embedded = EmbedInWallpaper(true);

        var b = screen.Bounds;
        SetBounds(b.Left, b.Top, b.Width, b.Height);
        if (!IsShown) Show(new { type = "intro" });
        // Without the wallpaper layer it must still never cover the apps in use: keep it at the very bottom.
        if (!embedded || !WallpaperAttached)
        {
            Log.Write("A: wallpaper layer missing, showing behind every window instead");
            Native.SetWindowPos(Hwnd, 1 /* HWND_BOTTOM */, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (type == "stageHot")
        {
            _zones = Rects(msg, "zones");
            _hot = Rects(msg, "hot");
            ApplyPointer();
            return;
        }
        if (type == "openPanel") { if (_placed != null) _app.TogglePanelOn(_placed); return; }
        _app.HandlePlayback(type, msg);
    }
}

// ====================================================================== 모드 메뉴
/// <summary>The A B C D menu that opens from the widget's mode button (mockup "모드 메뉴와 곡 알림").</summary>
internal sealed class ModeMenuSurface : WebSurface
{
    const double W = 300, H = 506, Pad = 20;
    readonly FlowApp _app;

    public ModeMenuSurface(FlowApp app) : base("menu.html", new SurfaceOptions { Popup = true }) => _app = app;

    /// <summary>Opens next to <paramref name="anchor"/> (screen px), or at the cursor.</summary>
    public void Open(Native.RECT? anchor)
    {
        Native.GetCursorPos(out var cur);
        var screen = anchor is { } a ? _app.Widget?.AnchorScreen ?? Screens.At(a.Left, a.Top) : Screens.At(cur.X, cur.Y);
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
        SetBounds(Placement.Fit(screen.Work, x, y, w, h));
        Show();
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (_app.HandlePlayback(type, msg)) return; // Space, arrows, M, L work here too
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

    public int? Selection { get; set; }
    public double? UndoOffset { get; set; }

    public FixSurface(FlowApp app) : base("fix.html", new SurfaceOptions { Popup = true }) => _app = app;

    protected override void OnShowing() => _ = _app.LoadCandidatesAsync(this);

    public void Open(Native.RECT? anchor)
    {
        Native.GetCursorPos(out var cur);
        var screen = anchor is { } a ? _app.Widget?.AnchorScreen ?? Screens.At(a.Left, a.Top) : Screens.At(cur.X, cur.Y);
        var sc = screen.Scale;
        var w = (int)Math.Round((W + Pad * 2) * sc);
        var h = (int)Math.Round((H + Pad * 2) * sc);
        var x = (anchor?.Left ?? cur.X) - w / 3;
        var y = (anchor?.Top ?? cur.Y) - h;
        SetBounds(Placement.Fit(screen.Work, x, y, w, h));
        Show();
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        string? Str(string k) => msg.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        switch (type)
        {
            case "offset" or "tapSync" or "resetOffset" or "undoOffset": _app.AdjustSync(this, type, msg); break;
            case "pick" or "none" or "research":
                if (!_app.CurrentFix(this, msg)) return;
                if (type == "research") _app.ResearchLyrics();
                else if (!_app.PickLyrics(type == "none" ? "none" : Str("source") ?? "", Str("id") ?? "")) return;
                Hide();
                break;
            case "close": Hide(); break;
            default: _app.HandlePlayback(type, msg); break; // Space, arrows, M, L work here too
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

    public SettingsSurface(FlowApp app) : base("settings.html", new SurfaceOptions { AppWindow = true, NoActivate = false }) => _app = app;

    public string Page => _page;
    protected override void OnShowing()
    {
        _app.PushSettings(this);
        Post(new { type = "page", value = _page });
    }

    public void Center() => PlaceCentered(Width + Pad * 2, Height + Pad * 2);

    public void Go(string page) { _page = page; if (IsShown) Post(new { type = "page", value = page }); }

    bool _capturing;
    protected override void OnDeactivated()
    {
        if (!_capturing) return;
        OnInputReset();
        Post(new { type = "cancelCapture" });
    }

    protected override void OnInputReset()
    {
        if (_capturing) _app.SuspendHotkeys(false);
        _capturing = false;
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (_app.HandlePlayback(type, msg) || _app.HandleCommon(type, msg)) return;
        switch (type)
        {
            case "settingsPage": _page = msg.GetProperty("value").GetString() ?? "general"; break;
            case "close": Hide(); break;
            case "set": _app.ChangeSetting(msg, this); break;
            case "capture" when IsShown && IsReady:
                _capturing = msg.TryGetProperty("on", out var on) && on.GetBoolean();
                _app.SuspendHotkeys(_capturing);
                break;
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

    object? _targets;
    protected override void OnVisible()
    {
        if (_targets == null) return;
        Post(_targets);
        Post(new { type = "start" });
    }

    public void Start(Screen screen, object targets)
    {
        Screen = screen;
        var b = screen.Bounds;
        SetBounds(b.Left, b.Top, b.Width, b.Height);
        _targets = new { type = "targets", value = targets, scale = screen.Scale };
        Show();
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

    bool _placed;
    protected override void OnShowing()
    {
        if (!_placed)
        {
            PlaceCentered(W + Pad * 2, H + Pad * 2, Screens.Roles().Work);
            _placed = true;
        }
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
    public LyricsWindowSurface(FlowApp app) : base("lyricswin.html", new SurfaceOptions { AppWindow = true, NoActivate = false, Resizable = true, MinWidth = 420, MinHeight = 300 }) => _app = app;

    protected override void OnShowing()
    {
        if (!_placed) { PlaceCentered(1080, 700); _placed = true; }
    }

    protected override void OnMoved()
    {
        KeepReachable();
        _app.LyricsWindowMoved(this);
    }

    protected override void OnPageReady()
    {
        Post(new { type = "pin", value = _pinned });
        Post(new { type = "panel", value = _panelShown });
    }

    bool _pinned, _placed, _panelShown;

    protected override void OnCloseRequested() => Hide();
    protected override void OnBoundsChanged() { if (IsShown) _app.LyricsWindowMoved(this); }
    protected override void OnHidden() => _app.LyricsWindowHidden(this);
    public void PanelShown(bool on) => Post(new { type = "panel", value = _panelShown = on });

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
            case "fix": _app.ShowLyricsFix(null, msg); break;
            case "panel": _app.TogglePanel(null, fromLyrics: true); break;
        }
    }
}
