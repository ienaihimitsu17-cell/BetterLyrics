using System.Runtime.InteropServices;
using Flow.Services;
using Flow.Surfaces;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Flow;

/// <summary>
/// Flow starts here. Everything is created once: the tray, the shortcuts, the media reader and every
/// screen. After that, screens are only shown and hidden.
/// </summary>
public partial class App : Application
{
    const int HotkeyWidget = 1;

    Mutex? _single;
    MessageWindow? _host;
    Tray? _tray;
    WidgetSurface? _widget;
    DispatcherQueueTimer? _meterTimer;
    CancellationTokenSource? _lyricsCts;
    string _lyricsKey = "";
    bool _hotkeyOk;

    internal MediaService Media { get; private set; } = null!;
    internal PearClient Pear { get; } = new();
    internal LyricsService Lyrics { get; } = new();
    internal UsageMeter Meter { get; } = new();

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Log.Write($"unhandled: {e.Exception}");
            e.Handled = true; // keep running; the log says what happened
        };
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write($"task: {e.Exception}"); e.SetObserved(); };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        _single = new Mutex(true, @"Local\Flow.SingleInstance", out var first);
        if (!first)
        {
            Exit(); // already running: the tray icon is the way in
            return;
        }

        var started = System.Diagnostics.Stopwatch.StartNew();
        Log.Write($"--- Flow {typeof(App).Assembly.GetName().Version} starting");
        FlowSettings.Load();
        var ui = DispatcherQueue.GetForCurrentThread();

        _host = new MessageWindow();
        _host.Message += OnHostMessage;
        _hotkeyOk = Native.RegisterHotKey(_host.Handle, HotkeyWidget, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, '2');
        if (!_hotkeyOk) Log.Write("Ctrl+Alt+2 is taken by another app (BetterLyrics?)");

        _tray = new Tray(_host);
        _tray.LeftClick += ToggleWidget;
        _tray.RightClick += ShowTrayMenu;

        Media = new MediaService(ui);
        Media.Changed += OnSongChanged;

        try
        {
            _widget = new WidgetSurface(this);
            await _widget.InitAsync();
            Meter.Attach(await WebSurface.Environment);
            if (FlowSettings.Current.WidgetVisible) _widget.Show();
        }
        catch (Exception ex)
        {
            Log.Write($"widget failed to start: {ex}");
            MessageBox("Flow 위젯을 열지 못했어요. 로그를 확인해 주세요:\n" + FlowPaths.Logs, "Flow");
        }

        await Media.StartAsync();
        _ = RefreshVolumeAsync();

        _meterTimer = ui.CreateTimer();
        _meterTimer.Interval = TimeSpan.FromSeconds(2);
        _meterTimer.Tick += (_, _) => UpdateTooltip(Meter.Sample());
        _meterTimer.Start();

        Log.Write($"ready in {started.ElapsedMilliseconds}ms");
    }

    // ---- song, lyrics, volume ----

    void OnSongChanged(NowPlaying now)
    {
        _widget?.Post(new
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
        });

        if (now.Key != _lyricsKey)
        {
            _lyricsKey = now.Key;
            _ = LoadLyricsAsync(now);
            if (now.IsPear) _ = RefreshLikedAsync();
        }
        UpdateTooltip(Meter.Last);
    }

    async Task LoadLyricsAsync(NowPlaying song)
    {
        _lyricsCts?.Cancel();
        var cts = _lyricsCts = new CancellationTokenSource();
        _widget?.Post(new { type = "lyrics", key = song.Key, synced = false, lines = Array.Empty<object>(), loading = true });
        try
        {
            var found = await Lyrics.GetAsync(song, cts.Token);
            if (cts.IsCancellationRequested) return;
            _widget?.Post(new { type = "lyrics", key = found.Key, synced = found.Synced, lines = found.Lines.Select(l => new { t = l.T, text = l.Text }), source = found.Source });
        }
        catch (OperationCanceledException) { }
    }

    async Task RefreshLikedAsync()
    {
        var liked = await Pear.GetLikedAsync();
        if (liked != null) _widget?.Post(new { type = "liked", value = liked.Value });
    }

    internal async Task LikeAsync()
    {
        if (!Media.Current.IsPear) return;
        if (await Pear.LikeAsync()) await RefreshLikedAsync();
    }

    async Task RefreshVolumeAsync()
    {
        var v = await Pear.GetVolumeAsync();
        if (v != null) _widget?.Post(new { type = "volume", value = v.Value });
    }

    /// <summary>Mouse wheel on the widget: Pear's volume in steps of 4; other players get the system volume keys.</summary>
    internal async Task NudgeVolumeAsync(int direction)
    {
        if (Media.Current.IsPear)
        {
            var current = Pear.LastVolume ?? await Pear.GetVolumeAsync();
            if (current != null)
            {
                var next = Math.Clamp(current.Value + direction * 4, 0, 100);
                _widget?.Post(new { type = "volume", value = next, show = true });
                await Pear.SetVolumeAsync(next);
                return;
            }
        }
        byte key = direction > 0 ? (byte)0xAF : (byte)0xAE; // VK_VOLUME_UP / DOWN
        Native.keybd_event(key, 0, 0, 0);
        Native.keybd_event(key, 0, 2 /* KEYUP */, 0);
    }

    // ---- tray, menus, shortcuts ----

    bool OnHostMessage(uint msg, nint wParam, nint lParam)
    {
        if (msg == Native.WM_HOTKEY && wParam == HotkeyWidget) { ToggleWidget(); return true; }
        return false;
    }

    void ToggleWidget()
    {
        if (_widget == null) return;
        if (_widget.IsShown) _widget.Hide(); else _widget.Show();
        FlowSettings.Current.WidgetVisible = _widget.IsShown;
        FlowSettings.Save();
    }

    void UpdateTooltip(UsageSample usage)
    {
        var song = Media?.Current is { Title.Length: > 0 } s ? $"{s.Title} · {s.Artist}" : "재생 중인 곡 없음";
        _tray?.SetTooltip($"Flow — {song}\n{usage.Short}");
    }

    enum Cmd { Show = 1, Small, Normal, Large, StyleCover, StyleAlbum, StyleMinimal, StyleGlass, Reset, Usage, Logs, Quit }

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

    internal void ShowWidgetMenu()
    {
        if (_host == null) return;
        var items = SizeAndStyleItems().Append(Services.MenuItem.Separator)
            .Append(new Services.MenuItem((int)Cmd.Show, _hotkeyOk ? "위젯 숨기기\tCtrl+Alt+2" : "위젯 숨기기"));
        Run((Cmd)PopupMenu.Show(_host.Handle, items));
    }

    void ShowTrayMenu()
    {
        if (_host == null) return;
        var shown = _widget?.IsShown == true;
        var items = new List<Services.MenuItem>
        {
            new((int)Cmd.Show, (shown ? "위젯 숨기기" : "위젯 보이기") + (_hotkeyOk ? "\tCtrl+Alt+2" : "")),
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
            case Cmd.Show: ToggleWidget(); break;
            case Cmd.Small: _widget?.SetSize(WidgetSize.Small); break;
            case Cmd.Normal: _widget?.SetSize(WidgetSize.Normal); break;
            case Cmd.Large: _widget?.SetSize(WidgetSize.Large); break;
            case Cmd.StyleCover: _widget?.SetStyle(WidgetStyle.Cover); break;
            case Cmd.StyleAlbum: _widget?.SetStyle(WidgetStyle.Album); break;
            case Cmd.StyleMinimal: _widget?.SetStyle(WidgetStyle.Minimal); break;
            case Cmd.StyleGlass: _widget?.SetStyle(WidgetStyle.Glass); break;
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

    void Quit()
    {
        Log.Write("quit");
        _meterTimer?.Stop();
        if (_host != null) Native.UnregisterHotKey(_host.Handle, HotkeyWidget);
        _tray?.Dispose();
        _host?.Dispose();
        _single?.ReleaseMutex();
        Exit();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);
    static void MessageBox(string text, string caption) => MessageBoxW(0, text, caption, 0x40 /* info */);
}
