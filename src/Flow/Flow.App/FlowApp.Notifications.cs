using Flow.Services;
using Flow.Surfaces;

namespace Flow;

// Song toasts, island flyouts and upcoming song notices.
internal sealed partial class FlowApp
{
    /// <summary>Shows a flyout on the island (volume, media, next song, a recognized song) for a moment.</summary>
    void Flash(object message) => FlashWhen(message, null);

    async void FlashWhen(object message, Func<bool>? relevant)
    {
        if (_captionOnly) return;
        var screen = FlyoutScreen();
        if (!Screens.Available || Reserved(screen)) return; // never over a game
        if (S.HiddenAll) return;
        if (await ReadyAsync(Island) is not { } isl || _captionOnly || S.HiddenAll || !Screens.Available) return;
        screen = FlyoutScreen();
        if (!Reserved(screen) && (relevant == null || relevant()))
        {
            isl.Flash(message, screen);
            if (isl.Persistent) FlashCopies(message);
        }
    }

    void OnMediaKey(MediaKeys.Key key)
    {
        if (key is MediaKeys.Key.VolumeUp or MediaKeys.Key.VolumeDown or MediaKeys.Key.VolumeMute)
            SystemInput("mediaKeys", key.ToString());
        if (!S.MediaFlyout) return;
        if (key is MediaKeys.Key.Next or MediaKeys.Key.Previous or MediaKeys.Key.PlayPause or MediaKeys.Key.Stop)
            Flash(new { type = "flash", kind = "media", ms = 3000 });
    }

    void OnSpeakerVolume()
    {
        Log.Write($"volume system changed {MixAt(Environment.TickCount64)}");
        if (!S.MediaFlyout || DateTime.UtcNow < _speakerQuietUntil) return;
        var v = Audio.SpeakerVolume();
        Flash(new { type = "flash", kind = "volume", source = "system", level = v?.Level, muted = v?.Muted });
    }

    /// <summary>YouTube's small list thumbnails ask for 60 px; the same picture at a size that stays sharp.</summary>
    static string BiggerThumb(string url) =>
        System.Text.RegularExpressions.Regex.Replace(url, @"=w\d+-h\d+", "=w240-h240");

    bool CanShowNext(TrackContext track)
    {
        var now = Media.Current;
        if (_captionOnly || !Current(track) || !S.UpNext || _applied == "D" || S.HiddenAll || _sleepEndOfSong ||
            !now.IsPear || !now.Playing || now.DurationMs < 30000) return false;
        return now.DurationMs - Media.PositionNow() is > 0 and <= 11000;
    }

    sealed record NextBanner(PearClient.SongRef Song, long Until);

    // A cold or recovering widget can miss the first post. Never extend the
    // banner past its original expiry or into a different playback.
    void SendBanner(WebSurface surface, TrackContext track)
    {
        if (track.Banner is not { } banner || !CanShowNext(track)) return;
        var ms = Math.Min(banner.Until - Environment.TickCount64, Media.Current.DurationMs - Media.PositionNow());
        if (ms <= 0) return;
        var n = banner.Song;
        surface.Post(new { type = "upnext", title = n.Title, artist = n.Artist, image = n.Image, ms });
        track.UpNextShown |= surface.IsShown && surface is not StripSurface { ShowsBanner: false };
    }

    void UpNextTick()
    {
        var track = _track;
        if (_editingQueue || track.UpNextShown || track.UpNextBusy || !CanShowNext(track)) return;
        if (Media.Current.DurationMs - Media.PositionNow() >= 7000) _ = ShowUpNextAsync(track);
    }

    async Task ShowUpNextAsync(TrackContext track)
    {
        var revision = track.QueueRevision;
        track.UpNextBusy = true;
        try
        {
            var n = await Pear.NextSongAsync();
            if (track.QueueRevision != revision || !CanShowNext(track)) return;
            if (n == null || string.IsNullOrEmpty(n.Image))
            {
                var queued = await NextFromQueueAsync();
                if (track.QueueRevision != revision || !CanShowNext(track)) return;
                n ??= queued ?? _nextSong;
                if (queued?.Image is { Length: > 0 } image && n != null && queued.VideoId == n.VideoId) n = n with { Image = image };
            }
            if (n == null || n.VideoId == Media.Current.VideoId || (Media.Current.VideoId == null && Matches(Media.Current, n))) return;
            if (n.Image is { Length: > 0 } small) n = n with { Image = BiggerThumb(small) };
            PrefetchLyrics(n);
            track.Banner = new(n, Environment.TickCount64 + 6000);
            foreach (var screen in new WebSurface?[] { _widget, _strip })
            {
                if (screen is not { IsShown: true, IsReady: true }) continue;
                SendBanner(screen, track);
            }
            if (_island is { Persistent: true, IsShown: true } || !track.UpNextShown)
            {
                var island = await ReadyAsync(Island);
                if (island == null || track.QueueRevision != revision || !CanShowNext(track)) return;
                var screen = FlyoutScreen();
                if (!Screens.Available || Reserved(screen)) return;
                var next = new { type = "flash", kind = "next", title = n.Title, artist = n.Artist, image = n.Image, ms = 5000 };
                island.Flash(next, screen);
                if (island.Persistent) FlashCopies(next);
                track.UpNextShown |= island.IsShown;
            }
            if (track.UpNextShown) Log.Write($"up next: {n.Title}");
        }
        finally { track.UpNextBusy = false; }
    }

    ToastSurface? Toast => _captionOnly ? null : Surface(ref _toast, () => new ToastSurface(this));

    void PopToast()
    {
        // In C the only display belongs to the game, including during focus changes.
        if (_applied == "C" && Screens.All().Count < 2) return;
        if (_island is { Persistent: true, IsShown: true }) { if (S.SongToast) Flash(new { type = "flash", kind = "media", ms = 3200 }); return; }
        if (!Screens.Available || !S.SongToast || S.HiddenAll || _applied == "D") return;
        if (Fullscreen != null && _applied != "C") return; // never over a game
        Screen screen;
        var corner = S.ToastPosition;
        if (_applied == "C")
        {
            if (FreeScreen() is not { } free) return;
            screen = free;
            corner = ToastCorner.BottomLeft; // mockup C: bottom-left of the free monitor
        }
        else screen = _applied == "B" ? WidgetScreen : Screens.Roles().Work;
        Toast?.Pop(screen, corner);
    }
}
