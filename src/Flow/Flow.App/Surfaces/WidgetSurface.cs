using System.Text.Json;
using Flow.Services;

namespace Flow.Surfaces;

/// <summary>
/// The player widget (mockup "위젯 4스타일 × 3크기"). The card sits in the bottom-right of the window with
/// a margin for its shadow, so it grows up and to the left when the small size expands on hover.
/// </summary>
internal sealed class WidgetSurface : WebSurface
{
    /// <summary>Space around the card for its shadow, in CSS px. Must match --pad in widget.css.</summary>
    const double Pad = 28;

    public static (double W, double H) CardSize(WidgetSize size) => size switch
    {
        WidgetSize.Small => (340, 84),
        WidgetSize.Large => (420, 520),
        _ => (400, 236),
    };

    readonly FlowApp _app;
    bool _expanded;

    public WidgetSurface(FlowApp app) : base("widget.html", topmost: true, appWindow: false) => _app = app;

    static FlowSettings S => FlowSettings.Current;

    protected override void OnPageReady()
    {
        PushLook();
        Place();
        _app.Replay(this);
    }

    /// <summary>Bottom-right corner of the card in physical px (saved, or 28px in from the work area corner).</summary>
    (int Right, int Bottom) Anchor()
    {
        if (S.WidgetRight is int r && S.WidgetBottom is int b)
        {
            // Keep it on a screen that still exists.
            var info = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
            if (Native.GetMonitorInfo(Native.MonitorFromPoint(new Native.POINT { X = r - 10, Y = b - 10 }, 0), ref info)) return (r, b);
        }
        var (_, work) = Native.PrimaryMonitor();
        var inset = (int)Math.Round(28 * Scale);
        return (work.Right - inset, work.Bottom - inset);
    }

    public void Place()
    {
        var (r, b) = Anchor();
        var (w, h) = CardSize(_expanded ? WidgetSize.Normal : S.WidgetSize);
        var pad = (int)Math.Round(Pad * Scale);
        PlaceBottomRight(r + pad, b + pad, w + Pad * 2, h + Pad * 2);
    }

    public void PushLook() => Post(new { type = "look", size = S.WidgetSize, style = S.WidgetStyle });

    public void SetSize(WidgetSize size)
    {
        var before = CardSize(_expanded ? WidgetSize.Normal : S.WidgetSize);
        S.WidgetSize = size;
        FlowSettings.Save();
        _expanded = false;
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

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (_app.HandlePlayback(type, msg)) return;
        switch (type)
        {
            case "expand": // small size: hover opens it like a dynamic island
                var on = msg.GetProperty("on").GetBoolean();
                if (S.WidgetSize != WidgetSize.Small || on == _expanded) break;
                _expanded = on;
                Place();
                if (on) Post(new { type = "expanded", value = true });
                break;
            case "menu": _app.ShowWidgetMenu(); break;
            case "modes":
            case "cover": _app.ShowHome(); break;
            case "hide":
                Hide();
                S.WidgetVisible = false;
                S.Mode = "D";
                FlowSettings.Save();
                _app.PushModes();
                break;
            case "fps": _fps?.TrySetResult(msg.GetProperty("value").GetInt32()); break;
        }
    }

    protected override void OnMoved() => SaveAnchor();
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

    void SaveAnchor()
    {
        if (!Native.GetWindowRect(Hwnd, out var rect)) return;
        var pad = (int)Math.Round(Pad * Scale);
        S.WidgetRight = rect.Right - pad;
        S.WidgetBottom = rect.Bottom - pad;
        FlowSettings.Save();
    }
}
