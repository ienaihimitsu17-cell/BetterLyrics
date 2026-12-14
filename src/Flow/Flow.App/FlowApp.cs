using System.Runtime.InteropServices;
using System.Text.Json;
using Flow.Music;
using Flow.Services;
using Flow.Surfaces;

namespace Flow;

/// <summary>
/// Everything Flow is made of, created once: tray, shortcuts, media reader, and every screen.
/// After start-up, screens are only shown and hidden.
/// </summary>
internal sealed class FlowApp
{
    const int HotkeyWidget = 1;

    readonly MessageWindow _host;
    readonly bool _autostart;
    Tray? _tray;
    WidgetSurface? _widget;
    HomeSurface? _home;
    IDisposable? _meterTimer;
    CancellationTokenSource? _lyricsCts;
    string _lyricsKey = "";
    bool _hotkeyOk;
    object? _lastSongMessage, _lastLyricsMessage;
    RecentSong? _continueFrom; // what was playing when Flow last ran

    public MediaService Media { get; } = new();
    public PearClient Pear { get; } = new();
    public LyricsService Lyrics { get; } = new();
    public UsageMeter Meter { get; } = new();
    public WidgetSurface? Widget => _widget;

    public FlowApp(MessageWindow host, bool autostart)
    {
        _host = host;
        _autostart = autostart;
    }

    public async void Start()
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        Log.Write($"--- Flow {typeof(FlowApp).Assembly.GetName().Version} starting{(_autostart ? " (with Windows)" : "")}");
        FlowSettings.Load();
        _continueFrom = FlowSettings.Current.LastSong;

        _host.Message += OnHostMessage;
        _hotkeyOk = Native.RegisterHotKey(_host.Handle, HotkeyWidget, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, '2');
        if (!_hotkeyOk) Log.Write("Ctrl+Alt+2 is taken by another app (BetterLyrics?)");

        _tray = new Tray(_host);
        _tray.LeftClick += ShowHome;
        _tray.RightClick += ShowTrayMenu;

        Media.Changed += OnSongChanged;

        try
        {
            _widget = new WidgetSurface(this);
            _home = new HomeSurface(this);
            await Task.WhenAll(_widget.InitAsync(), _home.InitAsync());
            Meter.Attach(await WebSurface.Environment);
        }
        catch (Exception ex)
        {
            Log.Write($"screens failed to start: {ex}");
            MessageBox("Flow 화면을 열지 못했어요. 로그를 확인해 주세요:\n" + FlowPaths.Logs, "Flow");
        }

        // Started by the user: the launch intro, then the main menu. Started with Windows: quietly, widget only.
        if (_autostart)
        {
            if (FlowSettings.Current.WidgetVisible) _widget?.Show(new { type = "intro" });
        }
        else
        {
            _home?.Show(new { type = "intro" });
            if (FlowSettings.Current.WidgetVisible) _widget?.Show(new { type = "visible", value = true, animate = true });
        }

        await Media.StartAsync();
        _ = RefreshVolumeAsync();
        _ = LoadFeedAsync();

        _meterTimer = UiThread.Every(TimeSpan.FromSeconds(2), () => UpdateTooltip(Meter.Sample()));
        Log.Write($"ready in {started.ElapsedMilliseconds}ms");
    }

    // ---------------------------------------------------------------- song, lyrics, volume

    void Broadcast(object message)
    {
        _widget?.Post(message);
        _home?.Post(message);
    }

    /// <summary>A screen finished loading: give it the current song and lyrics right away.</summary>
    public void Replay(WebSurface surface)
    {
        if (_lastSongMessage != null) surface.Post(_lastSongMessage);
        if (_lastLyricsMessage != null) surface.Post(_lastLyricsMessage);
    }

    void OnSongChanged(NowPlaying now)
    {
        _lastSongMessage = new
        {
            type = "song",
            title = now.Title,
            artist = now.Artist,
            album = now.Album,
            art = now.Art,
            duration = now.DurationMs,
            position = now.PositionMs,
            at = now.PositionAt,
            playing = now.Playing,
            isPear = now.IsPear,
            palette = now.Palette,
        };
        Broadcast(_lastSongMessage);

        if (now.Key != _lyricsKey)
        {
            _lyricsKey = now.Key;
            _ = LoadLyricsAsync(now);
            if (now.IsPear)
            {
                _ = RefreshLikedAsync();
                _ = RememberSongAsync();
            }
        }
        UpdateTooltip(Meter.Last);
    }

    async Task LoadLyricsAsync(NowPlaying song)
    {
        _lyricsCts?.Cancel();
        var cts = _lyricsCts = new CancellationTokenSource();
        Broadcast(new { type = "lyrics", key = song.Key, synced = false, lines = Array.Empty<object>(), loading = true });
        try
        {
            var found = await Lyrics.GetAsync(song, cts.Token);
            if (cts.IsCancellationRequested) return;
            _lastLyricsMessage = new { type = "lyrics", key = found.Key, synced = found.Synced, lines = found.Lines.Select(l => new { t = l.T, text = l.Text }).ToArray(), source = found.Source };
            Broadcast(_lastLyricsMessage);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Saves Pear's current song (with its id) for "이어서 듣기", and sends what plays next.</summary>
    async Task RememberSongAsync()
    {
        await Task.Delay(1500); // Pear updates its song info a moment after the media session
        var song = await Pear.CurrentSongAsync();
        if (song != null)
        {
            FlowSettings.Current.LastSong = new RecentSong(song.VideoId, song.Title, song.Artist, song.Image);
            FlowSettings.Save();
        }
        var next = await Pear.NextSongAsync();
        _home?.Post(new { type = "next", title = next?.Title, artist = next?.Artist, image = next?.Image });
    }

    async Task RefreshLikedAsync()
    {
        var liked = await Pear.GetLikedAsync();
        if (liked != null) Broadcast(new { type = "liked", value = liked.Value });
    }

    public async Task LikeAsync()
    {
        if (!Media.Current.IsPear) return;
        if (await Pear.LikeAsync()) await RefreshLikedAsync();
    }

    async Task RefreshVolumeAsync()
    {
        var v = await Pear.GetVolumeAsync();
        if (v != null) Broadcast(new { type = "volume", value = v.Value });
    }

    /// <summary>Mouse wheel: Pear's volume in steps of 4; other players get the system volume keys.</summary>
    public async Task NudgeVolumeAsync(int direction)
    {
        if (Media.Current.IsPear)
        {
            var current = Pear.LastVolume ?? await Pear.GetVolumeAsync();
            if (current != null)
            {
                var next = Math.Clamp(current.Value + direction * 4, 0, 100);
                Broadcast(new { type = "volume", value = next, show = true });
                await Pear.SetVolumeAsync(next);
                return;
            }
        }
        byte key = direction > 0 ? (byte)0xAF : (byte)0xAE; // VK_VOLUME_UP / DOWN
        Native.keybd_event(key, 0, 0, 0);
        Native.keybd_event(key, 0, 2 /* KEYUP */, 0);
    }

    public async Task SetVolumeAsync(int value)
    {
        value = Math.Clamp(value, 0, 100);
        Broadcast(new { type = "volume", value });
        await Pear.SetVolumeAsync(value);
    }

    /// <summary>Playback commands shared by every screen.</summary>
    public bool HandlePlayback(string type, JsonElement msg)
    {
        switch (type)
        {
            case "toggle": _ = Media.TogglePlayAsync(); return true;
            case "next": _ = Media.NextAsync(); return true;
            case "prev": _ = Media.PreviousAsync(); return true;
            case "seek": _ = Media.SeekAsync(msg.GetProperty("ms").GetDouble()); return true;
            case "wheel": _ = NudgeVolumeAsync(msg.GetProperty("dy").GetDouble() < 0 ? +1 : -1); return true;
            case "volume": _ = SetVolumeAsync(msg.GetProperty("value").GetInt32()); return true;
            case "like": _ = LikeAsync(); return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- main menu: feed, search, modes

    /// <summary>Cards under "바로 듣기": where you left off, liked songs, a mix, and a mood for this time of day.</summary>
    public async Task LoadFeedAsync()
    {
        var cards = new List<object>();
        var cont = _continueFrom ?? FlowSettings.Current.LastSong;
        cards.Add(cont != null
            ? new { id = "continue", title = cont.Title, sub = cont.Artist, image = cont.Image, videoId = cont.VideoId, art = "continue" }
            : new { id = "continue", title = "이어서 듣기", sub = "Pear에서 한 곡 들으면 여기 생겨요", image = (string?)null, videoId = (string?)null, art = "continue" });
        cards.Add(new { id = "liked", title = "좋아요 표시한 곡", sub = "내가 좋아한 노래 전부", playlistId = "LM", art = "liked" });
        _home?.Post(new { type = "feed", cards });

        // The mix and the mood come from YouTube Music through Pear; fill them in when they arrive.
        var (moodWord, moodQuery) = DateTime.Now.Hour switch
        {
            >= 0 and < 5 => ("새벽", "새벽 감성 플레이리스트"),
            < 11 => ("아침", "아침 상쾌한 플레이리스트"),
            < 17 => ("오후", "나른한 오후 플레이리스트"),
            < 21 => ("저녁", "저녁 감성 플레이리스트"),
            _ => ("밤", "밤 감성 플레이리스트"),
        };
        var mixTask = Pear.BrowseAsync("FEmusic_home");
        var moodTask = Pear.SearchAsync(moodQuery);
        MusicItem? mix = null, mood = null;
        try
        {
            var home = await mixTask;
            var playlists = home?.Shelves.SelectMany(s => s.Items).Where(i => i.PlaylistId != null && i.Kind is MusicItemKind.Playlist or MusicItemKind.Album).ToList() ?? [];
            mix = playlists.FirstOrDefault(i => i.Title.Contains("믹스") || i.Title.Contains("Mix", StringComparison.OrdinalIgnoreCase)) ?? playlists.FirstOrDefault();
            var found = await moodTask;
            mood = found?.Shelves.SelectMany(s => s.Items).FirstOrDefault(i => i.Kind == MusicItemKind.Playlist && i.PlaylistId != null);
        }
        catch (Exception ex) { Log.Write($"feed failed: {ex.Message}"); }

        cards.Add(mix != null
            ? new { id = "mix", title = mix.Title, sub = string.IsNullOrEmpty(mix.Byline) ? "오늘의 믹스" : mix.Byline, playlistId = mix.PlaylistId, art = "mix" }
            : new { id = "mix", title = "오늘의 믹스", sub = "Pear를 켜면 추천이 와요", playlistId = (string?)null, art = "mix" });
        cards.Add(mood != null
            ? new { id = "mood", title = $"{moodWord} 감성", sub = mood.Title, playlistId = mood.PlaylistId, art = "mood-" + moodWord }
            : new { id = "mood", title = $"{moodWord} 감성", sub = "지금 시간에 어울리는 곡", playlistId = (string?)null, art = "mood-" + moodWord });
        _home?.Post(new { type = "feed", cards });
    }

    public async Task SearchAsync(string query, int token)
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
        _home?.Post(new { type = "results", token, query, items, error = page == null && !string.IsNullOrWhiteSpace(query) });
    }

    public void SetMode(string mode)
    {
        switch (mode)
        {
            case "B":
                _widget?.Show();
                FlowSettings.Current.WidgetVisible = true;
                break;
            case "D":
                _widget?.Hide();
                FlowSettings.Current.WidgetVisible = false;
                break;
            default:
                _home?.Post(new { type = "toast", text = mode == "A" ? "A 배경 가사는 다음 업데이트에서 켜져요" : "C 게임형은 다음 업데이트에서 켜져요" });
                return;
        }
        FlowSettings.Current.Mode = mode;
        FlowSettings.Save();
        PushModes();
    }

    public void PushModes() => _home?.Post(new { type = "modes", mode = FlowSettings.Current.Mode, auto = FlowSettings.Current.AutoMode });

    public void PushLook()
    {
        var s = FlowSettings.Current;
        _widget?.PushLook();
        _home?.Post(new { type = "widgetLook", size = s.WidgetSize, style = s.WidgetStyle });
    }

    // ---------------------------------------------------------------- tray, menus, shortcuts

    bool OnHostMessage(uint msg, nint wParam, nint lParam)
    {
        if (msg == Native.WM_HOTKEY && wParam == HotkeyWidget) { ToggleWidget(); return true; }
        if (msg == Program.WM_SHOW_HOME) { ShowHome(); return true; }
        return false;
    }

    public void ShowHome() => _home?.BringToFront();

    void ToggleWidget()
    {
        if (_widget == null) return;
        _widget.Toggle();
        FlowSettings.Current.WidgetVisible = _widget.IsShown;
        FlowSettings.Current.Mode = _widget.IsShown ? "B" : "D";
        FlowSettings.Save();
        PushModes();
    }

    void UpdateTooltip(UsageSample usage)
    {
        var song = Media.Current is { Title.Length: > 0 } s ? $"{s.Title} · {s.Artist}" : "재생 중인 곡 없음";
        _tray?.SetTooltip($"Flow — {song}\n{usage.Short}");
    }

    enum Cmd { Home = 1, Widget, Small, Normal, Large, StyleCover, StyleAlbum, StyleMinimal, StyleGlass, Reset, Usage, Logs, Quit }

    IEnumerable<Services.MenuItem> SizeAndStyleItems()
    {
        var s = FlowSettings.Current;
        yield return new((int)Cmd.Small, "작게", s.WidgetSize == WidgetSize.Small);
        yield return new((int)Cmd.Normal, "보통", s.WidgetSize == WidgetSize.Normal);
        yield return new((int)Cmd.Large, "크게", s.WidgetSize == WidgetSize.Large);
        yield return Services.MenuItem.Separator;
        yield return new(0, "스타일", Children: new Services.MenuItem[]
        {
            new((int)Cmd.StyleCover, "앨범 배경", s.WidgetStyle == WidgetStyle.Cover),
            new((int)Cmd.StyleAlbum, "앨범 색", s.WidgetStyle == WidgetStyle.Album),
            new((int)Cmd.StyleMinimal, "미니멀", s.WidgetStyle == WidgetStyle.Minimal),
            new((int)Cmd.StyleGlass, "글래스", s.WidgetStyle == WidgetStyle.Glass),
        });
        yield return new((int)Cmd.Reset, "제자리로 (오른쪽 아래)");
    }

    public void ShowWidgetMenu()
    {
        var items = SizeAndStyleItems().Append(Services.MenuItem.Separator)
            .Append(new Services.MenuItem((int)Cmd.Home, "메인 메뉴 열기"))
            .Append(new Services.MenuItem((int)Cmd.Widget, _hotkeyOk ? "위젯 숨기기\tCtrl+Alt+2" : "위젯 숨기기"));
        Run((Cmd)PopupMenu.Show(_host.Handle, items));
    }

    void ShowTrayMenu()
    {
        var shown = _widget?.IsShown == true;
        var items = new List<Services.MenuItem>
        {
            new((int)Cmd.Home, "메인 메뉴 열기"),
            new((int)Cmd.Widget, (shown ? "위젯 숨기기" : "위젯 보이기") + (_hotkeyOk ? "\tCtrl+Alt+2" : "")),
            new(0, "위젯", Children: SizeAndStyleItems().ToList()),
            Services.MenuItem.Separator,
            new((int)Cmd.Usage, $"사용량 · {Meter.Last.Short}"),
            new((int)Cmd.Logs, "로그 폴더 열기"),
            Services.MenuItem.Separator,
            new((int)Cmd.Quit, "Flow 끝내기"),
        };
        Run((Cmd)PopupMenu.Show(_host.Handle, items));
    }

    void Run(Cmd cmd)
    {
        switch (cmd)
        {
            case Cmd.Home: ShowHome(); break;
            case Cmd.Widget: ToggleWidget(); break;
            case Cmd.Small: _widget?.SetSize(WidgetSize.Small); PushLook(); break;
            case Cmd.Normal: _widget?.SetSize(WidgetSize.Normal); PushLook(); break;
            case Cmd.Large: _widget?.SetSize(WidgetSize.Large); PushLook(); break;
            case Cmd.StyleCover: _widget?.SetStyle(WidgetStyle.Cover); PushLook(); break;
            case Cmd.StyleAlbum: _widget?.SetStyle(WidgetStyle.Album); PushLook(); break;
            case Cmd.StyleMinimal: _widget?.SetStyle(WidgetStyle.Minimal); PushLook(); break;
            case Cmd.StyleGlass: _widget?.SetStyle(WidgetStyle.Glass); PushLook(); break;
            case Cmd.Reset:
                FlowSettings.Current.WidgetRight = FlowSettings.Current.WidgetBottom = null;
                FlowSettings.Save();
                _widget?.Place();
                break;
            case Cmd.Usage: ShowUsage(); break;
            case Cmd.Logs: System.Diagnostics.Process.Start("explorer.exe", FlowPaths.Logs); break;
            case Cmd.Quit: Quit(); break;
        }
    }

    async void ShowUsage()
    {
        var fps = _widget == null ? null : await _widget.MeasureFpsAsync();
        var u = Meter.Sample();
        var lines = string.Join("\n", u.Parts.Select(p => $"  {p.Name}: {p.Mb:0} MB, CPU {p.Cpu:0.0}%"));
        var frames = fps is int f ? $"위젯 화면: 초당 {f}프레임" : "위젯 화면: 숨겨져 있어서 프레임을 못 쟀어요";
        Log.Write($"usage check {u.Short}, fps {fps?.ToString() ?? "-"}");
        MessageBox($"지금 Flow가 쓰는 양 (작업 관리자 기준)\n\n전체: {u.TotalMb:0} MB, CPU {u.CpuPercent:0.0}%\n{frames}\n\n{lines}\n\n1분마다 로그에도 적혀요.", "Flow 사용량");
    }

    public void Quit()
    {
        Log.Write("quit");
        _meterTimer?.Dispose();
        Native.UnregisterHotKey(_host.Handle, HotkeyWidget);
        _tray?.Dispose();
        _host.Dispose();
        Program.Quit();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);
    static void MessageBox(string text, string caption) => MessageBoxW(0, text, caption, 0x40 /* info */);
}
