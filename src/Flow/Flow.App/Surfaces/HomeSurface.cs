using System.Text.Json;
using Flow.Services;

namespace Flow.Surfaces;

/// <summary>
/// The main menu (mockup "Flow 메인 메뉴"): opens after the launch intro when Flow is started by hand,
/// and from the tray icon. Closing it only hides it; music and widgets keep going.
/// </summary>
internal sealed class HomeSurface : WebSurface
{
    public const double Width = 1240, Height = 812;
    const double Pad = 24; // shadow room around the window card; must match --pad in home.css

    readonly FlowApp _app;
    bool _placed;
    int _searchToken;

    public HomeSurface(FlowApp app) : base("home.html", topmost: false, appWindow: true) => _app = app;

    protected override void OnPageReady()
    {
        PlaceCentered(Width + Pad * 2, Height + Pad * 2);
        _placed = true;
        var s = FlowSettings.Current;
        Post(new { type = "widgetLook", size = s.WidgetSize, style = s.WidgetStyle });
        _app.PushModes();
        _app.Replay(this);
    }

    public new void BringToFront()
    {
        if (!_placed) PlaceCentered(Width + Pad * 2, Height + Pad * 2);
        base.BringToFront();
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (_app.HandlePlayback(type, msg)) return;
        string? Str(string k) => msg.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        switch (type)
        {
            case "close":
            case "minimize":
                Hide();
                break;
            case "search":
                var token = ++_searchToken;
                _ = _app.SearchAsync(Str("q") ?? "", token);
                break;
            case "play":
                _ = _app.Pear.PlayAsync(Str("videoId"), Str("playlistId"));
                break;
            case "mode":
                _app.SetMode(Str("mode") ?? "B");
                break;
            case "auto":
                FlowSettings.Current.AutoMode = msg.GetProperty("value").GetBoolean();
                FlowSettings.Save();
                _app.PushModes();
                break;
            case "widgetStyle":
                if (Enum.TryParse<WidgetStyle>(Str("value"), true, out var style)) { _app.Widget?.SetStyle(style); _app.PushLook(); }
                break;
            case "widgetSize":
                if (Enum.TryParse<WidgetSize>(Str("value"), true, out var size)) { _app.Widget?.SetSize(size); _app.PushLook(); }
                break;
            case "refreshFeed":
                _ = _app.LoadFeedAsync();
                break;
            case "soon":
                Post(new { type = "toast", text = $"{Str("what") ?? "이 기능"}은(는) 다음 업데이트에서 열려요" });
                break;
        }
    }
}
