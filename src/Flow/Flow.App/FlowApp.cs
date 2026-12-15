using System.Runtime.InteropServices;
using System.Text.Json;
using Flow.Music;
using Flow.Services;
using Flow.Services.Lyrics;
using Flow.Surfaces;

namespace Flow;

/// <summary>
/// Everything Flow is made of: tray, shortcuts, media reader, lyrics, modes and every screen.
/// Screens used all the time are created once at start and afterwards only shown and hidden.
/// </summary>
internal sealed class FlowApp
{
    readonly MessageWindow _host;
    readonly bool _autostart;
    bool _introPending; // started with Windows: the widget plays the logo intro when it first appears
    Tray? _tray;
    Hotkeys? _hotkeys;
    IDisposable? _meterTimer, _modeTimer, _idleTimer, _volumeTimer;

    WidgetSurface? _widget;
    StripSurface? _strip;
    ToastSurface? _toast;
    StageSurface? _stage;
    HomeSurface? _home;
    ModeMenuSurface? _menu;
    FixSurface? _fix;
    SettingsSurface? _settings;
    TourSurface? _tour;
    FirstRunSurface? _firstRun;
    LyricsWindowSurface? _lyricsWindow;

    CancellationTokenSource? _lyricsCts;
    string _lyricsKey = "";
    LyricsState? _lyrics;
    object? _lastSongMessage, _lastLyricsMessage;
    object? _lastVolumeMessage, _lastLikedMessage;
    VolumeController _volume = null!;
    RecentSong? _continueFrom; // what was playing when Flow last ran

    public MediaService Media { get; } = new();
    public PearClient Pear { get; } = new();
    public LyricsService Lyrics { get; } = new();
    public UsageMeter Meter { get; } = new();
    public WidgetSurface? Widget => _widget;

    static FlowSettings S => FlowSettings.Current;

    public FlowApp(MessageWindow host, bool autostart)
    {
        _host = host;
        _autostart = autostart;
        _introPending = autostart;
    }

    IEnumerable<WebSurface> Live => new WebSurface?[] { _widget, _strip, _toast, _stage, _caption, _panel, _home, _menu, _fix, _settings, _tour, _firstRun, _lyricsWindow, _island, _ctx }
        .Concat(_pickers)
        .Where(s => s is { IsClosed: false }).Cast<WebSurface>();

    CaptionSurface? _caption;
    PanelSurface? _panel;
    IslandSurface? _island;
    MusicPage? _homePage;
    readonly List<PickerSurface> _pickers = [];
    string? _picking; // mode waiting for a monitor pick

    // Prewarm and user commands use the same factories. Keep the instance we
    // awaited: a loss or shutdown can retire it while the controller is starting.
    SettingsSurface Settings() => _settings is { IsClosed: false } ? _settings : _settings = new SettingsSurface(this);
    FixSurface Fix() => _fix is { IsClosed: false } ? _fix : _fix = new FixSurface(this);
    LyricsWindowSurface LyricsWindow() => _lyricsWindow is { IsClosed: false } ? _lyricsWindow : _lyricsWindow = new LyricsWindowSurface(this);
    PanelSurface Panel() => _panel is { IsClosed: false } ? _panel : _panel = new PanelSurface(this);
    IslandSurface Island() => _island is { IsClosed: false } ? _island : _island = new IslandSurface(this);
    ContextMenuSurface ContextMenu() => _ctx is { IsClosed: false } ? _ctx : _ctx = new ContextMenuSurface(this);

    async Task<T?> ReadyAsync<T>(Func<T> get) where T : WebSurface
    {
        // A transient flash or prewarm must not replace a persistent island awaiting retry.
        if (_quitting || _waiting.Contains(typeof(T))) return null;
        try
        {
            var screen = get();
            await screen.InitAsync();
            return !_quitting && screen.IsReady ? screen : null;
        }
        catch (Exception ex) { Log.Write($"{typeof(T).Name} failed: {ex.Message}"); return null; }
    }

    // Mode screens call Show before awaiting the controller. Keep HWND failures
    // local too, so one broken window can't interrupt the rest of Arrange.
    T? Surface<T>(ref T? slot, Func<T> create, Action? retry = null) where T : WebSurface
    {
        if (slot is { IsClosed: false }) return slot;
        if (_quitting || _waiting.Contains(typeof(T))) return null;
        try { return slot = create(); }
        catch (Exception ex)
        {
            Log.Write($"{typeof(T).Name} window failed: {ex.Message}");
            if (retry != null) _ = RetryStartAsync(typeof(T), retry);
            return null;
        }
    }

    readonly Dictionary<Type, int> _startFailures = [];
    readonly HashSet<Type> _waiting = [];

    async Task RetryStartAsync(Type type, Action retry)
    {
        // A shared renderer failure can schedule several Arranges. Don't let
        // one window's retry bypass another's backoff.
        var failures = _startFailures.GetValueOrDefault(type);
        if (failures >= 3 || !_waiting.Add(type)) return;
        _startFailures[type] = failures + 1;
        await Task.Delay(TimeSpan.FromSeconds(1 << failures));
        _waiting.Remove(type);
        if (_quitting) return;
        try { retry(); }
        catch (Exception ex) { Log.Write($"{type.Name} retry failed: {ex.Message}"); }
    }

    // ================================================================ start

    public async void Start()
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        Log.Write($"--- Flow {typeof(FlowApp).Assembly.GetName().Version} starting{(_autostart ? " (with Windows)" : "")}");
        FlowSettings.Load();
        _continueFrom = S.LastSong;
        _volume = new VolumeController(Pear, S.LastVolume, PearPlugins.IsEnabled("crossfade"), S.InterruptedFade)
        {
            StillPaused = () => Media.Current.IsPear && Media.IsPaused,
        };
        S.InterruptedFade = null;
        _volume.Changed += ShowVolume;
        _volume.Confirmed += level => { S.LastVolume = level; FlowSettings.Save(); };
        _volume.Diverged += VolumeDiverged;

        _host.Message += OnHostMessage;
        _hotkeys = new Hotkeys(_host);
        _hotkeys.Pressed += OnHotkey;
        _hotkeys.Apply();

        _tray = new Tray(_host);
        _tray.LeftClick += ShowHome;
        _tray.RightClick += ShowTrayMenu;

        if (S.PearWithFlow) EnsurePear();
        Startup.Apply(S.StartWithWindows);

        Media.Changed += now => OnSongChanged(now);
        Media.MetadataChanged += () => _ = IdentifyAsync(_track, recheck: true);
        WebSurface.LostSurface += OnSurfaceLost;
        WebSurface.Reshown += Replay;

        try
        {
            _widget = new WidgetSurface(this);
            _strip = new StripSurface(this);
            _toast = new ToastSurface(this);
            _stage = new StageSurface(this);
            _home = new HomeSurface(this);
            _menu = new ModeMenuSurface(this);
            await Task.WhenAll(_widget.InitAsync(), _strip.InitAsync(), _toast.InitAsync(), _stage.InitAsync(), _home.InitAsync(), _menu.InitAsync());
            Meter.Attach(await WebSurface.Environment);
        }
        catch (Exception ex)
        {
            Log.Write($"screens failed to start: {ex}");
            MessageBox("Flow 화면을 열지 못했어요. 로그를 확인해 주세요:\n" + FlowPaths.Logs, "Flow");
        }

        if (_quitting) return;
        ApplyMode(S.Mode, auto: false, first: true);

        if (!_autostart)
        {
            if (!S.FirstRunDone) OpenFirstRun();
            else OpenHome(true);
        }

        // YouTube Music's own lyrics: found by the playing video (from Pear), so they are always this recording
        // Source searches run on workers. Keep Pear's auth and backoff state on the UI thread.
        var ui = TaskScheduler.FromCurrentSynchronizationContext();
        Task<T> OnUi<T>(Func<Task<T>> work) =>
            Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.None, ui).Unwrap();
        Services.Lyrics.YouTubeMusicSource.LyricsPageId = id => OnUi(() => Pear.LyricsPageIdAsync(id));
        Services.Lyrics.YouTubeMusicSource.BrowseThroughPear = id => OnUi(() => Pear.BrowseRawAsync(id));

        Log.Write(PearPlugins.VolumeReport());
        await Media.StartAsync();
        if (_quitting) return;
        StartVolumePolling();
        _idleTimer = UiThread.Every(TimeSpan.FromMinutes(1), ReleaseIdleScreens);
        MediaKeys.Pressed += OnMediaKey;
        if (S.MediaFlyout) MediaKeys.Start();
        Audio.SpeakerVolumeChanged += OnSpeakerVolume;
        if (S.MediaFlyout) UiThread.After(TimeSpan.FromSeconds(3), Audio.WatchSpeakerVolume); // after start-up noise
        _ = PrewarmAsync();
        _syncTimer = UiThread.Every(TimeSpan.FromSeconds(20), () => _ = CheckDriftAsync());
        _meterTimer = UiThread.Every(TimeSpan.FromSeconds(2), () => UpdateTooltip(Meter.Sample()));
        _modeTimer = UiThread.Every(TimeSpan.FromSeconds(1), ModeTick);
        Log.Write($"ready in {started.ElapsedMilliseconds}ms");
    }

    // ================================================================ broadcasting

    void Broadcast(object message)
    {
        foreach (var s in Live) if (s.IsShown && s.IsReady) s.Post(message);
    }

    // Only the pages with a lyrics engine need the (potentially large) word timings.
    static bool UsesLyrics(WebSurface s) => s is WidgetSurface or StripSurface or IslandSurface or CaptionSurface
        or PanelSurface or HomeSurface or StageSurface or LyricsWindowSurface;

    int _lyricsVersion;
    void Replay(WebSurface surface)
    {
        _startFailures.Remove(surface.GetType());
        surface.Post(ThemeMessage());
        surface.Post(ModesMessage());
        if (_lastSongMessage != null) surface.Post(_lastSongMessage);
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
            surface.Post(SleepMessage());
            surface.Post(new { type = "recognizing", value = _recognizing });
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

    object ModesMessage() => new { type = "modes", mode = S.Mode, auto = S.AutoMode, desired = _desired, hidden = S.HiddenAll, locked = S.WidgetLocked, widgetClosed = S.WidgetClosed };

    public void PushModes() => Broadcast(ModesMessage());

    // ================================================================ song, lyrics, volume

    // Object identity rejects delayed A → B → A replies, even with identical tags.
    // Resolving an initially unknown video id replaces the context, but the user
    // is still listening to the same playback (sleep timer, toast, progress).
    sealed class TrackContext(string key, long playback)
    {
        public readonly string Key = key;
        public readonly long Playback = playback;
        public readonly CancellationTokenSource Lifetime = new();
        public int Probe, LikeRequest, QueueRequest, RelatedRequest;
        public bool UpNextBusy, UpNextShown;
        public PearClient.SongRef? Info;
    }

    TrackContext _track = new(NowPlaying.Empty.RecordingKey, 0);
    NowPlaying _previous = NowPlaying.Empty;
    bool Current(TrackContext track) => !_quitting && track == _track && track.Key == Media.Current.RecordingKey;

    void OnSongChanged(NowPlaying now, PearClient.SongRef? identified = null)
    {
        if (_quitting) return;
        var previous = _previous;
        _previous = now;
        var refining = identified != null && previous.VideoId == null && previous.MetadataKey == now.MetadataKey;
        var previousPosition = previous.PositionMs + (previous.Playing ? Math.Max(0, now.PositionAt - previous.PositionAt) : 0);
        var replay = now.RecordingKey == _track.Key && now.PositionMs < 2000 && previous.DurationMs >= 30000
            && previousPosition >= previous.DurationMs - 11000;
        var changed = now.RecordingKey != _track.Key || replay;
        if (changed)
        {
            var old = _track;
            old.Lifetime.Cancel();
            _track = new TrackContext(now.RecordingKey, old.Playback + (refining ? 0 : 1))
            {
                Info = identified,
                UpNextShown = refining && old.UpNextShown,
            };
            // Seeking to the start also re-arms up-next, but shouldn't fire the sleep timer.
            if (replay && _sleepEndOfSong && _sleepPlayback == old.Playback) _sleepPlayback = _track.Playback;
            _lyricsCts?.Cancel();
            _nextSong = null;
            _lastLikedMessage = null;
            if (!refining) _songStarted = DateTime.UtcNow;
        }
        var track = _track;
        var connected = now.IsPear && !_volume.IsPear;
        _volume.Player(now.IsPear, now.Playing, changed && !refining);
        if (connected || (changed && !refining && now.IsPear)) _ = _volume.RefreshAsync(connected ? 12 : 0);
        _lastSongMessage = new
        {
            type = "song",
            playback = track.Playback,
            title = now.Title,
            artist = now.Artist,
            album = now.Album,
            art = _hiArt.TryGetValue(track.Key, out var hi) ? hi : now.Art,
            duration = now.DurationMs,
            position = now.PositionMs,
            at = now.PositionAt,
            playing = now.Playing,
            isPear = now.IsPear,
            palette = now.Palette,
        };
        Broadcast(_lastSongMessage);

        if (changed)
        {
            _lyricsKey = now.Key;
            _ = LoadLyricsAsync(now, track);
            if (_fix is { IsShown: true }) _ = LoadCandidatesAsync(_fix);
            if (now.IsPear)
            {
                if (identified == null) _ = IdentifyAsync(track);
                else
                {
                    _ = RememberSongAsync(track, identified);
                    _ = LoadSharpArtAsync(track, identified);
                    _ = RefreshLikedAsync(track);
                }
            }
            if (_panel is { IsShown: true }) { _ = SendQueueAsync(_panel); _ = SendRelatedAsync(_panel); }
            if (!refining && !replay && !string.IsNullOrEmpty(now.Title)) PopToast();
        }
        // Check the lyrics clock against Pear right after the moments drift can start: new song, resume, seek.
        var resumed = now.Playing && !_wasPlaying;
        if (now.IsPear && now.Playing && resumed)
            UiThread.After(TimeSpan.FromSeconds(3), () => _ = CheckDriftAsync());
        _wasPlaying = now.Playing;
        _pausedSince = now.Playing || string.IsNullOrEmpty(now.Title) ? null : _pausedSince ?? DateTime.UtcNow;
        UpdateTooltip(Meter.Last);
    }

    // ---- safety net for the lyrics clock: compare with Pear's own clock every few seconds ----
    IDisposable? _syncTimer;
    bool _driftBusy, _wasPlaying;

    DateTime _songStarted = DateTime.UtcNow;

    /// <summary>
    /// Pear's clock is only trusted when it is clearly consistent: the song has been playing a while (around a song
    /// change Pear reports the old song's time with the new title), two readings 1.5 s apart move forward by about
    /// 1.5 s, both disagree with ours by the same amount, and that amount is a few seconds, not minutes.
    /// </summary>
    async Task CheckDriftAsync()
    {
        var track = _track;
        var now = Media.Current;
        if (_driftBusy || !now.IsPear || !now.Playing || string.IsNullOrEmpty(now.Title)) return;
        if (DateTime.UtcNow - _songStarted < TimeSpan.FromSeconds(8)) return;
        _driftBusy = true;
        try
        {
            var a = await Pear.ProgressAsync();
            if (!Current(track)) return;
            var oursA = Media.PositionNow();
            await Task.Delay(1500);
            var b = await Pear.ProgressAsync();
            var oursB = Media.PositionNow();
            if (a is not { Paused: false } pa || b is not { Paused: false } pb) return;
            if (!Current(track) || !Media.Current.Playing) return;
            if (pb.VideoId != null && pb.VideoId != Media.Current.VideoId)
            {
                _ = IdentifyAsync(track);
                return;
            }
            if (pb.Title == null || !string.Equals(pb.Title, now.Title, StringComparison.OrdinalIgnoreCase)) return;
            var step = pb.ElapsedSeconds - pa.ElapsedSeconds;
            if (step < 0 || step > 3) return; // Pear's clock itself jumped (song change, seek): not now
            // Pear counts whole seconds: its real position is in [s, s+1)
            var diffA = oursA - (pa.ElapsedSeconds * 1000 + 500);
            var diffB = oursB - (pb.ElapsedSeconds * 1000 + 500);
            if (Math.Abs(diffA - diffB) > 1200) return;              // not consistent
            var diff = (diffA + diffB) / 2;
            if (Math.Abs(diff) < 1300 || Math.Abs(diff) > 30000) return; // fine, or too odd to trust
            Log.Write($"lyrics clock off by {diff / 1000:0.0}s, corrected");
            Media.Correct(oursB - diffB);
        }
        catch (Exception) { }
        finally { _driftBusy = false; }
    }

    // ---- sharp cover: Windows hands over a small thumbnail; Pear knows the full-size image ----
    readonly Dictionary<string, string> _hiArt = [];
    static readonly HttpClient ArtHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    static bool Matches(NowPlaying now, PearClient.SongRef song)
    {
        var title = LyricsConvert.NormalizeTitle(now.Title);
        var artist = LyricsConvert.NormalizeArtists(now.Artist).FirstOrDefault();
        return title.Length > 0 && title == LyricsConvert.NormalizeTitle(song.Title)
            && artist != null && artist == LyricsConvert.NormalizeArtists(song.Artist).FirstOrDefault();
    }

    async Task IdentifyAsync(TrackContext track, bool recheck = false)
    {
        // Pear can lag Windows at a skip. Share the validated id with lyrics,
        // history and cover art, including when only the recording changed.
        var probe = ++track.Probe;
        for (var i = 0; i < 8; i++)
        {
            await Task.Delay(i == 0 ? (recheck ? 450 : 80) : 400);
            if (!Current(track) || probe != track.Probe) return;
            var info = await Pear.CurrentSongAsync();
            if (!Current(track) || probe != track.Probe) return;
            var now = Media.Current;
            if (info == null || !Matches(now, info)) continue;
            if (now.VideoId != info.VideoId) OnSongChanged(Media.Identify(info.VideoId), info);
            else if (track.Info == null)
            {
                track.Info = info;
                _ = RememberSongAsync(track, info);
                _ = LoadSharpArtAsync(track, info);
                _ = RefreshLikedAsync(track);
                if (_panel is { IsShown: true }) _ = SendRelatedAsync(_panel);
            }
            else if (recheck && i == 0) continue; // Pear may still be on the previous id
            return;
        }
    }

    async Task LoadSharpArtAsync(TrackContext track, PearClient.SongRef info)
    {
        try
        {
            var key = track.Key;
            if (_hiArt.ContainsKey(key)) return;
            var src = info.Image;
            if (string.IsNullOrEmpty(src)) return;
            // YouTube Music cover URLs carry their size ("=w544-h544-..."); ask for a big one.
            var m = System.Text.RegularExpressions.Regex.Match(src, @"=w\d+-h\d+");
            if (!m.Success) return; // video thumbnails (i.ytimg.com) are 16:9 with bars: keep Windows' square one
            var url = src[..m.Index] + "=w1200-h1200-l90-rj";
            var bytes = await ArtHttp.GetByteArrayAsync(url, track.Lifetime.Token);
            if (bytes.Length < 2000 || !Current(track)) return;
            var name = $"hi-{Guid.NewGuid():N}.jpg";
            await File.WriteAllBytesAsync(Path.Combine(MediaService.ArtFolder, name), bytes, track.Lifetime.Token);
            if (!Current(track)) return;
            _hiArt[key] = $"https://flow.art/{name}?v={DateTime.UtcNow.Ticks % 100000}";
            if (_hiArt.Count > 40) _hiArt.Remove(_hiArt.Keys.First());
            OnSongChanged(Media.Current);
        }
        catch (OperationCanceledException) when (!Current(track)) { }
        catch (Exception ex) { Log.Write($"sharp cover: {ex.Message}"); }
    }

    async Task LoadLyricsAsync(NowPlaying song, TrackContext track)
    {
        _lyricsCts?.Cancel();
        var cts = _lyricsCts = new CancellationTokenSource();
        SendLyrics(LyricsState.Loading(song.Key));
        try
        {
            // Normally identification wins within one local round trip. Never
            // hold the other sources up for a slow Pear authorization dialog.
            if (song.IsPear && song.VideoId == null) await Task.Delay(450, cts.Token);
            var found = await Lyrics.GetAsync(song, cts.Token);
            if (!Current(track) || cts.IsCancellationRequested) return;
            SendLyrics(found);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Write($"lyrics failed: {ex}");
            if (Current(track) && !cts.IsCancellationRequested) SendLyrics(LyricsState.None(song.Key));
        }
    }

    void SendLyrics(LyricsState state)
    {
        _lyrics = state;
        _lastLyricsMessage = null;
        BroadcastLyrics();
    }

    void BroadcastLyrics(object? offset = null)
    {
        ++_lyricsVersion;
        foreach (var s in Live)
        {
            if (!s.IsShown || !s.IsReady || !UsesLyrics(s)) continue;
            // A delta only makes sense if this renderer received the preceding version.
            if (offset != null && s.LyricsVersion == _lyricsVersion - 1) s.Post(offset);
            else s.Post(_lastLyricsMessage ??= LyricsMessage(_lyrics!));
            s.LyricsVersion = _lyricsVersion;
        }
    }

    double LyricsOffset(string key) => Lyrics.OffsetFor(key) + S.LyricsGlobalOffset;

    object LyricsMessage(LyricsState state)
    {
        // Keep the original lines so changing credit visibility never needs a new search.
        var r = state.Result is { } raw ? LyricsService.Clean(raw) : null;
        return new
        {
            type = "lyrics",
            key = state.Key,
            status = state.Status,
            synced = r?.Synced ?? false,
            wordSynced = r?.WordSynced ?? false,
            source = r == null ? null : LyricsSourceInfo.Name(r.Source),
            offset = LyricsOffset(state.Key),
            lines = r?.Lines.Select(l => new
            {
                t = l.T,
                e = l.E,
                text = l.Text,
                words = l.Words?.Select(w => new object[] { w.T, w.D, w.Text }).ToArray(),
                tr = l.Tr,
                ro = l.Ro,
                side = l.Side,
                bg = l.Bg,
            }).ToArray() ?? [],
        };
    }

    void SendLyricsOffset()
    {
        if (_lyrics == null) return;
        _lastLyricsMessage = null; // rebuild with the new offset only if another screen asks for a replay
        BroadcastLyrics(new { type = "lyricsOffset", offset = LyricsOffset(_lyrics.Key) });
    }

    public void NudgeOffset(double deltaMs)
    {
        if (string.IsNullOrEmpty(_lyricsKey)) return;
        var v = Lyrics.ChangeOffset(_lyricsKey, deltaMs);
        SendLyricsOffset();
        if (_fix is { IsShown: true }) _fix.Post(new { type = "offset", value = v });
    }

    public async Task LoadCandidatesAsync(FixSurface fix)
    {
        var track = _track;
        var song = Media.Current;
        fix.Post(new
        {
            type = "fixState",
            title = song.Title,
            offset = Lyrics.OffsetFor(song.Key),
            current = _lyrics?.Result is { } cur ? $"{cur.Source}|{cur.CandidateId}" : _lyrics?.Status == "hidden" ? "none" : "",
            loading = true,
        });
        if (string.IsNullOrEmpty(song.Title)) { fix.Post(new { type = "candidates", items = Array.Empty<object>() }); return; }
        List<LyricsResult> list;
        var q = LyricsService.Query(song);
        try { list = await Lyrics.CandidatesAsync(song, track.Lifetime.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { Log.Write($"candidates failed: {ex}"); list = []; }
        if (!fix.IsShown || !Current(track)) return;
        fix.Post(new
        {
            type = "candidates",
            items = list.OrderByDescending(c => LyricsService.Rank(c, q, 0)).Take(8).Select(c => new
            {
                source = c.Source.ToString(),
                sourceName = LyricsSourceInfo.Name(c.Source),
                id = c.CandidateId,
                title = c.Title,
                artist = c.Artist,
                first = c.Lines.FirstOrDefault(l => l.Text.Length > 0 && !l.Text.StartsWith('♪'))?.Text ?? "",
                sync = c.SyncLabel,
                translation = c.Lines.Any(l => l.Tr != null) && (LyricsService.IsChinese(c.Lines.Select(l => l.Text)) || c.Lines.Any(l => l.Tr != null && !LyricsService.IsChinese([l.Tr]))),
                match = (int)Math.Round(c.Score * 100),
                fit = LyricsService.Fit(c, q),
            }).ToArray(),
        });
    }

    public void PickLyrics(string source, string id)
    {
        var song = Media.Current;
        if (string.IsNullOrEmpty(song.Title)) return;
        var picked = Lyrics.Pick(song, source, id);
        if (picked.Status == "none") return; // the candidate is no longer available
        _lyricsCts?.Cancel();
        SendLyrics(picked);
    }

    public void ResearchLyrics()
    {
        var song = Media.Current;
        if (string.IsNullOrEmpty(song.Title)) return;
        Lyrics.ClearPick(song);
        _ = LoadLyricsAsync(song, _track);
    }

    /// <summary>Saves Pear's current song (with its id) for "이어서 듣기", and sends what plays next.</summary>
    const int MaxRecent = 50;

    /// <summary>최근 들은 곡 for the music panel's 내 음악.</summary>
    public void SendRecent(WebSurface to) =>
        to.Post(new { type = "recent", items = S.RecentSongs.Select(r => new { title = r.Title, sub = r.Artist, image = r.Image, videoId = r.VideoId }).ToArray() });

    // ---------------------------------------------------------------- 잠자기 타이머
    // After the chosen time (or at the end of this song) the music fades out over a few seconds and pauses;
    // the volume is then put back, so the next play starts as loud as before.
    DateTime? _sleepAt;
    bool _sleepEndOfSong;
    long _sleepPlayback;
    string? _pauseSource;
    const double SleepFadeSeconds = 8;

    // ---------------------------------------------------------------- 지금 나오는 곡 찾기
    bool _recognizing;
    SongRecognizer.Match? _found;

    public async void RecognizeNow()
    {
        if (_recognizing) return;
        _recognizing = true;
        Log.Write("recognize: listening");
        Flash(new { type = "flash", kind = "next", label = "듣는 중…", title = "지금 나오는 소리를 10초 들어요", artist = "", ms = 12000 });
        Broadcast(new { type = "recognizing", value = true });
        try
        {
            var (m, err) = await SongRecognizer.RecognizeAsync(10, CancellationToken.None);
            _found = m;
            if (m != null)
            {
                Flash(new { type = "flash", kind = "found", label = "찾았어요", title = m.Title, artist = m.Artist, image = m.Image, ms = 6500 });
                _panel?.Post(new { type = "found", title = m.Title, artist = m.Artist, image = m.Image });
            }
            else
            {
                Flash(new { type = "flash", kind = "next", label = "못 찾았어요", title = err ?? "어떤 곡인지 찾지 못했어요", artist = "음악이 나오는 동안 다시 해 보세요", ms = 4000 });
                _panel?.Post(new { type = "found", error = err ?? "어떤 곡인지 찾지 못했어요" });
            }
        }
        catch (Exception ex) { Log.Write($"recognize failed: {ex}"); }
        finally { _recognizing = false; Broadcast(new { type = "recognizing", value = false }); }
    }

    /// <summary>The recognized song, played in YouTube Music (Pear).</summary>
    async Task PlayFoundAsync(WebSurface? from)
    {
        if (_found is not { } m) return;
        var page = await Pear.SearchAsync($"{m.Title} {m.Artist}");
        var song = page?.Shelves.SelectMany(s => s.Items).FirstOrDefault(i => i.CanPlay && i.VideoId != null);
        if (song != null) { await Pear.PlayAsync(song.VideoId, null); from?.Post(new { type = "toast", text = $"{m.Title} 재생" }); }
        else from?.Post(new { type = "toast", text = "YouTube Music에서 그 곡을 찾지 못했어요" });
    }

    void SetIsland(bool on)
    {
        S.IslandOn = on;
        FlowSettings.Save();
        Log.Write($"island {(on ? "on" : "off")}");
        Arrange();
        PushModes();
        PushSettingsIfOpen();
    }

    void SetStrip(bool on)
    {
        S.StripOn = on;
        FlowSettings.Save();
        Arrange();
        PushModes();
        PushSettingsIfOpen();
    }

    /// <summary>minutes &gt; 0: after that long; -1: when this song ends; 0: off.</summary>
    public void SetSleep(int minutes)
    {
        _volume.EndFade(cancelWait: true);
        _sleepEndOfSong = minutes < 0;
        _sleepAt = minutes > 0 ? DateTime.UtcNow.AddMinutes(minutes) : null;
        _sleepPlayback = _track.Playback;
        Log.Write(minutes == 0 ? "sleep timer off" : minutes < 0 ? "sleep timer: end of this song" : $"sleep timer: {minutes} min");
        PushSleep();
        if (minutes != 0) Broadcast(new { type = "toast", text = minutes < 0 ? "이 곡이 끝나면 멈춰요" : $"{minutes}분 뒤에 멈춰요" });
    }

    object SleepMessage() => new
    {
        type = "sleep",
        on = _sleepAt != null || _sleepEndOfSong,
        endsAt = _sleepAt is { } at ? (double?)new DateTimeOffset(at, TimeSpan.Zero).ToUnixTimeMilliseconds() : null,
        endOfSong = _sleepEndOfSong,
    };

    void PushSleep() => Broadcast(SleepMessage());

    int SleepMinutesLeft => _sleepAt is { } at ? (int)Math.Ceiling((at - DateTime.UtcNow).TotalMinutes) : 0;

    /// <summary>Once a second (from ModeTick).</summary>
    void SleepTick()
    {
        if (_volume.AwaitingPause && _pauseSource != Media.Current.Source) _volume.EndFade(cancelWait: true);
        if ((_volume.AwaitingPause || (_volume.IsPear && _volume.Recovery != null)) && _volume.PauseTick(Media.IsPaused))
            _ = Media.PauseAsync();
        if (_sleepAt == null && !_sleepEndOfSong) return;
        var now = Media.Current;
        double left;
        if (_sleepEndOfSong)
        {
            if (_track.Playback != _sleepPlayback) left = 0; // the next song already began: stop right away
            else left = now.DurationMs > 0 ? (now.DurationMs - Media.PositionNow()) / 1000 : double.MaxValue;
        }
        else left = (_sleepAt!.Value - DateTime.UtcNow).TotalSeconds;

        // A backward seek or manual pause interrupts the fade, not the end-of-song timer.
        if (left > SleepFadeSeconds)
        {
            _volume.EndFade();
            return;
        }
        if (left > 0.9)
        {
            if (now.IsPear && now.Playing) _ = _volume.FadeAsync((left - 0.9) / (SleepFadeSeconds - 0.9));
            return;
        }
        _sleepAt = null;
        _sleepEndOfSong = false;
        _pauseSource = now.Source;
        _volume.WaitForPause();
        _ = Media.PauseAsync();
        PushSleep();
    }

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
        var next = await Pear.NextSongAsync();
        if (!Current(track)) return;
        next ??= await NextFromQueueAsync();
        if (!Current(track)) return;
        _nextSong = next;
        if (_home is { IsShown: true }) _home.Post(NextMessage());
    }

    object NextMessage() => new { type = "next", title = _nextSong?.Title, artist = _nextSong?.Artist, image = _nextSong?.Image };

    async Task RefreshLikedAsync(TrackContext track)
    {
        var request = ++track.LikeRequest;
        var liked = await Pear.GetLikedAsync();
        if (liked == null || !Current(track) || request != track.LikeRequest) return;
        _lastLikedMessage = new { type = "liked", value = liked.Value };
        Broadcast(_lastLikedMessage);
    }

    public async Task LikeAsync()
    {
        if (!Media.Current.IsPear) return;
        var track = _track;
        ++track.LikeRequest;
        if (await Pear.LikeAsync() && Current(track)) await RefreshLikedAsync(track);
    }

    // ---------------------------------------------------------------- volume
    void EnsurePear()
    {
        if (!PearProcess.IsRunning()) _volume.Reset(starting: true);
        PearProcess.EnsureRunning(S.PearHidden);
    }

    void ShowVolume(bool show)
    {
        var value = _volume.Level ?? -1;
        var muted = _volume.Muted;
        _lastVolumeMessage = new { type = "volume", value, muted };
        if (show && value >= 0) Broadcast(new { type = "volume", value, muted, show = true });
        else Broadcast(_lastVolumeMessage);
    }

    void StartVolumePolling()
    {
        _volumeTimer ??= UiThread.Every(TimeSpan.FromSeconds(4), () =>
        {
            if (!_quitting && Media.Current.IsPear && Live.Any(x => x.IsShown)) _ = _volume.RefreshAsync();
        });
    }

    static void SystemVolumeKey(byte key)
    {
        Native.keybd_event(key, 0, 0, 0);
        Native.keybd_event(key, 0, 2 /* KEYUP */, 0);
    }

    public Task ToggleMuteAsync()
    {
        if (Media.Current.IsPear) return _volume.ToggleAsync();
        SystemVolumeKey(0xAD);
        return Task.CompletedTask;
    }

    public async Task NudgeVolumeAsync(int step, bool flash = false)
    {
        if (!Media.Current.IsPear)
        {
            SystemVolumeKey(step > 0 ? (byte)0xAF : (byte)0xAE);
            return;
        }
        await _volume.NudgeAsync(step);
        if (flash && S.MediaFlyout && Media.Current.IsPear && _volume.Level is int v)
            Flash(new { type = "flash", kind = "volume", level = v, muted = _volume.Muted });
    }

    public Task SetVolumeAsync(int value, bool final) =>
        Media.Current.IsPear ? _volume.SetAsync(value, final) : Task.CompletedTask;

    bool _warnedCrossfade, _warningPending;

    void VolumeDiverged()
    {
        _volume.Crossfade = PearPlugins.IsEnabled("crossfade");
        if (!_warnedCrossfade && _volume.Crossfade) _warningPending = true;
        ShowVolumeWarning();
    }

    void ShowVolumeWarning()
    {
        if (!_warningPending || _quitting || S.HiddenAll || _touring) return;
        var screen = _applied == "B" ? WidgetScreen : Screens.Roles().Work;
        if (_fullscreen?.Device == screen.Device)
        {
            var free = Screens.All().FirstOrDefault(s => s.Device != screen.Device);
            if (free == null) return;
            screen = free;
        }
        _warningPending = false;
        if (!_volume.Crossfade) return;
        _warnedCrossfade = true;
        Toast?.Pop(screen, S.ToastPosition, warning: true);
    }

    /// <summary>Playback commands shared by every screen.</summary>
    public bool HandlePlayback(string type, JsonElement msg)
    {
        switch (type)
        {
            case "toggle": _ = Media.TogglePlayAsync(); return true;
            case "next": _ = Media.NextAsync(); return true;
            case "prev": _ = Media.PreviousAsync(); return true;
            case "seek":
                _ = Media.SeekAsync(msg.GetProperty("ms").GetDouble());
                UiThread.After(TimeSpan.FromSeconds(3), () => _ = CheckDriftAsync());
                return true;
            case "wheel": _ = NudgeVolumeAsync(msg.GetProperty("dy").GetDouble() < 0 ? +4 : -4); return true;
            case "volumeStep" when msg.TryGetProperty("d", out var d) && d.TryGetInt32(out var step): _ = NudgeVolumeAsync(step); return true;
            case "volume": _ = SetVolumeAsync(msg.GetProperty("value").GetInt32(), !msg.TryGetProperty("live", out var live) || !live.GetBoolean()); return true;
            case "like": _ = LikeAsync(); return true;
            case "mute": _ = ToggleMuteAsync(); return true;
        }
        return false;
    }

    /// <summary>Commands any screen may send: search, play, modes, opening other screens.</summary>
    public bool HandleCommon(string type, JsonElement msg)
    {
        string? Str(string k) => msg.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        switch (type)
        {
            case "search": _ = SearchAsync(Str("q") ?? ""); return true;
            case "play": _ = Pear.PlayAsync(Str("videoId"), Str("playlistId")); return true;
            case "openList" when Str("browseId") is { Length: > 0 } bid && _home != null:
                _ = OpenListAsync(_home, bid, Str("title"), Str("playlistId"));
                return true;
            case "mode": RequestMode(Str("mode") ?? "B"); return true;
            case "auto": SetAuto(msg.GetProperty("value").GetBoolean()); return true;
            case "lock": S.WidgetLocked = !S.WidgetLocked; FlowSettings.Save(); PushLook(); PushModes(); return true;
            case "widgetStyle":
                if (Enum.TryParse<WidgetStyle>(Str("value"), true, out var style)) { _widget?.SetStyle(style); PushLook(); }
                return true;
            case "widgetSize":
                if (Enum.TryParse<WidgetSize>(Str("value"), true, out var size)) { _widget?.SetSize(size); PushLook(); }
                return true;
            case "openSettings": OpenSettings(Str("page") ?? "general"); return true;
            case "openTour": StartTour(); return true;
            case "openFix": ShowLyricsFix(null); return true;
            case "openLyricsWindow": OpenLyricsWindow(); return true;
            case "openPanel": TogglePanel("now"); return true;
            case "recognize": RecognizeNow(); return true;
            case "playFound": _ = PlayFoundAsync(null); return true;
            case "sleep" when msg.TryGetProperty("minutes", out var sm) && sm.TryGetInt32(out var minutes): SetSleep(minutes); return true;
            case "openHome": ShowHome(); return true;
            case "pearShow": PearProcess.Show(); return true;
            case "showWidget": ShowWidget(); return true;
        }
        return false;
    }

    // ================================================================ main menu: feed and search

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

    async Task FetchFeedAsync()
    {
        var cards = new List<object>();
        var cont = _continueFrom ?? S.LastSong;
        cards.Add(cont != null
            ? new { id = "continue", title = cont.Title, sub = cont.Artist, image = cont.Image, videoId = cont.VideoId, playlistId = (string?)null, art = "continue" }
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

    // ================================================================ music panel

    /// <summary>Opens the music panel (against the lyrics window when that is open); with no tab, a second press closes it.</summary>
    public async void TogglePanel(string? tab = null, bool fromLyrics = false)
    {
        try
        {
            if (await ReadyAsync(Panel) is not { } panel) return;
            if (panel.IsShown && tab == null && !(fromLyrics && !panel.IsDocked)) { panel.Hide(); return; }
            if (fromLyrics && !S.PanelDocked) { S.PanelDocked = true; FlowSettings.Save(); } // its button puts it back against it
            panel.Open(tab, LyricsWindowShown);
            LyricsWindowShown?.PanelShown(panel.IsShown);
        }
        catch (Exception ex) { Log.Write($"panel failed: {ex.Message}"); }
    }

    public LyricsWindowSurface? LyricsWindowShown => _lyricsWindow is { IsShown: true, IsClosed: false } lw ? lw : null;

    public void LyricsWindowMoved(LyricsWindowSurface lw) => _panel?.Follow(lw);

    public void LyricsWindowHidden(LyricsWindowSurface lw) => _panel?.LyricsClosed(lw);

    public void PanelHidden() => _lyricsWindow?.PanelShown(false);

    /// <summary>Panel opened: queue, related and (if not loaded yet) YouTube Music home.</summary>
    public void RefreshPanel(PanelSurface p)
    {
        _ = SendQueueAsync(p);
        _ = SendRelatedAsync(p);
        if (_homePage != null) SendShelves(p);
        else _ = LoadFeedAsync();
    }

    public async Task SendQueueAsync(WebSurface to)
    {
        var track = _track;
        var request = ++track.QueueRequest;
        var q = await Pear.QueueAsync();
        if (!to.IsShown || !Current(track) || request != track.QueueRequest) return;
        to.Post(new
        {
            type = "queue",
            error = q == null,
            items = (q ?? []).Select(i => new
            {
                title = i.Title, sub = i.Artist, image = i.ThumbnailUrl, videoId = i.VideoId, duration = i.Duration,
                index = i.QueueIndex, current = i.IsCurrent,
            }).ToArray(),
        });
    }

    public async Task QueueActionAsync(WebSurface to, Func<Task<bool>> action)
    {
        var ok = false;
        try { ok = await action(); } catch (Exception) { }
        if (!ok) to.Post(new { type = "toast", text = "Pear가 그 요청을 받지 않았어요" });
        await Task.Delay(350);
        await SendQueueAsync(to);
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
            if (await Pear.WatchNextAsync(song.VideoId) is { } wn)
            {
                if (wn.Artist != null) chips.Add(new { kind = "artist", title = $"{LyricsConvert.MainArtist(now.Artist)} 노래", image = song.Image, videoId = (string?)null, playlistId = (string?)null, browseId = (string?)wn.Artist });
                if (wn.Related != null) chips.Add(new { kind = "related", title = "관련 음악", image = song.Image, videoId = (string?)null, playlistId = (string?)null, browseId = (string?)wn.Related });
            }
        }
        catch (Exception) { }
        if (to.IsShown && Current(track) && request == track.RelatedRequest) to.Post(new { type = "related", chips });
    }

    /// <summary>내 음악: liked songs, saved playlists and albums.</summary>
    public async Task SendLibraryAsync(WebSurface to)
    {
        var pl = Pear.BrowseAsync("FEmusic_liked_playlists");
        var al = Pear.BrowseAsync("FEmusic_liked_albums");
        MusicPage? p = null, a = null;
        try { p = await pl; } catch (Exception) { }
        try { a = await al; } catch (Exception) { }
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
    public async Task OpenListAsync(WebSurface to, string browseId, string? title, string? playlistId)
    {
        var page = await Pear.BrowseAsync(browseId);
        var items = page?.Shelves.SelectMany(sh => sh.Items).Where(i => i.VideoId != null).Take(300).Select(ItemJson).ToArray() ?? [];
        to.Post(new
        {
            type = "list",
            browseId,
            title = page?.Header?.Title is { Length: > 0 } t ? t : title ?? "",
            sub = page?.Header?.Subtitle ?? "",
            image = page?.Header?.ThumbnailUrl,
            playlistId = playlistId ?? (browseId.StartsWith("VL") ? browseId[2..] : null),
            items,
            error = page == null,
        });
    }

    public async Task SearchAsync(string query)
    {
        var page = string.IsNullOrWhiteSpace(query) ? null : await Pear.SearchAsync(query);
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
        // A search already in flight must finish even if its view was hidden in the meantime.
        var reply = new { type = "results", query, items, error = page == null && !string.IsNullOrWhiteSpace(query) };
        _home?.Post(reply);
        _panel?.Post(reply);
    }

    // ================================================================ modes

    string _applied = "";
    string _desired = "B";
    string _lastDesired = "B";
    int _stableTicks;
    DateTime? _pausedSince;
    bool _pauseHidden;
    Screen? _fullscreen;

    /// <summary>
    /// A: big lyrics on the wallpaper. B: widget + taskbar lyrics. C: large widget on the monitor without the game.
    /// D: nothing. Choosing by hand stops "자동" until it is turned back on.
    /// </summary>
    public void ApplyMode(string mode, bool auto, bool first = false)
    {
        if (mode is not ("A" or "B" or "C" or "D")) mode = "B";
        if (!auto && !first && S.AutoMode)
        {
            S.AutoMode = false;
            Log.Write("auto mode off (chosen by hand)");
        }
        // A widget closed with × comes back when the mode changes or a mode is picked by hand.
        if (!auto || mode != _applied) S.WidgetClosed = false;
        if (!auto) S.HiddenAll = false;
        S.Mode = mode;
        FlowSettings.Save();
        _applied = mode;
        Log.Write($"mode {mode}{(auto ? " (auto)" : "")}");
        Arrange();
        PushModes();
    }

    /// <summary>
    /// A mode picked with the mouse: with two or more monitors, ask where it goes first (each monitor shows
    /// "이 화면에 띄우기"). Shortcuts and automatic switching use the last pick without asking.
    /// </summary>
    public async void RequestMode(string mode)
    {
        var screens = Screens.All();
        if (mode is not ("A" or "B" or "C") || screens.Count < 2 || !S.AskMonitor || _touring)
        {
            ApplyMode(mode, auto: false);
            return;
        }
        _picking = mode;
        try
        {
            _pickers.RemoveAll(p => p.IsClosed);
            while (_pickers.Count < screens.Count) _pickers.Add(new PickerSurface(this));
            var pickers = _pickers.ToArray();
            await Task.WhenAll(pickers.Select(p => p.InitAsync()));
            if (_quitting || _picking != mode) return;
            if (!_pickers.SequenceEqual(pickers) || pickers.Any(p => !p.IsReady))
            {
                MonitorPicked(null, false);
                return;
            }
            var (work, game) = Screens.Roles();
            var current = mode == "B" ? WidgetScreen.Device : S.ModeMonitors.GetValueOrDefault(mode) ?? (mode == "C" ? game.Device : work.Device);
            var (name, what) = mode switch
            {
                "A" => ("A 감상형", "바탕화면에 큰 가사"),
                "B" => ("B 작업형", "위젯 + 작업표시줄 가사"),
                _ => ("C 게임형", "게임 화면 아래 자막 가사"),
            };
            var sorted = screens.OrderBy(x => x.Bounds.Left).ToList();
            for (var i = 0; i < sorted.Count; i++)
            {
                var sc = sorted[i];
                var where = sorted.Count == 2 ? (i == 0 ? "왼쪽 모니터" : "오른쪽 모니터") : $"{i + 1}번째 모니터";
                pickers[i].Open(sc, new
                {
                    type = "pick", mode, modeName = name, what, screen = sc.Name, where,
                    size = $"{sc.Bounds.Width}×{sc.Bounds.Height}", primary = sc.Primary, current = sc.Device == current,
                });
            }
            foreach (var p in pickers.Skip(sorted.Count)) p.HideNow();
        }
        catch (Exception ex)
        {
            Log.Write($"monitor picker failed: {ex.Message}");
            if (_quitting || _picking != mode) return;
            MonitorPicked(null, false);
            ApplyMode(mode, auto: false);
        }
    }

    /// <summary>The user picked a monitor (or cancelled with Esc / 취소: device null).</summary>
    public void MonitorPicked(string? device, bool neverAsk)
    {
        var mode = _picking;
        _picking = null;
        foreach (var p in _pickers) p.Hide();
        if (neverAsk) { S.AskMonitor = false; FlowSettings.Save(); }
        if (mode == null || device == null) return;
        var before = S.ModeMonitors.GetValueOrDefault(mode);
        S.ModeMonitors[mode] = device;
        if (mode == "B")
        {
            // The card may have been dragged to a different monitor since the last pick.
            if (WidgetScreen.Device != device) S.WidgetRight = S.WidgetBottom = null;
            if (before != device) S.StripLeft = null;
        }
        FlowSettings.Save();
        if (_applied == mode) { Arrange(); PushModes(); } else ApplyMode(mode, auto: false);
        _widget?.PlaceFor(null);
        _strip?.Place();
    }

    void SetAuto(bool on)
    {
        S.AutoMode = on;
        FlowSettings.Save();
        if (on) { _stableTicks = 0; ModeTick(); }
        PushModes();
    }

    /// <summary>Shows and places every screen for the current mode, fullscreen apps and pause state.</summary>
    void Arrange()
    {
        if (_quitting) return;
        var mode = _applied;
        var hidden = S.HiddenAll || (_pauseHidden && !_touring);
        var (work, game) = Screens.Roles();
        var fs = _fullscreen;

        Screen? Picked(string m) => Screens.ByDevice(S.ModeMonitors.GetValueOrDefault(m) ?? "");

        // 섬: its own switch, in every mode (alone in D); never over a full-screen game
        var islandScreen = FlyoutScreen();
        var islandOn = S.IslandOn && !S.HiddenAll && !_touring && !(fs != null && fs.Device == islandScreen.Device);
        if (islandOn) Surface(ref _island, () => new IslandSurface(this), Arrange)?.SetPersistent(true, islandScreen);
        else if (_island is { Persistent: true } isl) { isl.SetPersistent(false, islandScreen); isl.HideNow(); }

        // Widget (B)
        var widgetOn = !hidden && !S.WidgetClosed && mode == "B" && (S.WidgetOn || _touring);
        if (widgetOn && Surface(ref _widget, () => new WidgetSurface(this), Arrange) is { } widget)
        {
            widget.PlaceFor(null);
            var onFsScreen = fs != null && widget.AnchorScreen.Device == fs.Device;
            if (onFsScreen) widget.HideNow();
            else if (!widget.IsShown)
            {
                widget.Show(_introPending ? new { type = "intro" } : null);
                _introPending = false;
            }
        }
        else if (_widget is { IsShown: true }) _widget.Hide();

        // Taskbar lyrics (B only)
        var stripOn = !hidden && mode == "B" && S.StripOn;
        if (stripOn && Surface(ref _strip, () => new StripSurface(this), Arrange) is { } strip && strip.Place())
        {
            var onFsScreen = fs != null && Screens.Of(strip.Hwnd).Device == fs.Device;
            if (onFsScreen) strip.HideNow(); else if (!strip.IsShown) strip.Show();
        }
        else if (_strip is { IsShown: true }) _strip.Hide();

        // Wallpaper lyrics (A)
        if (!S.HiddenAll && mode == "A")
        {
            if (Surface(ref _stage, () => new StageSurface(this), Arrange) is { IsShown: false } stage)
                stage.ShowOn(Picked("A") ?? work);
        }
        else if (_stage is { IsShown: true }) _stage.Hide();

        // Game subtitles (C): on the full-screen game's monitor, else the one picked for C, else the game monitor
        if (!hidden && mode == "C")
            Surface(ref _caption, () => new CaptionSurface(this), Arrange)?.ShowOn(fs ?? Picked("C") ?? game);
        else if (_caption is { IsShown: true }) _caption.Hide();

        // The free lyrics window follows "모두 숨기기"
        if (S.HiddenAll && _lyricsWindow is { IsShown: true }) _lyricsWindow.Hide();
        UpdateStageReactive();
    }

    // ---------------------------------------------------------------- A: the background moves with the music
    Audio.Loopback? _beat;
    double _beatLp, _beatSq, _beatBass;
    int _beatCount;

    void UpdateStageReactive()
    {
        var want = S.StageReactive && _applied == "A" && _stage is { IsShown: true, IsReady: true } && !S.HiddenAll;
        if (want && _beat == null) _beat = Audio.StartLoopback(OnBeatSamples);
        else if (!want && _beat != null) { _beat.Dispose(); _beat = null; }
    }

    /// <summary>On the loopback thread: loudness and bass, 25 times a second.</summary>
    void OnBeatSamples(float[] buf, int n, int rate)
    {
        var a = 1 - Math.Exp(-2 * Math.PI * 150 / rate); // one-pole low-pass: the bass
        for (var i = 0; i < n; i++)
        {
            double x = buf[i];
            _beatLp += a * (x - _beatLp);
            _beatSq += x * x;
            _beatBass += _beatLp * _beatLp;
            if (++_beatCount < rate / 25) continue;
            var l = Math.Round(Math.Sqrt(_beatSq / _beatCount), 4);
            var b = Math.Round(Math.Sqrt(_beatBass / _beatCount), 4);
            _beatSq = _beatBass = 0;
            _beatCount = 0;
            UiThread.Run(() => { if (_stage is { IsShown: true, IsReady: true }) _stage.Post(new { type = "beat", l, b }); });
        }
    }

    void OnSurfaceLost(WebSurface lost)
    {
        if (_quitting) return;
        if (!lost.Initialized && lost.WasShown &&
            lost is WidgetSurface or StripSurface or StageSurface or IslandSurface or CaptionSurface or HomeSurface)
            _ = RetryStartAsync(lost.GetType(), () => _ = ReplaceLostAsync(lost));
        else _ = ReplaceLostAsync(lost);
    }

    // Re-evaluate mode and fullscreen placement after a loss. Popups and transient
    // notifications are recreated on demand so stale actions cannot reopen.
    async Task ReplaceLostAsync(WebSurface lost)
    {
        if (_quitting) return;
        try
        {
            if (lost == _stage || lost == _widget || lost == _strip || lost == _island || lost == _caption)
            {
                if (lost == _stage) { _beat?.Dispose(); _beat = null; }
                if (lost == _widget && lost.IntroPending) _introPending = true;
                if (lost == _island) _island = null;
                if (lost == _caption) _caption = null;
                Arrange();
            }
            else if (lost == _toast) _toast = null;
            else if (lost == _menu) _menu = null;
            else if (lost == _ctx) _ctx = null;
            else if (lost == _fix) _fix = null;
            else if (lost == _tour) { _tour = null; TourEnded(); }
            else if (lost == _firstRun) { _firstRun = null; if (lost.WasShown) OpenFirstRun(); }
            else if (lost == _home)
            {
                _home = null;
                if (lost.WasShown) OpenHome(lost.IntroPending);
            }
            else if (lost == _settings)
            {
                var page = _settings.Page;
                _settings = null;
                if (lost.WasShown) OpenSettings(page);
            }
            else if (lost == _lyricsWindow)
            {
                _lyricsWindow = null;
                if (lost.WasShown && !S.HiddenAll) OpenLyricsWindow();
            }
            else if (lost == _panel)
            {
                var tab = _panel.Tab;
                _panel = null;
                if (lost.WasShown) TogglePanel(tab);
            }
            else if (lost is PickerSurface picker && _pickers.Remove(picker) && _picking != null)
                MonitorPicked(null, false);
            if (Live.Any(s => s.IsShown)) Meter.Attach(await WebSurface.Environment);
        }
        catch (Exception ex) { Log.Write($"could not restore {_applied}: {ex.Message}"); }
    }

    // ---------------------------------------------------------------- 섬 · media flyout · 다음 곡
    Screen WidgetScreen => _widget?.AnchorScreen ?? Screens.Roles().Work;
    Screen FlyoutScreen() => Screens.ByDevice(S.IslandMonitor) ?? WidgetScreen;

    public void WidgetMoved()
    {
        // A drop can change the default island monitor or put the card over a game.
        if (_fullscreen != null || (S.IslandOn && string.IsNullOrEmpty(S.IslandMonitor))) Arrange();
    }

    /// <summary>Shows a flyout on the island (volume, media, next song, a recognized song) for a moment.</summary>
    async void Flash(object message)
    {
        var screen = FlyoutScreen();
        if (_fullscreen != null && _fullscreen.Device == screen.Device) return; // never over a game
        if (S.HiddenAll) return;
        if (await ReadyAsync(Island) is { } isl && _fullscreen?.Device != screen.Device && !S.HiddenAll)
            isl.Flash(message, screen);
    }

    void OnMediaKey(MediaKeys.Key key)
    {
        if (!S.MediaFlyout) return;
        if (key is MediaKeys.Key.Next or MediaKeys.Key.Previous or MediaKeys.Key.PlayPause or MediaKeys.Key.Stop)
            Flash(new { type = "flash", kind = "media", ms = 3000 });
    }

    DateTime _speakerQuietUntil = DateTime.UtcNow.AddSeconds(5);

    void OnSpeakerVolume()
    {
        if (!S.MediaFlyout || DateTime.UtcNow < _speakerQuietUntil) return;
        if (Audio.SpeakerVolume() is { } v) Flash(new { type = "flash", kind = "volume", level = v.Level, muted = v.Muted });
    }

    PearClient.SongRef? _nextSong;

    /// <summary>YouTube's small list thumbnails ask for 60 px; the same picture at a size that stays sharp.</summary>
    static string BiggerThumb(string url) =>
        System.Text.RegularExpressions.Regex.Replace(url, @"=w\d+-h\d+", "=w240-h240");

    /// <summary>The song after the current one in Pear's queue.</summary>
    async Task<PearClient.SongRef?> NextFromQueueAsync()
    {
        var q = await Pear.QueueAsync();
        if (q is not { Count: > 0 }) return null;
        var cur = q.FindIndex(i => i.IsCurrent);
        var n = cur >= 0 && cur + 1 < q.Count ? q[cur + 1] : null;
        return n?.VideoId is { } id ? new PearClient.SongRef(id, n.Title, n.Artist ?? "", n.ThumbnailUrl, null) : null;
    }

    bool CanShowNext(TrackContext track)
    {
        var now = Media.Current;
        if (!Current(track) || !S.UpNext || _applied == "D" || S.HiddenAll || _sleepEndOfSong ||
            !now.IsPear || !now.Playing || now.DurationMs < 30000) return false;
        return now.DurationMs - Media.PositionNow() is > 0 and <= 11000;
    }

    void UpNextTick()
    {
        var track = _track;
        if (track.UpNextShown || track.UpNextBusy || !CanShowNext(track)) return;
        if (Media.Current.DurationMs - Media.PositionNow() >= 7000) _ = ShowUpNextAsync(track);
    }

    async Task ShowUpNextAsync(TrackContext track)
    {
        track.UpNextBusy = true;
        try
        {
            var n = await Pear.NextSongAsync();
            if (!CanShowNext(track)) return;
            if (n == null || string.IsNullOrEmpty(n.Image))
            {
                var queued = await NextFromQueueAsync();
                if (!CanShowNext(track)) return;
                n ??= queued ?? _nextSong;
                if (queued?.Image is { Length: > 0 } image && n != null && queued.VideoId == n.VideoId) n = n with { Image = image };
            }
            if (n == null || n.VideoId == Media.Current.VideoId || (Media.Current.VideoId == null && Matches(Media.Current, n))) return;
            if (n.Image is { Length: > 0 } small) n = n with { Image = BiggerThumb(small) };
            var up = new { type = "upnext", title = n.Title, artist = n.Artist, image = n.Image };
            foreach (var screen in new WebSurface?[] { _widget, _strip })
            {
                if (screen is not { IsShown: true, IsReady: true }) continue;
                screen.Post(up);
                track.UpNextShown |= screen.IsShown;
            }
            if (_island is { Persistent: true, IsShown: true } || !track.UpNextShown)
            {
                var island = await ReadyAsync(Island);
                if (island == null || !CanShowNext(track)) return;
                var screen = FlyoutScreen();
                if (_fullscreen?.Device == screen.Device) return;
                island.Flash(new { type = "flash", kind = "next", title = n.Title, artist = n.Artist, image = n.Image, ms = 5000 }, screen);
                track.UpNextShown |= island.IsShown;
            }
            if (track.UpNextShown) Log.Write($"up next: {n.Title}");
        }
        finally { track.UpNextBusy = false; }
    }

    // ---------------------------------------------------------------- 따라갈 플레이어
    Services.MenuItem PlayerMenu()
    {
        var players = Media.Players();
        var items = new List<Services.MenuItem> { new(PlayerCmdBase, "자동 (Pear 먼저)", S.PreferredPlayer == "") };
        if (players.Count > 0) items.Add(Services.MenuItem.Separator);
        for (var i = 0; i < players.Count && i < 20; i++)
            items.Add(new(PlayerCmdBase + 1 + i, players[i].Name + (players[i].Playing ? " · 재생 중" : ""), players[i].Id == S.PreferredPlayer || S.PreferredPlayer == "" && players[i].Id == Media.SessionId));
        _playerChoices = players;
        var title = S.PreferredPlayer == "" ? "따라갈 플레이어 · 자동" : $"따라갈 플레이어 · {players.FirstOrDefault(p => p.Id == S.PreferredPlayer).Name ?? "없음"}";
        return new(0, title, Children: items);
    }

    const int PlayerCmdBase = 1000;
    IReadOnlyList<(string Id, string Name, bool Playing)> _playerChoices = [];

    void ChoosePlayer(int index)
    {
        S.PreferredPlayer = index < 0 ? "" : _playerChoices.ElementAtOrDefault(index).Id ?? "";
        FlowSettings.Save();
        Log.Write($"player: {(S.PreferredPlayer == "" ? "auto" : S.PreferredPlayer)}");
        Media.Repick();
    }

    /// <summary>Once a second: full-screen apps, being away, and "일시정지하면 위젯 숨기기".</summary>
    void ModeTick()
    {
        SleepTick();
        UpNextTick();
        var fsNow = Screens.OwnWindowInFront() ? _fullscreen : Screens.FullscreenScreen();
        var fsChanged = fsNow?.Device != _fullscreen?.Device;
        _fullscreen = fsNow;
        ShowVolumeWarning();

        var idle = Native.IdleSeconds();
        _desired = fsNow != null && S.AutoGame ? "C" : S.AutoIdle && idle >= S.IdleMinutes * 60 ? "A" : "B";
        if (_desired == _lastDesired) _stableTicks++; else { _stableTicks = 0; _lastDesired = _desired; }

        var pauseHide = S.HideWhenPaused && _pausedSince is { } since && DateTime.UtcNow - since > TimeSpan.FromSeconds(5);
        var pauseChanged = pauseHide != _pauseHidden;
        _pauseHidden = pauseHide;

        if (S.AutoMode && !_touring && !S.HiddenAll && _stableTicks >= 2 && _desired != _applied)
        {
            ApplyMode(_desired, auto: true);
            return;
        }
        if (fsChanged || pauseChanged) Arrange();
    }

    // ================================================================ screens

    public void ShowHome() => OpenHome(false);

    void OpenHome(bool intro)
    {
        if (_quitting) return;
        var home = Surface(ref _home, () => new HomeSurface(this), () => OpenHome(intro));
        if (intro) home?.Show(new { type = "intro" });
        else home?.BringToFront();
    }

    void ShowWidget()
    {
        S.HiddenAll = false;
        S.WidgetClosed = false;
        if (_applied is not ("B" or "C")) ApplyMode("B", auto: false);
        else { FlowSettings.Save(); Arrange(); PushModes(); }
    }

    /// <summary>The widget's ×: in B the taskbar lyrics stay; with nothing left on screen it becomes D.</summary>
    public void HideWidget()
    {
        S.WidgetClosed = true;
        FlowSettings.Save();
        if (_applied == "B" && _strip is not { IsShown: true }) { ApplyMode("D", auto: false); return; }
        Arrange();
        PushModes();
    }

    void ToggleHideAll()
    {
        S.HiddenAll = !S.HiddenAll;
        FlowSettings.Save();
        Arrange();
        PushModes();
    }

    ToastSurface? Toast => Surface(ref _toast, () => new ToastSurface(this));

    void PopToast()
    {
        if (_island is { Persistent: true, IsShown: true }) { if (S.SongToast) Flash(new { type = "flash", kind = "media", ms = 3200 }); return; }
        if (!S.SongToast || S.HiddenAll || _applied == "D") return;
        if (_fullscreen != null && _applied != "C") return; // never over a game
        Screen screen;
        var corner = S.ToastPosition;
        if (_applied == "C" && _fullscreen != null)
        {
            screen = Screens.All().FirstOrDefault(s => s.Device != _fullscreen.Device) ?? Screens.Roles().Work;
            corner = ToastCorner.BottomLeft; // mockup C: bottom-left of the free monitor
        }
        else screen = _applied == "B" ? WidgetScreen : Screens.Roles().Work;
        Toast?.Pop(screen, corner);
    }

    public async void ShowModeMenu(Native.RECT? anchor)
    {
        var menu = await ReadyAsync(() => _menu is { IsClosed: false } ? _menu : _menu = new ModeMenuSurface(this));
        menu?.Open(anchor);
    }

    public async void ShowLyricsFix(Native.RECT? anchor)
    {
        var fix = await ReadyAsync(Fix);
        fix?.Open(anchor);
    }

    public async void OpenSettings(string page)
    {
        if (await ReadyAsync(Settings) is not { } settings) return;
        settings.Go(page);
        if (settings.IsShown) { settings.BringToFront(); return; }
        settings.Center();
        settings.Show();
    }

    // ---------------------------------------------------------------- memory
    // Every screen is its own little browser page (10–60 MB each). The ones used now and then are made ready a
    // few seconds after start (so they open at once), and after sitting hidden for a while they are closed to give
    // the memory back; the next time they are opened they are simply made again (a fraction of a second).
    void ReleaseIdleScreens()
    {
        if (_quitting) return;
        var now = DateTime.UtcNow;
        bool Idle(WebSurface? s, double minutes) => s is { IsClosed: false, IsShown: false, HiddenSince: { } h } && (now - h).TotalMinutes >= minutes;
        void Release(WebSurface s, string name) { Log.Write($"memory: closed the hidden {name}"); s.Close(); }

        if (Idle(_settings, 10)) { Release(_settings!, "settings"); _settings = null; }
        if (Idle(_fix, 10)) { Release(_fix!, "lyrics fix"); _fix = null; }
        if (Idle(_firstRun, 2)) { Release(_firstRun!, "first-run"); _firstRun = null; }
        if (Idle(_lyricsWindow, 20)) { Release(_lyricsWindow!, "lyrics window"); _lyricsWindow = null; }
        if (Idle(_panel, 20)) { Release(_panel!, "music panel"); _panel = null; }
        if (Idle(_caption, 15)) { Release(_caption!, "game subtitles"); _caption = null; }
        if (_island is { Persistent: false } && Idle(_island, 30) && !S.MediaFlyout && !S.UpNext) { Release(_island, "island"); _island = null; }
        if (_picking != null) return;
        for (var i = _pickers.Count - 1; i >= 0; i--)
            if (Idle(_pickers[i], 3)) { Release(_pickers[i], "monitor picker"); _pickers.RemoveAt(i); }
    }

    async Task PrewarmAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(4));
        await ReadyAsync(Settings);
        await ReadyAsync(Fix);
        await ReadyAsync(LyricsWindow);
        await ReadyAsync(Panel);
        if (S.MediaFlyout || S.UpNext) await ReadyAsync(Island);
        await ReadyAsync(ContextMenu);
    }

    async void OpenFirstRun()
    {
        if (await ReadyAsync(() => _firstRun = new FirstRunSurface(this)) is { } first)
            first.Show(new { type = "intro" });
        else OpenHome(true);
    }

    public void FirstRunEnded(bool tour)
    {
        Startup.Apply(S.StartWithWindows);
        Arrange();
        if (tour) UiThread.After(TimeSpan.FromMilliseconds(500), StartTour);
        else OpenHome(true);
    }

    bool _touring;
    (string Mode, bool Auto)? _beforeTour;

    public async void StartTour()
    {
        try
        {
            if (_quitting) return;
            if (_touring)
            {
                if (_tour is { IsShown: true } running) running.BringToFront();
                return; // a second click can also arrive while waiting for the widget
            }
            _tour?.Close();
            _tour = null;
            Log.Write("tour: starting");
            // The tour points at the real widget and taskbar lyrics, so show B first (put back afterwards).
            _touring = true;
            _beforeTour = (_applied, S.AutoMode);
            if (_applied != "B" || S.HiddenAll || S.WidgetClosed) ApplyMode("B", auto: false);
            else Arrange();
            await Task.Delay(700);
            _widget?.Post(new { type = "reportRects" });
            await Task.Delay(250);
            if (_quitting) return;
            if (_widget is not { IsShown: true }) { Log.Write("tour: the widget is not on screen"); TourEnded(); return; }
            var screen = _widget.AnchorScreen;
            var win = _widget.WindowRect(); // origin only: reportRects is relative to the reserve
            var strip = _strip is { IsShown: true } ? _strip.ContentRect() : (Native.RECT?)null;
            object Rel(Native.RECT r) => new[] { r.Left - screen.Bounds.Left, r.Top - screen.Bounds.Top, r.Width, r.Height };
            var targets = new
            {
                widgetWindow = Rel(win),
                widget = _widget.TourRects,
                widgetZoom = _widget.CssScale / screen.Scale,
                strip = strip is { } sr && Screens.At(sr.Left, sr.Top).Device == screen.Device ? Rel(sr) : null,
            };
            var tour = _tour = new TourSurface(this);
            await tour.InitAsync();
            if (_quitting || tour != _tour || !tour.IsReady) return;
            tour.Start(screen, targets);
            Log.Write($"tour: shown on {screen.Name}");
            // only now that the tour is really up: the windows it would cover step aside
            if (_home is { IsShown: true } h && Screens.Of(h.Hwnd).Device == screen.Device) h.Hide();
            _settings?.Hide();
        }
        catch (Exception ex)
        {
            Log.Write($"tour failed: {ex}");
            try { _tour?.Close(); } catch (Exception) { }
            _tour = null;
            TourEnded();
        }
    }

    /// <summary>Tour over: the mode and auto switching go back to what they were.</summary>
    public void TourEnded()
    {
        if (!_touring) return;
        _touring = false;
        if (_beforeTour is { } before)
        {
            _beforeTour = null;
            if (before.Auto) { SetAuto(true); Arrange(); return; }
            if (before.Mode != _applied) { ApplyMode(before.Mode, auto: false); return; }
        }
        Arrange();
    }

    async void OpenLyricsWindow()
    {
        if (await ReadyAsync(LyricsWindow) is not { } lyrics) return;
        lyrics.BringToFront();
        // an open music panel joins it
        if (_panel is { IsShown: true, IsDocked: false } p && S.PanelDocked) p.DockTo(lyrics);
        lyrics.PanelShown(_panel is { IsShown: true });
    }

    // ================================================================ settings window

    /// <summary>설정 → Pear 기능: Discord / 크로스페이드 (Pear restarts for it).</summary>
    async Task SetPearPluginAsync(string id, bool on, WebSurface from)
    {
        var name = id == "discord" ? "Discord에 듣는 곡 표시" : "크로스페이드";
        if (PearProcess.IsRunning()) from.Post(new { type = "toast", text = $"{name}를 바꾸려고 Pear를 잠깐 다시 켜요" });
        _volume.Reset(starting: true);
        var ok = await PearPlugins.SetAsync(id, on, Pear);
        if (_quitting) return;
        _volume.Crossfade = PearPlugins.IsEnabled("crossfade");
        _volume.Reset(starting: true);
        var text = ok ? $"{name} {(on ? "켰어요" : "껐어요")}" : $"{name}를 바꾸지 못했어요 · 로그를 봐 주세요";
        if (from is ToastSurface) Flash(new { type = "flash", kind = "next", label = "Pear 설정", title = text, ms = 4000 });
        else from.Post(new { type = "toast", text });
        if (ok && on && id == "discord") Log.Write("Discord: needs the Discord app running on this PC");
        _ = _volume.RefreshAsync(12);
        PushSettingsIfOpen();
    }

    void PushSettingsIfOpen()
    {
        foreach (var s in new WebSurface?[] { _settings, _firstRun }) if (s is { IsShown: true }) PushSettings(s, withPearStatus: false);
    }

    public void PushSettings(WebSurface to, bool withPearStatus = true)
    {
        var (work, game) = Screens.Roles();
        // Everything the settings screens show, without the Pear access token.
        var node = JsonSerializer.SerializeToNode(S, SettingsJson)!.AsObject();
        node.Remove("pearToken");
        node.Remove("lastSong");
        node.Remove("recentSongs");
        node.Remove("bLook");
        node["pearDiscord"] = PearPlugins.IsEnabled("discord");
        node["pearCrossfade"] = PearPlugins.IsEnabled("crossfade");
        to.Post(new
        {
            type = "settings",
            s = node,
            monitors = Screens.All().Select(m => new { device = m.Device, name = m.Name, primary = m.Primary, w = m.Bounds.Width, h = m.Bounds.Height, x = m.Bounds.Left }).ToArray(),
            work = work.Device,
            game = game.Device,
            sources = S.LyricsOrder.Select(x => new { id = x.ToString(), name = LyricsSourceInfo.Name(x), desc = LyricsSourceInfo.Description(x), on = S.LyricsEnabled.Contains(x), available = x != LyricsSource.AppleMusic }).ToArray(),
            hotkeys = Hotkeys.Actions.Select(a => new { id = a.Id, label = a.Label, keys = S.Hotkeys.GetValueOrDefault(a.Id, ""), failed = _hotkeys?.Failed.Contains(a.Id) == true }).ToArray(),
            cached = LyricsService.CachedCount(),
            version = typeof(FlowApp).Assembly.GetName().Version?.ToString(3),
            pearInstalled = PearProcess.Installed,
        });
        if (withPearStatus) _ = PushPearStatusAsync(to);
    }

    /// <summary>While the settings page records a new shortcut, the old ones must not fire.</summary>
    public void SuspendHotkeys(bool on)
    {
        if (_quitting) return;
        if (on) _hotkeys?.Release();
        else _hotkeys?.Apply();
    }

    static readonly JsonSerializerOptions SettingsJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    async Task PushPearStatusAsync(WebSurface to)
    {
        var ms = await Pear.PingAsync();
        to.Post(new { type = "pearStatus", ok = ms != null, ms, running = PearProcess.IsRunning(), installed = PearProcess.Installed });
    }

    /// <summary>One setting changed in the settings window (or first run): save, apply, tell every screen.</summary>
    public void ChangeSetting(JsonElement msg, WebSurface from)
    {
        var key = msg.GetProperty("key").GetString() ?? "";
        var v = msg.GetProperty("value");
        bool B() => v.ValueKind == JsonValueKind.True;
        int I() => v.ValueKind == JsonValueKind.Number ? v.GetInt32() : int.TryParse(v.GetString(), out var n) ? n : 0;
        string Str() => v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString();
        T E<T>() where T : struct, Enum => Enum.TryParse<T>(Str(), true, out var e) ? e : default;

        switch (key)
        {
            // 일반
            case "startWithWindows": S.StartWithWindows = B(); S.StartupChosen = true; Startup.Apply(S.StartWithWindows); break;
            case "pearHidden": S.PearHidden = B(); break;
            case "hideWhenPaused": S.HideWhenPaused = B(); S.PauseHideChosen = true; break;
            case "songToast": S.SongToast = B(); break;
            case "islandOn": SetIsland(B()); break;
            case "stripOn": SetStrip(B()); break;
            case "widgetOn": S.WidgetOn = B(); S.WidgetClosed = false; FlowSettings.Save(); Arrange(); PushModes(); break;
            case "mediaFlyout": S.MediaFlyout = B(); if (S.MediaFlyout) { MediaKeys.Start(); Audio.WatchSpeakerVolume(); } else MediaKeys.Stop(); break;
            case "upNext": S.UpNext = B(); break;
            case "stageReactive": S.StageReactive = B(); UpdateStageReactive(); break;
            case "pearDiscord": _ = SetPearPluginAsync("discord", B(), from); break;
            case "pearCrossfade": _ = SetPearPluginAsync("crossfade", B(), from); break;
            case "toastPosition": S.ToastPosition = E<ToastCorner>(); Toast?.Pop(Screens.Roles().Work, S.ToastPosition); break;
            case "checkUpdates": S.CheckUpdates = B(); break;
            // 모드 · 배치
            case "autoMode": S.AutoMode = B(); _stableTicks = 0; break;
            case "autoGame": S.AutoGame = B(); break;
            case "autoIdle": S.AutoIdle = B(); break;
            case "idleMinutes": S.IdleMinutes = Math.Clamp(I(), 1, 120); break;
            case "workMonitor": S.WorkMonitor = Str(); if (S.GameMonitor == S.WorkMonitor) S.GameMonitor = ""; Arrange(); break;
            case "gameMonitor": S.GameMonitor = Str(); if (S.GameMonitor == S.WorkMonitor) S.WorkMonitor = ""; Arrange(); break;
            case "resetLayout": S.WidgetRight = S.WidgetBottom = null; S.WidgetWidth = S.WidgetHeight = null; S.StripLeft = null; S.StripWidth = 420; S.StripLevel = 0; Arrange(); break;
            case "saveLayoutB": // the widget and strip positions are saved whenever they are moved; confirm it
                from.Post(new { type = "toast", text = "지금 위젯과 작업표시줄 가사 위치를 B 배치로 저장했어요" });
                break;
            case "mode": RequestMode(Str()); break;
            case "askMonitor": S.AskMonitor = B(); break;
            // 화면
            case "widgetStyle": S.WidgetStyle = E<WidgetStyle>(); break;
            case "widgetSize": _widget?.SetSize(E<WidgetSize>()); break;
            case "blur": S.BlurPercent = Math.Clamp(I(), 0, 100); break;
            case "opacity": S.OpacityPercent = Math.Clamp(I(), 0, 80); break;
            case "radius": S.CornerRadius = Math.Clamp(I(), 0, 40); break;
            case "mood": S.Mood = E<Mood>(); break;
            case "appearance": S.Appearance = E<Appearance>(); break;
            case "coverSlot": S.CoverSlot = E<CoverSlot>(); break;
            case "lyricsAlign": S.LyricsAlign = E<LyricsAlign>(); break;
            case "lyricsTextSize": S.LyricsTextSize = E<TextSize>(); break;
            // 가사
            case "lyricsOrder":
                var order = v.EnumerateArray().Select(x => Enum.TryParse<LyricsSource>(x.GetString(), out var s) ? s : (LyricsSource?)null).OfType<LyricsSource>().Distinct().ToList();
                foreach (var s in LyricsSourceInfo.DefaultOrder) if (!order.Contains(s)) order.Add(s);
                S.LyricsOrder = order;
                break;
            case "lyricsSource":
                if (Enum.TryParse<LyricsSource>(msg.GetProperty("source").GetString(), out var src) && src != LyricsSource.AppleMusic)
                { if (B()) S.LyricsEnabled.Add(src); else S.LyricsEnabled.Remove(src); }
                break;
            case "lyricsGlobalOffset":
                S.LyricsGlobalOffset = Math.Clamp((int)Math.Round(msg.GetProperty("value").GetDouble() / 100) * 100, -3000, 3000);
                SendLyricsOffset();
                break;
            case "showTranslation": S.ShowTranslation = B(); break;
            case "showRomanization": S.ShowRomanization = B(); break;
            case "hideCredits":
                S.LyricsHideCredits = B();
                if (_lyrics?.Result != null) SendLyrics(_lyrics);
                break;
            case "lyricsCache": S.LyricsCache = B(); break;
            case "clearCache": LyricsService.ClearCache(); break;
            // 단축키
            case "hotkey":
                var action = msg.GetProperty("action").GetString() ?? "";
                var text = Str();
                if (Hotkeys.Actions.Any(a => a.Id == action) && (text.Length == 0 || Hotkeys.TryParse(text, out _, out _)))
                {
                    S.Hotkeys[action] = text;
                    _hotkeys?.Apply();
                }
                break;
            case "hotkeysDefault": S.Hotkeys = Hotkeys.Defaults(); _hotkeys?.Apply(); break;
            // 연결
            case "pearWithFlow": S.PearWithFlow = B(); if (S.PearWithFlow) EnsurePear(); break;
            case "pearOnly": S.PearOnly = B(); Media.Refresh(); break;
            case "pearPort":
            case "pearReconnect":
                if (key == "pearPort") S.PearPort = Math.Clamp(I(), 1, 65535);
                Pear.Forget();
                _volume.Reset(starting: true);
                _ = _volume.RefreshAsync(12);
                break;
            // 도움말 · 정보
            case "hints": S.Hints = B(); break;
            case "openLogs": Shell.Open(FlowPaths.Logs); break;
            case "zipLogs":
                var zip = Shell.ZipLogs();
                from.Post(new { type = "toast", text = zip != null ? "바탕화면에 로그 압축 파일을 만들었어요" : "로그를 묶지 못했어요" });
                if (zip != null) Shell.Open(Path.GetDirectoryName(zip)!);
                break;
            case "checkUpdate":
                from.Post(new { type = "toast", text = "개인용 빌드라 업데이트 서버가 없어요 · 새 버전은 GitHub 빌드에서 받아요" });
                break;
            default:
                Log.Write($"unknown setting {key}");
                return;
        }
        FlowSettings.Save();
        if (key is "widgetStyle" or "widgetSize" or "blur" or "opacity" or "radius" or "mood" or "coverSlot" or "lyricsAlign" or "lyricsTextSize" or "showTranslation" or "showRomanization" or "hints")
            PushLook();
        if (key is "autoMode" or "mode") PushModes();
        // Every open settings-like screen shows the new values.
        foreach (var s in new WebSurface?[] { _settings, _firstRun }) if (s is { IsShown: true }) PushSettings(s, withPearStatus: key is "pearPort" or "pearReconnect" or "pearWithFlow");
    }

    /// <summary>First run, step 1: is Pear there, signed in, and lyrics ready?</summary>
    public async Task CheckSetupAsync(FirstRunSurface to)
    {
        to.Post(new { type = "checks", pear = (bool?)null, signedIn = (bool?)null, lyrics = (bool?)null });
        if (S.PearWithFlow) EnsurePear();
        bool? pear = null;
        for (var i = 0; i < 6 && pear != true; i++)
        {
            pear = await Pear.PingAsync() != null;
            if (pear != true) await Task.Delay(1500);
        }
        bool? signedIn = pear == true ? await Pear.SignedInAsync() : false;
        to.Post(new { type = "checks", pear, signedIn, lyrics = true, installed = PearProcess.Installed });
    }

    // ================================================================ tray, shortcuts

    bool _arrangePending;

    bool OnHostMessage(uint msg, nint wParam, nint lParam)
    {
        if (msg == Program.WM_SHOW_HOME) { ShowHome(); return true; }
        // The widget's anchor can change DPI without Windows changing the DPI of its reserve.
        // Let the shell finish updating monitor and taskbar bounds before placing both overlays.
        if ((msg == 0x007E /* WM_DISPLAYCHANGE */ || msg == 0x001A /* WM_SETTINGCHANGE */) && !_arrangePending)
        {
            _arrangePending = true;
            UiThread.After(TimeSpan.FromMilliseconds(800), () =>
            {
                _arrangePending = false;
                if (!_quitting) Arrange();
            });
        }
        return false;
    }

    void OnHotkey(string action)
    {
        switch (action)
        {
            case "modeA": ApplyMode("A", auto: false); break;
            case "modeB": ApplyMode("B", auto: false); break;
            case "modeC": ApplyMode("C", auto: false); break;
            case "modeD": ApplyMode("D", auto: false); break;
            case "hideAll": ToggleHideAll(); break;
            case "toggle": _ = Media.TogglePlayAsync(); break;
            case "next": _ = Media.NextAsync(); break;
            case "prev": _ = Media.PreviousAsync(); break;
            case "volUp": _ = NudgeVolumeAsync(+5, flash: true); break;
            case "volDown": _ = NudgeVolumeAsync(-5, flash: true); break;
            case "lyricsSooner": NudgeOffset(+100); break;
            case "lyricsLater": NudgeOffset(-100); break;
        }
    }

    void UpdateTooltip(UsageSample usage)
    {
        var song = Media.Current is { Title.Length: > 0 } s ? $"{s.Title} · {s.Artist}" : "재생 중인 곡 없음";
        _tray?.SetTooltip($"Flow — {song}\n모드 {_applied} · {usage.Short}");
    }

    enum Cmd { Home = 1, ModeA, ModeB, ModeC, ModeD, Auto, HideAll, Lock, Small, Normal, Large, StyleCover, StyleAlbum, StyleMinimal, StyleGlass, Reset, LyricsWindow, Fix, Settings, Tour, Usage, Logs, Quit, HideWidget, Panel,
        SleepOff, Sleep15, Sleep30, Sleep45, Sleep60, Sleep90, SleepSong, Recognize, IslandToggle, StripToggle, WidgetToggle }

    Services.MenuItem SleepMenu()
    {
        var on = _sleepAt != null || _sleepEndOfSong;
        var title = _sleepEndOfSong ? "잠자기 타이머 · 이 곡 끝나면" : _sleepAt != null ? $"잠자기 타이머 · {SleepMinutesLeft}분 남음" : "잠자기 타이머";
        return new(0, title, on, Children: new Services.MenuItem[]
        {
            new((int)Cmd.Sleep15, "15분 뒤"),
            new((int)Cmd.Sleep30, "30분 뒤"),
            new((int)Cmd.Sleep45, "45분 뒤"),
            new((int)Cmd.Sleep60, "1시간 뒤"),
            new((int)Cmd.Sleep90, "1시간 30분 뒤"),
            new((int)Cmd.SleepSong, "이 곡 끝나면", _sleepEndOfSong),
            Services.MenuItem.Separator,
            new((int)Cmd.SleepOff, "끄기", !on, Enabled: on),
        });
    }

    static string Key(string action) => FlowSettings.Current.Hotkeys.TryGetValue(action, out var k) && k.Length > 0 ? "\t" + k : "";

    IEnumerable<Services.MenuItem> SizeAndStyleItems()
    {
        yield return new((int)Cmd.Small, "작게", S.WidgetSize == WidgetSize.Small);
        yield return new((int)Cmd.Normal, "보통", S.WidgetSize == WidgetSize.Normal);
        yield return new((int)Cmd.Large, "크게", S.WidgetSize == WidgetSize.Large);
        yield return Services.MenuItem.Separator;
        yield return new(0, "스타일", Children: new Services.MenuItem[]
        {
            new((int)Cmd.StyleCover, "앨범 배경", S.WidgetStyle == WidgetStyle.Cover),
            new((int)Cmd.StyleAlbum, "앨범 색", S.WidgetStyle == WidgetStyle.Album),
            new((int)Cmd.StyleMinimal, "미니멀", S.WidgetStyle == WidgetStyle.Minimal),
            new((int)Cmd.StyleGlass, "글래스", S.WidgetStyle == WidgetStyle.Glass),
        });
        yield return new((int)Cmd.Lock, "위젯 잠금", S.WidgetLocked);
        yield return new((int)Cmd.Reset, "제자리로 · 원래 크기");
    }

    /// <summary>The widget's menu (⋯, the top bar, right-click): main menu, modes, look, hide.</summary>
    public void ShowWidgetMenu()
    {
        var items = new List<Services.MenuItem>
        {
            new((int)Cmd.Home, "메인 메뉴 열기"),
            new((int)Cmd.Panel, "음악 패널 (대기열 · 내 음악)"),
            new((int)Cmd.LyricsWindow, "가사 창 열기"),
            new((int)Cmd.Fix, "가사 고치기 (싱크 · 다른 가사)"),
            SleepMenu(),
            new((int)Cmd.Recognize, "지금 나오는 곡 찾기"),
            Services.MenuItem.Separator,
            new(0, "모드", Children: new Services.MenuItem[]
            {
                new((int)Cmd.Auto, "자동", S.AutoMode),
                Services.MenuItem.Separator,
                new((int)Cmd.IslandToggle, "섬 (화면 위 가운데)", S.IslandOn),
                new((int)Cmd.StripToggle, "작업표시줄 가사", S.StripOn),
                Services.MenuItem.Separator,
                new((int)Cmd.ModeA, "A 감상형" + Key("modeA"), _applied == "A"),
                new((int)Cmd.ModeB, "B 작업형" + Key("modeB"), _applied == "B"),
                new((int)Cmd.ModeC, "C 게임형" + Key("modeC"), _applied == "C"),
                new((int)Cmd.ModeD, "D 숨김" + Key("modeD"), _applied == "D"),
            }),
            Services.MenuItem.Separator,
        };
        items.AddRange(SizeAndStyleItems());
        items.Add(Services.MenuItem.Separator);
        items.Add(PlayerMenu());
        items.Add(new((int)Cmd.Settings, "설정"));
        items.Add(new((int)Cmd.HideWidget, "위젯 숨기기"));
        ShowMenu(items);
    }

    ContextMenuSurface? _ctx;

    /// <summary>Flow's own menu at the pointer (the plain Windows one only if that can't open).</summary>
    async void ShowMenu(List<Services.MenuItem> items)
    {
        try
        {
            if (await ReadyAsync(ContextMenu) is { } menu)
            {
                menu.Open(items, id => Run((Cmd)id));
                if (!menu.IsClosed) return;
            }
        }
        catch (Exception ex) { Log.Write($"menu failed: {ex.Message}"); }
        if (!_quitting) Run((Cmd)PopupMenu.Show(_host.Handle, items));
    }

    void ShowTrayMenu()
    {
        var items = new List<Services.MenuItem>
        {
            new((int)Cmd.Home, "메인 메뉴 열기"),
            new((int)Cmd.Panel, "음악 패널"),
            SleepMenu(),
            new((int)Cmd.Recognize, "지금 나오는 곡 찾기"),
            PlayerMenu(),
            Services.MenuItem.Separator,
            new((int)Cmd.Auto, "자동으로 돌아가기", S.AutoMode),
            new((int)Cmd.ModeA, "A 감상형" + Key("modeA"), _applied == "A"),
            new((int)Cmd.ModeB, "B 작업형" + Key("modeB"), _applied == "B"),
            new((int)Cmd.ModeC, "C 게임형" + Key("modeC"), _applied == "C"),
            new((int)Cmd.ModeD, "D 숨김" + Key("modeD"), _applied == "D"),
            new((int)Cmd.HideAll, "가사 창 모두 숨기기" + Key("hideAll"), S.HiddenAll),
            Services.MenuItem.Separator,
            new((int)Cmd.IslandToggle, "섬 (화면 위 가운데)", S.IslandOn),
            new((int)Cmd.WidgetToggle, "위젯", S.WidgetOn),
            new((int)Cmd.StripToggle, "작업표시줄 가사", S.StripOn),
            Services.MenuItem.Separator,
            new(0, "위젯", Children: SizeAndStyleItems().ToList()),
            new((int)Cmd.LyricsWindow, "가사 창 열기"),
            new((int)Cmd.Fix, "가사 고치기"),
            new((int)Cmd.Settings, "설정"),
            new((int)Cmd.Tour, "1분 둘러보기"),
            Services.MenuItem.Separator,
            new((int)Cmd.Usage, $"사용량 · {Meter.Last.Short}"),
            new((int)Cmd.Logs, "로그 폴더 열기"),
            Services.MenuItem.Separator,
            new((int)Cmd.Quit, "Flow 끝내기"),
        };
        ShowMenu(items);
    }

    void Run(Cmd cmd)
    {
        switch (cmd)
        {
            case Cmd.Home: ShowHome(); break;
            case Cmd.ModeA: RequestMode("A"); break;
            case Cmd.ModeB: RequestMode("B"); break;
            case Cmd.ModeC: RequestMode("C"); break;
            case Cmd.ModeD: ApplyMode("D", auto: false); break;
            case Cmd.Auto: SetAuto(!S.AutoMode); break;
            case Cmd.HideAll: ToggleHideAll(); break;
            case Cmd.Lock: S.WidgetLocked = !S.WidgetLocked; FlowSettings.Save(); PushLook(); PushModes(); break;
            case Cmd.Small: _widget?.SetSize(WidgetSize.Small); PushLook(); break;
            case Cmd.Normal: _widget?.SetSize(WidgetSize.Normal); PushLook(); break;
            case Cmd.Large: _widget?.SetSize(WidgetSize.Large); PushLook(); break;
            case Cmd.StyleCover: _widget?.SetStyle(WidgetStyle.Cover); PushLook(); break;
            case Cmd.StyleAlbum: _widget?.SetStyle(WidgetStyle.Album); PushLook(); break;
            case Cmd.StyleMinimal: _widget?.SetStyle(WidgetStyle.Minimal); PushLook(); break;
            case Cmd.StyleGlass: _widget?.SetStyle(WidgetStyle.Glass); PushLook(); break;
            case Cmd.Reset:
                S.WidgetRight = S.WidgetBottom = null;
                S.WidgetWidth = S.WidgetHeight = null;
                FlowSettings.Save();
                Arrange();
                break;
            case Cmd.LyricsWindow: OpenLyricsWindow(); break;
            case Cmd.Fix: ShowLyricsFix(null); break;
            case Cmd.Settings: OpenSettings("general"); break;
            case Cmd.Tour: StartTour(); break;
            case Cmd.Usage: ShowUsage(); break;
            case Cmd.Logs: Shell.Open(FlowPaths.Logs); break;
            case Cmd.Quit: Quit(); break;
            case Cmd.HideWidget: HideWidget(); break;
            case Cmd.Panel: TogglePanel("now"); break;
            case Cmd.SleepOff: SetSleep(0); break;
            case Cmd.Sleep15: SetSleep(15); break;
            case Cmd.Sleep30: SetSleep(30); break;
            case Cmd.Sleep45: SetSleep(45); break;
            case Cmd.Sleep60: SetSleep(60); break;
            case Cmd.Sleep90: SetSleep(90); break;
            case Cmd.SleepSong: SetSleep(-1); break;
            case Cmd.Recognize: RecognizeNow(); break;
            case Cmd.IslandToggle: SetIsland(!S.IslandOn); break;
            case Cmd.StripToggle: SetStrip(!S.StripOn); break;
            case Cmd.WidgetToggle: S.WidgetOn = !S.WidgetOn; S.WidgetClosed = false; FlowSettings.Save(); Arrange(); PushModes(); PushSettingsIfOpen(); break;
            case >= (Cmd)PlayerCmdBase: ChoosePlayer((int)cmd - PlayerCmdBase - 1); break;
        }
    }

    async void ShowUsage()
    {
        var fps = _widget == null ? null : await _widget.MeasureFpsAsync();
        var u = Meter.Sample();
        var lines = string.Join("\n", u.Parts.Select(p => $"  {p.Name}: {p.Mb:0} MB, CPU {p.Cpu:0.0}%"));
        var frames = fps is int f ? $"위젯 화면: 초당 {f}프레임" : "위젯 화면: 숨겨져 있어서 프레임을 못 쟀어요";
        Log.Write($"usage check {u.Short}, fps {fps?.ToString() ?? "-"}");
        MessageBox($"지금 Flow가 쓰는 양 (작업 관리자 기준)\n\n전체: {u.TotalMb:0} MB, CPU {u.CpuPercent:0.0}%\n{frames}\n\n{lines}", "Flow 사용량");
    }

    bool _quitting;

    public async void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        _track.Lifetime.Cancel();
        _lyricsCts?.Cancel();
        WebSurface.Reshown -= Replay;
        WebSurface.LostSurface -= OnSurfaceLost;
        try { MediaKeys.Stop(); _beat?.Dispose(); } catch (Exception) { }
        Log.Write("quit");
        // Whatever happens below, the process ends within a few seconds.
        _ = Task.Delay(TimeSpan.FromSeconds(6)).ContinueWith(_ => { Log.Write("quit: forced exit"); Environment.Exit(0); });

        _meterTimer?.Dispose();
        _modeTimer?.Dispose();
        _idleTimer?.Dispose();
        _volumeTimer?.Dispose();
        _volume.Player(false, false, false);
        S.InterruptedFade = _volume.Recovery;
        _syncTimer?.Dispose();
        _hotkeys?.Release();
        _tray?.Dispose();
        foreach (var s in Live.ToList()) s.HideNow(); // gone from the screen at once
        Lyrics.FlushOffsets();
        FlowSettings.SaveNow();

        if (S.PearWithFlow && PearProcess.IsRunning())
        {
            // Ask Pear to quit; if its API isn't up (e.g. it was just started) or it doesn't listen, close it.
            try { await Pear.QuitAsync().WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
            for (var i = 0; i < 10 && PearProcess.IsRunning(); i++) await Task.Delay(150);
            if (PearProcess.IsRunning()) PearProcess.Kill();
        }

        foreach (var s in Live.ToList()) s.Close();
        _host.Dispose();
        Program.Quit();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);
    static void MessageBox(string text, string caption) => MessageBoxW(0, text, caption, 0x40 /* info */);
}
