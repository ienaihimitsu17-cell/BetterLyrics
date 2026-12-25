using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// Broadcasts and replay of the latest player, theme and mode state to visible pages.
internal sealed partial class FlowApp
{
    void Broadcast(object message)
    {
        foreach (var s in Live) if (s.Rendering) s.Post(message);
        _remote?.Broadcast(message);
    }

    // Only the pages with a lyrics engine need the (potentially large) word timings.
    static bool UsesLyrics(WebSurface s) => s is WidgetSurface or StripSurface or IslandSurface or CaptionSurface
        or PanelSurface or HomeSurface or StageSurface or LyricsWindowSurface or CaptionEditSurface;

    void Replay(WebSurface surface)
    {
        _startFailures.Remove(surface.GetType());
        if (WebSurface.LoadedEnvironment is { } env) Meter.Attach(env);
        if (!_prewarmScheduled && !_budget.Constrained)
        {
            _prewarmScheduled = true;
            UiThread.After(TimeSpan.FromSeconds(4), () => _ = PrewarmAsync());
        }
        surface.Post(ThemeMessage());
        surface.Post(ModesMessage());
        if (_lastSongMessage != null) surface.Post(_lastSongMessage);
        if (surface is WidgetSurface or StripSurface) SendBanner(surface, _track);
        if (_lyrics != null && UsesLyrics(surface) && surface.LyricsVersion != _lyricsVersion)
        {
            surface.Post(_lastLyricsMessage ??= LyricsMessage(_lyrics));
            surface.LyricsVersion = _lyricsVersion;
        }
        if (_lastVolumeMessage != null) surface.Post(_lastVolumeMessage);
        if (_lastLikedMessage != null) surface.Post(_lastLikedMessage);
        if (surface is StageSurface) UpdateStageReactive();
        if (surface is HomeSurface home)
        {
            home.Post(NextMessage());
            ShowFeed(home);
        }
        if (surface is PanelSurface)
        {
            surface.Post(PanelConnection());
            surface.Post(SleepMessage());
            surface.Post(new { type = "recognizing", value = _recognizing });
            if (_found is { } song)
                surface.Post(new { type = "found", title = song.Title, artist = song.Artist, image = song.Image, replay = true });
            SendRecent(surface);
        }
    }

    object ThemeMessage() => new
    {
        type = "theme",
        style = S.WidgetStyle,
        size = S.WidgetSize,
        mood = S.Mood,
        appearance = S.Appearance,
        cover = S.CoverSlot,
        align = S.LyricsAlign,
        textSize = S.LyricsTextSize,
        blur = S.BlurPercent,
        opacity = S.OpacityPercent,
        radius = S.CornerRadius,
        translation = S.ShowTranslation,
        romanization = S.ShowRomanization,
        locked = S.WidgetLocked,
        hints = S.Hints,
    };

    public void PushLook()
    {
        _widget?.PushLook();
        Broadcast(ThemeMessage());
    }

    object ModesMessage() => new
    {
        type = "modes", mode = S.Mode, auto = S.AutoMode, desired = _desired, hidden = S.HiddenAll,
        locked = S.WidgetLocked, widgetClosed = S.WidgetClosed,
        modeKeys = "ABCD".ToDictionary(k => k.ToString(), k =>
            _hotkeys?.Failed.Contains("mode" + k) == true ? "" : S.Hotkeys.GetValueOrDefault("mode" + k, "")),
    };

    public void PushModes() => Broadcast(ModesMessage());
}
