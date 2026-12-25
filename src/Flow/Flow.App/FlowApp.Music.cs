using System.Text.Json;
using Flow.Music;
using Flow.Services;
using Flow.Services.Lyrics;
using Flow.Surfaces;

namespace Flow;

// Listening history, home feed, queue, recommendations, library and search.
internal sealed partial class FlowApp
{
    readonly HomeRecommendations _recommendations = new();
    MusicPage? _homePage;

    int _feedTries;
    object? _feed;
    CancellationTokenSource? _feedLoad;
    int _feedVersion;
    bool _refreshingFeed;

    void ShowFeed(HomeSurface home)
    {
        if (_feed != null) home.Post(_feed);
        SendShelves(home);
    }

    void FeedBusy(bool value)
    {
        _refreshingFeed = value;
        var message = new { type = "feedBusy", value };
        if (_home is { IsShown: true }) _home.Post(message);
        if (_panel is { IsShown: true }) _panel.Post(message);
    }

    public async Task LoadFeedAsync(IPageSink? requester = null)
    {
        var refresh = requester != null;
        if (_quitting || (_home is not { IsShown: true } && _panel is not { IsShown: true })) return;
        if (!refresh && (_feedLoad != null || _homePage != null)) return;

        // Home and the panel share a feed. Supersede even an automatic retry,
        // and invalidate its delayed callbacks before cancelling the HTTP call.
        var version = ++_feedVersion;
        _feedLoad?.Cancel();
        using var load = _feedLoad = new CancellationTokenSource();
        if (refresh) FeedBusy(true);
        if (_feed == null) _ = LoadCardsAsync(null, loading: true);
        MusicPage? page = null, extra = null;
        string? alternative = null;
        try
        {
            if (refresh)
            {
                await Task.Delay(150, load.Token);
                load.CancelAfter(TimeSpan.FromSeconds(16));
            }
            page = await Pear.BrowseAsync("FEmusic_home", refresh: refresh, ct: load.Token);
            if (refresh && page != null && _recommendations.Alternative(page) is { } option)
            {
                alternative = option.Token != null ? "continuation" : "chip";
                // Bound optional discovery. A slow mood must not lose the
                // freshly fetched home rows or hold the spinner indefinitely.
                load.CancelAfter(TimeSpan.FromSeconds(3));
                extra = await Pear.BrowseAsync("FEmusic_home", option.Params, option.Token, refresh: true, ct: load.Token);
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex) { Log.Write($"feed failed: {ex.GetType().Name}"); }
        if (_quitting || version != _feedVersion) return;
        _feedLoad = null;
        if (refresh) FeedBusy(false);

        if (refresh && (page == null || !HomeRecommendations.HasRows(page)))
        {
            Log.Write($"feed refresh #{version}: {(page == null ? "failed" : "empty")} kept={_homePage != null}");
            if (_homePage == null)
            {
                PostShelves(null);
                _ = LoadCardsAsync(null);
            }
            if (requester is { IsShown: true }) requester.Post(new { type = "toast", text = "추천을 새로 받지 못했어요. 잠시 후 다시 시도해 주세요." });
            return;
        }

        var first = _homePage == null;
        if (page != null)
        {
            var visible = _recommendations.Select(page, extra, alternative != null);
            var same = _homePage != null && HomeRecommendations.Same(_homePage, visible);
            if (refresh)
                Log.Write($"feed refresh #{version}: rows={visible.Shelves.Count} extra={alternative ?? "none"} received={extra != null} same={same}");
            if (same && requester is { IsShown: true })
                requester.Post(new { type = "toast", text = "아직 새로운 추천이 없어요." });
            PostShelves(visible);
        }
        else if (_feedTries >= 20) PostShelves(null);
        if (page == null && _feedTries++ < 20)
            UiThread.After(TimeSpan.FromSeconds(4), () =>
            {
                if (version == _feedVersion) _ = LoadFeedAsync();
            });
        else
        {
            _feedTries = 0;
            if (first) _ = LoadCardsAsync(page);
        }
    }

    int _playRequest;

    public async Task PlayItemAsync(IPageSink sender, JsonElement msg)
    {
        string? Id(string key) => msg.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var request = ++_playRequest;
        var ok = await Pear.PlayAsync(Id("videoId"), Id("playlistId"));
        if (request == _playRequest && sender.IsShown && !sender.IsClosed)
            sender.Post(new { type = "toast", text = ok ? "재생을 요청했어요" : "Pear에 재생을 요청하지 못했어요" });
    }

    // Mood search shares Pear's serial search channel. It must never delay
    // the recommendation rows or run on every refresh of those rows.
    async Task LoadCardsAsync(MusicPage? home, bool loading = false)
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
        if (loading)
        {
            cards.Add(new { id = "mix", title = "오늘의 믹스", sub = "불러오는 중…", image = (string?)null, videoId = (string?)null, playlistId = (string?)null, art = "mix" });
            cards.Add(new { id = "mood", title = $"{moodWord} 감성", sub = "불러오는 중…", image = (string?)null, videoId = (string?)null, playlistId = (string?)null, art = "mood-" + moodWord });
            _feed = new { type = "feed", cards };
            if (_home is { IsShown: true }) _home.Post(_feed);
            return;
        }

        MusicItem? mix = null, mood = null;
        try
        {
            var playlists = home?.Shelves.SelectMany(s => s.Items).Where(i => i.PlaylistId != null && i.Kind is MusicItemKind.Playlist or MusicItemKind.Album).ToList() ?? [];
            mix = playlists.FirstOrDefault(i => i.Title.Contains("믹스") || i.Title.Contains("Mix", StringComparison.OrdinalIgnoreCase)) ?? playlists.FirstOrDefault();
            var found = home == null ? null : await Pear.SearchAsync(moodQuery);
            mood = found?.Shelves.SelectMany(s => s.Items).FirstOrDefault(i => i.Kind == MusicItemKind.Playlist && i.PlaylistId != null);
        }
        catch (Exception ex) { Log.Write($"feed failed: {ex.Message}"); }

        if (_quitting) return;
        cards.Add(mix != null
            ? new { id = "mix", title = mix.Title, sub = string.IsNullOrEmpty(mix.Byline) ? "Pear 추천" : mix.Byline, image = (string?)null, videoId = (string?)null, playlistId = mix.PlaylistId, art = "mix", browseId = (string?)(mix.BrowseId ?? "VL" + mix.PlaylistId) }
            : new { id = "mix", title = "오늘의 믹스", sub = "Pear에 연결되면 추천이 와요", image = (string?)null, videoId = (string?)null, playlistId = (string?)null, art = "mix", browseId = (string?)null });
        cards.Add(mood != null
            ? new { id = "mood", title = $"{moodWord} 감성", sub = mood.Title, image = (string?)null, videoId = (string?)null, playlistId = mood.PlaylistId, art = "mood-" + moodWord, browseId = (string?)(mood.BrowseId ?? "VL" + mood.PlaylistId) }
            : new { id = "mood", title = $"{moodWord} 감성", sub = "Pear에 연결되면 추천이 와요", image = (string?)null, videoId = (string?)null, playlistId = (string?)null, art = "mood-" + moodWord, browseId = (string?)null });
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

    public void SendShelves(IPageSink to)
    {
        if (_homePage != null) SendShelves(to, _homePage);
        else if (_feedLoad == null) _ = LoadFeedAsync();
        to.Post(new { type = "feedBusy", value = _refreshingFeed });
    }

    void SendShelves(IPageSink to, MusicPage? page)
    {
        var shelves = (page?.Shelves ?? [])
            .Select(sh => new
            {
                title = sh.Title,
                items = sh.Items.Select(ItemJson).ToArray(),
            })
            .ToArray();
        to.Post(new { type = "shelves", shelves, error = page == null });
    }

    /// <summary>Saves Pear's current song (with its id) for "이어서 듣기", and sends what plays next.</summary>
    const int MaxRecent = 50;

    /// <summary>최근 들은 곡 for the music panel's 내 음악.</summary>
    public void SendRecent(IPageSink to) =>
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
        p.Post(AccountJson());
        _ = SendQueueAsync(p);
        _ = SendRelatedAsync(p);
        SendShelves(p);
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

    /// <summary>Everyone showing the queue: the panel, the main menu's 이어서 재생, the phones.</summary>
    IEnumerable<IPageSink> QueueTargets()
    {
        if (_panel is { IsShown: true }) yield return _panel;
        if (_home is { IsShown: true }) yield return _home;
        if (RemoteSink.IsShown) yield return RemoteSink;
    }

    /// <summary>The song or the queue changed: one read for everyone showing it.</summary>
    void RefreshQueues()
    {
        if (QueueTargets().FirstOrDefault() is { } any) _ = SendQueueAsync(any);
    }

    // One read goes to every page showing the queue (they share the request number that
    // guards queue edits), so a second page asking never starves the first.
    public async Task SendQueueAsync(IPageSink requester)
    {
        if (_editingQueue) return;
        var track = _track;
        var request = ++track.QueueRequest;
        var now = Media.Current;
        IPageSink[] Targets() => QueueTargets().Append(requester).Distinct().Where(t => t.IsShown && !t.IsClosed).ToArray();
        bool Live() => Targets().Length > 0 && Current(track) && request == track.QueueRequest;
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
        var queue = new
        {
            type = "queue", playback = track.Playback, request,
            error = info == null, loading = radio is { IsCompleted: false },
            items = q.Select(i => new
            {
                title = i.Title, sub = i.Artist, image = i.ThumbnailUrl, videoId = i.VideoId, duration = i.Duration,
                index = i.QueueIndex, current = i.IsCurrent,
            }).ToArray(),
        };
        foreach (var to in Targets()) to.Post(queue);
        if (radio == null) return;
        var rows = await radio;
        if (!Live()) return;
        var seen = q.Select(i => i.VideoId).ToHashSet();
        var items = rows.Where(i => !i.IsCurrent && !string.IsNullOrWhiteSpace(i.VideoId) &&
                !string.IsNullOrWhiteSpace(i.Title) && seen.Add(i.VideoId))
            .Take(12).Select(i => new { title = i.Title, sub = i.Artist, image = i.ThumbnailUrl,
                videoId = i.VideoId, duration = i.Duration }).ToArray();
        var automix = new { type = "automix", playback = track.Playback, request, suggested = info!.Automix == null, items };
        foreach (var to in Targets()) to.Post(automix);
    }

    // A new playback or a refresh while the dialog was open invalidates its indices.
    public bool QueueStillCurrent(IPageSink to, long playback, int request)
    {
        if (Current(_track) && _track.Playback == playback && _track.QueueRequest == request) return true;
        to.Post(new { type = "toast", text = "대기열이 바뀌었어요. 다시 확인해 주세요." });
        _ = SendQueueAsync(to);
        return false;
    }

    public async Task QueueActionAsync(IPageSink to, Func<Task<bool>> action, string? success = null)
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
        if (to.IsShown) await SendQueueAsync(to);
        else RefreshQueues();
    }

    /// <summary>"이 곡에서 이어지는": a radio from this song, the artist's songs, related music.</summary>
    public async Task SendRelatedAsync(IPageSink to)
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

    /// <summary>내 음악: liked songs, saved playlists and albums. One read answers every page that asked meanwhile.</summary>
    Task? _library;
    readonly HashSet<IPageSink> _libraryWaiting = [];
    public Task SendLibraryAsync(IPageSink to)
    {
        _libraryWaiting.Add(to);
        if (_library is { IsCompleted: false }) return _library;
        return _library = LoadLibraryAsync();
    }

    async Task LoadLibraryAsync()
    {
        var pl = Pear.BrowseAsync("FEmusic_liked_playlists");
        var al = Pear.BrowseAsync("FEmusic_liked_albums");
        MusicPage? p = null, a = null;
        try { p = await pl; } catch (Exception) { }
        try { a = await al; } catch (Exception) { }
        var waiting = _libraryWaiting.ToArray();
        _libraryWaiting.Clear();
        object[] Items(MusicPage? page) => page?.Shelves.SelectMany(sh => sh.Items)
            .Where(i => i.BrowseId != null && i.BrowseId != "VLLM" && i.PlaylistId != "LM").Take(60).Select(ItemJson).ToArray() ?? [];
        var library = new { type = "library", playlists = Items(p), albums = Items(a), error = p == null && a == null };
        foreach (var to in waiting.Where(t => !t.IsClosed))
        {
            to.Post(library);
            SendRecent(to);
        }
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
    public async Task OpenListAsync(IPageSink to, string browseId, string? title, string? playlistId, string? continuation, string? requestId)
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

    // Each search box (home, panel, the phones) has one pending query. None supersedes another
    // or the independent home recommendation request.
    readonly Dictionary<string, CancellationTokenSource> _searches = new();

    void CancelSearch(string page)
    {
        if (_searches.Remove(page, out var previous)) previous.Cancel();
    }

    public async Task SearchAsync(string query, string? requestId = null, string page = "home")
    {
        CancelSearch(page);
        if (string.IsNullOrWhiteSpace(query)) return;
        using var search = _searches[page] = new CancellationTokenSource();
        MusicPage? found;
        try { found = await Pear.SearchAsync(query, ct: search.Token); }
        catch (OperationCanceledException) when (search.IsCancellationRequested) { return; }
        finally { if (!search.IsCancellationRequested) _searches.Remove(page); }
        if (search.IsCancellationRequested) return;
        var items = found?.Shelves.SelectMany(s => s.Items)
            .Where(i => i.CanPlay)
            .Take(page == "remote" ? 30 : 12)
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
        var reply = new { type = "results", requestId, query, items, error = found == null };
        if (page == "remote") RemoteSink.Post(reply);
        else
        {
            _home?.Post(reply);
            _panel?.Post(reply);
        }
    }
}

internal sealed partial class FlowApp
{
    /// <summary>The music panel's requests (play, lists, queue, 내 음악 …), also from the main menu and the phones.</summary>
    public bool HandleMusic(IPageSink to, string type, JsonElement msg)
    {
        string? Str(string k) => msg.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int Int(string k) => msg.TryGetProperty(k, out var v) && v.TryGetInt32(out var i) ? i : -1;
        switch (type)
        {
            case "play": _ = PlayItemAsync(to, msg); return true;
            case "openList" when Str("browseId") is { Length: > 0 } bid:
                _ = OpenListAsync(to, bid, Str("title"), Str("playlistId"), Str("continuation"), Str("requestId"));
                return true;
            case "queue": _ = SendQueueAsync(to); return true;
            case "queueAdd" when Str("videoId") is { Length: > 0 } id:
                _ = QueueActionAsync(to, () => Pear.AddToQueueAsync(id), "대기열에 추가 요청을 보냈어요");
                return true;
            case "queuePlay": _ = QueueActionAsync(to, () => Pear.PlayQueueIndexAsync(Int("index"))); return true;
            case "queueMove": _ = QueueActionAsync(to, () => Pear.MoveInQueueAsync(Int("from"), Int("to"))); return true;
            case "queueRemove" or "queueClear" or "shuffle":
                var playback = msg.TryGetProperty("playback", out var play) && play.TryGetInt64(out var n) ? n : -1;
                if (!QueueStillCurrent(to, playback, Int("request"))) return true;
                if (type == "queueClear") _ = QueueActionAsync(to, Pear.ClearQueueAsync);
                else if (type == "shuffle") _ = QueueActionAsync(to, Pear.ShuffleAsync, "대기열을 섞었어요");
                else _ = QueueActionAsync(to, () => Pear.RemoveFromQueueAsync(Int("index")));
                return true;
            case "related": _ = SendRelatedAsync(to); return true;
            case "library": _ = SendLibraryAsync(to); return true;
            case "home": SendShelves(to); return true;
            case "refreshFeed": _ = LoadFeedAsync(to); return true;
        }
        return false;
    }
}
