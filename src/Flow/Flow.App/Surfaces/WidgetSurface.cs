using System.Text.Json;
using Flow.Services;

namespace Flow.Surfaces;

/// <summary>
/// The player widget (mockup "위젯 4스타일 × 3크기"). The card sits in the bottom-right of the window with a margin for
/// its shadow and the hover bar, so it grows up and to the left when it gets bigger.
/// In B it is where the user put it, in the size they chose. In C it is large, on the monitor without the game.
/// </summary>
internal sealed class WidgetSurface : WebSurface
{
    /// <summary>Room around the card for its shadow and the hover bar, in CSS px. Must match --pad in widget.css.</summary>
    public const double Pad = 28;

    public static (double W, double H) CardSize(WidgetSize size) => size switch
    {
        WidgetSize.Small => (340, 84),
        WidgetSize.Large => (420, 520),
        _ => (400, 236),
    };

    (double W, double H) Card()
    {
        if (_cScreen != null) return CardSize(WidgetSize.Large);
        var p = CardSize(S.WidgetSize);
        return (S.WidgetWidth ?? p.W, S.WidgetHeight ?? p.H);
    }

    static string Layout(double h) => h <= 110 ? "small" : h >= 380 ? "large" : "normal";

    readonly FlowApp _app;
    bool _expanded, _sizing, _placing;
    (int X, int Y)? _grab;
    (double W, double H) _area = (1100, 1000);
    (double W, double H) _dragLimit;
    double _scale;
    // Windows assigns DPI by the largest intersection with the HWND. Most of the reserve can
    // be on a different display from the card, so the browser, input and region use its anchor.
    public override double CssScale => _scale > 0 ? _scale : base.CssScale;
    Screen? _cScreen; // set while placed for mode C

    public WidgetSurface(FlowApp app) : base("widget.html", new SurfaceOptions { Topmost = true }) => _app = app;

    static FlowSettings S => FlowSettings.Current;

    /// <summary>The size shown right now (C always shows the large card).</summary>
    public WidgetSize EffectiveSize => _cScreen != null ? WidgetSize.Large : S.WidgetSize;

    protected override void OnShowing()
    {
        BoundCard(); // a previous renderer may have left the whole reserve open during a drag
        SendLayout();
    }

    // ---------------------------------------------------------------- placement

    public void PlaceFor(Screen? cScreen)
    {
        if (_cScreen != cScreen) _expanded = false;
        _cScreen = cScreen;
        Place();
    }

    public Screen AnchorScreen => Anchor().Screen;

    /// <summary>Bottom-right of the card, in physical screen pixels.</summary>
    (int Right, int Bottom, Screen Screen) Anchor()
    {
        if (_cScreen is { } c)
        {
            var sc = c.Scale;
            var h = CardSize(WidgetSize.Large).H;
            return (c.Work.Right - (int)Math.Round(40 * sc), c.Work.Top + (c.Work.Height + (int)Math.Round(h * sc)) / 2, c);
        }
        return SavedAnchor();
    }

    public static (int Right, int Bottom, Screen Screen) SavedAnchor()
    {
        if (S.WidgetAnchor is { } a && Screens.ByDevice(a.Monitor) is { } at)
        {
            var r = at.Work.Right - (int)Math.Round(a.Right * at.Scale);
            var b = at.Work.Bottom - (int)Math.Round(a.Bottom * at.Scale);
            return EffectiveAnchor(at, r, b);
        }
        var work = Screens.ByDevice(S.ModeMonitors.GetValueOrDefault("B") ?? "") ?? Screens.Roles().Work;
        var inset = (int)Math.Round(Pad * work.Scale);
        return EffectiveAnchor(work, work.Work.Right - inset, work.Work.Bottom - inset);
    }

    // Apply constraints to the displayed card only. A small card needs room to
    // expand without moving under the pointer. Its hover bar sits 26 px above it.
    static (int, int, Screen) EffectiveAnchor(Screen screen, int right, int bottom)
    {
        var work = screen.Work;
        var sc = screen.Scale;
        var size = CardSize(S.WidgetSize);
        var w = S.WidgetWidth ?? size.W;
        var h = S.WidgetHeight ?? size.H;
        if (h <= 110)
        {
            var normal = CardSize(WidgetSize.Normal);
            w = Math.Max(w, normal.W);
            h = normal.H;
        }
        w = Math.Min(w, Reserve(work.Width / sc, 1100));
        h = Math.Min(h, Reserve(work.Height / sc, 1000));
        var minRight = work.Left + (int)Math.Ceiling(w * sc);
        var minBottom = work.Top + (int)Math.Ceiling((h + Pad) * sc);
        return (Math.Clamp(right, Math.Min(minRight, work.Right), work.Right),
            Math.Clamp(bottom, Math.Min(minBottom, work.Bottom), work.Bottom), screen);
    }

    // Keep the viewport fixed across drops on the same display, even if the transparent
    // part hangs off-screen. Only a drag depends on the space above and left of the anchor.
    static double Reserve(double extent, double cap) => Math.Clamp(Math.Floor(extent - 2 * Pad), 1, cap);
    static double DragLimit(double area, double room, double minimum) =>
        Math.Min(area, Math.Max(minimum, Math.Floor(room - Pad - 8)));

    void Place(bool sendLayout = true)
    {
        if (_placing || _grab != null || IsClosed) return;
        _placing = true;
        try
        {
            var (r, b, screen) = Anchor();
            var sc = screen.Scale;
            var work = screen.Work;
            _area = _cScreen == null ? (Reserve(work.Width / sc, 1100), Reserve(work.Height / sc, 1000)) : Card();
            _dragLimit = (DragLimit(_area.W, (r - work.Left) / sc, 300), DragLimit(_area.H, (b - work.Top) / sc, 84));
            var pad = (int)Math.Round(Pad * sc);
            var rect = WindowRect();
            var w = (int)Math.Round((_area.W + 2 * Pad) * sc);
            var h = (int)Math.Round((_area.H + 2 * Pad) * sc);
            var resized = rect.Width != w || rect.Height != h || _scale != sc;
            _scale = sc;
            if (resized || rect.Right != r + pad || rect.Bottom != b + pad)
            {
                var target = Placement.At(r + pad - w, b + pad - h, w, h);
                if (resized) SetBounds(target);
                else GlideTo(target);
            }
            // Keep input bounded even before the first page layout or after a DPI change.
            if (resized && !_sizing) BoundCard();
            if (sendLayout && IsShown && IsReady) SendLayout();
            _app.WidgetLayoutChanged(this);
        }
        finally { _placing = false; }
    }

    void SendLimits() => Post(new { type = "sizeArea", maxW = _area.W, maxH = _area.H, dragW = _dragLimit.W, dragH = _dragLimit.H });

    void SendLayout()
    {
        SendLimits();
        PushLook();
    }

    // A visible panel settles towards the same anchor, without chasing each glide frame.
    public Native.RECT LandingCard => CardRect(Destination);
    public override Native.RECT ContentRect() => CardRect(WindowRect());

    Native.RECT CardRect(Native.RECT r)
    {
        var sc = CssScale;
        var card = _expanded ? CardSize(WidgetSize.Normal) : Card();
        r.Right -= (int)Math.Round(Pad * sc);
        r.Bottom -= (int)Math.Round(Pad * sc);
        r.Left = r.Right - (int)Math.Round(Math.Min(_area.W, card.W) * sc);
        r.Top = r.Bottom - (int)Math.Round(Math.Min(_area.H, card.H) * sc);
        return r;
    }

    protected override void OnBoundsChanged()
    {
        if (MovingWindow && IsShown) _app.WidgetLayoutChanged(this);
    }

    protected override void OnHidden() => _app.WidgetLayoutChanged(this);

    void BoundCard()
    {
        var card = _expanded ? CardSize(WidgetSize.Normal) : Card();
        var w = (float)Math.Min(_area.W, card.W);
        var h = (float)Math.Min(_area.H, card.H);
        SetShape([((float)(_area.W + Pad) - w - 10, (float)_area.H - h, w + 20, h + (float)Pad + 10, 0f)]);
    }

    void EndSizing(JsonElement msg)
    {
        if (!_sizing)
        {
            // The page may already have committed a mouseup before it saw sizeCancel.
            if (msg.TryGetProperty("moved", out var late) && late.GetBoolean()) { _expanded = false; PushLook(); }
            return;
        }
        _sizing = false;
        if (_cScreen != null || S.WidgetLocked || (msg.TryGetProperty("moved", out var moved) && !moved.GetBoolean())) return;
        if (msg.TryGetProperty("w", out var w) && msg.TryGetProperty("h", out var h) && w.TryGetDouble(out var cw) && h.TryGetDouble(out var ch))
        {
            var old = Card();
            if (_expanded || Math.Abs(cw - old.W) > .5 || Math.Abs(ch - old.H) > .5)
            {
                _expanded = false;
                // A card placed flush with an edge can already occupy the safety margin.
                // Resizing just the other axis must not shrink that dimension.
                S.WidgetWidth = cw == old.W ? old.W : Math.Min(_dragLimit.W, Math.Round(Math.Max(cw, 300)));
                S.WidgetHeight = ch == old.H ? old.H : Math.Min(_dragLimit.H, Math.Round(Math.Max(ch, 84)));
                S.WidgetSize = S.WidgetHeight <= 110 ? WidgetSize.Small : S.WidgetHeight >= 380 ? WidgetSize.Large : WidgetSize.Normal;
                FlowSettings.Save();
                Place(sendLayout: false);
                SendLimits();
                _app.PushLook();
            }
        }
    }

    protected override void OnDpiChanged() => Place();

    public void PushLook()
    {
        if (!IsShown || !IsReady) return;
        var card = Card();
        var w = Math.Min(card.W, _area.W);
        var h = Math.Min(card.H, _area.H);
        Post(new
        {
            type = "look", size = Layout(h), w, h,
            style = S.WidgetStyle,
            locked = S.WidgetLocked,
            modeC = _cScreen != null,
            blur = S.BlurPercent,
            opacity = S.OpacityPercent,
            radius = S.CornerRadius,
            mood = S.Mood,
        });
    }

    public void PresetChanged()
    {
        _expanded = false;
        Place();
    }

    // ---------------------------------------------------------------- page messages

    protected override bool TakesKeysOnClick => true;

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (_app.HandlePlayback(type, msg)) return;
        switch (type)
        {
            case "expand": // small size: hover opens it like a dynamic island
                var on = msg.GetProperty("on").GetBoolean();
                if (_cScreen != null || (on && Card().H > 110)) break;
                _expanded = on;
                _app.WidgetLayoutChanged(this);
                if (on) Post(new { type = "expanded", value = true });
                break;
            case "menu": _app.ShowWidgetMenu(); break;
            case "modes": _app.ShowModeMenu(ElementRect(msg)); break;
            case "fix": _app.ShowLyricsFix(ElementRect(msg), msg); break;
            case "hide": _app.HideWidget(); break;
            case "cover": _app.TogglePanel(from: this); break; // the cover opens the music panel (mockup)
            case "home": _app.ShowHome(); break;
            case "shape": // where the card is: the transparent margin around it lets clicks through
                if (!msg.TryGetProperty("rects", out var rs) || rs.ValueKind != JsonValueKind.Array) break;
                var rects = rs.EnumerateArray().Where(r => r.GetArrayLength() == 5)
                    .Select(r => (r[0].GetSingle(), r[1].GetSingle(), r[2].GetSingle(), r[3].GetSingle(), r[4].GetSingle())).ToList();
                if (rects.Count > 0) SetShape(rects);
                break;
            case "sizeStart":
                if (!IsShown || S.WidgetLocked || _cScreen != null || LeftCaptureLost)
                    Post(new { type = "sizeCancel" });
                else if (!LeftReleased)
                {
                    _sizing = true;
                    SetShape(null);
                }
                break;
            case "sizeEnd": EndSizing(msg); break;
            case "rects":
                if (msg.TryGetProperty("request", out var id) && id.TryGetInt32(out var n) && n == _rectRequest)
                    _rects?.TrySetResult(msg.Clone());
                break;
            case "fps": _fps?.TrySetResult(msg.GetProperty("value").GetInt32()); break;
        }
    }

    /// <summary>Screen rectangle (physical px) of a page element the page told us about.</summary>
    public Native.RECT? ElementRect(JsonElement msg)
    {
        if (!msg.TryGetProperty("rect", out var r) || r.GetArrayLength() != 4) return null;
        var win = WindowRect();
        var sc = CssScale;
        return new Native.RECT
        {
            Left = win.Left + (int)Math.Round(r[0].GetDouble() * sc),
            Top = win.Top + (int)Math.Round(r[1].GetDouble() * sc),
            Right = win.Left + (int)Math.Round((r[0].GetDouble() + r[2].GetDouble()) * sc),
            Bottom = win.Top + (int)Math.Round((r[1].GetDouble() + r[3].GetDouble()) * sc),
        };
    }

    int _rectRequest;
    TaskCompletionSource<JsonElement>? _rects;

    public async Task<JsonElement> MeasureForTourAsync()
    {
        await InitAsync();
        if (!IsShown || IsClosed) throw new OperationCanceledException();
        _rects?.TrySetCanceled();
        var source = _rects = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ++_rectRequest;
        if (Presented) RequestRects();
        try { return await source.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { if (_rects == source) _rects = null; }
    }

    void RequestRects() => Post(new { type = "reportRects", request = _rectRequest });
    protected override void OnVisible()
    {
        if (_rects != null) RequestRects();
    }

    // Windows may constrain the top of a title bar. Here the title bar is inside the
    // card, potentially hundreds of pixels below the top of the reserve.
    protected override void OnMoveStarted()
    {
        if (_cScreen != null || !Native.GetCursorPos(out var p)) return;
        var win = WindowRect();
        _grab = (win.Right - p.X, win.Bottom - p.Y);
        _app.WidgetLayoutChanged(this);
    }

    protected override bool OnMoving(ref Native.RECT rect)
    {
        if (_grab is not { } grab || !Native.GetCursorPos(out var p)) return false;
        var w = rect.Width;
        var h = rect.Height;
        rect.Right = p.X + grab.X;
        rect.Bottom = p.Y + grab.Y;
        rect.Left = rect.Right - w;
        rect.Top = rect.Bottom - h;
        return true;
    }

    protected override void OnMoved()
    {
        _grab = null;
        if (_cScreen != null || _sizing)
        {
            _app.WidgetLayoutChanged(this);
            return;
        }
        var rect = WindowRect();
        var pad = (int)Math.Round(Pad * CssScale);
        var r = rect.Right - pad;
        var b = rect.Bottom - pad;
        var handle = Native.MonitorFromPoint(new Native.POINT { X = r - 1, Y = b - 1 }, 2 /* nearest */);
        var screen = Screens.All().FirstOrDefault(x => x.Handle == handle) ?? AnchorScreen;
        var work = screen.Work;
        // Remember the drop, not a temporary correction for the current layout.
        S.SaveAnchor(screen, Math.Clamp(r, work.Left, work.Right), Math.Clamp(b, work.Top, work.Bottom));
        FlowSettings.Save();
        Place();
        _app.WidgetMoved();
    }

    protected override void OnCaptureLost()
    {
        if (!_sizing) return;
        _sizing = false;
        BoundCard();
        Post(new { type = "sizeCancel" });
    }

    protected override void OnInputReset()
    {
        _grab = null;
        OnCaptureLost();
        _expanded = false;
        _rects?.TrySetCanceled();
        _fps?.TrySetCanceled();
        _fps = null;
    }

    protected override bool CursorInside() => Native.GetCursorPos(out var p) && WindowFromPoint(p) == Hwnd;

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern nint WindowFromPoint(Native.POINT point);

    protected override void OnCaptionRightClick() => _app.ShowWidgetMenu();

    TaskCompletionSource<int>? _fps;

    /// <summary>How many frames per second the widget really draws (counted by the page for 1 s).</summary>
    public async Task<int?> MeasureFpsAsync()
    {
        if (!IsShown) return null;
        var fps = _fps = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(new { type = "measure" });
        try { return await fps.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { return null; }
    }
}
