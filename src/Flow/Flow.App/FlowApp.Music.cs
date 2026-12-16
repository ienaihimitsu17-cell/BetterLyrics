using System.Text.Json;
using Flow.Music;
using Flow.Services;
using Flow.Services.Lyrics;
using Flow.Surfaces;

namespace Flow;

// Listening history, home feed, queue, recommendations, library and search.
internal sealed partial class FlowApp
{
    MusicPage? _homePage;

    /// <summary>Cards under "바로 듣기": where you left off, liked songs, a mix, and a mood for this time of day.</summary>
    int _feedTries;
    object? _feed;
    bool _loadingFeed;

    void ShowFeed(HomeSurface home)
    {
        if (_feed != null) home.Post(_feed);
        if (_homePage != null) SendShelves(home);
        else if (!_loadingFeed) _ = LoadFeedAsync();
    }

    public async Task LoadFeedAsync()
    {
        if (_loadingFeed || (_home is not { IsShown: true } && _panel is not { IsShown: true })) return;
        _loadingFeed = true;
        try { await FetchFeedAsync(); }
        finally { _loadingFeed = false; }
    }

    int _playRequest;

    public async Task PlayItemAsync(WebSurface sender, JsonElement msg)
    {
        string? Id(string key) => msg.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var request = ++_playRequest;
        var ok = await Pear.PlayAsync(Id("videoId"), Id("playlistId"));
        if (request == _playRequest && sender.IsShown && !sender.IsClosed)
            sender.Post(new { type = "toast", text = ok ? "재생을 요청했어요" : "Pear에 재생을 요청하지 못했어요" });
    }

    async Task FetchFeedAsync()
    {
        var cards = new List<object>();
        var cont = _continueFrom ?? S.LastSong;
        cards.Add(cont != null
            ? new { id = "continue", title = cont.Title, sub = cont.Artist, image = cont.Image, videoId = (string?)cont.VideoId, playlistId = (string?)null, art = "continue" }
            : new { id = "continue", title = "이어서 듣기", sub = "Pear에서 한 곡 들으면 여기 생겨요", image = (string?)null, videoId = (string?)null, playlistId = (string?)null, art = "continue" });
        cards.Add(new { id = "liked", title = "좋아요 표시한 곡", sub = "누르면 곡 목록 · ▶ 전체 재생", image = (string?)null, videoId = (string?)null, playlistId = (string?)"LM", art = "liked", browseId = "VLLM" });
        var (moodWord, moodQuery) = DateTime.Now.Hour switch
        {
            < 5 => ("새벽", "새벽 감성 플레이리스트"),
            < 11 => ("아침", "아침 상쾌한 플레이리스트"),
            < 17 => ("오후", "나른한 오후 플레이리스트"),
            < 21 => ("저녁", "저녁 감성 플레이리스트"),
            _ => ("밤", "밤 감성 플레이리스트"),
        };
        cards.Add(new { id = "mix", title = "오늘의 믹스", sub = "불러오는 중…", image = (string?)null, videoId = (string?)null, playlistId = (string?)null, art = "mix" });
        cards.Add(new { id = "mood", title = $"{moodWord} 감성", sub = "불러오는 중…", image = (string?)null, videoId = (string?)null, playlistId = (string?)null, art = "mood-" + moodWord });
        _feed = new { type = "feed", cards };
        if (_home is { IsShown: true }) _home.Post(_feed);

        MusicItem? mix = null, mood = null;
        MusicPage? homePage = null;
        try
        {
            var home = homePage = await Pear.BrowseAsync("FEmusic_home");
            var playlists = home?.Shelves.SelectMany(s => s.Items).Where(i => i.PlaylistId != null && i.Kind is MusicItemKind.Playlist or MusicItemKind.Album).ToList() ?? [];
            mix = playlists.FirstOrDefault(i => i.Title.Contains("믹스") || i.Title.Contains("Mix", StringComparison.OrdinalIgnoreCase)) ?? playlists.FirstOrDefault();
            var found = await Pear.SearchAsync(moodQuery);
            mood = found?.Shelves.SelectMany(s => s.Items).FirstOrDefault(i => i.Kind == MusicItemKind.Playlist && i.PlaylistId != null);
        }
        catch (Exception ex) { Log.Write($"feed failed: {ex.Message}"); }

        if (homePage != null || _feedTries >= 20) PostShelves(homePage); // otherwise keep the loading placeholders
        // Pear may still be starting (Flow starts it): ask again until its home page answers.
        if (homePage == null && _feedTries++ < 20) UiThread.After(TimeSpan.FromSeconds(4), () => _ = LoadFeedAsync());
        else if (homePage != null) _feedTries = 0;

        cards[2] = mix != null
            ? new { id = "mix", title = mix.Title, sub = string.IsNullOrEmpty(mix.Byline) ? "Pear 추천" : mix.Byline, image = (string?)null, videoId = (string?)null, playlistId = mix.PlaylistId, art = "mix", browseId = (string?)(mix.BrowseId ?? "VL" + mix.PlaylistId) }
            : new { id = "mix", title = "오늘의 믹스", sub = "Pear에 연결되면 추천이 와요", image = (string?)null, videoId = (string?)null, playlistId = (string?)null, art = "mix", browseId = (string?)null };
        cards[3] = mood != null
            ? new { id = "mood", title = $"{moodWord} 감성", sub = mood.Title, image = (string?)null, videoId = (string?)null, playlistId = mood.PlaylistId, art = "mood-" + moodWord, browseId = (string?)(mood.BrowseId ?? "VL" + mood.PlaylistId) }
            : new { id = "mood", title = $"{moodWord} 감성", sub = "Pear에 연결되면 추천이 와요", image = (string?)null, videoId = (string?)null, playlistId = (string?)null, art = "mood-" + moodWord, browseId = (string?)null };
        _feed = new { type = "feed", cards };
        if (_home is { IsShown: true }) _home.Post(_feed);
    }

    /// <summary>YouTube Music's own home rows (빠른 선곡, 다시 듣기, 자주 듣는 음악 …) under 바로 듣기.</summary>
    void PostShelves(MusicPage? page)
    {
        _homePage = page ?? _homePage;
        if (_home is { IsShown: true }) SendShelves(_home, page);
        if (_panel is { IsShown: true }) SendShelves(_panel, page);
    }

    public void SendShelves(WebSurface to) => SendShelves(to, _homePage);

    void SendShelves(WebSurface to, MusicPage? page)
    {
        var shelves = (page?.Shelves ?? [])
            .Where(sh => !string.IsNullOrWhiteSpace(sh.Title) && sh.Items.Any(i => i.CanPlay || i.BrowseId != null))
            .Take(6)
            .Select(sh => new
            {
                title = sh.Title,
                items = sh.Items.Where(i => i.CanPlay || i.BrowseId != null).Take(14).Select(ItemJson).ToArray(),
            })
            .ToArray();
        to.Post(new { type = "shelves", shelves, error = page == null });
    }

    /// <summary>Saves Pear's current song (with its id) for "이어서 듣기", and sends what plays next.</summary>
    const int MaxRecent = 50;

    /// <summary>최근 들은 곡 for the music panel's 내 음악.</summary>
    public void SendRecent(WebSurface to) =>
        to.Post(new { type = "recent", items = S.RecentSongs.Select(r => new { title = r.Title, sub = r.Artist, image = r.Image, videoId = r.VideoId }).ToArray() });

    async Task RememberSongAsync(TrackContext track, PearClient.SongRef song)
    {
        await Task.Delay(1500);
        if (!Current(track)) return;
        S.LastSong = new RecentSong(song.VideoId, song.Title, song.Artist, song.Image);
        S.RecentSongs.RemoveAll(r => r.VideoId == song.VideoId);
        S.RecentSongs.Insert(0, S.LastSong);
        if (S.RecentSongs.Count > MaxRecent) S.RecentSongs.RemoveRange(MaxRecent, S.RecentSongs.Count - MaxRecent);
        FlowSettings.Save();
        if (_panel is { IsShown: true }) SendRecent(_panel);
    }

    async Task RefreshNextAsync(TrackContext track)
    {
        var revision = track.QueueRevision;
        // Queue and like-state don't need the current recording's video id.
        await Task.Delay(1500);
        if (!Current(track) || revision != track.QueueRevision) return;
        var next = await Pear.NextSongAsync();
        if (!Current(track) || revision != track.QueueRevision) return;
        next ??= await NextFromQueueAsync();
        if (!Current(track) || revision != track.QueueRevision) return;
        _nextSong = next;
        PrefetchLyrics(next);
        if (_home is { IsShown: true }) _home.Post(NextMessage());
    }

    object NextMessage() => new { type = "next", title = _nextSong?.Title, artist = _nextSong?.Artist, image = _nextSong?.Image };

    /// <summary>The song after the current one in Pear's queue.</summary>
    async Task<PearClient.SongRef?> NextFromQueueAsync()
    {
        var q = await Pear.QueueAsync(Media.Current.VideoId);
        return QueuedNext(q);
    }

    static PearClient.SongRef? QueuedNext(List<MusicItem>? q)
    {
        if (q is not { Count: > 0 }) return null;
        var cur = q.FindIndex(i => i.IsCurrent);
        var n = cur >= 0 && cur + 1 < q.Count ? q[cur + 1] : null;
        return n?.VideoId is { } id ? new PearClient.SongRef(id, n.Title, n.Artist ?? "", n.ThumbnailUrl, null, n.Duration) : null;
    }

    void PrefetchLyrics(PearClient.SongRef? next)
    {
        if (!Media.Current.IsPear || next == null || next.VideoId == Media.Current.VideoId) return;
        Lyrics.Prefetch(NowPlaying.Empty with
        {
            Title = next.Title, Artist = next.Artist, DurationMs = DurationMs(next), VideoId = next.VideoId, IsPear = true,
        });
    }

    /// <summary>Panel opened: queue, related and (if not loaded yet) YouTube Music home.</summary>
    public void RefreshPanel(PanelSurface p)
    {
        _ = SendQueueAsync(p);
        _ = SendRelatedAsync(p);
        if (_homePage != null) SendShelves(p);
        else _ = LoadFeedAsync();
    }

    bool _editingQueue;

    Task<PearClient.WatchInfo?> WatchAsync(TrackContext track, string id) =>
        track.Watch ??= Pear.WatchNextAsync(id);

    // Pear's signed-in next page can supply a better seed than the generic
    // song radio. Neither is a promise about the live player queue.
    async Task<List<MusicItem>> LoadRadioAsync(TrackContext track, string id, string? preview)
    {
        try
        {
            var watch = await WatchAsync(track, id);
            if (watch == null || !Current(track)) return [];
            var playlist = preview ?? watch.Preview ?? "RDAMVM" + id;
            var rows = await Pear.RadioAsync(id, playlist, watch.Direct, track.Lifetime.Token);
            if (!Current(track)) return [];
            Log.Write($"queue: radio via {(watch.Direct ? "web" : "Pear")} preview={preview != null || watch.Preview != null} rows={rows.Count}");
            return rows;
        }
        catch (OperationCanceledException) { return []; }
        catch (Exception) { Log.Write("queue: radio unavailable"); return []; }
    }

    public async Task SendQueueAsync(WebSurface to)
    {
        if (_editingQueue) return;
        var track = _track;
        var request = ++track.QueueRequest;
        var now = Media.Current;
        bool Live() => to.IsShown && Current(track) && request == track.QueueRequest;
        var info = await Pear.QueueInfoAsync(now.VideoId);
        if (!Live()) return;
        var q = info?.Items ?? [];
        PrefetchLyrics(QueuedNext(q));

        // Queue edits and tab changes re-filter the same result. Keep suggestions
        // out of the physical index space used to move, play and remove rows.
        Task<List<MusicItem>>? radio = null;
        if (info is { AutoPlaying: true } && now.IsPear && now.VideoId is { Length: > 0 } id &&
            q.FirstOrDefault(i => i.IsCurrent)?.VideoId == id)
        {
            radio = info.Automix != null ? Task.FromResult(info.Automix)
                : track.Radio ??= LoadRadioAsync(track, id, info.Preview);
        }
        to.Post(new
        {
            type = "queue", playback = track.Playback, request,
            error = info == null, loading = radio is { IsCompleted: false },
            items = q.Select(i => new
            {
                title = i.Title, sub = i.Artist, image = i.ThumbnailUrl, videoId = i.VideoId, duration = i.Duration,
                index = i.QueueIndex, current = i.IsCurrent,
            }).ToArray(),
        });
        if (radio == null) return;
        var rows = await radio;
        if (!Live()) return;
        var seen = q.Select(i => i.VideoId).ToHashSet();
        var items = rows.Where(i => !i.IsCurrent && !string.IsNullOrWhiteSpace(i.VideoId) &&
                !string.IsNullOrWhiteSpace(i.Title) && seen.Add(i.VideoId))
            .Take(12).Select(i => new { title = i.Title, sub = i.Artist, image = i.ThumbnailUrl,
                videoId = i.VideoId, duration = i.Duration }).ToArray();
        to.Post(new { type = "automix", playback = track.Playback, request, suggested = info!.Automix == null, items });
    }

    // A new playback or a refresh while the dialog was open invalidates its indices.
    public bool QueueStillCurrent(WebSurface to, long playback, int request)
    {
        if (Current(_track) && _track.Playback == playback && _track.QueueRequest == request) return true;
        to.Post(new { type = "toast", text = "대기열이 바뀌었어요. 다시 확인해 주세요." });
        _ = SendQueueAsync(to);
        return false;
    }

    public async Task QueueActionAsync(WebSurface to, Func<Task<bool>> action, string? success = null)
    {
        // Replaying a pending index after a shuffle could remove a different song.
        if (_editingQueue)
        {
            to.Post(new { type = "toast", text = "대기열을 바꾸는 중이에요. 잠시 후 다시 시도해 주세요." });
            return;
        }
        // An earlier read can arrive during the edit and unlock obsolete indices.
        var track = _track;
        ++track.QueueRequest;
        _editingQueue = true;
        try
        {
            var ok = false;
            try { ok = await action(); } catch (Exception) { }
            if (!ok) to.Post(new { type = "toast", text = "Pear가 그 요청을 받지 않았어요" });
            else if (success != null) to.Post(new { type = "toast", text = success });
            if (ok && Current(track))
            {
                ++track.QueueRevision;
                track.Banner = null;
                track.UpNextShown = false;
                _nextSong = null;
                Lyrics.ForgetNext();
                if (_home is { IsShown: true }) _home.Post(NextMessage());
                Broadcast(new { type = "clearNext" });
                _ = RefreshNextAsync(track);
            }
            await Task.Delay(350);
        }
        finally { _editingQueue = false; }
        if (_panel is { IsShown: true }) await SendQueueAsync(_panel);
    }

    /// <summary>"이 곡에서 이어지는": a radio from this song, the artist's songs, related music.</summary>
    public async Task SendRelatedAsync(WebSurface to)
    {
        var track = _track;
        var request = ++track.RelatedRequest;
        var now = Media.Current;
        var song = track.Info;
        if (!to.IsShown || !Current(track)) return;
        if (song == null) { to.Post(new { type = "related", chips = Array.Empty<object>() }); return; }
        var chips = new List<object>
        {
            new { kind = "radio", title = "비슷한 곡 라디오", image = song.Image, videoId = (string?)song.VideoId, playlistId = (string?)("RDAMVM" + song.VideoId), browseId = (string?)null },
        };
        try
        {
            if (await WatchAsync(track, song.VideoId) is { } wn)
            {
                if (wn.Artist != null) chips.Add(new { kind = "artist", title = $"{LyricsConvert.MainArtist(now.Artist)} 노래", image = song.Image, videoId = (string?)null, playlistId = (string?)null, browseId = (string?)wn.Artist });
                if (wn.Related != null) chips.Add(new { kind = "related", title = "관련 음악", image = song.Image, videoId = (string?)null, playlistId = (string?)null, browseId = (string?)wn.Related });
            }
        }
        catch (Exception) { }
        if (to.IsShown && Current(track) && request == track.RelatedRequest) to.Post(new { type = "related", chips });
    }

    /// <summary>내 음악: liked songs, saved playlists and albums.</summary>
    Task? _library;
    WebSurface? _libraryTarget;
    public Task SendLibraryAsync(WebSurface to)
    {
        if (_libraryTarget == to && _library is { IsCompleted: false }) return _library;
        _libraryTarget = to;
        return _library = LoadLibraryAsync(to);
    }

    async Task LoadLibraryAsync(WebSurface to)
    {
        var pl = Pear.BrowseAsync("FEmusic_liked_playlists");
        var al = Pear.BrowseAsync("FEmusic_liked_albums");
        MusicPage? p = null, a = null;
        try { p = await pl; } catch (Exception) { }
        try { a = await al; } catch (Exception) { }
        if (_libraryTarget != to) return;
        _libraryTarget = null;
        if (to.IsClosed) return;
        object[] Items(MusicPage? page) => page?.Shelves.SelectMany(sh => sh.Items)
            .Where(i => i.BrowseId != null && i.BrowseId != "VLLM" && i.PlaylistId != "LM").Take(60).Select(ItemJson).ToArray() ?? [];
        to.Post(new { type = "library", playlists = Items(p), albums = Items(a), error = p == null && a == null });
        SendRecent(to);
    }

    static object ItemJson(MusicItem i) => new
    {
        title = i.Title,
        sub = string.IsNullOrEmpty(i.Byline) ? i.Subtitle : i.Byline,
        image = i.ThumbnailUrl,
        videoId = i.VideoId,
        playlistId = i.PlaylistId,
        browseId = i.BrowseId,
        kind = i.Kind switch { MusicItemKind.Song => "song", MusicItemKind.Album => "album", MusicItemKind.Playlist => "playlist", MusicItemKind.Artist => "artist", _ => "other" },
        duration = i.Duration,
    };

    /// <summary>Songs of a playlist/album (좋아요 표시한 곡, a mix …) so one can be picked.</summary>
    public async Task OpenListAsync(WebSurface to, string browseId, string? title, string? playlistId, string? continuation, string? requestId)
    {
        var page = await Pear.BrowseAsync(browseId, continuation: continuation);
        var items = page?.Shelves.SelectMany(sh => sh.Items).Where(i => i.VideoId != null).Select(ItemJson).ToArray() ?? [];
        to.Post(new
        {
            type = "list", requestId, continuation, next = page?.Continuation,
            browseId,
            title = page?.Header?.Title is { Length: > 0 } t ? t : title ?? "",
            sub = page?.Header?.Subtitle ?? "",
            image = page?.Header?.ThumbnailUrl,
            playlistId = playlistId ?? (browseId.StartsWith("VL") ? browseId[2..] : null)
                ?? page?.Header?.Play?.PlaylistId ?? page?.Shelves.FirstOrDefault()?.PlayAll?.PlaylistId,
            items,
            error = page == null,
        });
    }

    // Each search box has one pending query. Neither box supersedes the other
    // or the independent home recommendation request.
    readonly Dictionary<bool, CancellationTokenSource> _searches = new();

    void CancelSearch(bool panel)
    {
        if (_searches.Remove(panel, out var previous)) previous.Cancel();
    }

    public async Task SearchAsync(string query, string? requestId = null, bool panel = false)
    {
        CancelSearch(panel);
        if (string.IsNullOrWhiteSpace(query)) return;
        using var search = _searches[panel] = new CancellationTokenSource();
        MusicPage? page;
        try { page = await Pear.SearchAsync(query, ct: search.Token); }
        catch (OperationCanceledException) when (search.IsCancellationRequested) { return; }
        finally { if (!search.IsCancellationRequested) _searches.Remove(panel); }
        if (search.IsCancellationRequested) return;
        var items = page?.Shelves.SelectMany(s => s.Items)
            .Where(i => i.CanPlay)
            .Take(12)
            .Select(i => new
            {
                title = i.Title,
                sub = i.Byline,
                image = i.ThumbnailUrl,
                videoId = i.VideoId,
                playlistId = i.Kind == MusicItemKind.Song ? null : i.PlaylistId,
                kind = i.Kind switch { MusicItemKind.Song => "노래", MusicItemKind.Album => "앨범", MusicItemKind.Playlist => "재생목록", MusicItemKind.Artist => "아티스트", _ => "" },
                duration = i.Duration,
            })
            .ToArray() ?? [];
        // Home and panel can search for the same text concurrently. Only the requesting page accepts the reply.
        var reply = new { type = "results", requestId, query, items, error = page == null };
        _home?.Post(reply);
        _panel?.Post(reply);
    }
}
