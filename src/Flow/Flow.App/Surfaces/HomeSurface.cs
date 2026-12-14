using System.Text.Json;
using Flow.Services;

namespace Flow.Surfaces;

/// <summary>
/// The main menu (mockup "Flow 메인 메뉴"): opens after the launch intro when Flow is started by hand, and from the
/// tray icon. Closing it only hides it; music and widgets keep going.
/// </summary>
internal sealed class HomeSurface : WebSurface
{
    public const double Width = 1240, Height = 812;
    const double Pad = 28; // shadow room around the window card; must match --pad in home.css

    readonly FlowApp _app;
    bool _placed;

    public HomeSurface(FlowApp app) : base("home.html", new SurfaceOptions { AppWindow = true, NoActivate = false }) => _app = app;

    protected override void OnPageReady()
    {
        if (!_placed) { PlaceCentered(Width + Pad * 2, Height + Pad * 2); _placed = true; }
        _app.PushLook();
        _app.PushModes();
        _app.Replay(this);
        _ = _app.LoadFeedAsync();
    }

    protected override void OnDpiChanged() => PlaceCentered(Width + Pad * 2, Height + Pad * 2, Screens.Of(Hwnd));

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (_app.HandlePlayback(type, msg) || _app.HandleCommon(type, msg)) return;
        switch (type)
        {
            case "close":
            case "minimize":
                Hide();
                break;
            case "refreshFeed":
                _ = _app.LoadFeedAsync();
                break;
        }
    }
}
