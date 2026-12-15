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

    readonly FlowApp _app;
    bool _expanded;
    Screen? _cScreen; // set while placed for mode C

    public WidgetSurface(FlowApp app) : base("widget.html", new SurfaceOptions { Topmost = true }) => _app = app;

    static FlowSettings S => FlowSettings.Current;

    /// <summary>The size shown right now (C always shows the large card).</summary>
    public WidgetSize EffectiveSize => _cScreen != null ? WidgetSize.Large : S.WidgetSize;

    protected override void OnPageReady()
    {
        PushLook();
        Place();
        _app.Replay(this);
    }

    // ---------------------------------------------------------------- placement

    /// <summary>B: where the user put it. C: large, right-middle of <paramref name="cScreen"/>.</summary>
    public void PlaceFor(Screen? cScreen)
    {
        _cScreen = cScreen;
        _expanded = false;
        PushLook();
        Place();
    }

    /// <summary>Bottom-right corner of the card in physical px (saved, or 28 px in from the work monitor's corner).</summary>
    (int Right, int Bottom, double Scale) Anchor()
    {
        if (_cScreen is { } c)
        {
            var sc = c.Scale;
            var (w, h) = CardSize(WidgetSize.Large);
            return (c.Work.Right - (int)Math.Round(40 * sc), c.Work.Top + (c.Work.Height + (int)Math.Round(h * sc)) / 2, sc);
        }
        if (S.WidgetRight is int r && S.WidgetBottom is int b)
        {
            var at = Screens.All().FirstOrDefault(x => r - 10 >= x.Bounds.Left && r - 10 < x.Bounds.Right && b - 10 >= x.Bounds.Top && b - 10 < x.Bounds.Bottom);
            if (at != null) return (r, b, at.Scale); // still on a monitor that exists
        }
        var work = Screens.ByDevice(S.ModeMonitors.GetValueOrDefault("B") ?? "") ?? Screens.Roles().Work;
        var s = work.Scale;
        var inset = (int)Math.Round(28 * s);
        return (work.Work.Right - inset, work.Work.Bottom - inset, s);
    }

    public void Place()
    {
        var (r, b, sc) = Anchor();
        var (w, h) = CardSize(_expanded ? WidgetSize.Normal : EffectiveSize);
        var pad = (int)Math.Round(Pad * sc);
        PlaceBottomRight(r + pad, b + pad, w + Pad * 2, h + Pad * 2, sc);
    }

    protected override void OnDpiChanged() => Place();

    public void PushLook() => Post(new
    {
        type = "look",
        size = EffectiveSize,
        style = S.WidgetStyle,
        locked = S.WidgetLocked,
        modeC = _cScreen != null,
        blur = S.BlurPercent,
        opacity = S.OpacityPercent,
        radius = S.CornerRadius,
        mood = S.Mood,
    });

    public void SetSize(WidgetSize size)
    {
        if (size == S.WidgetSize) return;
        var before = CardSize(_expanded ? WidgetSize.Normal : EffectiveSize);
        S.WidgetSize = size;
        FlowSettings.Save();
        _expanded = false;
        if (_cScreen != null) { PushLook(); return; } // C keeps the large card; the choice applies in B
        // Grow the window first (so nothing is clipped), or shrink it after the page's animation.
        if (CardSize(size).H >= before.H) { Place(); PushLook(); }
        else { PushLook(); UiThread.After(TimeSpan.FromMilliseconds(380), Place); }
    }

    public void SetStyle(WidgetStyle style)
    {
        S.WidgetStyle = style;
        FlowSettings.Save();
        PushLook();
    }

    // ---------------------------------------------------------------- page messages

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (_app.HandlePlayback(type, msg)) return;
        switch (type)
        {
            case "expand": // small size: hover opens it like a dynamic island
                var on = msg.GetProperty("on").GetBoolean();
                if (EffectiveSize != WidgetSize.Small || on == _expanded) break;
                _expanded = on;
                Place();
                if (on) Post(new { type = "expanded", value = true });
                break;
            case "menu": _app.ShowWidgetMenu(); break;
            case "modes": _app.ShowModeMenu(ElementRect(msg)); break;
            case "fix": _app.ShowLyricsFix(ElementRect(msg)); break;
            case "hide": _app.HideWidget(); break;
            case "cover": _app.ShowHome(); break;
            case "resize": // dragging the card's edge: +1 bigger, -1 smaller
                if (S.WidgetLocked || _cScreen != null) break;
                var dir = msg.GetProperty("dir").GetInt32();
                var next = (int)S.WidgetSize + Math.Sign(dir);
                if (next is >= 0 and <= 2) { SetSize((WidgetSize)next); _app.PushLook(); }
                break;
            case "rects": TourRects = msg.Clone(); break;
            case "fps": _fps?.TrySetResult(msg.GetProperty("value").GetInt32()); break;
        }
    }

    /// <summary>Screen rectangle (physical px) of a page element the page told us about.</summary>
    public Native.RECT? ElementRect(JsonElement msg)
    {
        if (!msg.TryGetProperty("rect", out var r) || r.GetArrayLength() != 4) return null;
        var win = WindowRect();
        var sc = Scale;
        return new Native.RECT
        {
            Left = win.Left + (int)Math.Round(r[0].GetDouble() * sc),
            Top = win.Top + (int)Math.Round(r[1].GetDouble() * sc),
            Right = win.Left + (int)Math.Round((r[0].GetDouble() + r[2].GetDouble()) * sc),
            Bottom = win.Top + (int)Math.Round((r[1].GetDouble() + r[3].GetDouble()) * sc),
        };
    }

    /// <summary>Where the card, cover, mode button and edge are (for the tour), as the page last reported.</summary>
    public JsonElement? TourRects { get; private set; }

    protected override void OnMoved()
    {
        if (_cScreen != null) return; // C's spot is automatic
        var rect = WindowRect();
        var pad = (int)Math.Round(Pad * Scale);
        S.WidgetRight = rect.Right - pad;
        S.WidgetBottom = rect.Bottom - pad;
        FlowSettings.Save();
    }

    protected override void OnCaptionRightClick() => _app.ShowWidgetMenu();

    TaskCompletionSource<int>? _fps;

    /// <summary>How many frames per second the widget really draws (counted by the page for 1 s).</summary>
    public async Task<int?> MeasureFpsAsync()
    {
        if (!IsShown) return null;
        _fps = new TaskCompletionSource<int>();
        Post(new { type = "measure" });
        try { return await _fps.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { return null; }
    }
}
