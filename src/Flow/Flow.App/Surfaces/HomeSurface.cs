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

    bool _launching;

    public void ClaimLaunch()
    {
        if (IsShown || IsReady || IsClosed) return;
        // Use the launcher's foreground grant before waiting for WebView2. Keep
        // transparent client space out of hit testing until the first presentation.
        EnsurePlacement();
        _launching = true;
        SetShape([(0, 0, 1, 1, 0)]);
        Native.ShowWindow(Hwnd, 5 /* SW_SHOW */);
        Log.Write($"home: launch foreground={Native.SetForegroundWindow(Hwnd)}");
    }

    protected override void OnShowing()
    {
        EnsurePlacement();
        if (_launching) { SetShape(null); _launching = false; }
        _app.PushUpdateTo(this);
        _app.PushRemoteTo(this);
    }

    public void EnsurePlacement()
    {
        if (_placed || !Screens.Available) return;
        PlaceCentered(Width + Pad * 2, Height + Pad * 2);
        _placed = true;
    }

    public override Native.RECT ContentRect()
    {
        var r = WindowRect();
        var pad = (int)Math.Round(Pad * Math.Min(CssScale, Math.Min(r.Width / 1260d, r.Height / 868d)));
        r.Left += pad; r.Right -= pad;
        r.Top += pad; r.Bottom -= pad;
        return r;
    }

    protected override void OnMessage(string type, JsonElement msg)
    {
        if (type == "openPanel") { _app.TogglePanel("now", from: this); return; }
        // play, lists, 이어서 재생 and 내 음악 (the card beside the modes), the same as the music panel
        if (_app.HandleMusic(this, type, msg)) return;
        if (type.StartsWith("remote", StringComparison.Ordinal)) { _app.HandleRemoteSetup(type, msg); return; }
        if (_app.HandlePlayback(type, msg) || _app.HandleCommon(type, msg)) return;
        switch (type)
        {
            case "close":
            case "minimize":
                Hide();
                break;
        }
    }
}
