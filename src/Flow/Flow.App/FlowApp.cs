using System.Runtime.InteropServices;
using Flow.Services;
using Flow.Services.Lyrics;
using Flow.Surfaces;

namespace Flow;

// Startup, shutdown and shared state. Keep service and clock initializers in declaration order.
internal sealed partial class FlowApp
{
    readonly MessageWindow _host;
    readonly bool _autostart;
    bool _introPending; // started with Windows: the widget plays the logo intro when it first appears
    Tray? _tray;
    Hotkeys? _hotkeys;
    IDisposable? _meterTimer, _modeTimer, _idleTimer, _volumeTimer;
    IDisposable? _syncTimer;
    bool _mediaStarting, _mediaStarted;

    async Task StartMediaAsync()
    {
        if (_mediaStarting || _quitting) return;
        if (_mediaStarted) { Media.Refresh(); return; }
        _mediaStarting = true;
        try
        {
            for (int attempt = 0; attempt < 3 && !_quitting; attempt++)
            {
                if (attempt > 0) await Task.Delay(attempt * 2000);
                if (_quitting) break;
                try { await Media.StartAsync(); _mediaStarted = true; break; }
                catch (Exception ex) { Log.Write($"media startup: {ex.GetType().Name}"); }
            }
        }
        finally { _mediaStarting = false; }
    }

    bool _quitting;

    CancellationTokenSource? _lyricsCts;
    string _lyricsKey = "";
    LyricsState? _lyrics;
    object? _lastSongMessage, _lastLyricsMessage;
    object? _lastVolumeMessage, _lastLikedMessage;
    VolumeController _volume = null!;
    RecentSong? _continueFrom; // what was playing when Flow last ran
    int _lyricsVersion;
    PearClient.SongRef? _nextSong;

    public MediaService Media { get; } = new();
    public PearClient Pear { get; } = new();
    public LyricsService Lyrics { get; } = new();
    readonly ResourceBudget _budget = new();
    public UsageMeter Meter { get; } = new();
    public WidgetSurface? Widget => _widget;

    static FlowSettings S => FlowSettings.Current;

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
    CaptionSurface? _caption;
    PanelSurface? _panel;
    IslandSurface? _island;
    readonly List<PickerSurface> _pickers = [];
    string? _picking; // mode waiting for a monitor pick
    readonly Dictionary<Type, int> _startFailures = [];

    TrackContext _track = new(NowPlaying.Empty.RecordingKey, 0);
    NowPlaying _previous = NowPlaying.Empty;
    DateTime _songStarted = DateTime.UtcNow;
    DateTime? _pausedSince;
    DateTime? _silentSince; // nothing playing (paused, stopped or no song) since

    string _applied = "";
    string _desired = "B";
    int _stableTicks;
    readonly Screens.FullscreenState _fullscreen = new();
    Screen[] _covered = [];
    Screen? Fullscreen => _covered.FirstOrDefault();
    bool Covered(Screen screen) => _covered.Any(s => s.Device == screen.Device);
    DateTime _speakerQuietUntil = DateTime.UtcNow.AddSeconds(5);

    DateTime? _sleepAt;
    bool _sleepEndOfSong;
    long _sleepPlayback;
    bool _recognizing;
    bool _touring;

    public FlowApp(MessageWindow host, bool autostart)
    {
        _host = host;
        _autostart = autostart;
        _introPending = autostart;
    }

    public void Start()
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        Log.Write($"--- Flow {typeof(FlowApp).Assembly.GetName().Version} starting{(_autostart ? " (with Windows)" : "")}");
        FlowSettings.Load();
        Screens.Refresh();
        RetryMissingTargets();
        BindMonitors();
        StartOutputs();
        StartUpdates();
        StartPearUpdates();
        StartRemote();
        DesktopPointer.Pointer += (kind, x, y, d) => _stage?.OnPointer(kind, x, y, d);
        _continueFrom = S.LastSong;
        var (lead, fade) = PearPlugins.CrossfadeWindow();
        var output = _sessions = new SessionVolume(Pear, Audio.PearSessions, () =>
            Media.Current.IsPear && Media.Current.Playing &&
            Media.Current.DurationMs - Media.PositionNow() > 6000 + (_volume.Crossfade ? lead : 0),
            previous: S.PearSessionLimit, guardMs: fade, inspect: Pear.InspectVolumeAsync);
        Pear.Connection.Settled += PearSettled;
        output.LimitChanged += limit =>
        {
            var first = S.PearSessionLimit == null;
            S.PearSessionLimit = limit;
            FlowSettings.Save();
            if (first) PublishPearStatus();
        };
        output.WriteBlocked += () =>
        {
            if (!_quitting && Screens.Available)
                Toast?.Pop(Screens.Roles().Work, S.ToastPosition, "Windows가 Pear 음량 변경을 막았어요");
        };
        _volume = new VolumeController(output, S.LastVolume, PearPlugins.IsEnabled("crossfade"), S.InterruptedFade)
        {
            MixAt = MixAt,
            SameProcess = SamePearProcess,
            StillPaused = () => Media.Current.IsPear && Media.IsPaused,
        };
        output.PinCheckDue += () =>
        {
            if (!_quitting && !_volume.Pending) _ = _volume.RefreshAsync();
        };
        _volume.RecoveryChanged += recovery =>
        {
            if (S.InterruptedFade == recovery) return;
            S.InterruptedFade = recovery;
            // A mixer gain survives a crash. Save the matching restore guard before lowering it.
            if (recovery != null) FlowSettings.SaveNow();
            else FlowSettings.Save();
        };
        _volume.Changed += ShowVolume;
        _volume.Confirmed += level => { S.LastVolume = level; FlowSettings.Save(); };

        // Replay the Windows level to early pages, even before Windows publishes media metadata.
        UpdateVolumePlayer(Media.Current);
        Log.Write($"volume startup mode={output.Mode} displayed={_volume.Output?.ToString() ?? "?"} LastVolume={S.LastVolume} savedCap={S.PearSessionLimit} crossfade={_volume.Crossfade} meter=default-system-mix");

        _host.Message += OnHostMessage;
        _hotkeys = new Hotkeys(_host);
        _hotkeys.Pressed += OnHotkey;
        _hotkeys.Apply();

        _tray = new Tray(_host);
        _tray.ShellRestarted += () => QueueDisplayRefresh(force: true);
        _tray.LeftClick += ShowHome;
        _tray.RightClick += ShowTrayMenu;

        if (!FlowSettings.SaveBlocked) Startup.Apply(S.StartWithWindows);

        Media.Changed += now => OnSongChanged(now);
        Media.ArtworkChanged += SendSong;
        Media.MetadataChanged += () => _ = IdentifyAsync(_track, recheck: true);
        WebSurface.EnvironmentFailed += EnvironmentFailed;
        WebSurface.LostSurface += OnSurfaceLost;
        WebSurface.Reshown += Replay;
        WebSurface.DisplayScaleChanged += CheckDisplayScale;

        // Arrange starts only the selected overlays. Media startup need not wait for WebView2.
        _budget.Sample();
        ApplyMode(S.Mode, auto: false, first: true);

        if (!_autostart)
        {
            if (!FlowSettings.SaveBlocked && !S.FirstRunDone) OpenFirstRun();
            else OpenHome(true);
        }

        // Unknown preferences are not consent to launch or stop a separate app.
        if (FlowSettings.SaveBlocked)
        {
            FlowSettings.Resumed += SettingsRecovered;
            if (Screens.Available) Toast?.Pop(Screens.Roles().Work, S.ToastPosition, "설정을 읽지 못했어요. 저장할 때 다시 시도할게요");
        }
        else if (FlowSettings.Recovered) SettingsRecovered();
        if (!FlowSettings.SaveBlocked && S.PearWithFlow) EnsurePear();
        else Pear.Connection.RefreshProcess();

        // YouTube Music's own lyrics: found by the playing video (from Pear), so they are always this recording
        // Source searches run on workers. Keep Pear's auth and backoff state on the UI thread.
        var ui = TaskScheduler.FromCurrentSynchronizationContext();
        Task<T> OnUi<T>(Func<Task<T>> work) =>
            Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.None, ui).Unwrap();
        Services.Lyrics.YouTubeMusicSource.LyricsPageId = id => OnUi(async () =>
            id == Media.Current.VideoId ? (await WatchAsync(_track, id))?.Lyrics : await Pear.LyricsPageIdAsync(id));
        Services.Lyrics.YouTubeMusicSource.BrowseThroughPear = id => OnUi(() => Pear.BrowseRawAsync(id));

        Log.Write(PearPlugins.VolumeReport());
        if (_volume.IsPear && output.SessionLevel != null) output.Probe(0, "startup");
        _ = StartMediaAsync();
        if (_quitting) return;
        StartVolumePolling();
        _idleTimer = UiThread.Every(TimeSpan.FromSeconds(30), ReleaseIdleScreens);
        MediaKeys.Pressed += OnMediaKey;
        if (S.MediaFlyout) MediaKeys.Start();
        Audio.SpeakerVolumeChanged += OnSpeakerVolume;
        if (S.MediaFlyout) UiThread.After(TimeSpan.FromSeconds(3), Audio.WatchSpeakerVolume); // after start-up noise
        _syncTimer = UiThread.Every(TimeSpan.FromSeconds(20), () => _ = CheckDriftAsync());
        var sampleTick = 0;
        _meterTimer = UiThread.Every(TimeSpan.FromSeconds(2), () =>
        {
            if (_captionOnly && sampleTick++ % 5 != 0) return;
            _budget.Sample();
            UpdateTooltip(Meter.Sample(WebSurface.ControllerCount));
        });
        _modeTimer = UiThread.Every(TimeSpan.FromSeconds(1), ModeTick);
        Log.Write($"ready in {started.ElapsedMilliseconds}ms");
        LogDisplays();
    }

    bool _environmentWarning;
    void EnvironmentFailed()
    {
        if (_quitting || _environmentWarning) return;
        _environmentWarning = true;
        UiThread.Run(() =>
        {
            if (!_quitting) MessageBox("Flow 화면을 열지 못했어요. WebView2 설치 상태와 로그를 확인해 주세요.\n" + FlowPaths.Logs, "Flow");
        });
    }

    void SettingsRecovered()
    {
        FlowSettings.Resumed -= SettingsRecovered;
        if (_quitting || !Screens.Available) return;
        Toast?.Pop(Screens.Roles().Work, S.ToastPosition, FlowSettings.Recovered
            ? "손상된 설정을 백업하고 기본값으로 복구했어요"
            : "설정을 다시 읽었어요. 일부 설정은 다음 실행부터 적용돼요");
    }

    public async void Quit(bool relaunch = false)
    {
        if (_quitting) return;
        _quitting = true;
        _feedLoad?.Cancel();
        FlowSettings.Resumed -= SettingsRecovered;
        Pear.Connection.Settled -= PearSettled;
        _pearWatch?.Dispose();
        _testCancel?.Cancel();
        if (_testRun != null) await _testRun;
        _monitor?.Dispose();
        _track.Lifetime.Cancel();
        Media.Stop();
        _lyricsCts?.Cancel();
        _search?.Cancel();
        Lyrics.ForgetNext();
        WebSurface.Reshown -= Replay;
        WebSurface.DisplayScaleChanged -= CheckDisplayScale;
        WebSurface.EnvironmentFailed -= EnvironmentFailed;
        WebSurface.LostSurface -= OnSurfaceLost;
        try { MediaKeys.Stop(); StopStageBeat(); StopRemote(); } catch (Exception) { }
        Log.Write(relaunch ? "quit: launcher rebuild, keeping Pear running" : "quit");
        // Whatever happens below, the process ends within a few seconds.
        _ = Task.Delay(TimeSpan.FromSeconds(6)).ContinueWith(_ => { Log.Write("quit: forced exit"); Log.Flush(); Environment.Exit(0); });

        StopUpdates();
        DesktopPointer.Clear();
        StopPearUpdates();
        Audio.OutputDevicesChanged -= OutputsChanged;
        Audio.StopWatchingOutputDevices();
        Audio.KillRouteHelpers();
        _accountCts?.Cancel();
        _meterTimer?.Dispose();
        _modeTimer?.Dispose();
        _idleTimer?.Dispose();
        _volumeTimer?.Dispose();
        _volume.Player(false, false, false);
        _volumeProcess?.Dispose();
        _syncTimer?.Dispose();
        _hotkeys?.Release();
        _tray?.Dispose();
        foreach (var s in Live.ToList()) s.HideNow(); // gone from the screen at once
        Lyrics.FlushOffsets();
        FlowSettings.SaveNow();

        if (!relaunch && !FlowSettings.SaveBlocked && S.PearWithFlow && PearProcess.IsRunning())
        {
            // Ask Pear to quit; if its API isn't up (e.g. it was just started) or it doesn't listen, close it.
            try { await Pear.QuitAsync().WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
            for (var i = 0; i < 10 && PearProcess.IsRunning(); i++) await Task.Delay(150);
            if (PearProcess.IsRunning()) PearProcess.Kill();
        }

        foreach (var s in Live.ToList()) s.Close();
        _host.Dispose();
        Log.Write("quit: surfaces closed");
        Program.Quit();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);
    static void MessageBox(string text, string caption) => MessageBoxW(0, text, caption, 0x40 /* info */);
}
